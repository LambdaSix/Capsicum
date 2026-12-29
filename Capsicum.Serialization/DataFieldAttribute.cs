namespace Capsicum.Serialization;

/// <summary>Persists a field or property at a contiguous zero-based schema position.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class DataFieldAttribute(int index) : Attribute {
    public int Index { get; } = index;
    public Type? Codec { get; init; }
    public string? CodecId { get; init; }
}
