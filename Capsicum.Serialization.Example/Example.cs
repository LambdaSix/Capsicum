using Capsicum.Interfaces;
using Capsicum.Serialization.Generated;

namespace Capsicum.Serialization.Example;

public readonly record struct Distance(int Millimetres);

internal readonly struct DistanceCodec : IValueCodec<Distance> {
    public static Distance Read(ref ComponentReader reader) =>
        reader.ReadInt32() is >= 0 and var n ? new(n) : throw new InvalidDataException("Negative distance.");

    public static void Write(ComponentWriter writer, Distance value) => writer.Write(value.Millimetres);
}

[RegisterComponent("movement")]
public record struct Movement : IComponent {
    [DataField(1, Codec = typeof(DistanceCodec), CodecId = "mm-i32")]
    public Distance Travelled { get; init; }
    [DataField(0)] public int Speed { get; init; }
    public bool Dirty { get; init; }
}

public sealed record Label(string Text) : IComponent;

public sealed class LabelSerializer(string name = "label")
    : ClassSerializer<Label>(name, [new("Text", "String")]) {
    protected override void Encode(in Label value, ComponentWriter writer) => writer.Write(value.Text);
    protected override Label Decode(ref ComponentReader reader) => new(reader.ReadString());
    protected override void EncodeField(in Label value, int index, ComponentWriter writer) => Encode(value, writer);
    protected override Label DecodeField(Label value, int index, ref ComponentReader reader) => Decode(ref reader);
}

public static class ExampleModule {
    public static ComponentSerializer[] Register() => [.. Components.Create(), new LabelSerializer()];

    public static string Copy(Pool pool) {
        var registry = new ComponentRegistry(Register());
        registry.CreateStores(pool);
        if (!registry.TryGet("movement", out var serializer)) throw new InvalidOperationException();
        Entity source = pool.CreateEntity().Add(new Movement { Speed = 7, Travelled = new(45) });
        Entity target = pool.CreateEntity();
        using var stream = new MemoryStream();
        using var writer = new ComponentWriter(stream);
        serializer.Write(source, writer);
        var reader = new ComponentReader(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        serializer.Read(target, ref reader);
        reader.RequireEnd();

        stream.SetLength(0);
        source.Replace(new Movement { Speed = 9 });
        serializer.WriteField(source, 0, writer);
        var patch = new ComponentReader(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        serializer.ReadField(target, 0, ref patch);
        patch.RequireEnd();
        return serializer.Schema;
    }
}

[GenerateValueSerializer]
public struct Position {
    public decimal X { get; private set; }
    public decimal Y { get; private set; }

    public Position(decimal y, decimal x) {
        X = x;
        Y = y;
    }
}
