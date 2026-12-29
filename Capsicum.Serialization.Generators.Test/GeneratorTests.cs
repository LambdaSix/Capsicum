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

    private static MetadataReference SharedValues(bool referenceAssembly = true) {
        var run = Compile("""
            public struct Statistics {
                [DataField(0)] public int Health;
                [DataField(1)] private int Armour;
            }
            public struct HiddenProperty {
                [DataField(0)] public int Health;
                [DataField(1)] private int Armour { get; set; }
            }
            public struct PublicStats { [DataField(0)] public int Health; }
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
            public struct Local { [DataField(0)] public Statistics Stats; }
            [RegisterComponent("player")] public struct Player : IComponent {
                [DataField(0)] public {{type}} Value;
            }
            """, out _, SharedValues(referenceAssembly));
        var diagnostic = run.Diagnostics.Single();
        Assert.That(diagnostic.Id, Is.EqualTo("CAP001"));
        Assert.That(diagnostic.Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(diagnostic.Location.IsInSource, Is.True);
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
                [DataField(0, Codec = typeof(StatsCodec), CodecId = "stats")] public PublicStats Value;
                [DataField(1)] public System.Collections.Immutable.ImmutableArray<Rank?[]> Ranks;
                [DataField(2)] public string?[] Names;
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
            [DataField(0, Codec = typeof(Narrow), CodecId = "distance")] public int Length;
        }
        """;

    private const string Second = """
        [RegisterComponent("b")] public struct B : IComponent {
            [DataField(0)] public Details[] Items;
        }
        public struct Details {
            [DataField(0, Codec = typeof(Wide), CodecId = "distance")] public int Width;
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
            var diagnostic = run.Diagnostics.Single();
            Assert.That(diagnostic.Id, Is.EqualTo("CAP001"));
            Assert.That(diagnostic.Severity, Is.EqualTo(DiagnosticSeverity.Error));
            Assert.That(diagnostic.Location.IsInSource, Is.True);
            Assert.That(diagnostic.AdditionalLocations.Single().IsInSource, Is.True);
            Assert.That(diagnostic.GetMessage(), Does.Contain("distance").And.Contain("A.Length")
                .And.Contain("Details.Width").And.Contain("Narrow").And.Contain(codec).And.Contain(type));
            return diagnostic.GetMessage();
        }
        Assert.That(Conflict(First + other), Is.EqualTo(Conflict(other + First)));
    }

    private const string Declaration = """
        [RegisterComponent("point")] public struct Point : IComponent {
            [DataField(0)] public int X;
            [DataField(1)] public Inner Y;
            public int Transient;
        }
        public struct Inner { [DataField(0)] public long Value; }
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
    public void AssemblyIdentityAndIncidentalDiscoveryOrderDoNotAffectOutput() {
        const string other = "[RegisterComponent(\"tag\")] public struct Tag : IComponent {}\n";
        var baseline = Generate(other + Declaration);
        Assert.That(Generate(other + Declaration), Is.EqualTo(baseline));
        Assert.That(Generate(Declaration.Replace("int Transient", "bool Ignored") + other), Is.EqualTo(baseline));
        Assert.That(Generate(Declaration.Replace("Point", "Renamed")).Schema, Is.EqualTo(baseline.Schema));
        Assert.That(Generate(Declaration.Replace("int X", "int @class")).Schema, Is.Not.EqualTo(baseline.Schema));
        Assert.That(Generate(Declaration.Replace("int X", "long X")).Schema, Is.Not.EqualTo(baseline.Schema));
        Assert.That(Generate(Declaration.Replace("long Value", "int Value")).Schema, Is.Not.EqualTo(baseline.Schema));
        Assert.That(Generate(Declaration.Replace("(0)] public int X", "(1)] public int X")
            .Replace("(1)] public Inner", "(0)] public Inner")).Schema, Is.Not.EqualTo(baseline.Schema));
    }

    [TestCase("[RegisterComponent(\"a\")] class C : IComponent {}", "struct")]
    [TestCase("[RegisterComponent(\"a\")] struct C {}", "IComponent")]
    [TestCase("[RegisterComponent(\" \")] struct C : IComponent {}", "nonblank")]
    [TestCase("[RegisterComponent(\"a\")] struct C : IComponent {} [RegisterComponent(\"a\")] struct D : IComponent {}", "already belongs")]
    [TestCase("[RegisterComponent(\"a\", Unsaved = true)] struct C : IComponent { [DataField(0)] public int X; }", "Unsaved")]
    [TestCase("[DataField(0)] public object X;", "Unsupported")]
    [TestCase("[DataField(0)] public readonly int X;", "writable")]
    [TestCase("[DataField(0)] private int X;", "accessible")]
    [TestCase("[DataField(0)] public int X { get; private set; }", "accessible")]
    [TestCase("[DataField(0)] public C[] Children;", "Recursive")]
    [TestCase("[DataField(0)] public int A, B;", "unique")]
    [TestCase("[DataField(1)] public int X;", "gaps")]
    [TestCase("[DataField(0, Codec = typeof(int), CodecId = \"wrong\")] public int X;", "IValueCodec")]
    [TestCase("[DataField(0, CodecId = \"missing\")] public int X;", "IValueCodec")]
    public void InvalidDeclarationsGiveLocatedDiagnostics(string source, string expected) {
        if (source.StartsWith("[DataField", StringComparison.Ordinal))
            source = "[RegisterComponent(\"test\")] struct C : IComponent { " + source + " }";
        var run = Compile(source, out _);
        var diagnostic = run.Diagnostics.Single();
        Assert.That(diagnostic.Id, Is.EqualTo("CAP001"));
        Assert.That(diagnostic.Location.IsInSource, Is.True);
        Assert.That(diagnostic.GetMessage(), Does.Contain(expected));
    }
}
