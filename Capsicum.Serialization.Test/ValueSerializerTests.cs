using System.Collections.Immutable;
using Capsicum.Interfaces;
using Capsicum.Serialization.Example;
using Capsicum.Serialization.Generated;
using NUnit.Framework;

namespace Capsicum.Serialization.Test;

[RegisterComponent("route")]
internal record struct Route(Position Destination, ImmutableArray<Position?[]> Stops, EntityHandle Target,
    EntityHandle?[] Links) : IComponent {
    [NoSerialize] public int Cache;
    public int Count => Links.Length;
}

[TestFixture]
public class ValueSerializerTests {
    private static readonly ComponentSerializer Serializer = Components.Create().Single(s => s.ComponentType == typeof(Route));

    private sealed class References(EntityHandle expected) : IEntityReferenceContext {
        public void WriteReference(ComponentWriter writer, EntityHandle handle) {
            if (handle != expected) throw new InvalidDataException();
            writer.Write((byte)42);
        }

        public EntityHandle ReadReference(ref ComponentReader reader) =>
            reader.ReadByte() == 42 ? expected : throw new InvalidDataException();
    }

    private static void Restore(Entity target, byte[] bytes, object? context, int? field = null) {
        var reader = new ComponentReader(bytes, context: context);
        if (field.HasValue) Serializer.ReadField(target, field.Value, ref reader);
        else Serializer.Read(target, ref reader);
        reader.RequireEnd();
    }

    [Test]
    public void ExportedValuesAndTranslatedReferencesComposeAcrossAssemblies() {
        var before = new EntityHandle(7, 3);
        var after = new EntityHandle(82, 1);
        var destination = new Position(2, -1);
        var stop = new Position(4, 3);
        var route = new Route(destination, [[null, stop]], before, [before, null]) { Cache = 12 };
        var source = new Entity().Add(route);
        var target = new Entity();
        using var stream = new MemoryStream();
        using var writer = new ComponentWriter(stream, new References(before));
        Serializer.Write(source, writer);
        Assert.That(Serializer.Fields.Select(f => f.Name), Is.EqualTo(new[] { "Destination", "Links", "Stops", "Target" }));
        Assert.That(Serializer.Fields[2].Schema, Is.EqualTo("array(array(?{X:Decimal,Y:Decimal}))"));
        Assert.That(Serializer.Fields[1].Schema, Is.EqualTo($"array(?{Serializer.Fields[3].Schema})"));
        Restore(target, stream.ToArray(), new References(after));
        var restored = target.Read<Route>();
        Assert.That(restored.Destination, Is.EqualTo(destination));
        Assert.That(restored.Stops.Single(), Is.EqualTo(new Position?[] { null, stop }));
        Assert.That(restored.Target, Is.EqualTo(after));
        Assert.That(restored.Links, Is.EqualTo(new EntityHandle?[] { after, null }));
        Assert.That(restored.Cache, Is.Zero);

        stream.SetLength(0);
        Serializer.WriteField(source, 3, writer);
        Assert.That(stream.ToArray(), Is.EqualTo(new byte[] { 42 }));
        Restore(target, stream.ToArray(), new References(before), 3);
        Assert.That(target.Read<Route>(), Is.EqualTo(restored with { Target = before }));
    }

    [Test]
    public void ReferenceFailuresDoNotFallBackToSlotsOrPublishPatches() {
        var original = new Route(default, [], new EntityHandle(3, 2), []);
        var entity = new Entity().Add(original);
        using var writer = new ComponentWriter(Stream.Null);
        Assert.Throws<InvalidOperationException>(() => Serializer.WriteField(entity, 3, writer));
        Assert.Throws<InvalidOperationException>(() => Restore(entity, [42], new object(), 3));
        Assert.Throws<InvalidDataException>(() => Restore(entity, [99], new References(default), 3));
        Assert.That(entity.Read<Route>(), Is.EqualTo(original));
    }
}
