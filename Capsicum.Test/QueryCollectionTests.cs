using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Capsicum.Test;

[TestFixture]
public class QueryCollectionTests {
    private struct Positive : IReadPredicate<Health>, IReadPredicate<Health, Mood> {
        public int Visits;
        public bool Match(scoped in Health health) {
            Visits++;
            return health.Points > 0;
        }
        public bool Match(scoped in Health health, scoped in Mood mood) =>
            Match(in health) && health.Points == mood.Anger;
    }

    private struct Callback(Action<int> action) : IReadPredicate<Health>, IReadPredicate<Health, Mood> {
        public bool Match(scoped in Health health) {
            var before = health.Points;
            action(before);
            Assert.That(health.Points, Is.EqualTo(before));
            return true;
        }
        public bool Match(scoped in Health health, scoped in Mood mood) {
            var before = mood.Anger;
            Match(in health);
            Assert.That(mood.Anger, Is.EqualTo(before));
            return true;
        }
    }

    private static Entity[] Results(EntityBuffer buffer) =>
        Enumerable.Range(0, buffer.Count).Select(i => buffer[i]).ToArray();

    [TestCase(0, 0)]
    [TestCase(8, 8)]
    [TestCase(5, 8)]
    [TestCase(8, 5)]
    [TestCase(6, 6)]
    [TestCase(4, 5)]
    public void JoinFollowsQueryOrderBeforeAndAfterChurn(int healthCount, int moodCount) {
        var pool = new Pool();
        var buffer = new EntityBuffer();
        var entities = Enumerable.Range(0, 8).Select(_ => pool.CreateEntity()).ToArray();
        for (var i = 0; i < healthCount; i++) entities[i].Add(new Health(i));
        for (var i = 7; i >= 8 - moodCount; i--) entities[i].Add(new Mood { Anger = i });
        entities[2].AddComponent(new FakeComponent());
        entities[4].AddComponent(new OtherComponent());
        pool.CreateEntity(false).Add(new Health(9)).Add(new Mood { Anger = 9 });
        var query = pool.Query().Without<FakeComponent>().Without<OtherComponent>();

        void Compare() {
            var matches = new List<Entity>();
            var expected = new Positive();
            foreach (var entity in query.With<Health>().With<Mood>())
                if (expected.Match(entity.Read<Health>(), entity.Read<Mood>())) matches.Add(entity);
            var actual = new Positive();
            query.CollectWhere<Health, Mood, Positive>(buffer, ref actual);
            Assert.That(actual.Visits, Is.EqualTo(expected.Visits));
            Assert.That(Results(buffer), Is.EqualTo(matches));
        }

        Compare();
        pool.RemoveEntity(entities[3]);
        pool.CreateEntity().Add(new Health(10)).Add(new Mood { Anger = 10 });
        Compare();
    }

    [Test]
    public void ExistingRequiredStoreCanDriveAndExclusionsApplyBeforeVisiting() {
        var pool = new Pool();
        var first = pool.CreateEntity().Add(new Health(1));
        var second = pool.CreateEntity().Add(new Health(2));
        pool.CreateEntity().Add(new Health(3));
        second.AddComponent(new FakeComponent());
        first.AddComponent(new FakeComponent());
        var query = pool.Query().With<FakeComponent>().Without<OtherComponent>();
        var buffer = new EntityBuffer();
        var predicate = new Positive();
        query.CollectWhere<Health, Positive>(buffer, ref predicate);
        Assert.That(Results(buffer), Is.EqualTo(new[] { second, first }));
        first.AddComponent(new OtherComponent());
        query.CollectWhere<Health, Positive>(buffer, ref predicate);
        Assert.That(predicate.Visits, Is.EqualTo(3));
        Assert.That(Results(buffer), Is.EqualTo(new[] { second }));
    }

    [Test]
    public void RetainedIdentitiesStayBoundToPoolAndGeneration() {
        var pool = new Pool();
        var other = new Pool();
        var original = pool.CreateEntity().Add(new Health(1));
        var foreign = other.CreateEntity().Add(new Health(1));
        pool.CreateEntity(false).Add(new Health(2));
        var predicate = new Positive();
        var buffer = new EntityBuffer();
        pool.Query().CollectWhere<Health, Positive>(buffer, ref predicate);
        Assert.That(predicate.Visits, Is.EqualTo(1));
        Assert.That(buffer[0].Handle, Is.EqualTo(foreign.Handle));
        Assert.That(other.HasEntity(buffer[0]), Is.False);
        pool.RemoveEntity(original);
        var replacement = pool.CreateEntity().Add(new Health(2));
        Assert.That(replacement.Handle.Index, Is.EqualTo(original.Handle.Index));
        Assert.That(buffer[0].TryRead<Health>(out _), Is.False);
        other.Query().CollectWhere<Health, Positive>(buffer, ref predicate);
        Assert.That(Results(buffer), Is.EqualTo(new[] { foreign }));
        buffer.Clear();
        Assert.That(buffer.Count, Is.Zero);
    }

