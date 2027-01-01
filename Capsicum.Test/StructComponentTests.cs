#nullable enable
using System;
using System.Collections.Generic;
using Capsicum.Events;
using Capsicum.Exceptions;
using Capsicum.Interfaces;
using Capsicum.Systems;
using NUnit.Framework;

namespace Capsicum.Test;

public struct Health : IComponent {
    public int Points;

    public Health(int points) => Points = points;
}

public struct Mood : IComponent {
    public int Anger;
}

[TestFixture]
public class StructComponentTests {
    [Test]
    public void A_struct_component_is_added_read_and_removed() {
        var pool = new Pool();
        var entity = pool.CreateEntity().Add(new Health(30));

        Assert.That(entity.HasComponent<Health>(), Is.True);
        Assert.That(entity.Read<Health>().Points, Is.EqualTo(30));

        entity.Remove<Health>();

        Assert.That(entity.HasComponent<Health>(), Is.False);
        Assert.Throws<ComponentNotRegisteredException>(() => entity.Read<Health>());
        Assert.Throws<ComponentNotRegisteredException>(() => entity.Remove<Health>());
    }

    [Test]
    public void A_change_through_ref_is_seen_by_a_later_read() {
        var pool = new Pool();
        var entity = pool.CreateEntity().Add(new Health(30));

        entity.Ref<Health>().Points -= 12;

        Assert.That(entity.Read<Health>().Points, Is.EqualTo(18));
        Assert.That(pool.StructComponents<Health>().Count, Is.EqualTo(1), "the value lives in the store, not in a copy");
    }

    [Test]
    public void Removing_one_entity_leaves_the_others_values_where_they_were() {
        var pool = new Pool();
        var entities = new List<Entity>();
        for (var index = 0; index < 5; index++) entities.Add(pool.CreateEntity().Add(new Health(index * 10)));

        entities[1].Remove<Health>();
        entities[3].Destroy();

        Assert.That(entities[0].Read<Health>().Points, Is.EqualTo(0));
        Assert.That(entities[2].Read<Health>().Points, Is.EqualTo(20));
        Assert.That(entities[4].Read<Health>().Points, Is.EqualTo(40), "the last entry moved into a hole and kept its value");
        Assert.That(pool.StructComponents<Health>().Count, Is.EqualTo(3));
    }

    [Test]
    public void Adding_twice_is_refused_and_a_released_entity_refuses_new_components() {
        var pool = new Pool();
        var entity = pool.CreateEntity().Add(new Health(1));

        Assert.Throws<ComponentAlreadyRegisteredException>(() => entity.Add(new Health(2)));
        Assert.That(entity.Read<Health>().Points, Is.EqualTo(1));
        entity.Destroy();
        Assert.Throws<InvalidOperationException>(() => entity.Add(new Health(3)));
    }

    [Test]
    public void Typed_events_carry_the_values() {
        var pool = new Pool();
        var store = pool.StructComponents<Health>();
        var seen = new List<string>();
        store.Added += (Entity _, in Health component) => seen.Add($"added {component.Points}");
        store.Replaced += (Entity _, in Health previous, in Health current) => seen.Add($"replaced {previous.Points}>{current.Points}");
        store.Removed += (Entity _, in Health component) => seen.Add($"removed {component.Points}");
        var entity = pool.CreateEntity().Add(new Health(5));

        entity.Replace(new Health(7));
        entity.Remove<Health>();

        Assert.That(seen, Is.EqualTo(new[] { "added 5", "replaced 5>7", "removed 7" }));
    }

    [Test]
    public void A_change_in_place_is_raised_by_dirty_with_the_new_value() {
        var pool = new Pool();
        var seen = new List<string>();
        pool.StructComponents<Health>().Changed += (Entity _, in Health component, string? field) => seen.Add($"{component.Points} {field ?? "*"}");
        var entity = pool.CreateEntity().Add(new Health(5));

        entity.Ref<Health>().Points = 9;
        entity.Dirty<Health>();
        entity.Ref<Health>().Points = 4;
        entity.DirtyField<Health>(nameof(Health.Points));
        entity.Replace(new Health(2));

        Assert.That(seen, Is.EqualTo(new[] { "9 *", "4 Points", "2 *" }));
    }

