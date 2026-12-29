namespace Capsicum.Serialization;

/// <summary>Includes a member in ordinal name order and optionally selects its codec.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class DataFieldAttribute : Attribute {
    public Type? Codec { get; init; }
    public string? CodecId { get; init; }
}
