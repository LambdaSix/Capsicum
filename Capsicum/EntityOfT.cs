#nullable enable
using System;
using Capsicum.Interfaces;

namespace Capsicum;

/// <summary>A directed event's target. Each access resolves the original entity and its current component storage.</summary>
/// <remarks>Reacquire references after adding or removing a <typeparamref name="T"/> on any entity, including during nested events.</remarks>
public readonly ref struct Entity<T> where T : struct, IComponent {
    private readonly Pool _pool;
    private readonly EntityHandle _handle;

    internal Entity(Entity owner) {
        _pool = owner.Pool;
        _handle = owner.Handle;
    }

    /// <summary>The original event target.</summary>
    /// <exception cref="InvalidOperationException">The target was released, even if the pool reused its object.</exception>
    public Entity Owner => _pool.TryGetEntity(_handle, out var entity)
        ? entity
        : throw new InvalidOperationException("The event target was released.");

    /// <summary>Read the component with read access alone, including an order key.</summary>
    public ref readonly T Read => ref Owner.Read<T>();

    /// <summary>Access the component with both read and write access. Change order keys through <c>Owner.Replace</c>.</summary>
    public ref T Comp => ref Owner.Ref<T>();

    /// <summary>The original event target.</summary>
    public static implicit operator Entity(Entity<T> entity) => entity.Owner;
}
