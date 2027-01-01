# Registered component serialization

The core package still contains `ISerializableComponent` and `Serialization.Binary.EntityReader` and
`EntityWriter`. That format identifies components by assembly-qualified type name and constructs
them at runtime. Use it only with trusted input. Its bytes and entry points are unchanged.

Add `Capsicum.Serialization` for a registry and typed payload I/O. Add
`Capsicum.Serialization.Generators` as a private analyzer to generate serializers.
The [example project](Capsicum.Serialization.Example/Capsicum.Serialization.Example.csproj)
shows the project reference settings. With packages, use `PrivateAssets="all"` on the generator.
The core has no dependency on either addition. Handwritten serializers need only the runtime.

## Usage

The [compiling example](Capsicum.Serialization.Example/Example.cs) includes a custom distance codec,
a handwritten class serializer, store initialization, a whole restore and a field patch.
For a simple generated registration in a .NET 10 project with nullable annotations enabled:

```csharp
using Capsicum;
using Capsicum.Interfaces;
using Capsicum.Serialization;
using Capsicum.Serialization.Generated;

[RegisterComponent("velocity")]
public record struct Velocity : IComponent {
    public int X;
    public int Y;
    [NoSerialize] public bool Cached;
}

[RegisterComponent("selected", Unsaved = true)]
public struct Selected : IComponent { }

public static class Module {
    public static ComponentSerializer[] Register() => Components.Create();

    public static ComponentRegistry Initialize(Pool pool) {
        var registry = new ComponentRegistry(Register());
        registry.CreateStores(pool);
        return registry;
    }
}
```

Each assembly with registrations gets an internal `Capsicum.Serialization.Generated.Components`.
Expose a local registration method like the one above. Pass
`[.. First.Register(), .. Second.Register(), new ManualSerializer()]` to the registry constructor.
No runtime assembly scan or process-wide registration occurs. Construct once and reuse.
The registry rejects blank or duplicate names and repeated exact types.
`TryGet` accepts an ordinal name or exact runtime type. `All` and its subset `Saved`
are immutable and sorted by ordinal name. Consumers can filter either list.
`CreateStores` includes unsaved components. It creates stores but does not reserve all future slots.

Use `[RegisterComponent]` to infer a name. The generator uses the unqualified CLR name and
removes one trailing `Component` when the result is nonempty. It preserves case.
For example, `VelocityComponent` becomes `Velocity`. `Weather` and `Component` keep their names.
Use `[RegisterComponent(Unsaved = true)]` to infer a name for an unsaved component.
An explicit name takes precedence and must be nonblank. Use one when a CLR rename would
otherwise change the wire name and schema used by existing saves or peers.

## Authoring rules

* Register top-level non-generic structs implementing `IComponent`. By default, the generator
  orders public instance fields and public readable properties with setters or init by ordinal name.
  Members must be assignable by the generated helper. Keep accessors free of side effects.
  Use `[NoSerialize]` for transient members or `[property: NoSerialize]` on positional parameters.
  Static members, indexers, backing fields and computed getter-only properties are excluded.
* `[DataField]` can include an accessible member or select a codec. It never changes ordering.
  Target positional properties with `[property: DataField(Codec = typeof(MyCodec), CodecId = "distance-mm-v1")]`.
  Do not combine `DataField` and `NoSerialize` on the same member.
* Field patch indices follow ordinal member name order. Adding, removing or renaming a member
  can change indices. When migrating from numbered fields, remove indices, mark transient members
  with `[NoSerialize]` and check schemas and payload order before reusing existing data.
* Local nested structs follow the same layout rules. Recursive shapes require a codec.
  Unsaved components skip implicit fields and reject explicit data fields. Empty saved markers have no payload.
* The generator never infers an imported struct's layout. Reference assemblies can omit private members.
  Export a codec or specify a codec for the full declared field type. Built-in primitives, strings,
  enums and supported wrappers retain their built-in representations.
