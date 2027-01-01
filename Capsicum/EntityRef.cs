#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Capsicum.Interfaces;

namespace Capsicum;

/// <summary>A pool and the generation of a slot captured by <see cref="Entity.Capture"/>. The default value is invalid.</summary>
/// <remarks>
/// Retains the pool, not a snapshot of components. Required operations throw <see cref="InvalidOperationException"/>
/// after release. Reacquire component refs after an add or remove of that type on any entity, including in callbacks.
/// </remarks>
public readonly struct EntityRef : IEquatable<EntityRef> {
    private readonly Pool? _pool;

    internal EntityRef(Entity entity) {
        _pool = entity.Pool;
        Handle = entity.Handle;
    }

    /// <summary>The captured local identity. Use only within the issuing pool.</summary>
    public EntityHandle Handle { get; }

    /// <summary>Whether the captured generation is still live in its issuing pool.</summary>
    public bool IsAlive => _pool != null && _pool.IsAlive(Handle);

    /// <summary>Resolve only within the expected pool. Do not retain the recyclable object across callbacks.</summary>
    public bool TryResolve(Pool expectedPool, [NotNullWhen(true)] out Entity? entity) {
        entity = null;
        return _pool != null && ReferenceEquals(_pool, expectedPool) && _pool.TryGetEntity(Handle, out entity);
    }

    internal Entity RequireEntity() => _pool != null && _pool.TryGetEntity(Handle, out var entity)
        ? entity
        : throw new InvalidOperationException("The captured entity is not live.");

    /// <summary>Shallow-copy a struct component. Returns false and default if absent or no longer live.</summary>
    public bool TryRead<T>(out T value) where T : struct, IComponent {
        if (IsAlive) return _pool!.TryRead(Handle.Index, out value);
        value = default;
        return false;
    }

    /// <summary>Get the current class instance, or false and null if absent or no longer live.</summary>
    public bool TryGetComponent<T>([NotNullWhen(true)] out T? component) where T : class, IComponent {
        component = IsAlive ? _pool!.Get<T>(Handle.Index) : null;
        return component != null;
    }

    /// <summary>Read a required struct by reference until the next add or remove of that type.</summary>
    public ref readonly T Read<T>() where T : struct, IComponent => ref RequireEntity().Read<T>();

    /// <summary>Mutate in place until the next add or remove of that type. Use Replace for order keys.</summary>
    public ref T Ref<T>() where T : struct, IComponent => ref RequireEntity().Ref<T>();

    /// <summary>Replace an existing struct and update any order it keys.</summary>
    public void Replace<T>(in T component) where T : struct, IComponent => RequireEntity().ReplaceValue(component);

    /// <summary>Report a change made in place.</summary>
    public void Dirty<T>() where T : struct, IComponent => RequireEntity().Dirty<T>();

    /// <inheritdoc />
    public bool Equals(EntityRef other) => ReferenceEquals(_pool, other._pool) && Handle == other.Handle;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is EntityRef other && Equals(other);

    /// <summary>In-process identity only. Do not use this hash for deterministic ordering.</summary>
    public override int GetHashCode() => unchecked(RuntimeHelpers.GetHashCode(_pool) * 397 ^ Handle.GetHashCode());

    /// <summary>Compare the issuing pool and captured handle.</summary>
    public static bool operator ==(EntityRef left, EntityRef right) => left.Equals(right);

    /// <summary>Compare the issuing pool and captured handle.</summary>
    public static bool operator !=(EntityRef left, EntityRef right) => !left.Equals(right);
}
