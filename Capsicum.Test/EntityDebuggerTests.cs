#nullable enable
using System;
using System.Diagnostics;
using System.Reflection;
using Capsicum.Interfaces;
using Capsicum.Systems;
using NUnit.Framework;

namespace Capsicum.Test;

[TestFixture]
public class EntityDebuggerTests {
    private sealed record Label(string Text) : IComponent;
    private readonly record struct Position(int X) : IComponent;

    [Test]
    public void DefaultHasNoPoolAndExpandsToAnEmptySnapshot() {
        var view = new View(default);

        Assert.That(Display(default), Is.EqualTo("Entity (slot 0, generation 0, default)"));
        Assert.That(view.Pool, Is.Null);
        Assert.That(view.Handle, Is.EqualTo(default(EntityHandle)));
        Assert.That(view.Components, Is.Empty);
    }

    [TestCase(true, "live listed")]
    [TestCase(false, "live unlisted")]
    public void LiveEntitiesShowTheirIssuingPoolAndBothComponentKinds(bool listed, string state) {
        var pool = new Pool(creationIndex: 5);
        var entity = pool.CreateEntity(addToPool: listed);
        var view = new View(entity);
        var label = new Label("original");
        var position = new Position(39);

        // The proxy was constructed before the components were attached.
        entity.AddComponent(label).Add(position);

        Assert.That(Display(entity), Is.EqualTo($"Entity (slot 5, generation 0, {state})"));
        Assert.That(view.Pool, Is.SameAs(pool));
        Assert.That(view.Handle, Is.EqualTo(entity.Handle));
        Assert.That(view.Components, Is.EquivalentTo(new IComponent[] { label, position }));
        Assert.That(view.Components, Has.Some.SameAs(label));
    }

    [Test]
    public void APreviouslyCreatedProxyNeverShowsAReplacementOccupant() {
        var pool = new Pool();
        var original = pool.CreateEntity().Add(new Position(1));
        var view = new View(original);
        Assert.That(view.Components, Is.EquivalentTo(new IComponent[] { new Position(1) }));

        pool.RemoveEntity(original);

        Assert.That(Display(original), Is.EqualTo("Entity (slot 1, generation 0, stale)"));
        Assert.That(view.Components, Is.Empty);

        var replacement = pool.CreateEntity().Add(new Position(99));

        Assert.That(Display(replacement), Is.EqualTo("Entity (slot 1, generation 1, live listed)"));
        Assert.That(Display(original), Is.EqualTo("Entity (slot 1, generation 0, stale)"));
        Assert.That(view.Pool, Is.SameAs(pool));
        Assert.That(view.Handle, Is.EqualTo(original.Handle));
        Assert.That(view.Components, Is.Empty);
        Assert.That(new View(replacement).Components, Is.EquivalentTo(new IComponent[] { new Position(99) }));
    }

    [Test]
    public void InspectionRespectsTheRunningAccessDeclarationWithoutChangingComponents() {
        var checker = new SystemAccessChecker();
        var pool = new Pool { AccessChecker = checker };
        var stale = pool.CreateEntity().Add(new Position(1));
        pool.RemoveEntity(stale);
        var label = new Label("original");
        var position = new Position(39);
        var entity = pool.CreateEntity().AddComponent(label).Add(position);
        var view = new View(entity);
        var positions = pool.StructComponents<Position>();
        var labels = pool.Components<Label>();
        positions.Added += (Entity _, in Position _) => Assert.Fail("Added a position during inspection.");
        positions.Removed += (Entity _, in Position _) => Assert.Fail("Removed a position during inspection.");
        positions.Changed += (Entity _, in Position _, string? _) => Assert.Fail("Changed a position during inspection.");
        labels.Added += (_, _) => Assert.Fail("Added a label during inspection.");
        labels.Removed += (_, _) => Assert.Fail("Removed a label during inspection.");
        labels.Replaced += (_, _, _) => Assert.Fail("Replaced a label during inspection.");

        RunChecked([typeof(Label)], () => {
            Assert.That(Display(entity), Is.EqualTo("Entity (slot 1, generation 1, live listed)"));
            Assert.That(view.Components, Is.EqualTo("Components unavailable (restricted access)"));
            var restrictedView = new View(entity);
            Assert.That(restrictedView.Pool, Is.SameAs(pool));
            Assert.That(restrictedView.Handle, Is.EqualTo(entity.Handle));
            Assert.That(new View(stale).Components, Is.Empty);
        });
        RunChecked([typeof(Label), typeof(Position)], () => {
            Assert.That(view.Components, Is.EquivalentTo(new IComponent[] { label, position }));
        });

        Assert.That(entity.GetComponent<Label>(), Is.SameAs(label));
        Assert.That(entity.Read<Position>(), Is.EqualTo(position));
        Assert.That(pool.Count, Is.EqualTo(1));

        void RunChecked(Type[] reads, Action body) =>
            new SystemSchedule<Context<Entity>>([new Inspector(reads, body)], checker: checker).Run(new(entity));
    }

    private static string Display(Entity entity) {
        var type = typeof(Entity);
        var display = type.GetCustomAttribute<DebuggerDisplayAttribute>()!;
        Assert.That(display.Value, Is.EqualTo("{DebuggerDisplay,nq}"));
        return (string)type.GetProperty("DebuggerDisplay", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(entity)!;
    }

    private sealed class View {
        private readonly Type _type;
        private readonly object _proxy;

        public View(Entity entity) {
            var proxy = typeof(Entity).GetCustomAttribute<DebuggerTypeProxyAttribute>()!;
            _type = Type.GetType(proxy.ProxyTypeName!, throwOnError: true)!;
            _proxy = Activator.CreateInstance(_type, entity)!;
        }

        public Pool? Pool => (Pool?)_type.GetProperty(nameof(Pool))!.GetValue(_proxy);
        public EntityHandle Handle => (EntityHandle)_type.GetProperty(nameof(Handle))!.GetValue(_proxy)!;
        public object Components => _type.GetProperty(nameof(Components))!.GetValue(_proxy)!;
    }

    private sealed class Inspector(Type[] reads, Action body) : ISystem<Context<Entity>> {
        public SystemDeclaration Declaration { get; } = SystemDeclaration.Create("inspect", reads, []);

        public int Run(in Context<Entity> context) {
            body();
            return 1;
        }
    }
}
