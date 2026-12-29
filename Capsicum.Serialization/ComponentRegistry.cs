using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Capsicum.Serialization;

/// <summary>Indexes one explicit set of registrations in ordinal wire-name order.</summary>
public sealed class ComponentRegistry {
    private readonly FrozenDictionary<string, ComponentSerializer> _names;
    private readonly FrozenDictionary<Type, ComponentSerializer> _types;

    public ComponentRegistry(IEnumerable<ComponentSerializer> serializers) {
        ArgumentNullException.ThrowIfNull(serializers);
        var names = new Dictionary<string, ComponentSerializer>(StringComparer.Ordinal);
        var types = new Dictionary<Type, ComponentSerializer>();
        foreach (ComponentSerializer item in serializers) {
            ArgumentNullException.ThrowIfNull(item);
            if (!names.TryAdd(item.Name, item))
                throw new ArgumentException($"Name '{item.Name}' conflicts between {names[item.Name].ComponentType.AssemblyQualifiedName} and {item.ComponentType.AssemblyQualifiedName}.");
            if (!types.TryAdd(item.ComponentType, item))
                throw new ArgumentException($"{item.ComponentType} has both '{types[item.ComponentType].Name}' and '{item.Name}' registrations.");
        }

        _names = names.ToFrozenDictionary(StringComparer.Ordinal);
        _types = types.ToFrozenDictionary();
        All = [.. names.Values.OrderBy(item => item.Name, StringComparer.Ordinal)];
        Saved = [.. All.Where(item => item.IsSaved)];
    }

    public ImmutableArray<ComponentSerializer> All { get; }
    public ImmutableArray<ComponentSerializer> Saved { get; }

    public bool TryGet(string name, [NotNullWhen(true)] out ComponentSerializer? serializer) =>
        _names.TryGetValue(name, out serializer);

    public bool TryGet(Type type, [NotNullWhen(true)] out ComponentSerializer? serializer) =>
        _types.TryGetValue(type, out serializer);

    public void CreateStores(Pool pool) {
        ArgumentNullException.ThrowIfNull(pool);
        foreach (ComponentSerializer item in All) item.CreateStore(pool);
    }
}