    [Test]
    public void Dirty_refuses_an_entity_without_the_component() {
        var pool = new Pool();
        var entity = pool.CreateEntity().Add(new Mood());
        var raised = 0;
        pool.StructComponents<Health>().Changed += (Entity _, in Health _, string? _) => raised++;

        entity.Dirty<Mood>();

        Assert.Throws<ComponentNotRegisteredException>(() => entity.Dirty<Health>());
        Assert.Throws<ComponentNotRegisteredException>(() => entity.DirtyField<Health>(nameof(Health.Points)));
        Assert.Throws<ArgumentException>(() => entity.DirtyField<Mood>(""));
        Assert.That(raised, Is.Zero);
    }

    [Test]
    public void Struct_components_given_at_creation_are_stored_without_events() {
        var pool = new Pool();
        var added = 0;
        pool.StructComponents<Health>().Added += (Entity _, in Health _) => added++;

        var entity = pool.CreateEntity(new IComponent[] { new Health(9), new FakeComponent() });

        Assert.That(entity.Read<Health>().Points, Is.EqualTo(9));
        Assert.That(entity.HasComponent<FakeComponent>(), Is.True);
        Assert.That(added, Is.Zero);
    }

    [Test]
    public void A_query_mixes_class_and_struct_components() {
        var pool = new Pool();
        var both = pool.CreateEntity().Add(new Health(1)).AddComponent(new FakeComponent());
        pool.CreateEntity().Add(new Health(2));
        pool.CreateEntity().AddComponent(new FakeComponent());
        var calm = pool.CreateEntity().Add(new Health(3)).AddComponent(new FakeComponent()).Add(new Mood());

        var matched = new List<Entity>();
        foreach (var entity in pool.Query().With<Health>().With<FakeComponent>().Without<Mood>()) matched.Add(entity);

        Assert.That(matched, Is.EqualTo(new[] { both }));
        Assert.That(calm.HasComponent<Mood>(), Is.True);
    }

    [Test]
    public void Adding_a_struct_component_a_running_query_names_throws() {
        var pool = new Pool();
        pool.CreateEntity().Add(new Health(1));
        pool.CreateEntity().Add(new Health(2));

        Assert.Throws<InvalidOperationException>(() => {
            foreach (var _ in pool.Query().With<Health>()) pool.CreateEntity().Add(new Health(3));
        });
    }

