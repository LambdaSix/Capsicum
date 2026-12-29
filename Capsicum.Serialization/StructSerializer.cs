using System.Collections.Immutable;
using Capsicum.Interfaces;

namespace Capsicum.Serialization;

public abstract class StructSerializer<T>(string name, ImmutableArray<ComponentField> fields, bool saved = true)
    : ComponentSerializer<T>(name, fields, saved) where T : struct, IComponent {
    public sealed override void CreateStore(Pool pool) => pool.StructComponents<T>();
    private protected sealed override T Get(Entity entity) => entity.Read<T>();

    private protected sealed override T MissingFieldTarget(Entity entity) => default;

    public sealed override void Remove(Entity entity) {
        if (Has(entity)) entity.Remove<T>();
    }

    private protected sealed override void Attach(Entity entity, T value, bool replace) {
        if (replace) entity.Replace(value);
        else entity.Add(value);
    }
}
