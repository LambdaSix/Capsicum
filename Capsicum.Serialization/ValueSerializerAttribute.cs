namespace Capsicum.Serialization;

/// <summary>Generates a public codec and exports its structural schema to consuming assemblies.</summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class GenerateValueSerializerAttribute : Attribute;

/// <summary>Exports a public IValueCodec for a value struct. Handwritten codecs supply a stable codec ID.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ValueSerializerAttribute(Type valueType, Type codec, string representation) : Attribute {
    public Type ValueType { get; } = valueType;
    public Type Codec { get; } = codec;
    public string Representation { get; } = representation;

    /// <summary>Generated exports carry the expanded structural schema in place of a codec ID.</summary>
    public bool Structural { get; init; }
}

/// <summary>Excludes an instance member from implicit serialization.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class NoSerializeAttribute : Attribute;