* For a custom representation implement `IValueCodec<T>` on a concrete accessible top-level type.
  Set both `Codec = typeof(MyCodec)` and `CodecId = "distance-mm-v1"` on the field.
  This selects exactly one codec for the entire declared type, including any null or collection framing.
  Use `reader.Context` and `writer.Context` for caller-supplied tables or validation state.
  Each CodecId names a stable wire representation. Within one compilation the generator
  compares IDs ordinally across components and nested fields. Reuse an ID only with
  the same codec implementation and declared value type, including nullability.
  CAP001 identifies conflicting uses. The schema records only the ID for a custom codec.
  Coordinate IDs across assemblies and maintain compatible implementations across releases.
  Change the ID when wire semantics change. Version incompatible saves and protocols.
  The generator cannot verify codec behavior or compare independently compiled manifests.
* Derive handwritten serializers from `StructSerializer<T>` or `ClassSerializer<T>`.
  Implement Encode, Decode and their field variants. Keep metadata and code in agreement.
  Decode classes into fresh instances of exactly T. Return a copy for patches.
  The registry freezes its indexes. Keep serializer implementations stateless.

## Shared values

In the defining assembly, reference the analyzer and mark the value once.

```csharp
[GenerateValueSerializer]
public readonly record struct Position(decimal X, decimal Y);
```

The generator emits a public `PositionValueCodec` in the value's namespace and an assembly
attribute containing the type, codec and expanded schema. The assembly needs no components.
Use a public top-level non-generic struct. For readonly fields, getter-only auto-properties
or private setters, supply one accessible constructor matching all serialized names
(case-insensitive) and types. Reads follow wire order regardless of parameter order.

A consuming assembly can declare the following component.

```csharp
[RegisterComponent("route")]
public record struct Route(Position Destination, Position?[] Stops, EntityHandle Target) : IComponent;
```

The generator reads exports from the current assembly and referenced assemblies at compile time.
It emits typed calls at each value, including inside nullable values, arrays and `ImmutableArray<T>`.
The enclosing serializer owns wrapper framing. Changes to the exported structural schema flow into
consumer schemas on rebuild. Rebuild consumers when changing an exported layout.

For a handwritten public codec, export its stable ID with the same assembly attribute.

```csharp
[assembly: ValueSerializer(typeof(Distance), typeof(DistanceCodec), "mm-i32")]
```

Use a single export per non-generic value struct. Ambiguous exports cause CAP001 on use.
An explicit field codec takes precedence over discovery and controls the entire field.

### Open generic value exports

A handwritten codec can export one wire representation for all type arguments.

```csharp
[assembly: ValueSerializer(typeof(Reference<>), typeof(ReferenceCodec<>), "key-i32")]

public readonly record struct Reference<T>(int Key);

public readonly struct ReferenceCodec<T> : IValueCodec<Reference<T>> {
    public static Reference<T> Read(ref ComponentReader reader) => new(reader.ReadInt32());
    public static void Write(ComponentWriter writer, Reference<T> value) => writer.Write(value.Key);
}
```

A consumer uses `Reference<PanelTag>` directly or inside supported wrappers.
The generator closes the codec with the same argument and emits a typed call.
An explicit field codec still wins. Give it a separate ID when it coexists with the open export.
Overlapping closed and open exports or duplicate open exports produce CAP001 on use.
The compiler can coalesce identical declarations when it emits assembly metadata.

Use a public top-level struct and a public top-level handwritten codec, each with one type parameter.
Both parameters can be unconstrained or declare the same non-generic base class as their sole constraint.
For example, both declarations can use `where T : Definition` for an abstract class `Definition`.
Additional, mismatched or unsupported constraints produce CAP001 on the consuming member.
Use a closed field codec for those constraints or for differently shaped mappings.

All closed forms share the exported wire ID. Changing only the type argument leaves the schema
unchanged. Use this export for codecs whose arguments share wire semantics. Change the ID when
those semantics change. Use closed field codecs with distinct IDs when the argument affects
encoding or must affect schema compatibility.

## Entity references

`Capsicum.Serialization` exports `EntityHandleCodec`. Supply an `IEntityReferenceContext` through
`ComponentWriter.Context` and `ComponentReader.Context`. Its `WriteReference` translates a handle
and writes the reference. Its `ReadReference` consumes the reference and returns a handle
for the destination pool. The caller defines the encoding, resolution and invalid-reference behavior.
The codec throws `InvalidOperationException` without a compatible context. It has no raw slot fallback.
The schema identifies the contextual codec. Callers must coordinate and version their context encoding separately.

## Restoration and errors

