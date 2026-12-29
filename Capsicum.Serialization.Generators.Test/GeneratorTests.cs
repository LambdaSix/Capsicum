using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace Capsicum.Serialization.Generators.Test;

[TestFixture]
public class GeneratorTests {
    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Entity).Assembly.Location).Append(typeof(ComponentRegistry).Assembly.Location)
            .Distinct().Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    private const string Header = """
        #nullable enable
        using Capsicum.Interfaces;
        using Capsicum.Serialization;

        """;

    private static GeneratorDriverRunResult Compile(string body, out Compilation result, params MetadataReference[] dependencies) {
        var compilation = CSharpCompilation.Create("Consumer" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(Header + body)], References.Concat(dependencies),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return CSharpGeneratorDriver.Create(new ComponentGenerator()).RunGeneratorsAndUpdateCompilation(
            compilation, out result, out _).GetRunResult();
    }

    private static Diagnostic AssertLocatedError(GeneratorDriverRunResult run) {
        var diagnostic = run.Diagnostics.Single();
        Assert.That(diagnostic.Id, Is.EqualTo("CAP001"));
        Assert.That(diagnostic.Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(diagnostic.Location.IsInSource, Is.True);
        return diagnostic;
    }

    private static MetadataReference SharedValues(bool referenceAssembly = true) {
        var run = Compile("""
            public struct Statistics {
                public int Health;
                [DataField] private int Armour;
            }
            public struct HiddenProperty {
                public int Health;
                [DataField] private int Armour { get; set; }
            }
            public struct PublicStats { public int Health; }
            public enum Rank : byte { First, Second }
            """, out var dependency);
        Assert.That(run.Diagnostics, Is.Empty);
        using var stream = new MemoryStream();
        var emitted = dependency.Emit(stream, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(
            metadataOnly: referenceAssembly, includePrivateMembers: !referenceAssembly));
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    [TestCase("Statistics", false)]
    [TestCase("Statistics", true)]
    [TestCase("PublicStats")]
    [TestCase("HiddenProperty")]
    [TestCase("Local")]
    [TestCase("Statistics[]")]
    [TestCase("Statistics?")]
    [TestCase("System.Collections.Immutable.ImmutableArray<Statistics>")]
    public void ExternalStructuresRequireCodecs(string type, bool referenceAssembly = true) {
        var run = Compile($$"""
            public struct Local { public Statistics Stats; }
            [RegisterComponent("player")] public struct Player : IComponent {
                public {{type}} Value;
            }
            """, out _, SharedValues(referenceAssembly));
        var diagnostic = AssertLocatedError(run);
        Assert.That(diagnostic.GetMessage(), Does.Contain(type is "PublicStats" or "HiddenProperty" ? type : "Statistics")
            .And.Contain(type == "Local" ? "Local.Stats" : "Player.Value").And.Contain("IValueCodec"));
    }

    [Test]
    public void ExternalCodecAndBuiltInShapesCompileFromMetadata() {
        var run = Compile("""
            public struct StatsCodec : IValueCodec<PublicStats> {
                public static PublicStats Read(ref ComponentReader r) => new() { Health = r.ReadInt32() };
                public static void Write(ComponentWriter w, PublicStats value) => w.Write(value.Health);
            }
            [RegisterComponent("player")] public struct Player : IComponent {
                [DataField(Codec = typeof(StatsCodec), CodecId = "stats")] public PublicStats Value;
                public System.Collections.Immutable.ImmutableArray<Rank?[]> Ranks;
                public string?[] Names;
            }
            """, out var result, SharedValues());
        Assert.That(run.Diagnostics, Is.Empty);
        var emitted = result.Emit(Stream.Null);
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
    }

    private const string ReferenceTypes = """
        public readonly record struct Reference<T>(int Key);
        public readonly struct ReferenceCodec<T> : IValueCodec<Reference<T>> {
            public static Reference<T> Read(ref ComponentReader r) => new(r.ReadInt32());
            public static void Write(ComponentWriter w, Reference<T> value) => w.Write(value.Key);
        }
        """;

    private const string ReferenceConsumer = """
        using System.Collections.Immutable;
        public struct FirstTag {}
        public struct SecondTag {}
        public record struct Slot(
            [property: DataField(Codec = typeof(ReferenceCodec<SecondTag>), CodecId = "second-key")]
            Reference<SecondTag> Target);
        public record struct Panel(ImmutableArray<Slot> Slots);
        [RegisterComponent("layout")]
        public record struct Layout(
            [property: DataField(Codec = typeof(ReferenceCodec<FirstTag>), CodecId = "first-key")]
            Reference<FirstTag> Active, ImmutableArray<Panel> Panels) : IComponent;

        public static class Module {
            public static byte[] RoundTrip() {
                var serializer = Capsicum.Serialization.Generated.Components.Create()[0];
                var pool = new Capsicum.Pool();
                var source = pool.CreateEntity().Add(new Layout(new(513), [new([new(new(29)), new(new(-7))])]));
                var target = pool.CreateEntity();
                using var stream = new System.IO.MemoryStream();
                using var writer = new ComponentWriter(stream);
                serializer.Write(source, writer);
                var bytes = stream.ToArray();
                var reader = new ComponentReader(bytes);
                serializer.Read(target, ref reader);
                reader.RequireEnd();
                var restored = target.Read<Layout>();
                if (restored.Active.Key != 513 || restored.Panels.Length != 1 ||
                    restored.Panels[0].Slots.Length != 2 || restored.Panels[0].Slots[0].Target.Key != 29 ||
                    restored.Panels[0].Slots[1].Target.Key != -7)
                    throw new System.InvalidOperationException("Restored layout differs.");
                return bytes;
            }
        }
        """;

    private static byte[] EmitImage(Compilation compilation, bool metadataOnly = false) {
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(
            metadataOnly: metadataOnly, includePrivateMembers: !metadataOnly));
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        return stream.ToArray();
    }

    private static T RunReferenceConsumer<T>(Compilation producer, Compilation consumer, string method) {
        var context = new AssemblyLoadContext("Reference test", isCollectible: true);
        try {
            context.LoadFromStream(new MemoryStream(EmitImage(producer)));
            var assembly = context.LoadFromStream(new MemoryStream(EmitImage(consumer)));
            return assembly.GetType("Module")!.GetMethod(method)!.CreateDelegate<Func<T>>()();
        } finally {
            context.Unload();
        }
    }

    [Test]
    public void ClosedFieldCodecsRoundTripDirectAndNestedReferences() {
        Assert.That(Compile(ReferenceTypes, out var producer).Diagnostics, Is.Empty);
        var reference = MetadataReference.CreateFromImage(EmitImage(producer, metadataOnly: true));
        Assert.That(Compile(ReferenceConsumer, out var consumer, reference).Diagnostics, Is.Empty);
        Assert.That(RunReferenceConsumer<byte[]>(producer, consumer, "RoundTrip"),
            Is.EqualTo(Convert.FromHexString("0102000001000000020000001D000000F9FFFFFF")));
    }

    private const string OpenExport =
        "[assembly: ValueSerializer(typeof(Reference<>), typeof(ReferenceCodec<>), \"key-i32\")]\n";

    private static MetadataReference ReferenceMetadata(string declaration, out Compilation producer) {
        Assert.That(Compile(declaration, out producer).Diagnostics, Is.Empty);
        return MetadataReference.CreateFromImage(EmitImage(producer, metadataOnly: true));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void OpenExportRoundTripsDirectNestedAndWrappedReferences(bool metadataOnly) {
        Assert.That(Compile(OpenExport + ReferenceTypes, out var producer).Diagnostics, Is.Empty);
        var reference = MetadataReference.CreateFromImage(EmitImage(producer, metadataOnly));
        var body = ReferenceConsumer
            .Replace("[property: DataField(Codec = typeof(ReferenceCodec<FirstTag>), CodecId = \"first-key\")]", "")
            .Replace("[property: DataField(Codec = typeof(ReferenceCodec<SecondTag>), CodecId = \"second-key\")]", "")
            .Replace("ImmutableArray<Panel> Panels)", "ImmutableArray<Panel> Panels, Reference<FirstTag>?[] Wrapped)")
            .Replace("new(new(-7))])]))", "new(new(-7))])], [null, new Reference<FirstTag>(-65)]))")
            .Replace("!= -7)", "!= -7 || restored.Wrapped.Length != 2 || restored.Wrapped[0] != null || restored.Wrapped[1]?.Key != -65)");
        var run = Compile(body, out var consumer, reference);
        Assert.That(run.Diagnostics, Is.Empty);
        Assert.That(run.GeneratedTrees.Single().ToString(), Does.Contain("ReferenceCodec<global::FirstTag>")
            .And.Contain("ReferenceCodec<global::SecondTag>").And.Contain("array(?codec(7:key-i32))"));
        Assert.That(RunReferenceConsumer<byte[]>(producer, consumer, "RoundTrip"),
            Is.EqualTo(Convert.FromHexString("0102000001000000020000001D000000F9FFFFFF020000000001BFFFFFFF")));
    }

    private const string ConstrainedExport =
        "[assembly: ValueSerializer(typeof(Reference<>), typeof(ReferenceCodec<>), \"key-u64\")]\n";

    private static string ConstrainedReferenceTypes(string valueBase, string codecBase) => $$"""
        public readonly record struct Reference<T>(ulong Key) where T : {{valueBase}};
        public readonly struct ReferenceCodec<T> : IValueCodec<Reference<T>> where T : {{codecBase}} {
            public static Reference<T> Read(ref ComponentReader r) => new(r.ReadUInt64());
            public static void Write(ComponentWriter w, Reference<T> value) => w.Write(value.Key);
        }
        """;

    [TestCase(true)]
    [TestCase(false)]
    public void MatchingBaseClassConstraintsRoundTripDirectAndNestedReferences(bool metadataOnly) {
        const string definitions = """
            public abstract class Definition {}
            public sealed class Material : Definition {}
            public sealed class Terrain : Definition {}
            """;
        const string consumerSource = """
            using System.Collections.Immutable;
            public record struct Slot(Reference<Terrain> Target);
            public record struct Panel(ImmutableArray<Slot> Slots);

            [RegisterComponent("layout")]
            public record struct Layout(Reference<Material> Active, ImmutableArray<Panel> Panels) : IComponent;

            public static class Module {
                public static int RoundTrip() {
                    const ulong materialKey = 0xFEDCBA9876543210UL;
                    const ulong terrainKey = 0x0123456789ABCDEFUL;
                    var serializer = Capsicum.Serialization.Generated.Components.Create()[0];
                    var pool = new Capsicum.Pool();
                    var source = pool.CreateEntity().Add(new Layout(new(materialKey), [new([new(new(terrainKey))])]));
                    var target = pool.CreateEntity();
                    using var stream = new System.IO.MemoryStream();
                    using var writer = new ComponentWriter(stream);
                    serializer.Write(source, writer);
                    var bytes = stream.ToArray();
                    var reader = new ComponentReader(bytes);
                    serializer.Read(target, ref reader);
                    reader.RequireEnd();
                    var restored = target.Read<Layout>();
                    if (restored.Active.Key != materialKey || restored.Panels.Length != 1 ||
                        restored.Panels[0].Slots.Length != 1 || restored.Panels[0].Slots[0].Target.Key != terrainKey)
                        throw new System.InvalidOperationException("Restored layout differs.");
                    return bytes.Length;
                }
            }
            """;
        var producerRun = Compile(ConstrainedExport + ConstrainedReferenceTypes("Definition", "Definition") + definitions,
            out var producer);
        Assert.That(producerRun.Diagnostics, Is.Empty);
        var reference = MetadataReference.CreateFromImage(EmitImage(producer, metadataOnly));
        var run = Compile(consumerSource, out var consumer, reference);
        Assert.That(run.Diagnostics, Is.Empty);
        Assert.That(RunReferenceConsumer<int>(producer, consumer, "RoundTrip"), Is.EqualTo(24));
    }

    [TestCase("Definition", "SpecialDefinition", """
        public abstract class Definition {}
        public abstract class SpecialDefinition : Definition {}
        public sealed class Material : SpecialDefinition {}
        """)]
    [TestCase("First.Definition", "Second.Definition", """
        namespace First { public abstract class Definition {} }
        namespace Second { public abstract class Definition : First.Definition {} }
        public sealed class Material : Second.Definition {}
        """)]
    [TestCase("Definition", "Definition, new()", """
        public abstract class Definition {}
        public sealed class Material : Definition {}
        """)]
    [TestCase("Definition<int>", "Definition<int>", """
        public abstract class Definition<T> {}
        public sealed class Material : Definition<int> {}
        """)]
    [TestCase("IDefinition", "IDefinition", """
        public interface IDefinition {}
        public sealed class Material : IDefinition {}
        """)]
    public void UnsupportedOpenConstraintsFailAtTheConsumingMember(string valueBase, string codecBase, string definitions) {
        var reference = ReferenceMetadata(ConstrainedExport + ConstrainedReferenceTypes(valueBase, codecBase) + definitions, out _);
        var run = Compile("""
            [RegisterComponent("entry")] public record struct Entry(Reference<Material> Item) : IComponent;

            public static class Checks {
                public static ReferenceCodec<Material> ClosedCodec { get; }
            }
            """, out var consumer, reference);
        var diagnostic = AssertLocatedError(run);
        Assert.That(diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan), Is.EqualTo("Item"));
        Assert.That(EmitImage(consumer), Is.Not.Empty);
    }

    private const string DirectReference = """
        [RegisterComponent("entry")] public record struct Entry(Reference<int> Item) : IComponent;
        """;

    private static string ReferenceSchema(string body, Compilation producer, MetadataReference reference) {
        var run = Compile(body + """

            public static class Module {
                public static string Schema() => Capsicum.Serialization.Generated.Components.Create()[0].Schema;
            }
            """, out var consumer, reference);
        Assert.That(run.Diagnostics, Is.Empty);
        return RunReferenceConsumer<string>(producer, consumer, "Schema");
    }

    [Test]
    public void OpenExportSchemaTracksRepresentationRatherThanTagType() {
        var reference = ReferenceMetadata(OpenExport + ReferenceTypes, out var producer);
        var changed = ReferenceMetadata(OpenExport.Replace("key-i32", "key-v2") + ReferenceTypes, out var changedProducer);
        var baseline = ReferenceSchema(DirectReference, producer, reference);
        Assert.That(baseline, Does.Contain("codec(7:key-i32)"));
        Assert.That(ReferenceSchema(DirectReference.Replace("<int>", "<long>"), producer, reference), Is.EqualTo(baseline));
        Assert.That(ReferenceSchema(DirectReference, changedProducer, changed), Is.Not.EqualTo(baseline));
    }

    [Test]
    public void OpenExportConflictsWithUnrelatedExplicitUseOfItsId() {
        const string other = """
            [RegisterComponent("other")] public struct Other : IComponent {
                [DataField(Codec = typeof(Narrow), CodecId = "key-i32")] public int Field;
            }
            """;
        var reference = ReferenceMetadata(OpenExport + ReferenceTypes, out _);
        var diagnostic = AssertLocatedError(Compile(Codecs + DirectReference + other, out var consumer, reference));
        Assert.That(diagnostic.GetMessage(), Does.Contain("CodecId 'key-i32'").And.Contain("Entry.Item").And.Contain("Other.Field"));
        Assert.That(diagnostic.AdditionalLocations.Single().IsInSource, Is.True);
        Assert.That(EmitImage(consumer), Is.Not.Empty);
    }

    [TestCase("[assembly: ValueSerializer(typeof(Reference<>), typeof(ReferenceCodec<>), \"duplicate\")]\n")]
    [TestCase("[assembly: ValueSerializer(typeof(Reference<int>), typeof(ReferenceCodec<int>), \"closed\")]\n")]
    public void AmbiguousOpenExportsFailUnlessTheFieldSelectsACodec(string second) {
        var reference = ReferenceMetadata(OpenExport + second + ReferenceTypes, out var producer);
        var diagnostic = AssertLocatedError(Compile(DirectReference, out _, reference));
        Assert.That(diagnostic.GetMessage(), Does.Contain("Entry.Item").And.Contain("Multiple value serializer exports"));

        string selected = DirectReference.Replace("Reference<int> Item",
            "[property: DataField(Codec = typeof(ReferenceCodec<int>), CodecId = \"explicit\")] Reference<int> Item");
        Assert.That(ReferenceSchema(selected, producer, reference), Does.Contain("codec(8:explicit)"));
    }

    [Test]
    public void IdenticalOpenExportsInSourceGiveALocatedDiagnostic() {
        var run = Compile(OpenExport + OpenExport + ReferenceTypes + DirectReference, out _);
        Assert.That(AssertLocatedError(run).GetMessage(), Does.Contain("Entry.Item").And.Contain("Multiple"));
    }

    [Test]
    public void ClosedFieldOverrideOfAnOpenExportNeedsItsOwnId() {
        var reference = ReferenceMetadata(OpenExport + ReferenceTypes, out var producer);
        const string body = """
            [RegisterComponent("entry")] public record struct Entry(
                Reference<long> First,
                [property: DataField(Codec = typeof(ReferenceCodec<int>), CodecId = "key-i32")]
                Reference<int> Second) : IComponent;
            """;
        var diagnostic = AssertLocatedError(Compile(body, out _, reference));
        Assert.That(diagnostic.GetMessage(), Does.Contain("CodecId 'key-i32'").And.Contain("Entry.Second"));
        Assert.That(ReferenceSchema(body.Replace("key-i32", "closed-i32"), producer, reference),
            Does.Contain("codec(7:key-i32)").And.Contain("codec(10:closed-i32)"));
    }

    [TestCase("", "")]
    [TestCase(OpenExport, "where T : class")]
    [TestCase(OpenExport, "where T : struct")]
    [TestCase(OpenExport, "incompatible")]
    [TestCase(OpenExport, "fixed argument")]
    public void InvalidOpenExportsGiveLocatedDiagnostics(string export, string change) {
        string types = change switch {
            "" => ReferenceTypes,
            "incompatible" => ReferenceTypes.Replace("IValueCodec<Reference<T>>", "IValueCodec<int>")
                .Replace("Reference<T> Read(ref ComponentReader r) => new(r.ReadInt32())", "int Read(ref ComponentReader r) => r.ReadInt32()")
                .Replace("Reference<T> value) => w.Write(value.Key)", "int value) => w.Write(value)"),
            "fixed argument" => ReferenceTypes.Replace("Reference<T>", "Reference<int>")
                .Replace("struct Reference<int>", "struct Reference<T>"),
            _ => ReferenceTypes.Replace("IValueCodec<Reference<T>>", "IValueCodec<Reference<T>> " + change)
        };
        var reference = ReferenceMetadata(export + types, out _);
        var diagnostic = AssertLocatedError(Compile(DirectReference, out var consumer, reference));
        Assert.That(diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan), Is.EqualTo("Item"));
        Assert.That(EmitImage(consumer), Is.Not.Empty);
    }

    private const string Codecs = """
        public struct Narrow : IValueCodec<int>, IValueCodec<long> {
            public static int Read(ref ComponentReader r) => r.ReadInt32();
            static long IValueCodec<long>.Read(ref ComponentReader r) => r.ReadInt64();
            public static void Write(ComponentWriter w, int value) => w.Write(value);
            public static void Write(ComponentWriter w, long value) => w.Write(value);
        }
        public struct Wide : IValueCodec<int> {
            public static int Read(ref ComponentReader r) => checked((int)r.ReadInt64());
            public static void Write(ComponentWriter w, int value) => w.Write((long)value);
        }
        """;

    private const string First = """
        [RegisterComponent("a")] public struct A : IComponent {
            [DataField(Codec = typeof(Narrow), CodecId = "distance")] public int Length;
        }
        """;

    private const string Second = """
        [RegisterComponent("b")] public struct B : IComponent {
            public Details[] Items;
        }
        public struct Details {
            [DataField(Codec = typeof(Wide), CodecId = "distance")] public int Width;
        }
        """;

    [Test]
    public void CodecIdsAllowIdenticalUsesAndOrdinallyDistinctRepresentations() {
        var repeated = Generate(Codecs + First + Second.Replace("Wide", "Narrow"));
        Assert.That(repeated.Schema, Is.EqualTo("1:a{6:Length17:codec(8:distance)}"));
        Assert.That(Generate(Codecs + First + Second.Replace("distance", "Distance")).Schema, Is.EqualTo(repeated.Schema));
    }

    [TestCase("Wide", "int")]
    [TestCase("Narrow", "long")]
    public void CodecIdentityConflictsAreLocatedAndDeterministic(string codec, string type) {
        string other = Second.Replace("Wide", codec).Replace("int Width", type + " Width");
        string Conflict(string declarations) {
            var run = Compile(Codecs + declarations, out var compilation);
            Assert.That(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
            var diagnostic = AssertLocatedError(run);
            Assert.That(diagnostic.AdditionalLocations.Single().IsInSource, Is.True);
            Assert.That(diagnostic.GetMessage(), Does.Contain("distance").And.Contain("A.Length")
                .And.Contain("Details.Width").And.Contain("Narrow").And.Contain(codec).And.Contain(type));
            return diagnostic.GetMessage();
        }
        Assert.That(Conflict(First + other), Is.EqualTo(Conflict(other + First)));
    }

    private const string Declaration = """
        [RegisterComponent("point")] public struct Point : IComponent {
            public int X;
            public Inner Y;
            [NoSerialize] public int Transient;
        }
        public struct Inner { public long Value; }
        """;

    private static (string Source, string Schema) Generate(string body) {
        var run = Compile(body + """

            public static class Module {
                public static string Schema() => Capsicum.Serialization.Generated.Components.Create()[0].Schema;
            }
            """, out var result);
        Assert.That(run.Diagnostics, Is.Empty);
        using var stream = new MemoryStream();
        var emitted = result.Emit(stream);
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        var module = Assembly.Load(stream.ToArray()).GetType("Module")!;
        return (run.GeneratedTrees.Single().ToString(), (string)module.GetMethod("Schema")!.Invoke(null, null)!);
    }

    [Test]
    public void MemberOrderIsOrdinalRegardlessOfDeclarationOrderOrCodecOverrides() {
        const string plain = "public int alpha;";
        const string custom = """[DataField(Codec = typeof(Narrow), CodecId = "distance")] public int Zulu;""";
        const string header = Codecs + """[RegisterComponent("mixed")] public struct Mixed : IComponent { """;
        var first = Generate(header + plain + custom + "}");
        Assert.That(first, Is.EqualTo(Generate(header + custom + plain + "}")));
        Assert.That(first.Schema, Is.EqualTo("5:mixed{4:Zulu17:codec(8:distance)5:alpha5:Int32}"));
    }

    [Test]
    public void AssemblyIdentityAndIncidentalDiscoveryOrderDoNotAffectOutput() {
        const string other = "[RegisterComponent(\"tag\")] public struct Tag : IComponent {}\n";
        var baseline = Generate(other + Declaration);
        Assert.That(Generate(other + Declaration), Is.EqualTo(baseline));
        Assert.That(Generate(Declaration.Replace("int Transient", "bool Ignored") + other), Is.EqualTo(baseline));
        Assert.That(Generate(Declaration.Replace("Point", "Renamed")).Schema, Is.EqualTo(baseline.Schema));
        Assert.That(Generate(Declaration.Replace("int X", "int @class")).Schema, Is.Not.EqualTo(baseline.Schema));
        Assert.That(Generate(Declaration.Replace("int X", "long X")).Schema, Is.Not.EqualTo(baseline.Schema));
        Assert.That(Generate(Declaration.Replace("long Value", "int Value")).Schema, Is.Not.EqualTo(baseline.Schema));
    }

    [Test]
    public void ComponentNamesAreInferredOrOverriddenAndKeepRegistrySemantics() {
        var registry = new ComponentRegistry(Registrations("""
            namespace Movement {
                [RegisterComponent] public struct VelocityComponent : IComponent {}
                [RegisterComponent] public struct Weather : IComponent {}
                [RegisterComponent] public struct Component : IComponent {}
                [RegisterComponent] public struct AirComponentComponent : IComponent {}
                [RegisterComponent("velocity")] public struct MotionComponent : IComponent {}
                [RegisterComponent(Unsaved = true)] public struct CacheComponent : IComponent {
                    public object Transient;
                }
            }
            """));
        Assert.That(registry.All.Select(item => item.Name), Is.EqualTo(
            new[] { "AirComponent", "Cache", "Component", "Velocity", "Weather", "velocity" }));
        Assert.That(registry.Saved.Select(item => item.Name), Is.EqualTo(
            new[] { "AirComponent", "Component", "Velocity", "Weather", "velocity" }));
        Assert.That(registry.TryGet("Cache", out var cache), Is.True);
        Assert.That(cache!.Fields, Is.Empty);
        Assert.That(cache.Schema, Is.EqualTo("5:Cache-"));
        var pool = new Pool();
        registry.CreateStores(pool);
        var entity = pool.CreateEntity();
        using var writer = new ComponentWriter(new MemoryStream());
        Assert.Throws<NotSupportedException>(() => cache.Write(entity, writer));
        Assert.Throws<NotSupportedException>(() => {
            var reader = new ComponentReader([]);
            cache.Read(entity, ref reader);
        });

        var other = Registrations("""
            [RegisterComponent("Velocity")] public struct Other : IComponent {}
            """);
        Assert.That(Assert.Throws<ArgumentException>(() => new ComponentRegistry([.. registry.All, .. other]))!
            .Message, Does.Contain("Velocity").And.Contain("Other"));

        static ComponentSerializer[] Registrations(string body) {
            var run = Compile(body + """

                public static class Module {
                    public static ComponentSerializer[] Create() => Capsicum.Serialization.Generated.Components.Create();
                }
                """, out var compilation);
            Assert.That(run.Diagnostics, Is.Empty);
            using var stream = new MemoryStream();
            var emitted = compilation.Emit(stream);
            Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
            var module = Assembly.Load(stream.ToArray()).GetType("Module")!;
            return module.GetMethod("Create")!.CreateDelegate<Func<ComponentSerializer[]>>()();
        }
    }

    [Test]
    public void InferredNameChangesSchemaWhenTheComponentIsRenamed() {
        const string registration = "[RegisterComponent] public struct WindComponent : IComponent {}";
        Assert.That(Generate(registration).Schema, Is.EqualTo("4:Wind{}"));
        Assert.That(Generate(registration.Replace("WindComponent", "BreezeComponent")).Schema, Is.EqualTo("6:Breeze{}"));
    }

    [TestCase("[RegisterComponent(\"\")] struct C : IComponent {}", "nonblank")]
    [TestCase("[RegisterComponent(null)] struct C : IComponent {}", "nonblank")]
    [TestCase("[RegisterComponent] struct CComponent : IComponent {} [RegisterComponent(\"C\")] struct D : IComponent {}", "already belongs")]
    [TestCase("[RegisterComponent(Unsaved = true)] struct C : IComponent { [DataField] public int X; }", "Unsaved")]
    [TestCase("[RegisterComponent(\"a\")] class C : IComponent {}", "struct")]
    [TestCase("[RegisterComponent(\"a\")] struct C {}", "IComponent")]
    [TestCase("[RegisterComponent(\" \")] struct C : IComponent {}", "nonblank")]
    [TestCase("[RegisterComponent(\"a\")] struct C : IComponent {} [RegisterComponent(\"a\")] struct D : IComponent {}", "already belongs")]
    [TestCase("[RegisterComponent(\"a\", Unsaved = true)] struct C : IComponent { [DataField] public int X; }", "Unsaved")]
    [TestCase("public object X;", "Unsupported")]
    [TestCase("public readonly int X;", "writable")]
    [TestCase("[DataField] private int X;", "accessible")]
    [TestCase("public int X { get; private set; }", "accessible")]
    [TestCase("public C[] Children;", "Recursive")]
    [TestCase("[DataField(Codec = typeof(int), CodecId = \"wrong\")] public int X;", "IValueCodec")]
    [TestCase("[DataField(CodecId = \"missing\")] public int X;", "IValueCodec")]
    public void InvalidDeclarationsGiveLocatedDiagnostics(string source, string expected) {
        if (!source.StartsWith("[RegisterComponent", StringComparison.Ordinal))
            source = "[RegisterComponent(\"test\")] struct C : IComponent { " + source + " }";
        var run = Compile(source, out _);
        var diagnostic = AssertLocatedError(run);
        Assert.That(diagnostic.GetMessage(), Does.Contain(expected));
    }

    [Test]
    public void LocalAndImportedExportsShareCodecsAndExpandedSchemas() {
        const string values = """
            [GenerateValueSerializer] public record struct Box(Point?[] Points);
            [GenerateValueSerializer] public readonly record struct Point(int X, int Y);
            """;
        const string consumer = """
            [RegisterComponent("shape")] public record struct Shape(Box Bounds) : IComponent;
            """;
        var producer = Compile(values, out var dependency);
        Assert.That(producer.Diagnostics, Is.Empty);
        using var stream = new MemoryStream();
        var emitted = dependency.Emit(stream, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(
            metadataOnly: true, includePrivateMembers: false));
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        var imported = Compile(consumer, out var result, MetadataReference.CreateFromImage(stream.ToArray()));
        Assert.That(imported.Diagnostics, Is.Empty);
        Assert.That(result.Emit(Stream.Null).Success, Is.True);
        var local = Compile(values + "\n" + consumer, out var combined);
        Assert.That(local.Diagnostics, Is.Empty);
        Assert.That(combined.Emit(Stream.Null).Success, Is.True);
        var source = imported.GeneratedTrees.Single().ToString();
        Assert.That(source, Is.EqualTo(local.GeneratedTrees.Single(t => t.FilePath.EndsWith("Components.g.cs")).ToString()));
        Assert.That(source, Does.Contain("global::BoxValueCodec").And.Contain("{Points:array(?{X:Int32,Y:Int32})}"));
    }

    [TestCase("[GenerateValueSerializer] public record struct V(int X); public class VValueCodec {}", "already in use")]
    [TestCase("[GenerateValueSerializer] internal struct V { public int X; }", "public")]
    [TestCase("[GenerateValueSerializer] public struct V { public readonly int X; }", "constructor")]
    [TestCase("[GenerateValueSerializer] public record struct V(V[] Values);", "Recursive")]
    [TestCase("[GenerateValueSerializer] public struct V { [DataField] private int X; }", "accessible")]
    [TestCase("[GenerateValueSerializer] public struct V { [DataField, NoSerialize] public int X; }", "NoSerialize")]
    [TestCase("[RegisterComponent(\"c\")] public record struct C(System.Guid Value) : IComponent;", "external")]
    public void InvalidValueDeclarationsAreLocated(string source, string message) {
        Assert.That(AssertLocatedError(Compile(source, out _)).GetMessage(), Does.Contain(message));
    }

    [TestCase("typeof(int), \"bad\"")]
    [TestCase("typeof(EntityHandleCodec), \"wrong-type\"")]
    [TestCase("typeof(Custom), \" \"")]
    public void InvalidExportsDoNotFallBackToStructuralInference(string arguments) {
        var run = Compile($$"""
            [assembly: ValueSerializer(typeof(Point), {{arguments}})]
            public record struct Point(int X);
            public struct Custom : IValueCodec<Point> {
                public static Point Read(ref ComponentReader r) => new(r.ReadInt32());
                public static void Write(ComponentWriter w, Point value) => w.Write(value.X);
            }
            [RegisterComponent("point")] public record struct C(Point?[] Points) : IComponent;
            """, out _);
        Assert.That(AssertLocatedError(run).GetMessage(), Does.Contain("C.Points").And.Contain("IValueCodec"));
    }

    [Test]
    public void DuplicateExportsFailUnlessTheFieldExplicitlySelectsACodec() {
        const string exports = """
            [assembly: ValueSerializer(typeof(Capsicum.EntityHandle), typeof(Custom), "custom")]
            public struct Custom : IValueCodec<Capsicum.EntityHandle> {
                public static Capsicum.EntityHandle Read(ref ComponentReader r) => default;
                public static void Write(ComponentWriter w, Capsicum.EntityHandle value) {}
            }
            [RegisterComponent("c")] public struct C : IComponent {
                [DataField] public Capsicum.EntityHandle Target;
            }
            """;
        Assert.That(AssertLocatedError(Compile(exports, out _)).GetMessage(), Does.Contain("Multiple"));
        var selected = Generate(exports.Replace("DataField", "DataField(Codec = typeof(Custom), CodecId = \"custom\")"));
        Assert.That(selected.Schema, Does.Contain("codec(6:custom)"));
    }
}
