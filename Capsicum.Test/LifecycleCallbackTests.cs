#nullable enable
using System;
using System.Collections.Generic;
using Capsicum.Interfaces;
using NUnit.Framework;

namespace Capsicum.Test;

[TestFixture]
public class LifecycleCallbackTests {
    private readonly record struct Meter(int Value) : IComponent;
    private readonly record struct Marker : IComponent;
    private readonly record struct Tail : IComponent;

    [Test]
    public void A_removed_component_cannot_be_reinserted_into_the_departing_slot() {
        var pool = new Pool();
        var owner = pool.CreateEntity().Add(new Meter(1)).AddComponent(new FakeComponent());
        var calls = 0;
        pool.StructComponents<Meter>().Removed += (Entity e, in Meter value) => {
            Assert.Throws<InvalidOperationException>(() => e.Add(new Meter(777)));
            calls++;
        };
        pool.Components<FakeComponent>().Removed += (e, component) => {
            Assert.Throws<InvalidOperationException>(() => e.AddComponent(component));
            calls++;
        };
        pool.RecycleEntity(owner, true);
        var next = pool.CreateEntity();
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(next.GetComponents(), Is.Empty);
        Assert.That(pool.StructComponents<Meter>().Count, Is.Zero);
        Assert.That(pool.Components<FakeComponent>().Count, Is.Zero);
    }

    [Test]
    public void Nested_bulk_removal_skips_the_current_release_and_visits_other_entities() {
        var pool = new Pool();
        var owner = pool.CreateEntity();
        var other = pool.CreateEntity();
        var calls = 0;
        pool.EntityRemoving += e => {
            calls++;
            if (e == owner) pool.RemoveAllEntities();
        };
        pool.RecycleEntity(owner);
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(other.IsEnabled, Is.False);
        Assert.That(pool.Count, Is.Zero);
        Assert.That(pool.CreateEntity().Handle.Index, Is.EqualTo(other.Handle.Index));
        Assert.That(pool.CreateEntity().Handle.Index, Is.EqualTo(owner.Handle.Index));
    }

    [TestCase("destroy")]
    [TestCase("remove")]
    [TestCase("recycle")]
    public void Teardown_guards_the_slot_but_allows_unrelated_creation(string release) {
        var pool = new Pool();
        var owner = pool.CreateEntity().Add(new Meter(1));
        var original = owner;
        Entity other = default;
        pool.StructComponents<Meter>().Removed += (Entity e, in Meter value) => {
            Assert.Throws<InvalidOperationException>(() => e.Destroy());
            Assert.Throws<InvalidOperationException>(() => pool.RecycleEntity(e));
            Assert.Throws<InvalidOperationException>(() => pool.RemoveEntity(e));
            Assert.Throws<InvalidOperationException>(() => e.Add(new Meter(777)));
            other = pool.CreateEntity().Add(new Meter(2));
        };

        if (release == "destroy") owner.Destroy(true);
        else if (release == "remove") pool.RemoveEntity(owner, true);
        else pool.RecycleEntity(owner, true);

        Assert.That(pool.Count, Is.EqualTo(1));
        Assert.That(pool.HasEntity(other));
        Assert.That(other.Read<Meter>().Value, Is.EqualTo(2));
        Assert.That(original.IsEnabled, Is.False);
        var next = pool.CreateEntity();
        Assert.That(next.Handle.Index, Is.EqualTo(original.Handle.Index));
        Assert.That(next.Handle.Generation, Is.EqualTo(original.Handle.Generation + 1));
        Assert.That(next, Is.Not.EqualTo(owner));
        Assert.That(next.HasComponent<Meter>(), Is.False);
        var extra = pool.CreateEntity();
        Assert.That(extra, Is.Not.EqualTo(next));
        Assert.That(extra.Handle.Index, Is.Not.EqualTo(next.Handle.Index));
        Assert.That(pool.Count, Is.EqualTo(3));
    }