Write requires an existing component. Whole reads add or replace. Generated whole reads
start from `default(T)`, including excluded members. A field read preserves the other members.
A missing struct starts from default. A missing class patch or missing write throws
`ComponentNotRegisteredException`. An invalid position throws `ArgumentOutOfRangeException`.
Unsaved payload operations throw `NotSupportedException`. Has returns false on released entities,
Remove skips absent components, and saved I/O on released entities throws `InvalidOperationException`.
Keep pool-bound `Entity` values out of saved data. Translate `EntityHandle` through the reference context.

Restore takes the original entity by value before decoding a component or field.
Immediately before attachment it checks that the original handle is still live.
If decoding returns after releasing the target, restore throws `InvalidOperationException`.
This also applies when the pool has already reused the slot.
Restore never attaches to that replacement or raises attachment events on it.
It cannot undo changes made by a decoder, including entity release and notifications.

Declare both read and write access during checked systems.
Normal store events and order constraints apply, including Added on first attachment,
Replaced on replacement and Changed for a struct replacement. A patch replaces the value
instead of mutating a store reference.

Give each reader only its allowed bytes. Reject unknown names before dispatch.
For a single framed payload, use a scratch entity if trailing data must prevent publication:

```csharp
static bool TryRestore(ComponentSerializer serializer, Entity scratch, System.ReadOnlySpan<byte> payload) {
    var reader = new ComponentReader(payload, maxElements: 1024, maxStringBytes: 8192);
    try {
        serializer.Read(scratch, ref reader);
        reader.RequireEnd();
        return true;
    } catch (System.IO.InvalidDataException) {
        return false; // Discard scratch and the reader.
    }
}
```

A read can consume part of its input on failure. RequireEnd runs after attachment.
Bound the whole payload outside the reader. Limit collection sizes for the size of each
element. The reader checks counts before allocation and detects truncation while decoding.
Give the writer and reader matching `maxElements` and `maxStringBytes` limits.
Each `Write` or `WriteField` on a component serializer starts a fresh collection budget.
Nested and sibling collections share that budget. Reuse the writer across payloads to retain its context.
For each payload, construct a reader with the same limits and the context for that read.
Custom codecs can use `WriteArrayLength` with `ReadArray` to share the budget.
The writer leaves the stream open. Discard partial writes on failure.

## Payload and schema

| Value | Representation |
| --- | --- |
| Signed and unsigned integers of 8, 16, 32 or 64 bits | Fixed width, little-endian |
| Single and Double | IEEE 754 bits, little-endian |
| Decimal | Four little-endian Int32 words in .NET decimal order, validated flags |
| Boolean | One byte, exactly 0 or 1 |
| Enum | Underlying integer width, only declared values on read and write, including flags |
| String | Canonical 7-bit encoded nonnegative Int32 UTF-8 byte count followed by strict UTF-8, no BOM |
| Nullable value or annotated nullable reference | Boolean presence followed by the value when present |
| One-dimensional array or ImmutableArray | Nonnegative little-endian Int32 count followed by elements, default immutable array becomes empty |
| Structural value or component | Concatenated fields in index order, no padding, identifiers or header |

Empty strings and arrays have zero length. Null requires a nullable declaration.
The defaults allow 16,384 UTF-8 bytes per string, excluding its prefix, and 4,096 array elements per payload.
Zero limits permit empty values. Negative limits are invalid.
An oversized built-in value throws `InvalidDataException` during writing.
Malformed or truncated built-in values throw `InvalidDataException`.
No input selects a CLR type. The application chooses registrations and framing.

`Fields[index]` exposes a name and wire description. `Schema` includes the stable name,
saved status and ordered field names and descriptions. Top-level tokens use invariant decimal
UTF-16 lengths and a colon. Nested descriptions expand structural fields and enum names and
values. Equivalent wire shapes can share a description across CLR types or assembly renames.
The schema is metadata, not an automatically negotiated version. No schema evolution or automatic
compatibility is provided. See the [migration example](OctoGhast-migration.md).

Registry construction and store growth may allocate. Warm lookups and fixed-size generated
struct I/O with a reused stream and writer need no per-call allocation. Strings, arrays, class
instances, custom code and event subscribers can allocate. The [Release tests](Capsicum.Serialization.Test/SerializationTests.cs)
measure a full warmed batch including removal, attachment and field replacement.
