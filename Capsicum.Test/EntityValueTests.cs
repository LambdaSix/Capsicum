#nullable enable
using System;
using System.Collections.Generic;
using Capsicum.Events;
using Capsicum.Exceptions;
using Capsicum.Interfaces;
using NUnit.Framework;

namespace Capsicum.Test;

[TestFixture]
public class EntityValueTests {
    private readonly record struct Link(int Value, object Tag) : IComponent;

    [Test]
    public void OnlyTheStandaloneConstructorMintsPubliclyAndDefaultDoesNotAllocateASlot() {
        Assert.That(typeof(Entity).IsValueType);
        Assert.That(typeof(Entity).GetConstructors(), Has.Length.EqualTo(1));
        Assert.That(typeof(Entity).GetProperty(nameof(Entity.Handle))!.CanWrite, Is.False);
        Assert.That(typeof(Entity).GetProperty(nameof(Entity.Pool))!.CanWrite, Is.False);
        var empty = (new Entity[1])[0];
        Assert.That(empty, Is.EqualTo(default(Entity)));
        Assert.That(empty.Pool, Is.Null);
        Assert.That(empty.Handle.IsValid, Is.False);
        empty.Destroy();
        Assert.Throws<InvalidOperationException>(() => empty.Add(new Health(1)));

        var standalone = new Entity();
        Assert.That(standalone.Pool.Count, Is.EqualTo(1));
        Assert.That(standalone.Pool.HasEntity(standalone));
    }

    [Test]
    public void LiveUnlistedIdentitiesResolveButOnlyListedGenerationsAppearInSlotOrder() {
        var pool = new Pool();
        var hidden = pool.CreateEntity(false).Add(new Health(7));
        var listed = pool.CreateEntity().Add(new Health(8));
        Assert.That(pool.TryGetEntity(hidden.Handle, out var resolved));
        Assert.That(resolved, Is.EqualTo(hidden));
        Assert.That(resolved.Read<Health>().Points, Is.EqualTo(7));
        var query = pool.Query().With<Health>();
        var matches = new List<Entity>();
        pool.QueryInto(query, matches);
        Assert.That(matches, Is.EqualTo(new[] { listed }));

        hidden.Destroy();
        var next = pool.CreateEntity().Add(new Health(9));
        Assert.That(next.Handle.Index, Is.EqualTo(hidden.Handle.Index));
        Assert.That(next.Handle.Generation, Is.Not.EqualTo(hidden.Handle.Generation));
        Assert.That(resolved.TryRead<Health>(out _), Is.False);
        pool.QueryInto(query, matches);
        Assert.That(matches, Is.EqualTo(new[] { next, listed }));
        Assert.That(pool, Is.EqualTo(matches));
    }

    [Test]
    public void ReassigningTheCallersVariableDuringDispatchCannotRedirectAFluentChain() {
        var pool = new Pool();
        var receiver = pool.CreateEntity();
        var first = receiver;
        var second = pool.CreateEntity();
        pool.StructComponents<Health>().Added += (Entity e, in Health hp) => receiver = second;
        receiver.Add(new Health(2)).AddComponent(new FakeComponent());
        Assert.That(receiver, Is.EqualTo(second));
        Assert.That(first.HasComponent<FakeComponent>());
        Assert.That(second.HasComponent<FakeComponent>(), Is.False);
    }