    [Test]
    public void Removing_hooks_cannot_mutate_the_target_but_can_release_other_entities() {
        var pool = new Pool();
        var owner = pool.CreateEntity().Add(new Meter(1)).AddComponent(new FakeComponent());
        var other = pool.CreateEntity();
        var calls = 0;
        void Check(Entity e) {
            if (e != owner) return;
            calls++;
            Assert.That(e.Read<Meter>().Value, Is.EqualTo(1));
            Assert.Throws<InvalidOperationException>(() => e.Destroy());
            Assert.Throws<InvalidOperationException>(() => pool.RecycleEntity(e));
            Assert.Throws<InvalidOperationException>(() => pool.RemoveEntity(e));
            Assert.Throws<InvalidOperationException>(() => e.Add(new Marker()));
            Assert.Throws<InvalidOperationException>(() => e.Remove<Meter>());
            Assert.Throws<InvalidOperationException>(() => e.Replace(new Meter(3)));
            Assert.Throws<InvalidOperationException>(() => e.AddComponent(new OtherComponent()));
            Assert.Throws<InvalidOperationException>(() => e.RemoveComponent<FakeComponent>());
            Assert.Throws<InvalidOperationException>(() => e.ReplaceComponent(new FakeComponent()));
            Assert.Throws<InvalidOperationException>(() => e.RemoveAllComponents());
            if (other.IsEnabled) pool.RemoveEntity(other);
        }
        pool.EntityRemoving += Check;
        pool.OnEntityRemoving += (_, args) => Check(args.Entity);
        pool.RemoveEntity(owner);
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(pool.Count, Is.Zero);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Throwing_subscriber_leaves_a_live_entity_available_for_retry(bool before) {
        var pool = new Pool();
        var owner = pool.CreateEntity().Add(new Meter(1));
        var handle = owner.Handle;
        var fail = true;
        void Fail() {
            if (fail) throw new ApplicationException();
        }
        if (before) pool.EntityRemoving += _ => Fail();
        else pool.StructComponents<Meter>().Removed += (Entity e, in Meter hp) => Fail();

        Assert.Throws<ApplicationException>(() => pool.RecycleEntity(owner, true));
        Assert.That(pool.IsAlive(handle));
        Assert.That(pool.Count, Is.EqualTo(1));
        fail = false;
        owner.Add(new Marker());
        pool.RecycleEntity(owner, true);
        var next = pool.CreateEntity();
        Assert.That(next.Handle.Index, Is.EqualTo(owner.Handle.Index));
        Assert.That(next.Handle.Generation, Is.EqualTo(handle.Generation + 1));
        Assert.That(next.HasComponent<Marker>(), Is.False);
        Assert.That(pool.CreateEntity(), Is.Not.EqualTo(next));
    }

    [TestCase("add")]
    [TestCase("remove")]
    [TestCase("replace")]
    [TestCase("class add")]
    [TestCase("class remove")]
    [TestCase("class replace")]
    [TestCase("all")]
    public void A_fluent_call_never_returns_or_continues_on_a_replacement(string operation) {
        var pool = new Pool();
        var owner = pool.CreateEntity();
        if (operation != "add") owner.Add(new Meter(1));
        if (operation != "class add") owner.AddComponent(new FakeComponent());
        if (operation == "all") owner.Add(new Tail());
        Entity replacement = default;
        var late = 0;
        void Reuse(Entity e) {
            pool.RecycleEntity(e);
            replacement = pool.CreateEntity().Add(new Meter(999)).AddComponent(new FakeComponent()).Add(new Tail());
        }

        var store = pool.StructComponents<Meter>();
        var classes = pool.Components<FakeComponent>();
        switch (operation) {
            case "add":
                store.Added += (Entity e, in Meter m) => { if (m.Value != 999) Reuse(e); };
                break;
            case "remove":
            case "all":
                store.Removed += (Entity e, in Meter m) => Reuse(e);
                break;
            case "replace":
                store.Replaced += (Entity e, in Meter oldValue, in Meter current) => Reuse(e);
                break;
            case "class add":
                classes.Added += (e, _) => { if (owner.IsEnabled) Reuse(e); };
                classes.Added += (e, c) => { if (e.GetComponent<FakeComponent>() != c) late++; };
                break;
            case "class remove":
                classes.Removed += (e, _) => Reuse(e);
                classes.Removed += (e, _) => late++;
                break;
            case "class replace":
                classes.Replaced += (e, _, _) => Reuse(e);
                classes.Replaced += (e, _, _) => late++;
                break;
        }

        Entity Change() => operation switch {
            "add" => owner.Add(new Meter(1)),
            "remove" => owner.Remove<Meter>(),
            "replace" => owner.Replace(new Meter(2)),
            "class add" => owner.AddComponent(new FakeComponent()),
            "class remove" => owner.RemoveComponent<FakeComponent>(),
            "class replace" => owner.ReplaceComponent(new FakeComponent()),
            _ => owner.RemoveAllComponents(true)
        };
        Assert.Throws<InvalidOperationException>(() => Change().Add(new Marker()));
        Assert.That(owner.IsEnabled, Is.False);
        Assert.That(late, Is.Zero);
        Assert.That(replacement.Handle.Index, Is.EqualTo(owner.Handle.Index));
        Assert.That(replacement.Handle.Generation, Is.Not.EqualTo(owner.Handle.Generation));
        Assert.That(replacement.HasComponent<Marker>(), Is.False);
        Assert.That(replacement.HasComponent<FakeComponent>());
        Assert.That(replacement.HasComponent<Tail>());
        Assert.That(replacement.Read<Meter>().Value, Is.EqualTo(999));
    }

    [Test]
    public void Created_subscribers_and_return_never_follow_a_recycled_slot() {
        var pool = new Pool();
        var first = true;
        var calls = 0;
        pool.OnEntityCreated += (_, args) => {
            if (!first) return;
            first = false;
            pool.RecycleEntity(args.Entity);
            pool.CreateEntity().Add(new Meter(999));
        };
        pool.OnEntityCreated += (_, args) => calls++;
        Assert.Throws<InvalidOperationException>(() => pool.CreateEntity().Add(new Marker()));
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(pool.Count, Is.EqualTo(1));
        foreach (var e in pool) Assert.That(e.HasComponent<Marker>(), Is.False);
    }

    private sealed class DestroyAspect : IEntityAspect {
        public void Setup(Entity entity) => entity.Destroy();
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Creation_cannot_list_or_populate_a_released_slot(bool aspect) {
        var pool = new Pool();
        Entity pending = default;
        pool.OnEntityCreated += (_, args) => pending = args.Entity;
        IEnumerable<IComponent> Components() {
            pending.Destroy();
            yield return new Marker();
        }
        if (aspect) Assert.Throws<InvalidOperationException>(() => pool.CreateEntity(new DestroyAspect()));
        else Assert.Throws<InvalidOperationException>(() => pool.CreateEntity(Components()));
        Assert.That(pool.Count, Is.Zero);
        Assert.That(pool.CreateEntity().HasComponent<Marker>(), Is.False);
    }
}
