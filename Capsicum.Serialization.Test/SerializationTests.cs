using Capsicum.Exceptions;
using Capsicum.Serialization.Example;
using Capsicum.Serialization.Generated;
using Capsicum.Systems;
using NUnit.Framework;

namespace Capsicum.Serialization.Test;

[TestFixture]
public class SerializationTests {
    private readonly ComponentRegistry _registry = new([.. ExampleModule.Register(), .. Components.Create()]);

    private ComponentSerializer Find(string name) =>
        _registry.TryGet(name, out var serializer) ? serializer : throw new ArgumentException(name);

    private static byte[] Write(ComponentSerializer serializer, Entity entity, int? field = null) {
        using var stream = new MemoryStream();
        using var writer = new ComponentWriter(stream);
        if (field.HasValue) serializer.WriteField(entity, field.Value, writer);
        else serializer.Write(entity, writer);
        return stream.ToArray();
    }

    private static void Read(ComponentSerializer serializer, Entity entity, byte[] bytes, int? field = null) {
        var reader = new ComponentReader(bytes);
        if (field.HasValue) serializer.ReadField(entity, field.Value, ref reader);
        else serializer.Read(entity, ref reader);
        reader.RequireEnd();
    }

    [Test]
    public void RegistrationsAreScopedSortedAndExact() {
        Assert.That(_registry.All.Select(s => s.Name), Is.EqualTo(new[] { "Cache", "bounded", "data", "label", "movement", "numbers", "probe", "route" }));
        Assert.That(_registry.Saved.Select(s => s.Name), Is.EqualTo(new[] { "bounded", "data", "label", "movement", "numbers", "probe", "route" }));
        Assert.That(_registry.TryGet("cache", out _), Is.False);
        Assert.That(_registry.TryGet(typeof(object), out _), Is.False);
        Assert.That(_registry.TryGet(typeof(Movement), out var found), Is.True);
        Assert.That(found, Is.SameAs(Find("movement")));
        Assert.That(new ComponentRegistry([new LabelSerializer()]).TryGet("movement", out _), Is.False);
        var name = Assert.Throws<ArgumentException>(() => new ComponentRegistry([found!, new LabelSerializer("movement")]));
        Assert.That(name!.Message, Does.Contain("Movement").And.Contain("Label"));
        Assert.Throws<ArgumentException>(() => new ComponentRegistry([new LabelSerializer(), new LabelSerializer("other")]));
        Assert.Throws<ArgumentException>(() => new LabelSerializer(" "));
        var pool = new Pool();
        _registry.CreateStores(pool);
        Entity entity = pool.CreateEntity().Add(new Cache());
        Assert.That(Find("Cache").Has(entity), Is.True);
        Assert.Throws<NotSupportedException>(() => Write(Find("Cache"), entity));
        Assert.Throws<NotSupportedException>(() => Read(Find("Cache"), entity, []));
        Assert.That(ExampleModule.Copy(pool), Is.EqualTo(found!.Schema));
    }

    [Test]
    public void WholeRestoreResetsTransientStateAndPatchPreservesOtherMembers() {
        var serializer = Find("movement");
        Assert.That(serializer.Fields.Select(f => f.Name), Is.EqualTo(new[] { "Speed", "Travelled" }));
        var pool = new Pool();
        var store = pool.StructComponents<Movement>();
        var value = new Movement { Speed = -2, Travelled = new(513), Dirty = true };
        Entity source = pool.CreateEntity().Add(value);
        Entity target = pool.CreateEntity();
        int added = 0, changed = 0, replaced = 0;
        store.Added += (Entity _, in Movement _) => added++;
        store.Changed += (Entity _, in Movement _, string? _) => changed++;
        store.Replaced += (Entity _, in Movement _, in Movement _) => replaced++;
        byte[] bytes = Write(serializer, source);
        Assert.That(bytes, Is.EqualTo(new byte[] { 254, 255, 255, 255, 1, 2, 0, 0 }));
        Read(serializer, target, bytes);
        Assert.That(target.Read<Movement>(), Is.EqualTo(value with { Dirty = false }));
        target.Ref<Movement>() = new Movement { Speed = 6, Dirty = true };
        byte[] patch = Write(serializer, source, 1);
        Assert.That(patch, Is.EqualTo(new byte[] { 1, 2, 0, 0 }));
        Read(serializer, target, patch, 1);
        Assert.That(target.Read<Movement>(), Is.EqualTo(value with { Speed = 6 }));
        Read(serializer, target, bytes);
        Assert.That((added, replaced, changed), Is.EqualTo((1, 2, 2)));
        Assert.That(target.Read<Movement>().Dirty, Is.False);
    }

