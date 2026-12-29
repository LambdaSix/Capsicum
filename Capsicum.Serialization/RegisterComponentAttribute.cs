namespace Capsicum.Serialization;

/// <summary>Generates a registration under a supplied or inferred name.</summary>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, Inherited = false)]
public sealed class RegisterComponentAttribute(string name) : Attribute {
    public RegisterComponentAttribute() : this(string.Empty) { }

    /// <summary>The supplied name, or an empty string when the generator infers it.</summary>
    public string Name { get; } = name;
    public bool Unsaved { get; init; }
}
