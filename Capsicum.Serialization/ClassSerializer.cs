using System.Collections.Immutable;
using Capsicum.Interfaces;

namespace Capsicum.Serialization;

/// <summary>Return a fresh instance from both decode methods to preserve replacement semantics.</summary>
public abstract class ClassSerializer<T>(string name, ImmutableArray<ComponentField> fields, bool saved = true)
    : ComponentSerializer<T>(name, fields, saved) where T : class, IComponent {
    public sealed override void CreateStore(Pool pool) => pool.Components<T>();
    private protected sealed override T Get(Entity entity) => entity.GetComponent<T>();

    private protected sealed override T MissingFieldTarget(Entity entity) =>
        throw new Exceptions.ComponentNotRegisteredException(entity, $"A field patch requires an existing {typeof(T)}.");

    public sealed override void Remove(Entity entity) {
        if (Has(entity)) entity.RemoveComponent<T>();
    }

    private protected sealed override void Attach(Entity entity, T value, bool replace) {
        if (value?.GetType() != typeof(T)) throw new InvalidDataException($"Expected exactly {typeof(T)}.");
        if (replace) entity.ReplaceComponent(value);
        else entity.AddComponent(value);
    }
}
