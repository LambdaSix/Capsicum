using System.Collections.Immutable;
using System.Text;
using Capsicum.Interfaces;
using Capsicum.Serialization.Generated;
using NUnit.Framework;

namespace Capsicum.Serialization.Test;

[RegisterComponent("bounded")]
internal record struct Bounded(string Text, ImmutableArray<byte[]> Nested, byte[] Sibling) : IComponent;

[TestFixture]
public class WriteLimitTests {
    private const int NestedField = 0;
    private const int TextField = 2;
    private static readonly ComponentSerializer Serializer =
        Components.Create().Single(s => s.ComponentType == typeof(Bounded));

    [TestCase(false)]
    [TestCase(true)]
    public void RejectsMultibyteStringsThatExceedTheDefaultByteLimit(bool fieldOnly) {
        var source = new Entity().Add(new Bounded(new string('é', 8193), [], []));
        using var writer = new ComponentWriter(Stream.Null);

        Assert.Throws<InvalidDataException>(() => Write(source, writer, fieldOnly ? TextField : null));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RejectsNestedArraysThatExceedTheDefaultElementBudget(bool fieldOnly) {
        var source = new Entity().Add(new Bounded("", [new byte[4096]], []));
        using var writer = new ComponentWriter(Stream.Null);

        Assert.Throws<InvalidDataException>(() => Write(source, writer, fieldOnly ? NestedField : null));
    }

    [TestCase(null)]
    [TestCase(TextField)]
    public void MultibyteStringsUseTheSameByteLimitOnReadAndWrite(int? field) {
        const int byteLimit = 4096;
        var exact = new Bounded(new string('é', 2048), [], []);
        var source = new Entity().Add(exact);
        using var stream = new MemoryStream();
        using var writer = new ComponentWriter(stream, maxStringBytes: byteLimit);

        Write(source, writer, field);
        Assert.That(Read(stream.ToArray(), 4096, byteLimit, field).Text, Is.EqualTo(exact.Text));

        source.Replace(exact with { Text = exact.Text + "a" });
        Assert.Throws<InvalidDataException>(() => Write(source, writer, field));
    }

    [TestCase(null)]
    [TestCase(NestedField)]
    public void CollectionsChargeNestedAndSiblingLengths(int? field) {
        const int elementLimit = 4;
        var exact = field.HasValue
            ? new Bounded("", [[1, 2, 3]], [])
            : new Bounded("", [[1, 2]], [3]);
        var source = new Entity().Add(exact);
        using var stream = new MemoryStream();
        using var writer = new ComponentWriter(stream, maxElements: elementLimit);

        Write(source, writer, field);
        var actual = Read(stream.ToArray(), elementLimit, 16384, field);
        Assert.That(actual.Nested.Single(), Is.EqualTo(exact.Nested.Single()));
        Assert.That(actual.Sibling, Is.EqualTo(exact.Sibling));

        source.Replace(field.HasValue ? exact with { Nested = [[1, 2, 3, 4]] } : exact with { Sibling = [3, 4] });
        Assert.Throws<InvalidDataException>(() => Write(source, writer, field));
    }

    [Test]
    public void EachWholeOrFieldPayloadGetsAFreshBudgetOnTheSameWriter() {
        const int elementLimit = 2;
        var source = new Entity().Add(new Bounded("é", [[7]], []));
        using var stream = new MemoryStream();
        var context = new object();
        using var writer = new ComponentWriter(stream, context, maxElements: elementLimit, maxStringBytes: 2);

        Serializer.Write(source, writer);
        int second = (int)stream.Position;
        Serializer.Write(source, writer);
        int third = (int)stream.Position;
        Serializer.WriteField(source, NestedField, writer);
        int fourth = (int)stream.Position;
        Serializer.WriteField(source, NestedField, writer);

        byte[] payloads = stream.ToArray();
        Assert.That(Read(payloads.AsSpan(0, second), elementLimit, 2).Nested.Single(), Is.EqualTo(new byte[] { 7 }));
        Assert.That(Read(payloads.AsSpan(second, third - second), elementLimit, 2).Text, Is.EqualTo("é"));
        Assert.That(Read(payloads.AsSpan(third, fourth - third), elementLimit, 2, NestedField).Nested.Single(),
            Is.EqualTo(new byte[] { 7 }));
        Assert.That(Read(payloads.AsSpan(fourth), elementLimit, 2, NestedField).Nested.Single(), Is.EqualTo(new byte[] { 7 }));
        Assert.That(writer.Context, Is.SameAs(context));
    }

    [Test]
    public void ZeroLimitsAllowEmptyValuesAndRejectNonemptyValues() {
        var empty = new Bounded("", default, []);
        var source = new Entity().Add(empty);
        using var stream = new MemoryStream();
        using var writer = new ComponentWriter(stream, maxElements: 0, maxStringBytes: 0);

        Serializer.Write(source, writer);
        var actual = Read(stream.ToArray(), 0, 0);
        Assert.That(actual.Text, Is.Empty);
        Assert.That(actual.Nested, Is.Empty);
        Assert.That(actual.Sibling, Is.Empty);

        source.Replace(empty with { Text = "a" });
        Assert.Throws<InvalidDataException>(() => Serializer.WriteField(source, TextField, writer));
        source.Replace(empty with { Nested = [[]] });
        Assert.Throws<InvalidDataException>(() => Serializer.WriteField(source, NestedField, writer));
    }

    [Test]
    public void InvalidConfigurationAndLengthsAreRejectedBeforeWriting() {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ComponentWriter(Stream.Null, maxElements: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ComponentWriter(Stream.Null, maxStringBytes: -1));
        using var stream = new MemoryStream();
        using var writer = new ComponentWriter(stream, maxElements: int.MaxValue);

        Assert.Throws<InvalidDataException>(() => writer.WriteArrayLength(-1));
        Assert.Throws<InvalidDataException>(() => writer.WriteArrayLength(int.MaxValue));
        Assert.Throws<EncoderFallbackException>(() => writer.Write("\uD800"));
        Assert.That(stream.Length, Is.Zero);
    }

    private static void Write(Entity source, ComponentWriter writer, int? field) {
        if (field is int index) Serializer.WriteField(source, index, writer);
        else Serializer.Write(source, writer);
    }

    private static Bounded Read(ReadOnlySpan<byte> payload, int maxElements, int maxStringBytes, int? field = null) {
        var target = new Entity().Add(new Bounded("", [], []));
        var reader = new ComponentReader(payload, maxElements, maxStringBytes);
        if (field is int index) Serializer.ReadField(target, index, ref reader);
        else Serializer.Read(target, ref reader);
        reader.RequireEnd();
        return target.Read<Bounded>();
    }
}
