#nullable enable
using Capsicum.Interfaces;

namespace Capsicum;

/// <summary>An entity with one of its struct components by reference, as an event handler receives it; changes through <see cref="Comp"/> change the store.</summary>
public readonly ref struct Entity<T> where T : struct, IComponent {
    private readonly ref T _comp;

    internal Entity(Entity owner, ref T comp) {
        Owner = owner;
        _comp = ref comp;
    }

    /// <summary>The entity that holds the component.</summary>
    public Entity Owner { get; }

    /// <summary>A writable reference directly into component storage.</summary>
    /// <remarks>
    /// Adding or removing a <typeparamref name="T"/> on any entity can invalidate this reference.
    /// Releasing or recycling an entity with that component can also invalidate it.
    /// Nested event handlers can make any of these changes.
    /// After such a change, resolve the original handle again and verify the live entity still has the component.
    /// Reacquire it through <see cref="Entity.Ref{T}"/> or <see cref="Entity.Read{T}"/> instead of using this view.
    /// Like <see cref="Entity.Ref{T}"/>, this writable reference requires declared read and write access when checked.
    /// Use <c>Owner.Read&lt;T&gt;()</c> for read-only access and <c>Owner.Replace</c> to change an order key.</remarks>
    /// <exception cref="System.InvalidOperationException">The component is an order key.</exception>
    public ref T Comp {
        get {
            Owner.CheckRef<T>();
            return ref _comp;
        }
    }

    /// <summary>The entity that holds the component.</summary>
    public static implicit operator Entity(Entity<T> entity) => entity.Owner;
}
