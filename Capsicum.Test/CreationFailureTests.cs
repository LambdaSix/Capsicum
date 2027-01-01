#nullable enable
using System;
using System.Collections.Generic;
using Capsicum.Exceptions;
using Capsicum.Interfaces;
using NUnit.Framework;

namespace Capsicum.Test;

[TestFixture]
public class CreationFailureTests {
    private sealed class Aspect(Action<Entity> setup) : IEntityAspect {
        public void Setup(Entity entity) => setup(entity);
    }

    [Test]
    public void Failed_creation_retires_only_the_partial_entity(
        [Values("aspect", "iterator", "duplicate", "created")] string path, [Values] bool listed) {
        var pool = new Pool();
        var order = pool.OrderBy<Serial>();
        var other = pool.CreateEntity().Add(new Serial(10));
        var expected = new ApplicationException("creation failed");
        Entity partial = default;
        var removals = 0;
        pool.OnEntityCreated += (_, args) => {
            if (partial.Handle.IsValid) return;
            partial = args.Entity;
            Assert.That(pool.HasEntity(partial), Is.EqualTo(listed && path == "created"));
            if (path == "created") Fail(partial);
        };
        pool.EntityRemoving += _ => removals++;
        pool.OnEntityRemoved += (_, _) => removals++;
        pool.Components<FakeComponent>().Removed += (_, _) => removals++;
        pool.StructComponents<Serial>().Removed += (Entity _, in Serial _) => removals++;

        void Fail(Entity entity) {
            entity.AddComponent(new FakeComponent()).Add(new Serial(20));
            throw expected;
        }

        IEnumerable<IComponent> Components() {
            yield return new Serial(20);
            yield return new FakeComponent();
            if (path == "duplicate") yield return new FakeComponent();
            throw expected;
        }

        void Create() {
            if (path == "created") pool.CreateEntity(listed);
            else if (path == "aspect") pool.CreateEntity(new Aspect(Fail), listed);
            else pool.CreateEntity(Components(), listed);
        }

        if (path == "duplicate") Assert.Throws<ComponentAlreadyRegisteredException>(Create);
        else Assert.That(Assert.Throws<ApplicationException>(Create), Is.SameAs(expected));

        Assert.That(partial.Handle.IsValid);
        Assert.That(pool.IsAlive(partial.Handle), Is.False);
        Assert.That(pool.TryGetEntity(partial.Handle, out _), Is.False);
        Assert.That(pool.Count, Is.EqualTo(1));
        Assert.That(removals, Is.Zero);
        Assert.That(pool.Components<FakeComponent>().Count, Is.Zero);
        Assert.That(pool.StructComponents<Serial>().Count, Is.EqualTo(1));
        Assert.That(order.Count, Is.EqualTo(1));
        var matches = new List<Entity>();
        pool.QueryInto(pool.Query().With<Serial>(), matches);
        Assert.That(matches, Is.EqualTo(new[] { other }));

        var next = pool.CreateEntity().Add(new Serial(20));
        Assert.That(next.Handle.Index, Is.EqualTo(partial.Handle.Index));
        Assert.That(next.Handle.Generation, Is.EqualTo(partial.Handle.Generation + 1));
        Assert.That(order.Count, Is.EqualTo(2));
        Assert.That(pool.CreateEntity().Handle.Index, Is.Not.EqualTo(next.Handle.Index));
    }

