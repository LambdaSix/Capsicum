using System.Collections.Immutable;
using Capsicum.Interfaces;

namespace Capsicum.Serialization;

public readonly record struct ComponentField(string Name, string Schema);

/// <summary>Describes a component and reads or writes its payload without entity framing.</summary>
public abstract class ComponentSerializer {
    private protected ComponentSerializer(string name, Type type, ImmutableArray<ComponentField> fields, bool saved) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (type.IsAbstract) throw new ArgumentException($"Expected a concrete component, got {type}.");
        if (fields.IsDefault || (!saved && fields.Length != 0))
            throw new ArgumentException("Supply an initialized field list, empty for unsaved components.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (ComponentField field in fields) {
            ArgumentException.ThrowIfNullOrWhiteSpace(field.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(field.Schema);
            if (!names.Add(field.Name)) throw new ArgumentException($"Repeated field {name}.{field.Name}.");
        }

        Name = name;
        ComponentType = type;
        Fields = fields;
        IsSaved = saved;
        Schema = Token(name) + (saved ? "{" + string.Concat(fields.Select(f => Token(f.Name) + Token(f.Schema))) + "}" : "-");
    }

    private static string Token(string value) => FormattableString.Invariant($"{value.Length}:{value}");

    public string Name { get; }
    public Type ComponentType { get; }
    public bool IsSaved { get; }
    public ImmutableArray<ComponentField> Fields { get; }
    public string Schema { get; }

    public abstract bool Has(Entity entity);
    /// <summary>Removes a held component through its typed store and leaves absent components alone.</summary>
    public abstract void Remove(Entity entity);
    public abstract void CreateStore(Pool pool);
    public abstract void Write(Entity entity, ComponentWriter writer);
    public abstract void Read(Entity entity, ref ComponentReader reader);
    public abstract void WriteField(Entity entity, int index, ComponentWriter writer);
    public abstract void ReadField(Entity entity, int index, ref ComponentReader reader);

    private protected void Check(Entity entity, int? index = null) {
        if (!IsSaved) throw new NotSupportedException($"Component '{Name}' is unsaved.");
        if (!entity.IsEnabled) throw new InvalidOperationException("Entity has been released.");
        if (index is int i && (uint)i >= (uint)Fields.Length) throw new ArgumentOutOfRangeException(nameof(index));
    }
}

/// <summary>Decodes a complete value before publishing it through the pool's checked APIs.</summary>
public abstract class ComponentSerializer<T>(string name, ImmutableArray<ComponentField> fields, bool saved = true)
    : ComponentSerializer(name, typeof(T), fields, saved) where T : IComponent {
    public sealed override bool Has(Entity entity) => entity.HasComponent<T>();

    private protected abstract T Get(Entity entity);
    private protected abstract T MissingFieldTarget(Entity entity);
    private protected abstract void Attach(Entity entity, T value, bool replace);

    public sealed override void Write(Entity entity, ComponentWriter writer) {
        Check(entity);
        T value = Get(entity);
        writer.BeginPayload();
        Encode(value, writer);
    }

    public sealed override void Read(Entity entity, ref ComponentReader reader) =>
        Restore(entity, null, ref reader);

    public sealed override void WriteField(Entity entity, int index, ComponentWriter writer) {
        Check(entity, index);
        T value = Get(entity);
        writer.BeginPayload();
        EncodeField(value, index, writer);
    }

    public sealed override void ReadField(Entity entity, int index, ref ComponentReader reader) =>
        Restore(entity, index, ref reader);

    private void Restore(Entity entity, int? index, ref ComponentReader reader) {
        Check(entity, index);
        Pool pool = entity.Pool;
        EntityHandle handle = entity.Handle;
        bool replace = Has(entity);
        T value = index is int field
            ? DecodeField(replace ? Get(entity) : MissingFieldTarget(entity), field, ref reader)
            : Decode(ref reader);

        // A decoder can recycle even the Entity object itself.
        if (!pool.IsAlive(handle)) throw new InvalidOperationException("Entity was released during decoding.");
        Attach(entity, value, replace);
    }

    protected abstract void Encode(in T value, ComponentWriter writer);
    protected abstract T Decode(ref ComponentReader reader);
    protected abstract void EncodeField(in T value, int index, ComponentWriter writer);
    protected abstract T DecodeField(T value, int index, ref ComponentReader reader);
}
