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
    [DataField(0)] public int X;
    [DataField(1)] public int Y;
    public bool Cached;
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
No assembly scan or process-wide registration occurs. Construct once and reuse.
The registry rejects blank or duplicate names and repeated exact types.
`TryGet` accepts an ordinal name or exact runtime type. `All` and its subset `Saved`
are immutable and sorted by ordinal name. Consumers can filter either list.
`CreateStores` includes unsaved components. It creates stores but does not reserve all future slots.

## Authoring rules

* Use top-level non-generic structs implementing `IComponent`. Give each saved field or
  property a unique consecutive index starting at zero. Use `[property: DataField(0)]`
  on a positional record parameter. Members must be accessible to the generated helper,
  readable and assignable, including via init. Keep accessors free of side effects.
* Apply the same field attributes to nested non-generic value structs. Recursive shapes
  require a codec. Unsaved registrations cannot have persisted fields. A saved marker
  with no fields has a zero-byte payload.
* Automatic structural serialization requires a type defined in the current compilation.
  Reference assemblies can omit private persisted members, even when the visible fields
  have consecutive indices. Use an explicit codec for imported structs, including those
  with only public fields. This rule applies inside local structs, nullable values and
  collections. Built-in primitives, strings, enums and supported wrappers remain available.
  For an imported `Statistics`, use `IValueCodec<Statistics>` on a direct field.
  For `Statistics?[]`, use `IValueCodec<Statistics?[]>` and handle both framing layers.
  Separate assemblies can still generate and combine their own component manifests.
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

## Restoration and errors

Write requires an existing component. Whole reads add or replace. Generated whole reads
start from `default(T)`, including excluded members. A field read preserves the other members.
A missing struct starts from default. A missing class patch or missing write throws
`ComponentNotRegisteredException`. An invalid position throws `ArgumentOutOfRangeException`.
Unsaved payload operations throw `NotSupportedException`. Has returns false on released entities,
Remove skips absent components, and saved I/O on released entities throws `InvalidOperationException`.
Discard entity references on recycling.

Restore captures the pool and generational handle before decoding a component or field.
Immediately before attachment it checks that the original handle is still live.
If decoding returns after releasing the target, restore throws `InvalidOperationException`.
This also applies when the pool reuses the slot or the same Entity object.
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
The writer leaves the stream open and imposes no size limits. Discard partial writes on failure.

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
The defaults allow 16,384 bytes per string and 4,096 array elements in total per reader.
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