    private readonly record struct FragileKey(Func<long> ReadKey) : IComponent, IOrderKey {
        public long OrderKey => ReadKey();
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Rollback_never_reads_the_key_even_when_order_insertion_failed(bool failDuringInsert) {
        var pool = new Pool();
        var order = pool.OrderBy<FragileKey>();
        var other = pool.CreateEntity().Add(new FragileKey(() => 2));
        var expected = new ApplicationException();
        Entity partial = default;
        var reads = 0;
        var attached = false;
        long ReadKey() {
            if (attached || reads >= 2) throw new InvalidOperationException("Key read during rollback");
            // Validation succeeds before the observer tries to insert the key.
            if (++reads == 2 && failDuringInsert) throw expected;
            return 1;
        }

        pool.OnEntityCreated += (_, args) => {
            if (partial.Handle.IsValid) return;
            partial = args.Entity;
            partial.Add(new FragileKey(ReadKey));
            attached = true;
            throw expected;
        };

        Assert.That(Assert.Throws<ApplicationException>(() => pool.CreateEntity()), Is.SameAs(expected));
        Assert.That(attached, Is.EqualTo(!failDuringInsert));
        Assert.That(pool.IsAlive(partial.Handle), Is.False);
        Assert.That(pool.Count, Is.EqualTo(1));
        Assert.That(pool.StructComponents<FragileKey>().Count, Is.EqualTo(1));
        Assert.That(order.Count, Is.EqualTo(1));

        var next = pool.CreateEntity().Add(new FragileKey(() => 1));
        Assert.That(next.Handle.Index, Is.EqualTo(partial.Handle.Index));
        Assert.That(next.Handle.Generation, Is.EqualTo(partial.Handle.Generation + 1));
        var ordered = new List<Entity>();
        foreach (var entity in order) ordered.Add(entity);
        Assert.That(ordered, Is.EqualTo(new[] { next, other }));
    }

    [Test]
    public void Rollback_clears_the_order_when_removal_failed_after_detaching_the_component() {
        var pool = new Pool();
        var order = pool.OrderBy<FragileKey>();
        var other = pool.CreateEntity().Add(new FragileKey(() => 2));
        var expected = new ApplicationException("Key unavailable during removal");
        Entity partial = default;
        pool.OnEntityCreated += (_, args) => {
            if (partial.Handle.IsValid) return;
            partial = args.Entity;
            var removing = false;
            partial.Add(new FragileKey(() => removing ? throw expected : 1));
            removing = true;
            partial.Remove<FragileKey>();
        };

        Assert.That(Assert.Throws<ApplicationException>(() => pool.CreateEntity()), Is.SameAs(expected));
        Assert.That(pool.IsAlive(partial.Handle), Is.False);
        Assert.That(pool.Count, Is.EqualTo(1));
        Assert.That(pool.StructComponents<FragileKey>().Count, Is.EqualTo(1));
        Assert.That(order.Count, Is.EqualTo(1));

        var next = pool.CreateEntity();
        Assert.That(next.Handle.Index, Is.EqualTo(partial.Handle.Index));
        Assert.That(next.Handle.Generation, Is.EqualTo(partial.Handle.Generation + 1));
        var ordered = new List<Entity>();
        foreach (var entity in order) ordered.Add(entity);
        Assert.That(ordered, Is.EqualTo(new[] { other }));

        next.Add(new FragileKey(() => 1));
        ordered.Clear();
        foreach (var entity in order) ordered.Add(entity);
        Assert.That(ordered, Is.EqualTo(new[] { next, other }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void An_exception_after_slot_reuse_leaves_the_successor_untouched(bool observer) {
        var pool = new Pool();
        var expected = new ApplicationException();
        Entity original = default;
        Entity successor = default;
        void Fail(Entity entity) {
            original = entity;
            entity.Destroy();
            successor = pool.CreateEntity().Add(new Serial(42));
            throw expected;
        }

        if (observer) {
            pool.OnEntityCreated += (_, args) => {
                if (!original.Handle.IsValid) Fail(args.Entity);
            };
            Assert.That(Assert.Throws<ApplicationException>(() => pool.CreateEntity()), Is.SameAs(expected));
        } else {
            Assert.That(Assert.Throws<ApplicationException>(() => pool.CreateEntity(new Aspect(Fail))), Is.SameAs(expected));
        }

        Assert.That(successor.Handle.Index, Is.EqualTo(original.Handle.Index));
        Assert.That(successor.Handle.Generation, Is.EqualTo(original.Handle.Generation + 1));
        Assert.That(pool.HasEntity(successor));
        Assert.That(successor.Read<Serial>().Value, Is.EqualTo(42));
        Assert.That(pool.Count, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Successful_composition_still_notifies_before_setup_and_lists_only_afterwards(bool listed) {
        var pool = new Pool();
        var steps = new List<string>();
        pool.OnEntityCreated += (_, args) => {
            Assert.That(args.Entity.IsEnabled);
            Assert.That(pool.HasEntity(args.Entity), Is.False);
            Assert.That(args.Entity.HasComponent<Serial>(), Is.False);
            steps.Add("created");
        };
        var entity = pool.CreateEntity(new Aspect(e => {
            e.Add(new Serial(1));
            Assert.That(pool.HasEntity(e), Is.False);
            steps.Add("setup");
        }), listed);
        Assert.That(steps, Is.EqualTo(new[] { "created", "setup" }));
        Assert.That(entity.Read<Serial>().Value, Is.EqualTo(1));
        Assert.That(pool.HasEntity(entity), Is.EqualTo(listed));
    }
}
