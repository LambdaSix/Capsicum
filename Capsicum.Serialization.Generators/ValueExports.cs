using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Capsicum.Serialization.Generators;

// A generator cannot see its own output in the current compilation. Resolve local exports
// on demand, so dependencies use exactly the same schema and calls as downstream assemblies.
internal sealed class ValueExports {
    private readonly ComponentGenerator.CodecIdentities _codecs;
    private readonly HashSet<INamedTypeSymbol> _local;
    private readonly HashSet<INamedTypeSymbol> _active = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, AttributeData?> _exports = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, (string Codec, string Schema)> _generated = new(SymbolEqualityComparer.Default);
    private readonly List<(string Attribute, string Body)> _sources = new();
    internal bool HasSources => _sources.Count != 0;

    internal ValueExports(Compilation compilation, ImmutableArray<INamedTypeSymbol> local, ComponentGenerator.CodecIdentities codecs) {
        _codecs = codecs;
        _local = new(local, SymbolEqualityComparer.Default);
        var attribute = compilation.GetTypeByMetadataName("Capsicum.Serialization.ValueSerializerAttribute");
        if (attribute == null) return;
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols.Prepend(compilation.Assembly)) {
            foreach (var export in assembly.GetAttributes()) {
                if (!SymbolEqualityComparer.Default.Equals(export.AttributeClass, attribute) ||
                    export.ConstructorArguments.Length != 3 ||
                    export.ConstructorArguments[0].Value is not INamedTypeSymbol value) continue;
                if (value.IsUnboundGenericType) value = value.OriginalDefinition;
                _exports[value] = _exports.ContainsKey(value) ? null : export;
            }
        }
    }

    internal (string Codec, string Schema)? Resolve(INamedTypeSymbol value, ISymbol member) {
        if (_local.Contains(value)) return Generate(value);
        bool hasExact = _exports.TryGetValue(value, out var export);
        AttributeData? openExport = null;
        bool hasOpen = value is { Arity: 1, ContainingType: null } &&
            _exports.TryGetValue(value.OriginalDefinition, out openExport);
        if (!hasOpen && (!hasExact || value.IsGenericType)) return null;
        if (hasExact && hasOpen) throw Conflict(value, member);
        export = hasOpen ? openExport : export;
        if (export == null) throw Conflict(value, member);
        var args = export.ConstructorArguments;
        if (args[1].Value is not INamedTypeSymbol codec || codec.DeclaredAccessibility != Accessibility.Public ||
            args[2].Value is not string representation || string.IsNullOrWhiteSpace(representation))
            throw InvalidCodec(value, member);

        bool structural = export.NamedArguments.Any(a => a.Key == "Structural" && a.Value.Value is true);
        if (hasOpen) {
            if (structural || value.DeclaredAccessibility != Accessibility.Public)
                throw new ShapeError(member, "An open export requires a public value struct and a handwritten codec ID.");
            var definition = codec.OriginalDefinition;
            if (!codec.IsUnboundGenericType || definition is not { Arity: 1, ContainingType: null })
                throw new ShapeError(member, "An open export requires a top-level open codec with one type parameter.");
            var valueDefinition = value.OriginalDefinition;
            var parameter = definition.TypeParameters[0];
            if (!CompatibleOpenConstraints(valueDefinition.TypeParameters[0], parameter))
                throw new ShapeError(member, "Open export parameters must both be unconstrained or declare the same non-generic base class as their only constraint.");
            if (!SerializerEmitter.ValidCodec(definition, valueDefinition.Construct(parameter), SymbolEqualityComparer.Default))
                throw InvalidCodec(value, member);
            codec = definition.Construct(value.TypeArguments, value.TypeArgumentNullableAnnotations);
        }

        if (!SerializerEmitter.ValidCodec(codec, value)) throw InvalidCodec(value, member);
        if (!structural) {
            // One wire ID describes the entire open export, including all of its closed forms.
            _codecs.Register(representation, hasOpen ? codec.OriginalDefinition : codec,
                hasOpen ? value.OriginalDefinition : value, member);
        }
        return (codec.ToDisplayString(SerializerEmitter.Format),
            structural ? representation : SerializerEmitter.CodecSchema(representation));
    }

    private static bool CompatibleOpenConstraints(ITypeParameterSymbol value, ITypeParameterSymbol codec) {
        if (HasOtherConstraints(value) || HasOtherConstraints(codec)) return false;
        if (value.ConstraintTypes.IsEmpty && codec.ConstraintTypes.IsEmpty) return true;

        return value.ConstraintTypes.Length == 1 && codec.ConstraintTypes.Length == 1 &&
            value.ConstraintTypes[0] is INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: false } baseClass &&
            baseClass.SpecialType is not (SpecialType.System_Enum or SpecialType.System_Delegate or SpecialType.System_MulticastDelegate) &&
            SymbolEqualityComparer.Default.Equals(baseClass, codec.ConstraintTypes[0]) &&
            value.ConstraintNullableAnnotations[0] == codec.ConstraintNullableAnnotations[0];
    }

    private static bool HasOtherConstraints(ITypeParameterSymbol parameter) =>
        parameter.HasConstructorConstraint || parameter.HasReferenceTypeConstraint ||
        parameter.HasValueTypeConstraint || parameter.HasUnmanagedTypeConstraint ||
        parameter.HasNotNullConstraint || parameter.AllowsRefLikeType;

    private static ShapeError InvalidCodec(INamedTypeSymbol value, ISymbol member) =>
        new(member, $"Export a public IValueCodec<{value}> with a nonblank representation.");

    private static ShapeError Conflict(INamedTypeSymbol value, ISymbol member) =>
        new(member, $"Multiple value serializer exports for {value}. Specify a field codec or remove the duplicate.");

    internal (string Codec, string Schema) Generate(INamedTypeSymbol value) {
        if (_generated.TryGetValue(value, out var result)) return result;
        if (_exports.ContainsKey(value)) throw Conflict(value, value);
        if (value.DeclaredAccessibility != Accessibility.Public || value.IsGenericType || value.IsRefLikeType ||
            value.ContainingType != null || value.IsFileLocal)
            throw new ShapeError(value, "Export a public top-level non-generic, non-ref struct.");
        if (value.ContainingNamespace.GetTypeMembers(value.Name + "ValueCodec", 0).Length != 0)
            throw new ShapeError(value, $"Generated name {value.Name}ValueCodec is already in use.");
        if (!_active.Add(value)) throw new ShapeError(value, "Recursive data requires an explicit codec.");
        try {
            string ns = value.ContainingNamespace.IsGlobalNamespace ? "" : value.ContainingNamespace.ToDisplayString();
            string name = value.Name + "ValueCodec";
            string codec = "global::" + (ns.Length == 0 ? "" : ns + ".") + name;
            var (schema, body) = new SerializerEmitter(value, _codecs, this).EmitValue(name);
            string type = value.ToDisplayString(SerializerEmitter.Format);
            string literal = SymbolDisplay.FormatLiteral(schema, true);
            _sources.Add(($"[assembly: global::Capsicum.Serialization.ValueSerializerAttribute(typeof({type}), typeof({codec}), {literal}, Structural = true)]",
                ns.Length == 0 ? body : $"namespace {ns} {{\n{body}\n}}"));
            return _generated[value] = (codec, schema);
        } finally {
            _active.Remove(value);
        }
    }

    internal string Source() => ("// <auto-generated/>\n#nullable enable\n" +
        string.Join("\n", _sources.Select(s => s.Attribute)) + "\n" +
        string.Join("\n", _sources.Select(s => s.Body)) + "\n").Replace("\r\n", "\n");
}
