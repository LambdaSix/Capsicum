#nullable enable
using System;
using System.Collections.Generic;
using Capsicum.Events;
using Capsicum.Interfaces;
using NUnit.Framework;

namespace Capsicum.Test;

[TestFixture]
public class EntityRefTests {
    private readonly record struct Link(int Value, object Tag) : IComponent;

    [Test]
    public void IdentityIncludesTheIssuingPoolAndSurvivesReleaseAsADictionaryKey() {
        var pool = new Pool();
        var entity = pool.CreateEntity();
        var foreign = new Entity().Capture();
        var target = entity.Capture();
        Assert.That(target.Handle, Is.EqualTo(foreign.Handle));
        Assert.That(target != foreign);
        Assert.That(target == entity.Capture());
        Assert.That(target.TryResolve(pool, out var resolved));
        Assert.That(resolved, Is.SameAs(entity));
        Assert.That(foreign.TryResolve(pool, out var wrong), Is.False);
        Assert.That(wrong, Is.Null);

        var keys = new Dictionary<EntityRef, int> { [target] = 1, [foreign] = 2, [default] = 3 };
        var copy = entity.Capture();
        pool.RemoveEntity(entity);
        var next = pool.CreateEntity().Capture();
        Assert.That(next.Handle.Index, Is.EqualTo(target.Handle.Index));
        Assert.That(keys[copy], Is.EqualTo(1));
        Assert.That(keys.ContainsKey(next), Is.False);
        Assert.That(entity.Capture(), Is.EqualTo(default(EntityRef)));
        Assert.That(entity.TryRead<Health>(out var hp), Is.False);
        Assert.That(hp.Points, Is.Zero);
        AssertInvalid(default, pool);
        AssertInvalid(target, pool);
    }

    private static void AssertInvalid(EntityRef target, Pool pool) {
        Assert.That(target.IsAlive, Is.False);
        Assert.That(target.TryResolve(pool, out var result), Is.False);
        Assert.That(result, Is.Null);
        Assert.That(target.TryRead<Health>(out var hp), Is.False);
        Assert.That(hp.Points, Is.Zero);
        Assert.That(target.TryGetComponent<FakeComponent>(out var component), Is.False);
        Assert.That(component, Is.Null);
        Assert.Throws<InvalidOperationException>(() => target.Read<Health>());
        Assert.Throws<InvalidOperationException>(() => target.Ref<Health>().Points++);
        Assert.Throws<InvalidOperationException>(() => target.Replace(new Health(0)));
        Assert.Throws<InvalidOperationException>(() => target.Dirty<Health>());
    }

    [Test]
    public void OptionalReadsHandleAbsentStoresHolesAndSparseBoundsAndCopyShallowly() {
        var pool = new Pool();
        var first = pool.CreateEntity();
        var target = first.Capture();
        void Miss(Entity entity) {
            Assert.That(entity.TryRead<Link>(out var a), Is.False);
            Assert.That(a, Is.EqualTo(default(Link)));
            Assert.That(entity.Capture().TryRead<Link>(out var b), Is.False);
            Assert.That(b, Is.EqualTo(default(Link)));
        }

        Miss(first);
        var tag = new object();
        first.Add(new Link(7, tag));
        for (var i = 0; i < 8; i++) Miss(pool.CreateEntity());
        Assert.That(first.TryRead<Link>(out var original));
        Assert.That(target.TryRead<Link>(out var copy));
        target.Replace(new Link(12, new object()));
        Assert.That(copy, Is.EqualTo(original));
        Assert.That(copy.Tag, Is.SameAs(tag));
        Assert.That(copy.Value, Is.EqualTo(7));
        Assert.That(target.Read<Link>().Value, Is.EqualTo(12));
        first.Remove<Link>();
        Miss(first);
    }

    [Test]
    public void ClassAccessReturnsTheInstanceAndOrderKeysRequireReplacement() {
        var pool = new Pool();
        var order = pool.OrderBy<Serial>();
        var first = pool.CreateEntity().Add(new Serial(1)).AddComponent(new FakeComponent());
        var second = pool.CreateEntity().Add(new Serial(2));
        var target = first.Capture();
        Assert.That(target.TryGetComponent<FakeComponent>(out var component));
        component!.Name = "changed";
        Assert.That(first.GetComponent<FakeComponent>().Name, Is.EqualTo("changed"));
        Assert.That(target.TryRead<Serial>(out var serial));
        Assert.That(serial.Value, Is.EqualTo(1));
        Assert.Throws<InvalidOperationException>(() => target.Ref<Serial>());
        target.Replace(new Serial(3));
        var ordered = new List<Entity>();
        foreach (var entity in order) ordered.Add(entity);
        Assert.That(ordered, Is.EqualTo(new[] { second, first }));
    }

    [Test]
    public void CollectedAndDirectedTargetsDoNotFollowRecyclingDuringDispatch() {
        var pool = new Pool();
        var first = pool.CreateEntity();
        var second = pool.CreateEntity().Add(new Health(2));
        first.Add(new Health(1));
        var collected = new List<EntityRef>();
        pool.QueryRefsInto(pool.Query().With<Health>(), collected);
        Assert.That(collected, Is.EqualTo(new[] { first.Capture(), second.Capture() }));
        var bus = new EntityEventBus();
        var changes = 0;
        pool.StructComponents<Health>().Changed += (Entity e, in Health h, string? field) => changes++;
        bus.Subscribe<Health, int>(0, (Entity<Health> receiver, ref int count) => {
            count++;
            pool.RecycleEntity(receiver.Owner);
            var replacement = pool.CreateEntity().Add(new Health(42)).AddComponent(new FakeComponent());
            Assert.That(replacement, Is.SameAs(first));
            Assert.That(replacement.Handle.Index, Is.EqualTo(collected[0].Handle.Index));
            Assert.That(receiver.Target, Is.EqualTo(collected[0]));
            AssertInvalid(receiver.Target, pool);
        });
        bus.Subscribe<Health, int>(1, (Entity<Health> receiver, ref int count) => count++);
        var calls = 0;
        bus.Raise(first, ref calls);
        Assert.That(calls, Is.EqualTo(1));
        foreach (var target in collected) {
            if (!target.TryRead<Health>(out _)) continue;
            target.Ref<Health>().Points++;
            target.Dirty<Health>();
        }
        Assert.That(changes, Is.EqualTo(1));
        Assert.That(first.Read<Health>().Points, Is.EqualTo(42));
        Assert.That(second.Read<Health>().Points, Is.EqualTo(3));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RecyclingInsideANotificationStopsDeliveryToTheReplacement(bool replace) {
        var pool = new Pool();
        var target = pool.CreateEntity().Add(new Health(1)).Capture();
        var store = pool.StructComponents<Health>();
        var late = 0;
        void Reuse(Entity entity) {
            pool.RecycleEntity(entity);
            pool.CreateEntity().Add(new Health(9));
        }
        store.Replaced += (Entity e, in Health old, in Health current) => Reuse(e);
        store.Replaced += (Entity e, in Health old, in Health current) => late++;
        store.Changed += (Entity e, in Health current, string? field) => Reuse(e);
        store.Changed += (Entity e, in Health current, string? field) => late++;
        if (replace) target.Replace(new Health(2));
        else target.Dirty<Health>();
        Assert.That(target.IsAlive, Is.False);
        Assert.That(late, Is.Zero);
    }
}
