#nullable enable
using System;
using NUnit.Framework;

namespace Capsicum.Test;

[TestFixture]
public sealed class EntityIndexTests {
    [Test]
    public void Duplicate_keys_leave_the_original_registration_until_removed() {
        var pool = new Pool();
        var index = new EntityIndex<string>(pool, 2, StringComparer.OrdinalIgnoreCase);
        var first = pool.CreateEntity();
        var second = pool.CreateEntity();
        index.Add("one", first);
        Assert.That(index.TryGet("ONE", out var found), Is.True);
        Assert.That(found, Is.EqualTo(first));
        Assert.That(index.TryAdd("One", second), Is.False);
        Assert.Throws<ArgumentException>(() => index.Add("ONE", second));
        Assert.That(index.Count, Is.EqualTo(1));
        Assert.That(index.TryGet("one", out found), Is.True);
        Assert.That(found, Is.EqualTo(first));

        Assert.That(index.Remove("ONE"), Is.True);
        Assert.That(index.Remove("one"), Is.False);
        Assert.That(index.TryGet("one", out found), Is.False);
        Assert.That(found, Is.EqualTo(default(Entity)));
        Assert.That(index.TryAdd("one", second), Is.True);
        Assert.That(index.TryGet("one", out found), Is.True);
        Assert.That(found, Is.EqualTo(second));
        Assert.That(first.IsEnabled, Is.True);
    }

    [Test]
    public void Clear_forgets_all_keys_without_releasing_even_unlisted_entities() {
        var pool = new Pool();
        var index = new EntityIndex<int>(pool);
        var entity = pool.CreateEntity(addToPool: false);
        index.Add(1, entity);
        index.Add(2, entity);
        Assert.That(index.TryGet(1, out var found), Is.True);
        Assert.That(found, Is.EqualTo(entity));
        Assert.That(index.Count, Is.EqualTo(2));
        var handles = index.Handles;
        Assert.That(handles, Is.EquivalentTo(new[] { entity.Handle, entity.Handle }));
        var keys = index.Keys;
        Assert.That(keys, Is.EquivalentTo(new[] { 1, 2 }));

        index.Clear();
        Assert.That(index.Count, Is.Zero);
        Assert.That(keys, Is.Empty);
        Assert.That(handles, Is.Empty);
        Assert.That(index.TryGet(1, out _), Is.False);
        Assert.That(pool.IsAlive(entity.Handle), Is.True);
    }

    [Test]
    public void Matching_handles_from_different_pools_are_not_interchangeable() {
        var pool = new Pool();
        var index = new EntityIndex<int>(pool);
        var local = pool.CreateEntity();
        var foreign = new Pool().CreateEntity();
        Assert.That(foreign.Handle, Is.EqualTo(local.Handle));
        Assert.Throws<ArgumentException>(() => index.Add(1, foreign));
        Assert.Throws<ArgumentException>(() => index.TryAdd(2, foreign));
        Assert.That(index.Count, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Release_reserves_the_key_but_cannot_redirect_lookup_to_a_reused_slot(bool recycle) {
        var pool = new Pool();
        var index = new EntityIndex<int>(pool);
        var original = pool.CreateEntity();
        var handle = original.Handle;
        index.Add(1, original);
        if (recycle) pool.RecycleEntity(original);
        else original.Destroy();
        Assert.That(index.TryGet(1, out _), Is.False);
        Assert.Throws<ArgumentException>(() => index.Add(2, original));
        Assert.Throws<ArgumentException>(() => index.TryAdd(1, original));

        var next = pool.CreateEntity();
        Assert.That(next.Handle.Index, Is.EqualTo(handle.Index));
        Assert.That(next.Handle.Generation, Is.Not.EqualTo(handle.Generation));
        Assert.That(next, Is.Not.EqualTo(original));
        Assert.That(index.TryGet(1, out var found), Is.False);
        Assert.That(found, Is.EqualTo(default(Entity)));
        Assert.That(index.Count, Is.EqualTo(1));
        Assert.That(index.ContainsKey(1), Is.True);
        Assert.That(index.Keys, Does.Contain(1));
        Assert.That(index.TryGetHandle(1, out var registered), Is.True);
        Assert.That(registered, Is.EqualTo(handle));
        Assert.That(index.Handles, Does.Contain(handle));
        Assert.That(index.TryAdd(1, next), Is.False);
        Assert.Throws<ArgumentException>(() => index.Add(1, next));
        Assert.That(index.Remove(1), Is.True);
        Assert.That(index.ContainsKey(1), Is.False);
        Assert.That(index.TryGetHandle(1, out _), Is.False);
        Assert.That(index.Count, Is.Zero);
        index.Add(1, next);
        Assert.That(index.TryGet(1, out found), Is.True);
        Assert.That(found, Is.EqualTo(next));
    }

    [Test]
    public void Enumerating_keys_and_handles_directly_allocates_nothing() {
        const int iterations = 1000;
        var pool = new Pool();
        var index = new EntityIndex<int>(pool);
        index.Add(1, pool.CreateEntity());
        index.Add(2, pool.CreateEntity());

        int Run() {
            var sum = 0;
            for (var i = 0; i < iterations; i++) {
                foreach (var key in index.Keys)
                    sum += key;
                foreach (var handle in index.Handles)
                    if (pool.IsAlive(handle)) sum++;
            }
            return sum;
        }

        Assert.That(Run(), Is.EqualTo(5 * iterations));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = Run();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo(5 * iterations));
        Assert.That(allocated, Is.Zero);
    }

    [Test]
    public void Lookup_removal_and_insertion_within_capacity_allocate_nothing() {
        const int iterations = 1000;
        var pool = new Pool();
        var entity = pool.CreateEntity();
        var index = new EntityIndex<int>(pool, capacity: 2);

        bool Cycle(int key) {
            index.Add(key, entity);
            return index.TryGetHandle(key, out var handle) && handle == entity.Handle
                && index.TryGet(key, out var found) && found == entity && index.Remove(key)
                && !index.TryGet(key, out _) && index.TryAdd(key, entity) && index.Remove(key);
        }

        int Run() {
            var completed = 0;
            for (var i = 0; i < iterations; i++)
                if (Cycle(i)) completed++;
            return completed;
        }

        Assert.That(Run(), Is.EqualTo(iterations));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var completed = Run();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(completed, Is.EqualTo(iterations));
        Assert.That(allocated, Is.Zero);
    }
}