    [Test]
    public void IdentityIncludesTheIssuingPoolAndSurvivesReleaseAsADictionaryKey() {
        var pool = new Pool();
        var entity = pool.CreateEntity();
        var foreign = new Entity();
        var target = entity;
        Assert.That(target.Handle, Is.EqualTo(foreign.Handle));
        Assert.That(target != foreign);
        Assert.That(target == entity);
        Assert.That(pool.TryGetEntity(target.Handle, out var resolved));
        Assert.That(resolved, Is.EqualTo(entity));
        Assert.That(pool.HasEntity(foreign), Is.False);
        Assert.That(foreign.Pool.HasEntity(foreign));
        var set = new HashSet<Entity> { target, foreign, default };
        Assert.That(set.Count, Is.EqualTo(3));

        var keys = new Dictionary<Entity, int> { [target] = 1, [foreign] = 2, [default] = 3 };
        var copy = entity;
        pool.RemoveEntity(entity);
        var next = pool.CreateEntity();
        Assert.That(next.Handle.Index, Is.EqualTo(target.Handle.Index));
        Assert.That(keys[copy], Is.EqualTo(1));
        Assert.That(keys.ContainsKey(next), Is.False);
        Assert.That(entity, Is.Not.EqualTo(default(Entity)));
        Assert.That(next.Handle.Generation, Is.Not.EqualTo(entity.Handle.Generation));
        Assert.That(set.Contains(resolved));
        Assert.That(set.Contains(next), Is.False);
        Assert.That(entity.TryRead<Health>(out var hp), Is.False);
        Assert.That(hp.Points, Is.Zero);
        AssertInvalid(default, pool);
        AssertInvalid(target, pool);
    }

    private static void AssertInvalid(Entity target, Pool pool) {
        Assert.That(target.IsEnabled, Is.False);
        Assert.That(pool.TryGetEntity(target.Handle, out var result), Is.False);
        Assert.That(result, Is.EqualTo(default(Entity)));
        Assert.That(target.TryRead<Health>(out var hp), Is.False);
        Assert.That(hp.Points, Is.Zero);
        Assert.That(target.TryGetComponent<FakeComponent>(out var component), Is.False);
        Assert.That(component, Is.Null);
        Assert.Throws<ComponentNotRegisteredException>(() => target.Read<Health>());
        Assert.Throws<ComponentNotRegisteredException>(() => target.Ref<Health>().Points++);
        Assert.Throws<ComponentNotRegisteredException>(() => target.Replace(new Health(0)));
        Assert.Throws<ComponentNotRegisteredException>(() => target.Dirty<Health>());
    }

    [Test]
    public void OptionalReadsHandleAbsentStoresHolesAndSparseBoundsAndCopyShallowly() {
        var pool = new Pool();
        var first = pool.CreateEntity();
        var target = first;
        void Miss(Entity entity) {
            Assert.That(entity.TryRead<Link>(out var a), Is.False);
            Assert.That(a, Is.EqualTo(default(Link)));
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
        var target = first;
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
        var collected = new List<Entity>();
        pool.QueryInto(pool.Query().With<Health>(), collected);
        Assert.That(collected, Is.EqualTo(new[] { first, second }));
        var bus = new EntityEventBus();
        var changes = 0;
        pool.StructComponents<Health>().Changed += (Entity e, in Health h, string? field) => changes++;
        Entity replacement = default;
        bus.Subscribe<Health, int>(0, (Entity<Health> receiver, ref int count) => {
            count++;
            pool.RecycleEntity(receiver.Owner);
            replacement = pool.CreateEntity().Add(new Health(42)).AddComponent(new FakeComponent());
            Assert.That(replacement.Handle.Generation, Is.Not.EqualTo(first.Handle.Generation));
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
        AssertInvalid(first, pool);
        first.Destroy();
        Assert.Throws<ComponentNotRegisteredException>(() => first.RemoveComponent<FakeComponent>());
        Assert.Throws<ComponentNotRegisteredException>(() => first.ReplaceComponent(new FakeComponent()));
        Assert.Throws<ComponentNotRegisteredException>(() => first.Remove<Health>());
        Assert.Throws<ArgumentException>(() => bus.Raise(first, ref calls));
        Assert.That(replacement.Read<Health>().Points, Is.EqualTo(42));
        Assert.That(replacement.HasComponent<FakeComponent>());
        Assert.That(second.Read<Health>().Points, Is.EqualTo(3));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RecyclingInsideANotificationStopsDeliveryToTheReplacement(bool replace) {
        var pool = new Pool();
        var target = pool.CreateEntity().Add(new Health(1));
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
        if (replace) Assert.Throws<InvalidOperationException>(() => target.Replace(new Health(2)));
        else target.Dirty<Health>();
        Assert.That(target.IsEnabled, Is.False);
        Assert.That(late, Is.Zero);
    }
}
