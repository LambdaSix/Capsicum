using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using WireCode = (string Schema, string Write, string Read);

namespace Capsicum.Serialization.Generators;

internal sealed class SerializerEmitter(INamedTypeSymbol component,
    ComponentGenerator.CodecIdentities codecs, ValueExports exports) {
    private const string Runtime = "global::Capsicum.Serialization.";
    private const string Reader = Runtime + "ComponentReader";
    private const string Writer = Runtime + "ComponentWriter";
    private const string BadIndex = "throw new global::System.ArgumentOutOfRangeException(nameof(index))";
    internal static readonly SymbolDisplayFormat Format = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
                                  SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private readonly HashSet<ITypeSymbol> _path = new(SymbolEqualityComparer.Default);
    private readonly StringBuilder _methods = new();
    private int _next;

    private static string Literal(string text) => SymbolDisplay.FormatLiteral(text, true);
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    internal string Emit(string id, string name, bool unsaved) {
        string type = component.ToDisplayString(Format);
        var fields = Fields(component, unsaved);
        if (unsaved && fields.Count != 0) throw new ShapeError(component, "Unsaved components cannot have data fields.");
        var metadata = new StringBuilder();
        var write = new StringBuilder();
        var read = new StringBuilder();
        foreach (var field in fields) {
            metadata.AppendLine($"            new({Literal(field.Name)}, {Literal(field.Schema)}),");
            write.AppendLine($"                case {field.Index}: W{field.Id}(w, value.@{field.Name}); return;");
            read.AppendLine($"                {field.Index} => value with {{ @{field.Name} = R{field.Id}(ref r) }},");
        }

        return $$"""
                private sealed class {{id}}() : {{Runtime}}StructSerializer<{{type}}>({{Literal(name)}}, [
            {{metadata}}        ], {{(unsaved ? "false" : "true")}}) {
                    protected override void Encode(in {{type}} value, {{Writer}} w) {
                        {{WriteFields(fields)}}
                    }
                    protected override {{type}} Decode(ref {{Reader}} r) => {{ReadFields(type, fields)}};
                    protected override void EncodeField(in {{type}} value, int index, {{Writer}} w) {
                        switch (index) {
            {{write}}                default: {{BadIndex}};
                        }
                    }
                    protected override {{type}} DecodeField({{type}} value, int index, ref {{Reader}} r) =>
                        index switch {
            {{read}}                _ => {{BadIndex}}
                        };
            {{_methods}}    }

            """;
    }

    internal (string Schema, string Body) EmitValue(string name) {
        string type = component.ToDisplayString(Format);
        var fields = Fields(component, allowConstructor: true);
        if (fields.Count == 0) throw Unsupported(component, type);
        string read = fields.All(f => f.Writable) ? ReadFields(type, fields) : Construct(type, fields);
        return (Schema(fields), $$"""
            public readonly struct {{name}} : {{Runtime}}IValueCodec<{{type}}> {
                public static void Write({{Writer}} w, {{type}} value) {
                    {{WriteFields(fields)}}
                }
                public static {{type}} Read(ref {{Reader}} r) => {{read}};
            {{_methods}}}
            """);
    }

    private string Construct(string type, List<Field> fields) {
        var constructors = component.InstanceConstructors.Where(c => Accessible(c) && c.Parameters.Length == fields.Count &&
            c.Parameters.All(p => p.RefKind == RefKind.None && fields.Count(f => f.Matches(p)) == 1) &&
            fields.All(f => c.Parameters.Count(f.Matches) == 1)).ToArray();
        if (constructors.Length != 1)
            throw new ShapeError(component, "Supply one accessible constructor matching all serialized member names and types.");
        // Named arguments keep evaluation in wire order even when the constructor uses another order.
        var parameters = constructors[0].Parameters;
        return $"new {type}(" + string.Join(", ", fields.Select(f =>
            $"@{parameters.Single(f.Matches).Name}: R{f.Id}(ref r)")) + ")";
    }

    private static string Schema(List<Field> fields) =>
        "{" + string.Join(",", fields.Select(f => f.Name + ":" + f.Schema)) + "}";

    private sealed class Field(string name, int index, string id, string schema, ITypeSymbol data, bool writable) {
        internal readonly bool Writable = writable;
        internal bool Matches(IParameterSymbol parameter) =>
            string.Equals(Name, parameter.Name, StringComparison.OrdinalIgnoreCase) &&
            SymbolEqualityComparer.IncludeNullability.Equals(data, parameter.Type);
        internal readonly string Name = name;
        internal readonly string Index = Number(index);
        internal readonly string Id = id;
        internal readonly string Schema = schema;
    }

    private static string WriteFields(List<Field> fields) =>
        string.Join(" ", fields.Select(f => $"W{f.Id}(w, value.@{f.Name});"));

    private static string ReadFields(string type, List<Field> fields) =>
        $"default({type}) with {{ " + string.Join(", ", fields.Select(f => $"@{f.Name} = R{f.Id}(ref r)")) + " }";

    private bool Accessible(ISymbol? symbol) => symbol != null &&
        (symbol.DeclaredAccessibility == Accessibility.Public ||
         ((symbol.DeclaredAccessibility == Accessibility.Internal || symbol.DeclaredAccessibility == Accessibility.ProtectedOrInternal) &&
          SymbolEqualityComparer.Default.Equals(component.ContainingAssembly, symbol.ContainingAssembly)));

    private static bool ImplicitMember(ISymbol member, bool allowConstructor) {
        if (member.IsStatic || member.IsImplicitlyDeclared || member.DeclaredAccessibility != Accessibility.Public ||
            member.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Capsicum.Serialization.NoSerializeAttribute"))
            return false;
        return member is IFieldSymbol || member is IPropertySymbol {
            IsIndexer: false, GetMethod.DeclaredAccessibility: Accessibility.Public
        } property && (property.SetMethod != null || allowConstructor &&
            property.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(f =>
                SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property)));
    }

    private List<Field> Fields(INamedTypeSymbol type, bool unsaved = false, bool allowConstructor = false) {
        if (!_path.Add(type)) throw new ShapeError(type, "Recursive data requires an explicit codec.");
        var ordered = new SortedDictionary<int, (ISymbol member, AttributeData? attribute)>();
        foreach (var member in type.GetMembers()) {
            var attributes = member.GetAttributes();
            foreach (var attr in attributes) {
                if (attr.AttributeClass?.ToDisplayString() != "Capsicum.Serialization.DataFieldAttribute") continue;
                if (attributes.Any(a => a.AttributeClass?.ToDisplayString() == "Capsicum.Serialization.NoSerializeAttribute"))
                    throw new ShapeError(member, "Cannot combine DataField with NoSerialize.");
                if (attr.ConstructorArguments.Length != 1 || attr.ConstructorArguments[0].Value is not int index ||
                    index < 0 || ordered.ContainsKey(index))
                    throw new ShapeError(member, "Supply a unique nonnegative field index.");
                ordered.Add(index, (member, attr));
            }
        }
        if (ordered.Count == 0 && !unsaved) {
            foreach (var member in type.GetMembers().Where(m => ImplicitMember(m, allowConstructor))
                .OrderBy(m => m.Name, StringComparer.Ordinal))
                ordered.Add(ordered.Count, (member, null));
        }

        var result = new List<Field>();
        foreach (var pair in ordered) {
            var (member, attr) = pair.Value;
            if (pair.Key != result.Count) throw new ShapeError(member, "Field positions must start at zero without gaps.");
            bool writable = member is IFieldSymbol { IsReadOnly: false } ||
                member is IPropertySymbol property && Accessible(property.SetMethod);
            ITypeSymbol? data = member switch {
                IFieldSymbol { IsFixedSizeBuffer: false, CanBeReferencedByName: true } f => f.Type,
                IPropertySymbol { IsIndexer: false, CanBeReferencedByName: true } p when Accessible(p.GetMethod) => p.Type,
                _ => null
            };
            if (data == null || member.IsStatic || !Accessible(member) || !writable && !allowConstructor)
                throw new ShapeError(member, "Use an accessible writable instance field or property with accessible get and set/init.");
            var (id, schema) = Value(data, member, attr);
            result.Add(new Field(member.Name, pair.Key, id, schema, data, writable));
        }
        _path.Remove(type);
        return result;
    }

    // Each value shape gets typed helpers so whole and positional operations share the same wire code.
    private (string id, string schema) Value(ITypeSymbol data, ISymbol member, AttributeData? attr = null) {
        string id = Number(_next++);
        string type = data.ToDisplayString(Format);
        var (schema, write, read) = Representation(data, type, member, attr);
        _methods.AppendLine($"        private static void W{id}({Writer} w, {type} value) {{ {write} }}");
        _methods.AppendLine($"        private static {type} R{id}(ref {Reader} r) => {read};");
        return (id, schema);
    }

    private WireCode Representation(ITypeSymbol data, string type,
        ISymbol member, AttributeData? attr) {
        if (attr != null && attr.NamedArguments.Length != 0)
            return CustomCodec(data, type, member, attr);

        ITypeSymbol? inner = data switch {
            INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n => n.TypeArguments[0],
            { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated } => data.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
            _ => null
        };
        if (inner != null) {
            var (id, schema) = Value(inner, member);
            return ("?" + schema, $"if (value is {{ }} item) {{ w.Write(true); W{id}(w, item); }} else w.Write(false);",
                $"r.ReadBoolean() ? R{id}(ref r) : null");
        }

        if (data.SpecialType is SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_Decimal or SpecialType.System_String)
            return (data.Name, "w.Write(value);", $"r.Read{data.Name}()");

        if (data is INamedTypeSymbol { EnumUnderlyingType: { } storage } enumeration)
            return EnumValue(enumeration, storage, type);

        if (data is IArrayTypeSymbol { IsSZArray: true } array)
            return ArrayValue(array.ElementType, member, immutable: false);

        if (data is INamedTypeSymbol named &&
            named.OriginalDefinition.ToDisplayString() == "System.Collections.Immutable.ImmutableArray<T>")
            return ArrayValue(named.TypeArguments[0], member, immutable: true);

        if (data is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsGenericType: false, IsRefLikeType: false } nested)
            return StructuralValue(nested, type, member);

        throw Unsupported(member, type);
    }

    private WireCode CustomCodec(ITypeSymbol data, string type, ISymbol member, AttributeData attr) {
        var codec = attr.NamedArguments.FirstOrDefault(a => a.Key == "Codec").Value.Value as INamedTypeSymbol;
        var key = attr.NamedArguments.FirstOrDefault(a => a.Key == "CodecId").Value.Value as string;
        if (codec == null || !Accessible(codec) || !ValidCodec(codec, data) || string.IsNullOrWhiteSpace(key))
            throw new ShapeError(member, $"Specify a top-level accessible IValueCodec<{type}> and a stable CodecId.");
        codecs.Register(key!, codec, data, member);
        return CodecCall(type, codec.ToDisplayString(Format), CodecSchema(key!));
    }

    internal static bool ValidCodec(INamedTypeSymbol codec, ITypeSymbol data) =>
        !codec.IsFileLocal && !codec.IsUnboundGenericType && !codec.IsAbstract && !codec.IsRefLikeType &&
        codec.ContainingType == null && codec.AllInterfaces.Any(i =>
            i.OriginalDefinition.ToDisplayString() == "Capsicum.Serialization.IValueCodec<T>" &&
            SymbolEqualityComparer.IncludeNullability.Equals(data, i.TypeArguments[0]));

    internal static string CodecSchema(string key) => $"codec({Number(key.Length)}:{key})";

    private static WireCode CodecCall(string type, string codec, string schema) {
        string args = $"<{type}, {codec}>";
        return (schema, $"w.WriteValue{args}(value);", $"r.ReadValue{args}()");
    }

    private static WireCode EnumValue(INamedTypeSymbol enumeration, INamedTypeSymbol storage, string type) {
        string entries = string.Join(",", enumeration.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => f.Name + "=" + Convert.ToString(f.ConstantValue, CultureInfo.InvariantCulture)));
        string error = "throw new global::System.IO.InvalidDataException(\"Undefined enum value.\")";
        return ($"enum({storage.Name}:{entries})",
            $"if (!global::System.Enum.IsDefined(value)) {error}; w.Write(({storage.ToDisplayString(Format)})value);",
            $"({type})r.Read{storage.Name}() is var item && global::System.Enum.IsDefined(item) ? item : {error}");
    }

    private WireCode ArrayValue(ITypeSymbol element, ISymbol member, bool immutable) {
        var (id, schema) = Value(element, member);
        string read = $"r.ReadArray<{element.ToDisplayString(Format)}>(R{id})";
        if (immutable) read = $"global::System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray({read})";
        string guard = immutable
            ? "if (value.IsDefault) { w.Write(0); return; }"
            : "global::System.ArgumentNullException.ThrowIfNull(value);";
        return ($"array({schema})", $"{guard} w.Write(value.Length); foreach (var item in value) W{id}(w, item);", read);
    }

    private WireCode StructuralValue(INamedTypeSymbol nested, string type, ISymbol member) {
        if (exports.Resolve(nested, member) is { } export)
            return CodecCall(type, export.Codec, export.Schema);
        // Reference assemblies can omit private persisted members. Only infer shapes from source.
        if (!SymbolEqualityComparer.Default.Equals(component.ContainingModule, nested.ContainingModule))
            throw new ShapeError(member, $"Cannot infer the complete schema of external struct {type}. " +
                "Export an IValueCodec or specify a field codec and a stable CodecId.");
        var fields = Fields(nested);
        if (fields.Count == 0) throw Unsupported(member, type);
        return (Schema(fields), WriteFields(fields), ReadFields(type, fields));
    }

    private static ShapeError Unsupported(ISymbol member, string type) =>
        new(member, $"Unsupported type {type}. Supply serializable members or specify a codec.");
}
