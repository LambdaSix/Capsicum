#nullable enable
using System;
using Capsicum.Events;
using Capsicum.Interfaces;
using Capsicum.Systems;
using NUnit.Framework;

namespace Capsicum.Test;

[TestFixture]
public class SystemAccessCheckerTests {
    private readonly record struct Hit(int Damage);

    private sealed class Probe(string name, Type[] reads, Type[] writes, Action<Entity> body) : ISystem<Context<Entity>> {
        public SystemDeclaration Declaration { get; } = SystemDeclaration.Create(name, reads, writes);

        public int Run(in Context<Entity> context) {
            body(context.Value);
            return 1;
        }
    }

    private sealed class Adapter(string name, Action<Entity> body) : ISystem<Context<Entity>> {
        public SystemDeclaration Declaration { get; } = SystemDeclaration.Unchecked(name);

        public int Run(in Context<Entity> context) {
            body(context.Value);
            return 1;
        }
    }

    private Pool _pool = null!;
    private Entity _entity;
    private SystemAccessChecker _checker = null!;

    [SetUp]
    public void Setup() {
        _checker = new SystemAccessChecker();
        _pool = new Pool { AccessChecker = _checker };
        _entity = _pool.CreateEntity(new IComponent[] {new FakeComponent()});
    }

    private void RunChecked(Type[] reads, Type[] writes, Action<Entity> body) =>
        new SystemSchedule<Context<Entity>>([new Probe("probe", reads, writes, body)], checker: _checker).Run(new (_entity));

    private struct CollectProbe(Action onMatch) : IReadPredicate<Health>, IReadPredicate<Health, Mood> {
        public bool Match(scoped in Health value) {
            onMatch();
            return true;
        }
        public bool Match(scoped in Health value, scoped in Mood other) => Match(in value);
    }

