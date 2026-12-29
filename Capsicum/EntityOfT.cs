#nullable enable
using Capsicum.Interfaces;

namespace Capsicum;

/// <summary>An entity with one of its struct components by reference, as an event handler receives it; changes through <see cref="Comp"/> change the store.</summary>
/// <remarks>Adding a <typeparamref name="T"/> to any entity may move the store's components, so don't use <see cref="Comp"/> after doing so.</remarks>
public readonly ref struct Entity<T> where T : struct, IComponent {
    private readonly ref T _comp;

    internal Entity(Entity owner, ref T comp) {
        Owner = owner;
        _comp = ref comp;
    }

    /// <summary>The entity that holds the component.</summary>
    public Entity Owner { get; }

    /// <summary>The component, in its store.</summary>
    /// <remarks>Like <see cref="Entity.Ref{T}"/>, this writable reference requires declared read and write access when checked.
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
