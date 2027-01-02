using System;
using System.Collections.Generic;
using Capsicum.Interfaces;

namespace Capsicum;

/// <summary>Tests a shallow copy of a required struct component.</summary>
public interface IReadPredicate<T> where T : struct, IComponent {
    bool Match(scoped in T value);
}

/// <summary>Tests shallow copies of two required struct components, in type argument order.</summary>
public interface IReadPredicate<T, U> where T : struct, IComponent where U : struct, IComponent {
    bool Match(scoped in T first, scoped in U second);
}

/// <summary>Reusable storage for pool- and generation-bound identities. Retained entries keep their pools alive.</summary>
public sealed class EntityBuffer(int capacity = 0) {
    private readonly List<Entity> _items = new(capacity);
    private bool _active;

    public int Count => _items.Count;
    public Entity this[int index] => _items[index];

    /// <summary>Releases the identities while retaining capacity.</summary>
    public void Clear() {
        if (_active) throw new InvalidOperationException("This buffer is already collecting entities.");
        _items.Clear();
    }

    internal List<Entity> Begin() {
        Clear();
        _active = true;
        return _items;
    }

    internal void End(bool completed) {
        if (!completed) _items.Clear();
        _active = false;
    }
}

/// <summary>Collects matching identities in query storage order, without sorting.</summary>
/// <remarks>
/// Each predicate type argument for a component appends a With clause. The smallest required store drives,
/// with the first winning ties. All named types require read access, even for an empty result.
/// Predicates run synchronously on shallow snapshots. Referenced objects remain shared. Replacement affects
/// future visits. Adding or removing any named component during a callback invalidates the walk.
/// A failed walk leaves its buffer empty and does not undo callback effects. Nested walks need separate buffers.
/// Recheck listing, membership and the predicate before acting on retained identities.
/// </remarks>
public static class QueryCollection {
    /// <summary>Replaces the buffer with query matches whose T passes the predicate.</summary>
    public static void CollectWhere<T, TPredicate>(this Query query, EntityBuffer buffer, ref TPredicate predicate)
        where T : struct, IComponent where TPredicate : struct, IReadPredicate<T> {
        ArgumentNullException.ThrowIfNull(buffer);
        var results = buffer.Begin();
        var completed = false;
        try {
            if (!query.HasClauses) {
                // A lone required store already supplies both the dense position and the only version to guard.
                var store = query.Pool.StructComponents<T>();
                var version = store.Version;
                for (var position = 0; position < store.Count; position++) {
                    var index = store.IndexAt(position);
                    if (!query.Pool.IsListed(index)) continue;
                    var snapshot = store.SnapshotAt(position);
                    var match = predicate.Match(in snapshot);
                    if (store.Version != version) Query.Guard.ThrowChanged(typeof(T).Name);
                    if (match) results.Add(query.Pool.SlotAt(index));
                }
            }
            else {
                var walk = query.With<T>();
                var guard = walk.CreateGuard();
                var driver = walk.SmallestStore();
                var store = query.Pool.StructStore<T>();
                for (var position = 0; position < driver.Count; position++) {
                    var index = driver.IndexAt(position);
                    if (!query.Matches(index)) continue;
                    var row = driver == store ? position : store.PositionOf(index);
                    if (row < 0) continue;
                    var snapshot = store.SnapshotAt(row);
                    var match = predicate.Match(in snapshot);
                    guard.ThrowIfChanged();
                    if (match) results.Add(query.Pool.SlotAt(index));
                }
            }
            completed = true;
        }
        finally {
            buffer.End(completed);
        }
    }

    /// <summary>Replaces the buffer with query matches whose T and U pass the predicate.</summary>
    public static void CollectWhere<T, U, TPredicate>(this Query query, EntityBuffer buffer, ref TPredicate predicate)
        where T : struct, IComponent where U : struct, IComponent where TPredicate : struct, IReadPredicate<T, U> {
        ArgumentNullException.ThrowIfNull(buffer);
        var results = buffer.Begin();
        var completed = false;
        try {
            var walk = query.With<T>().With<U>();
            var guard = walk.CreateGuard();
            var driver = walk.SmallestStore();
            var first = query.Pool.StructStore<T>();
            var second = query.Pool.StructStore<U>();
            for (var position = 0; position < driver.Count; position++) {
                var index = driver.IndexAt(position);
                if (!query.Matches(index)) continue;
                var a = driver == first ? position : first.PositionOf(index);
                var b = driver == second ? position : second.PositionOf(index);
                if (a < 0 || b < 0) continue;
                var firstValue = first.SnapshotAt(a);
                var secondValue = second.SnapshotAt(b);
                var match = predicate.Match(in firstValue, in secondValue);
                guard.ThrowIfChanged();
                if (match) results.Add(query.Pool.SlotAt(index));
            }
            completed = true;
        }
        finally {
            buffer.End(completed);
        }
    }
}
