#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Capsicum;

/// <summary>Maps caller-defined keys to handles in one pool.</summary>
/// <remarks>
/// Releasing an entity leaves its keys registered until <see cref="Remove"/> or <see cref="Clear"/>.
/// A stale registration still reserves its key but never resolves to a new occupant of the slot.
/// Use live entity references only within their lifetime. After <see cref="Pool.RecycleEntity"/> the same
/// object can represent a new entity, and registering it then records the new handle.
/// The caller coordinates access with the pool. No operation manages entity lifetime.
/// </remarks>
public sealed class EntityIndex<TKey> where TKey : notnull {
    private readonly Pool _pool;
    private readonly Dictionary<TKey, EntityHandle> _handles;

    /// <summary>Creates an empty index with space for the requested number of keys and the supplied or default key comparer.</summary>
    public EntityIndex(Pool pool, int capacity = 0, IEqualityComparer<TKey>? comparer = null) {
        ArgumentNullException.ThrowIfNull(pool);
        _pool = pool;
        _handles = new Dictionary<TKey, EntityHandle>(capacity, comparer);
    }

    /// <summary>The number of registered keys, including stale registrations.</summary>
    public int Count => _handles.Count;

    /// <summary>A live view of all registered keys, including stale ones, in unspecified order.</summary>
    /// <remarks>
    /// The concrete collection lets a direct <c>foreach</c> use the struct enumerator without boxing or allocating.
    /// Do not mutate the index during enumeration.
    /// </remarks>
    public Dictionary<TKey, EntityHandle>.KeyCollection Keys => _handles.Keys;

    /// <summary>A live, unordered view of registered handles, including stale handles and one entry per key.</summary>
    /// <remarks>Direct enumeration allocates nothing. Do not mutate the index during enumeration.</remarks>
    public Dictionary<TKey, EntityHandle>.ValueCollection Handles => _handles.Values;

    /// <summary>Whether the key is registered, even if its entity has been released.</summary>
    public bool ContainsKey(TKey key) => _handles.ContainsKey(key);

    /// <summary>Registers a live entity under a new key.</summary>
    /// <exception cref="ArgumentException">The key is already registered, or the entity is released or belongs to another pool.</exception>
    public void Add(TKey key, Entity entity) => _handles.Add(key, LiveHandle(entity));

    /// <summary>Registers a live entity or returns false without changing an existing registration, including a stale one.</summary>
    /// <exception cref="ArgumentException">The entity is released or belongs to another pool, even if the key is registered.</exception>
    public bool TryAdd(TKey key, Entity entity) => _handles.TryAdd(key, LiveHandle(entity));

    /// <summary>Returns the handle stored for this key, even if the entity has been released.</summary>
    public bool TryGetHandle(TKey key, out EntityHandle handle) => _handles.TryGetValue(key, out handle);

    /// <summary>Resolves the registered handle, returning false and a null entity for a missing key or released entity.</summary>
    public bool TryGet(TKey key, [NotNullWhen(true)] out Entity? entity) {
        entity = null;
        return TryGetHandle(key, out var handle) && _pool.TryGetEntity(handle, out entity);
    }

    /// <summary>Removes a live or stale registration and returns whether the key was registered.</summary>
    public bool Remove(TKey key) => _handles.Remove(key);

    /// <summary>Removes all registrations and retains the allocated capacity.</summary>
    public void Clear() => _handles.Clear();

    private EntityHandle LiveHandle(Entity entity) {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.Pool != _pool || !_pool.IsAlive(entity.Handle))
            throw new ArgumentException("The entity must be alive in this index's pool.", nameof(entity));
        return entity.Handle;
    }
}
