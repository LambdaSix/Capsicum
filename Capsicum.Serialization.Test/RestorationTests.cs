using Capsicum.Interfaces;
using Capsicum.Serialization.Generated;
using NUnit.Framework;

namespace Capsicum.Serialization.Test;

[RegisterComponent("probe")]
internal record struct Probe([property: DataField(0, Codec = typeof(ProbeCodec), CodecId = "probe-i32")] int Value) : IComponent;

internal struct ProbeCodec : IValueCodec<int> {
    public static int Read(ref ComponentReader reader) {
        int value = reader.ReadInt32();
        ((Action)reader.Context!)();
        return value;
    }

    public static void Write(ComponentWriter writer, int value) => writer.Write(value);
}

[TestFixture]
public class RestorationTests {
    private static readonly ComponentSerializer Generated = Components.Create().Single(s => s.ComponentType == typeof(Probe));

    private static void Restore(ComponentSerializer serializer, Entity entity, bool field, Action callback) {
        var reader = new ComponentReader(new byte[] { 42, 0, 0, 0 }, context: callback);
        if (field) serializer.ReadField(entity, 0, ref reader);
        else serializer.Read(entity, ref reader);
        reader.RequireEnd();
    }

    public enum Lifetime { Release, ReuseSlot, Recycle }

    [Test]
    public void GeneratedRestoreRejectsExpiredHandle([Values] bool field, [Values] Lifetime lifetime, [Values] bool present) {
        var pool = new Pool();
        var store = pool.StructComponents<Probe>();
        Entity target = pool.CreateEntity();
        if (present) target.Add(new Probe(1));
        EntityHandle original = target.Handle;
        Entity? occupant = null;
        int notifications = 0;
        void DuringDecode() {
            if (lifetime == Lifetime.Recycle) pool.RecycleEntity(target);
            else target.Destroy();
            if (lifetime != Lifetime.Release) {
                occupant = pool.CreateEntity();
                if (present) occupant.Add(new Probe(7));
            }
            store.Added += (Entity _, in Probe _) => notifications++;
            store.Replaced += (Entity _, in Probe _, in Probe _) => notifications++;
            store.Changed += (Entity _, in Probe _, string? _) => notifications++;
        }

        Assert.Throws<InvalidOperationException>(() => Restore(Generated, target, field, DuringDecode));
        Assert.That(pool.IsAlive(original), Is.False);
        Assert.That(notifications, Is.Zero);
        if (lifetime != Lifetime.Release) {
            Assert.That(occupant!.Handle.Index, Is.EqualTo(original.Index));
            Assert.That(ReferenceEquals(occupant, target), Is.EqualTo(lifetime == Lifetime.Recycle));
            Assert.That(occupant.HasComponent<Probe>(), Is.EqualTo(present));
            if (present) Assert.That(occupant.Read<Probe>().Value, Is.EqualTo(7));
        }
    }

    [Test]
    public void LiveTargetAcceptsAddAndReplacement([Values] bool field) {
        var target = new Entity();
        Restore(Generated, target, field, () => { });
        Assert.That(target.Read<Probe>().Value, Is.EqualTo(42));
        target.Replace(new Probe(7));
        Restore(Generated, target, field, () => { });
        Assert.That(target.Read<Probe>().Value, Is.EqualTo(42));
    }

    private sealed class ManualStruct() : StructSerializer<Probe>("manual", [new("Value", "Int32")]) {
        protected override Probe Decode(ref ComponentReader r) => new(ProbeCodec.Read(ref r));
        protected override Probe DecodeField(Probe value, int index, ref ComponentReader r) => Decode(ref r);
        protected override void Encode(in Probe value, ComponentWriter w) => w.Write(value.Value);
        protected override void EncodeField(in Probe value, int index, ComponentWriter w) => Encode(value, w);
    }

    private sealed record Box(int Value) : IComponent;

    private sealed class ManualClass() : ClassSerializer<Box>("manual", [new("Value", "Int32")]) {
        protected override Box Decode(ref ComponentReader r) => new(ProbeCodec.Read(ref r));
        protected override Box DecodeField(Box value, int index, ref ComponentReader r) => Decode(ref r);
        protected override void Encode(in Box value, ComponentWriter w) => w.Write(value.Value);
        protected override void EncodeField(in Box value, int index, ComponentWriter w) => Encode(value, w);
    }

    [Test]
    public void HandwrittenRestoreRejectsRecycledObject([Values] bool field, [Values] bool useClass) {
        ComponentSerializer serializer = useClass ? new ManualClass() : new ManualStruct();
        var pool = new Pool();
        Entity target = pool.CreateEntity().Add(new Probe(1)).AddComponent(new Box(1));
        void Recycle() {
            pool.RecycleEntity(target);
            Assert.That(pool.CreateEntity().Add(new Probe(7)).AddComponent(new Box(7)), Is.SameAs(target));
        }
        Assert.Throws<InvalidOperationException>(() => Restore(serializer, target, field, Recycle));
        Assert.That(target.GetComponent<Box>().Value, Is.EqualTo(7));
        Assert.That(target.Read<Probe>().Value, Is.EqualTo(7));
    }
}