    [Test]
    public void Ref_needs_a_read_and_a_write_and_read_needs_a_read() {
        var checker = new SystemAccessChecker();
        var pool = new Pool { AccessChecker = checker };
        var entity = pool.CreateEntity().Add(new Health(1));

        void Run(Type[] reads, Type[] writes, Action body) =>
            new SystemSchedule<ValueContext<int>>([new Body(reads, writes, body)], checker: checker).Run(new(0));

        Run([typeof(Health)], [typeof(Health)], () => entity.Ref<Health>().Points++);
        Run([typeof(Health)], [], () => _ = entity.Read<Health>().Points);

        Assert.Throws<UndeclaredAccessException>(() => Run([typeof(Health)], [], () => entity.Ref<Health>().Points++));
        Assert.Throws<UndeclaredAccessException>(() => Run([], [typeof(Health)], () => entity.Ref<Health>().Points++));
        Assert.Throws<UndeclaredAccessException>(() => Run([], [], () => _ = entity.Read<Health>().Points));
        Assert.Throws<UndeclaredAccessException>(() => Run([typeof(Health)], [], () => entity.Remove<Health>()));
        Assert.That(entity.Read<Health>().Points, Is.EqualTo(2), "only the declared update ran");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Add_and_remove_stop_dispatch_when_the_entity_is_recycled(bool adding) {
        var pool = new Pool();
        var entity = pool.CreateEntity();
        var target = entity;
        var store = pool.StructComponents<Health>();
        var seen = new List<int>();

        Entity replacement = default;
        void Recycle(Entity owner, in Health hp) {
            if (hp.Points != 42) return;
            pool.RecycleEntity(owner);
            replacement = pool.CreateEntity().Add(new Health(999));
            Assert.That(replacement.Handle.Generation, Is.Not.EqualTo(entity.Handle.Generation));
            Assert.That(replacement.Handle.Index, Is.EqualTo(target.Handle.Index));
        }

        void Record(Entity owner, in Health hp) => seen.Add(hp.Points);

        if (adding) {
            store.Added += Recycle;
            store.Added += Record;
            Assert.Throws<InvalidOperationException>(() => entity.Add(new Health(42)));
        } else {
            entity.Add(new Health(42));
            store.Removed += Recycle;
            store.Removed += Record;
            Assert.Throws<InvalidOperationException>(() => entity.Remove<Health>());
        }

        Assert.That(target.IsEnabled, Is.False);
        Assert.That(replacement.Read<Health>().Points, Is.EqualTo(999));
        // The nested Add belongs to the replacement. The outer notification must stop.
        Assert.That(seen, Is.EqualTo(adding ? new[] { 999 } : Array.Empty<int>()));
    }

    [Test]
    public void Release_delivers_the_removed_value_to_each_subscriber_before_retiring_the_slot() {
        var pool = new Pool();
        var owner = pool.CreateEntity().Add(new Health(42));
        var target = owner;
        var seen = new List<int>();
        var store = pool.StructComponents<Health>();
        void Record(Entity entity, in Health hp) {
            Assert.That(entity, Is.EqualTo(target));
            Assert.That(entity.HasComponent<Health>(), Is.False);
            seen.Add(hp.Points);
        }
        store.Removed += Record;
        store.Removed += Record;

        pool.RecycleEntity(owner, notifyComponents: true);

        Assert.That(seen, Is.EqualTo(new[] { 42, 42 }));
        Assert.That(target.IsEnabled, Is.False);
    }

    [TestCase(null)]
    [TestCase(nameof(Health.Points))]
    public void Dirty_keeps_the_payload_when_a_subscriber_compacts_the_store(string? field) {
        var pool = new Pool();
        var earlier = pool.CreateEntity().Add(new Health(7));
        var owner = pool.CreateEntity().Add(new Health(42));
        var target = owner;
        var store = pool.StructComponents<Health>();
        var seen = new List<(int, string?)>();
        store.Changed += (Entity e, in Health hp, string? name) => earlier.Remove<Health>();
        store.Changed += (Entity e, in Health hp, string? name) => seen.Add((hp.Points, name));

        if (field == null) target.Dirty<Health>();
        else owner.DirtyField<Health>(field);

        Assert.That(target.Read<Health>().Points, Is.EqualTo(42));
        Assert.That(seen, Is.EqualTo(new[] { (42, field) }));
    }

    [Test]
    public void Added_snapshots_an_input_borrowed_from_another_entity() {
        var pool = new Pool();
        var source = pool.CreateEntity().Add(new Health(42));
        var store = pool.StructComponents<Health>();
        var seen = 0;
        store.Added += (Entity e, in Health hp) => source.Ref<Health>().Points = 7;
        store.Added += (Entity e, in Health hp) => seen = hp.Points;

        var owner = pool.CreateEntity().Add(in source.Read<Health>());

        Assert.That(owner.Read<Health>().Points, Is.EqualTo(42));
        Assert.That(seen, Is.EqualTo(42));
    }

    [Test]
    public void Replaced_and_Changed_share_a_snapshot_even_if_the_input_slot_is_removed() {
        var pool = new Pool();
        var target = pool.CreateEntity().Add(new Health(7));
        var source = pool.CreateEntity().Add(new Health(42));
        var store = pool.StructComponents<Health>();
        var seen = new List<int>();
        store.Replaced += (Entity e, in Health old, in Health current) => source.Remove<Health>();
        store.Replaced += (Entity e, in Health old, in Health current) => {
            seen.Add(old.Points);
            seen.Add(current.Points);
        };
        store.Changed += (Entity e, in Health hp, string? field) => seen.Add(hp.Points);

        target.Replace(in source.Read<Health>());

        Assert.That(target.Read<Health>().Points, Is.EqualTo(42));
        Assert.That(seen, Is.EqualTo(new[] { 7, 42, 42 }));
    }

    private sealed class Body(Type[] reads, Type[] writes, Action body) : ISystem<ValueContext<int>> {
        public SystemDeclaration Declaration { get; } = SystemDeclaration.Create("body", reads, writes);

        public int Run(in ValueContext<int> context) {
            body();
            return 0;
        }
    }
}