    [Test]
    public void MalformedValuesNeverPublishAPartialComponent() {
        var serializer = Find("movement");
        var original = new Movement { Speed = 10 };
        Entity entity = new Entity().Add(original);
        for (int length = 0; length < 8; length++)
            Assert.Throws<InvalidDataException>(() => Read(serializer, entity, new byte[length]));
        Assert.Throws<InvalidDataException>(() => Read(serializer, entity, [1,0,0,0,255,255,255,255]));
        Assert.Throws<InvalidDataException>(() => Read(serializer, entity, [1], 0));
        Assert.That(entity.Read<Movement>(), Is.EqualTo(original));
    }

    [Test]
    public void MissingReleasedAndOutOfRangeOperationsFail() {
        var serializer = Find("movement");
        var entity = new Entity();
        Assert.Throws<ComponentNotRegisteredException>(() => Write(serializer, entity));
        Assert.Throws<ComponentNotRegisteredException>(() => Read(Find("label"), entity, [0], 0));
        Assert.Throws<InvalidDataException>(() => Read(serializer, entity, [1], 1));
        Assert.That(serializer.Has(entity), Is.False);
        Read(serializer, entity, [8,0,0,0], 1);
        Assert.That(entity.Read<Movement>(), Is.EqualTo(new Movement { Travelled = new(8) }));
        serializer.Remove(entity);
        serializer.Remove(entity);
        Assert.That(serializer.Has(entity), Is.False);
        Assert.Throws<ArgumentOutOfRangeException>(() => Write(serializer, entity, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Read(serializer, entity, [], 2));
        entity.Destroy();
        Assert.That(serializer.Has(entity), Is.False);
        Assert.Throws<InvalidOperationException>(() => Read(serializer, entity, new byte[8]));
        Assert.Throws<InvalidOperationException>(() => Write(serializer, entity));
    }

    [Test]
    public void HandwrittenClassesUseUtf8AndReplaceInstances() {
        var serializer = Find("label");
        var old = new Label("é");
        Entity entity = new Entity().AddComponent(old);
        byte[] bytes = Write(serializer, entity);
        Assert.That(bytes, Is.EqualTo(new byte[] { 2, 195, 169 }));
        Read(serializer, entity, bytes);
        Assert.That(entity.GetComponent<Label>(), Is.EqualTo(old).And.Not.SameAs(old));
        Read(serializer, entity, [0], 0);
        Assert.That(entity.GetComponent<Label>().Text, Is.Empty);
        string text = new('é', 64);
        entity.ReplaceComponent(new Label(text));
        byte[] longer = Write(serializer, entity);
        Assert.That(longer[..2], Is.EqualTo(new byte[] { 128, 1 }));
        Read(serializer, entity, longer);
        Assert.That(entity.GetComponent<Label>().Text, Is.EqualTo(text));
        foreach (byte[] invalid in new byte[][] { [1,255], [2,65], [128,0], [255,255,255,255,8] })
            Assert.Throws<InvalidDataException>(() => Read(serializer, entity, invalid));
    }

    [Test]
    public void NullableArraysAndNestedValuesHaveExplicitPresenceAndCount() {
        var serializer = Find("data");
        var value = new Data { Mode = Mode.On, Name = "", Pair = new(7, true), Items = [null, -1], Labels = ["x"] };
        Entity source = new Entity().Add(value);
        var target = new Entity();
        byte[] bytes = Write(serializer, source);
        Assert.That(bytes, Is.EqualTo(new byte[] {
            1,2,0,0,0,0,1,255,255,255,255, 1,0,0,0,1,120, 3,0,0,0, 1,0, 1,7,0,0,0,1
        }));
        Read(serializer, target, bytes);
        Data result = target.Read<Data>();
        Assert.That(result.Pair, Is.EqualTo(value.Pair));
        Assert.That(result.Mode, Is.EqualTo(Mode.On));
        Assert.That(result.Name, Is.Empty);
        Assert.That(result.Items, Is.EqualTo(value.Items));
        Assert.That(result.Labels, Is.EqualTo(value.Labels));
        source.Replace(default(Data));
        Read(serializer, target, Write(serializer, source));
        Assert.That(target.Read<Data>().Name, Is.Null);
        Assert.That(target.Read<Data>().Items, Is.Null);
        Assert.That(target.Read<Data>().Labels.IsEmpty, Is.True);
        source.Replace(new Data { Items = [] });
        Read(serializer, target, Write(serializer, source, 0), 0);
        Assert.That(target.Read<Data>().Items, Is.Empty);
        source.Replace(new Data { Mode = (Mode)1 });
        Assert.Throws<InvalidDataException>(() => Write(serializer, source));
        Assert.Throws<InvalidDataException>(() => Read(serializer, target, [1,0,0,0], 2));
        Assert.Throws<InvalidDataException>(() => Read(serializer, target, [2,0], 3));
        Assert.Throws<InvalidDataException>(() => Read(serializer, target, [1,255,255,255,255], 0));
        Assert.Throws<InvalidDataException>(() => Read(serializer, target, [255,255,255,127], 1));
    }

    [Test]
    public void NumericBoundariesSurviveAndInvalidDecimalFlagsFail() {
        var values = new Numbers {
            A = sbyte.MinValue, B = byte.MaxValue, C = short.MinValue, D = ushort.MaxValue,
            E = int.MinValue, F = uint.MaxValue, G = long.MinValue, H = ulong.MaxValue,
            I = float.MinValue, J = double.PositiveInfinity, K = decimal.MinValue
        };
        var serializer = Find("numbers");
        var entity = new Entity();
        Read(serializer, entity, Write(serializer, new Entity().Add(values)));
        Assert.That(entity.Read<Numbers>(), Is.EqualTo(values));
        var invalid = new byte[16];
        invalid[12] = 1;
        Assert.Throws<InvalidDataException>(() => Read(serializer, entity, invalid, 10));
    }

    [Test]
    public void ReaderEnforcesConfiguredBudgetsAndFraming() {
        Assert.Throws<InvalidDataException>(() => new ComponentReader(new byte[] { 1,65 }, maxStringBytes: 0).ReadString());
        Assert.Throws<InvalidDataException>(() => new ComponentReader(new byte[1]).RequireEnd());
        int decoded = 0;
        byte Element(ref ComponentReader r) {
            decoded++;
            return r.ReadByte();
        }
        Assert.Throws<InvalidDataException>(() => {
            var reader = new ComponentReader(new byte[] { 1,0,0,0,1, 1,0,0,0,2 }, maxElements: 1);
            reader.ReadArray(Element);
            reader.ReadArray(Element);
        });
        Assert.That(decoded, Is.EqualTo(1));
    }

    private sealed class Restore(ComponentSerializer serializer, Type[] reads, Type[] writes) : ISystem<Context<Entity>> {
        public SystemDeclaration Declaration { get; } = SystemDeclaration.Create("restore", reads, writes);
        public int Run(in Context<Entity> context) {
            Read(serializer, context.Value, new byte[8]);
            return 1;
        }
    }

    [Test]
    public void RestoreRequiresDeclaredPresenceReadAndWrite() {
        var checker = new SystemAccessChecker();
        Entity target = new Pool { AccessChecker = checker }.CreateEntity();
        Type[] movement = [typeof(Movement)];
        void Run(Type[] reads, Type[] writes) =>
            new SystemSchedule<Context<Entity>>([new Restore(Find("movement"), reads, writes)], checker: checker).Run(new(target));
        Assert.Throws<UndeclaredAccessException>(() => Run([], movement));
        Assert.Throws<UndeclaredAccessException>(() => Run(movement, []));
        Assert.That(target.HasComponent<Movement>(), Is.False);
        Run(movement, movement);
        Assert.That(target.HasComponent<Movement>(), Is.True);
    }

    [Test]
    public void WarmedStructOperationsAllocateNothing() {
        var pool = new Pool();
        _registry.CreateStores(pool);
        Entity entity = pool.CreateEntity().Add(new Movement { Speed = 5 });
        using var stream = new MemoryStream(16);
        using var writer = new ComponentWriter(stream);
        void Exercise() {
            if (!_registry.TryGet("movement", out var byName) || !_registry.TryGet(typeof(Movement), out var byType) ||
                byName != byType || !byName.Has(entity)) throw new InvalidOperationException();
            stream.Position = 0;
            byName.Write(entity, writer);
            byName.WriteField(entity, 1, writer);
            var reader = new ComponentReader(stream.GetBuffer().AsSpan(0, 12));
            entity.Remove<Movement>();
            byType.Read(entity, ref reader);
            byType.ReadField(entity, 1, ref reader);
            reader.RequireEnd();
        }
        void Batch() {
            for (int i = 0; i < 10000; i++) Exercise();
        }
        Batch();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Batch();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
    }
}
