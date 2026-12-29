using System.Reflection;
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
