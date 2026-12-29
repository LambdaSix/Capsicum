namespace Capsicum.Serialization;

/// <summary>Generates a registration under a stable application-supplied name.</summary>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, Inherited = false)]
public sealed class RegisterComponentAttribute(string name) : Attribute {
    public string Name { get; } = name;
    public bool Unsaved { get; init; }
}