    [Test]
    public void CollectionChecksEveryReadEvenOnEmptyStoresAndRestoresNestedChecks() {
        var buffer = new EntityBuffer();
        var probe = new CollectProbe(() => { });
        var query = _pool.Query().Without<OtherComponent>();
        void Join(Entity _) => query.CollectWhere<Health, Mood, CollectProbe>(buffer, ref probe);
        Assert.Throws<UndeclaredAccessException>(() =>
            RunChecked([], [], _ => _pool.Query().CollectWhere<Health, CollectProbe>(buffer, ref probe)));
        Type[] reads = [typeof(Health), typeof(Mood), typeof(OtherComponent)];
        foreach (var missing in reads) {
            var allowed = Array.FindAll(reads, type => type != missing);
            var error = Assert.Throws<UndeclaredAccessException>(() => RunChecked(allowed, [], Join));
            Assert.That(error!.Type, Is.EqualTo(missing));
        }
        _entity.Add(new Health(1)).Add(new Mood());
        probe = new CollectProbe(() => {
            var inner = new CollectProbe(() => { });
            Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [], _ =>
                _pool.Query().CollectWhere<Health, CollectProbe>(new EntityBuffer(), ref inner)));
            _entity.Replace(new Health(2));
        });
        Assert.That(Assert.Throws<UndeclaredAccessException>(() => RunChecked(reads, [], Join))!.IsWrite, Is.True);
        Assert.That(buffer.Count, Is.Zero);
        RunChecked(reads, [typeof(Health)], Join);
        Assert.That(buffer.Count, Is.EqualTo(1));
    }

    [Test]
    public void CheckedOperationsEnforceAccessEvenOnLiveMisses() {
        var target = _entity;
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [], e => e.TryRead<Health>(out _)));
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [], e => target.TryRead<Health>(out _)));
        _entity.Add(new Health(12));
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [], e => target.TryRead<Health>(out _)));
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [], e => target.TryGetComponent<FakeComponent>(out _)));
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [typeof(Health)], e => target.Ref<Health>()));
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([typeof(Health)], [], e => target.Ref<Health>()));
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([typeof(Health)], [], e => target.Dirty<Health>()));
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([typeof(Health)], [], e => target.Replace(new Health(1))));
        RunChecked([typeof(Health)], [], e => Assert.That(target.TryRead<Health>(out var hp) && hp.Points == 12));
    }

    [Test]
    public void ADeclaredReadPassesAndAnUndeclaredOneThrows() {
        RunChecked([typeof(FakeComponent)], [], entity => entity.GetComponent<FakeComponent>());

        var thrown = Assert.Throws<UndeclaredAccessException>(() =>
            RunChecked([typeof(OtherComponent)], [], entity => entity.GetComponent<FakeComponent>()));

        Assert.That(thrown!.System.Name, Is.EqualTo("probe"));
        Assert.That(thrown.Type, Is.EqualTo(typeof(FakeComponent)));
        Assert.That(thrown.IsWrite, Is.False);
    }

    [Test]
    public void AReadNeedsTheTypeInReadsEvenWhenTheSystemWritesIt() {
        RunChecked([typeof(FakeComponent)], [typeof(FakeComponent)], entity => entity.HasComponent<FakeComponent>());

        Assert.Throws<UndeclaredAccessException>(() =>
            RunChecked([], [typeof(FakeComponent)], entity => entity.HasComponent<FakeComponent>()));
    }

    [Test]
    public void AddingRemovingAndReplacingNeedADeclaredWrite() {
        RunChecked([], [typeof(OtherComponent)], entity => entity.AddComponent(new OtherComponent()));
        RunChecked([], [typeof(OtherComponent)], entity => entity.ReplaceComponent(new OtherComponent()));
        RunChecked([], [typeof(OtherComponent)], entity => entity.RemoveComponent<OtherComponent>());

        Assert.That(Assert.Throws<UndeclaredAccessException>(() =>
            RunChecked([typeof(OtherComponent)], [], entity => entity.AddComponent(new OtherComponent())))!.IsWrite, Is.True);
        Assert.That(_entity.HasComponent<OtherComponent>(), Is.False);
        Assert.Throws<UndeclaredAccessException>(() =>
            RunChecked([typeof(FakeComponent)], [], entity => entity.ReplaceComponent(new FakeComponent())));
        Assert.Throws<UndeclaredAccessException>(() =>
            RunChecked([typeof(FakeComponent)], [], entity => entity.RemoveComponent<FakeComponent>()));
    }

    [Test]
    public void Denied_component_write_aborts_creation_and_cleans_up_earlier_writes() {
        Entity partial = default;
        _pool.OnEntityCreated += (_, args) => partial = args.Entity;
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [typeof(OtherComponent)], _ =>
            _pool.CreateEntity(new IComponent[] { new OtherComponent(), new FakeComponent() })));
        Assert.That(partial.Handle.IsValid);
        Assert.That(partial.IsEnabled, Is.False);
        Assert.That(_pool.Components<OtherComponent>().Count, Is.Zero);
        Assert.That(_pool.Components<FakeComponent>().Count, Is.EqualTo(1));
    }

    [Test]
    public void Failed_creation_preserves_the_error_after_a_nested_system_wrote_its_component() {
        var failure = new ApplicationException();
        Entity partial = default;
        _pool.OnEntityCreated += (_, args) => {
            partial = args.Entity;
            RunChecked([], [typeof(OtherComponent)], _ => partial.AddComponent(new OtherComponent()));
            throw failure;
        };
        Assert.That(Assert.Throws<ApplicationException>(() => RunChecked([], [], _ => _pool.CreateEntity())), Is.SameAs(failure));
        Assert.That(partial.IsEnabled, Is.False);
        Assert.That(_pool.Components<OtherComponent>().Count, Is.Zero);
    }

    [Test]
    public void ReleasingAnEntityWritesEachComponentItHeld() {
        _entity.AddComponent(new OtherComponent());

        Assert.Throws<UndeclaredAccessException>(() => RunChecked([typeof(FakeComponent)], [typeof(OtherComponent)], entity => entity.Destroy()));
        Assert.That(_entity.HasComponent<FakeComponent>(), Is.True);
        Assert.That(_entity.HasComponent<OtherComponent>(), Is.True);

        RunChecked([], [typeof(FakeComponent), typeof(OtherComponent)], entity => entity.Destroy());

        Assert.That(_entity.IsEnabled, Is.False);
    }

    [Test]
    public void EnumeratingAQueryNeedsAReadOfEveryTypeItNames() {
        var matched = 0;
        RunChecked([typeof(FakeComponent), typeof(OtherComponent)], [], entity => {
            foreach (var _ in entity.Pool.Query().With<FakeComponent>().Without<OtherComponent>()) matched++;
        });
        Assert.That(matched, Is.EqualTo(1));

        Assert.Throws<UndeclaredAccessException>(() => RunChecked([typeof(FakeComponent)], [], entity => {
            foreach (var _ in entity.Pool.Query().With<FakeComponent>().Without<OtherComponent>()) { }
        }));
    }

    [Test]
    public void AQueryBuiltBeforeTheRunIsCheckedWhenEnumerated() {
        var cached = _pool.Query().With<FakeComponent>();

        var matched = 0;
        RunChecked([typeof(FakeComponent)], [], _ => {
            foreach (var entity in cached) matched++;
        });
        Assert.That(matched, Is.EqualTo(1));

        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [], _ => {
            foreach (var entity in cached) { }
        }));
    }

    [Test]
    public void TheOuterDeclarationAppliesAgainAfterANestedSchedule() {
        var inner = new SystemSchedule<Context<Entity>>([new Probe("inner", [typeof(OtherComponent)], [], _ => { })], checker: _checker);

        var thrown = Assert.Throws<UndeclaredAccessException>(() => RunChecked([typeof(FakeComponent)], [], entity => {
            entity.GetComponent<FakeComponent>();
            inner.Run(new (entity));
            entity.HasComponent<OtherComponent>();
        }));

        Assert.That(thrown!.System.Name, Is.EqualTo("probe"));
        Assert.That(thrown.Type, Is.EqualTo(typeof(OtherComponent)));
    }

    [Test]
    public void ClearingAnEventBufferNeedsAWrite() {
        var hits = new EventBuffer<Hit>(4) {AccessChecker = _checker};
        hits.TryEmit(new Hit(3));

        Assert.Throws<UndeclaredAccessException>(() => RunChecked([typeof(Hit)], [], _ => hits.Clear()));
        Assert.That(hits.Count, Is.EqualTo(1));

        RunChecked([], [typeof(Hit)], _ => hits.Clear());
        Assert.That(hits.Count, Is.EqualTo(0));
    }

    [Test]
    public void EmittingNeedsAWriteAndReadingNeedsARead() {
        var hits = new EventBuffer<Hit>(4) {AccessChecker = _checker};
        var reader = hits.CreateReader();

        RunChecked([], [typeof(Hit)], _ => hits.TryEmit(new Hit(3)));
        var read = 0;
        RunChecked([typeof(Hit)], [], _ => read = reader.Read().Length);
        Assert.That(read, Is.EqualTo(1));

        Assert.That(Assert.Throws<UndeclaredAccessException>(() => RunChecked([typeof(Hit)], [], _ => hits.TryEmit(new Hit(1))))!.IsWrite, Is.True);
        Assert.That(hits.Count, Is.EqualTo(1));
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [], _ => reader.Read()));
    }

    [Test]
    public void AccessOutsideARunningSystemIsNotChecked() {
        Assert.Throws<UndeclaredAccessException>(() => RunChecked([], [], entity => entity.GetComponent<FakeComponent>()));

        Assert.DoesNotThrow(() => _entity.GetComponent<FakeComponent>());
        Assert.DoesNotThrow(() => _entity.AddComponent(new OtherComponent()));
    }

    [Test]
    public void AnUncheckedEntryIsNotCheckedButTheSystemsAfterItAre() {
        var schedule = new SystemSchedule<Context<Entity>>([
            new Adapter("adapter", entity => entity.ReplaceComponent(new FakeComponent())),
            new Probe("probe", [], [], entity => entity.GetComponent<FakeComponent>())
        ], checker: _checker);

        var thrown = Assert.Throws<UndeclaredAccessException>(() => schedule.Run(new (_entity)));

        Assert.That(thrown!.System.Name, Is.EqualTo("probe"));
        Assert.That(thrown.IsWrite, Is.False);
    }

    [Test]
    public void ASystemAnUncheckedEntryRunsIsHeldToItsOwnDeclaration() {
        var inner = new SystemSchedule<Context<Entity>>([new Probe("inner", [typeof(OtherComponent)], [], entity => entity.GetComponent<FakeComponent>())], checker: _checker);
        var outer = new SystemSchedule<Context<Entity>>([new Adapter("adapter", entity => {
            entity.GetComponent<FakeComponent>();
            inner.Run(new (entity));
        })], checker: _checker);

        var thrown = Assert.Throws<UndeclaredAccessException>(() => outer.Run(new (_entity)));

        Assert.That(thrown!.System.Name, Is.EqualTo("inner"));
        Assert.That(thrown.Type, Is.EqualTo(typeof(FakeComponent)));
    }

    [Test]
    public void APoolWithoutACheckerIsNotChecked() {
        _pool.AccessChecker = null;

        Assert.DoesNotThrow(() => RunChecked([], [], entity => entity.GetComponent<FakeComponent>()));
    }
}