    [TestCase(typeof(Health))]
    [TestCase(typeof(Mood))]
    [TestCase(typeof(FakeComponent))]
    public void NestedChangesInvalidateTheOuterWalkEvenOnItsLastRow(Type type) {
        var pool = new Pool();
        pool.CreateEntity().Add(new Health(1)).Add(new Mood());
        var last = pool.CreateEntity().Add(new Health(2)).Add(new Mood());
        var output = new EntityBuffer();
        var inner = new EntityBuffer();
        var nested = new Callback(points => {
            if (points != 2) return;
            if (type == typeof(Health)) last.Remove<Health>();
            if (type == typeof(Mood)) last.Remove<Mood>();
            if (type == typeof(FakeComponent)) last.AddComponent(new FakeComponent());
        });
        var outer = new Callback(points => {
            if (points == 2) pool.Query().CollectWhere<Health, Callback>(inner, ref nested);
        });
        Assert.Throws<InvalidOperationException>(() =>
            pool.Query().Without<FakeComponent>().CollectWhere<Health, Mood, Callback>(output, ref outer));
        Assert.That(output.Count, Is.Zero);
        Assert.That(inner.Count, Is.EqualTo(type == typeof(Health) ? 0 : 2));
    }

    [Test]
    public void SnapshotSurvivesSwapRemovalAndRejectedRowStillInvalidatesTheWalk() {
        var pool = new Pool();
        var first = pool.CreateEntity().Add(new Health(1));
        pool.CreateEntity().Add(new Health(2));
        var buffer = new EntityBuffer();
        var predicate = new RemoveFirst(first);
        Assert.Throws<InvalidOperationException>(() => pool.Query().CollectWhere<Health, RemoveFirst>(buffer, ref predicate));
        Assert.That(predicate.Observed, Is.EqualTo(1));
        Assert.That(buffer.Count, Is.Zero);
    }

    private struct RemoveFirst(Entity first) : IReadPredicate<Health> {
        public int Observed;
        public bool Match(scoped in Health value) {
            first.Remove<Health>();
            Observed = value.Points;
            return false;
        }
    }

    [Test]
    public void ReplacingRowsKeepsCurrentSnapshotsAndChangesFutureVisits() {
        var pool = new Pool();
        var first = pool.CreateEntity().Add(new Health(1)).Add(new Mood { Anger = 1 });
        var last = pool.CreateEntity().Add(new Health(2)).Add(new Mood());
        var values = new List<int>();
        var predicate = new Callback(points => {
            values.Add(points);
            first.Replace(new Health(10)).Replace(new Mood());
            last.Replace(new Health(20));
        });
        var output = new EntityBuffer();
        pool.Query().CollectWhere<Health, Mood, Callback>(output, ref predicate);
        Assert.That(values, Is.EqualTo(new[] { 1, 20 }));
        Assert.That(Results(output), Is.EqualTo(new[] { first, last }));
    }

    [Test]
    public void FailedWalkClearsPartialResultsAndUnlocksTheBuffer() {
        var pool = new Pool();
        pool.CreateEntity().Add(new Health(1));
        pool.CreateEntity().Add(new Health(2));
        var buffer = new EntityBuffer();
        var inner = new Positive();
        var failure = new ApplicationException();
        var predicate = new Callback(points => {
            if (points != 2) return;
            Assert.Throws<InvalidOperationException>(buffer.Clear);
            Assert.Throws<InvalidOperationException>(() => pool.Query().CollectWhere<Health, Positive>(buffer, ref inner));
            throw failure;
        });
        Assert.That(Assert.Throws<ApplicationException>(() =>
            pool.Query().CollectWhere<Health, Callback>(buffer, ref predicate)), Is.SameAs(failure));
        Assert.That(buffer.Count, Is.Zero);
        pool.Query().CollectWhere<Health, Positive>(buffer, ref inner);
        Assert.That(buffer.Count, Is.EqualTo(2));
    }
}
