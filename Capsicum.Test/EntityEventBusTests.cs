#nullable enable
using System;
using System.Collections.Generic;
using Capsicum.Events;
using Capsicum.Interfaces;
using Capsicum.Systems;
using NUnit.Framework;

namespace Capsicum.Test;

/// <summary>The event bus: subscriber order, which subscribers a directed event reaches, attempts, and a raise that allocates nothing.</summary>
[TestFixture]
public sealed class EntityEventBusTests {
    private struct Crop : IComponent {
        public int Stage;
    }

    private struct Tap : IComponent;

    private struct Rained {
        public List<string>? Seen;
    }

    private struct Harvest {
        public List<string>? Seen;
    }

    private struct HarvestAttempt : ICancellableEvent {
        public List<string>? Seen;
        public string? Reason;
        public readonly bool Cancelled => Reason is not null;
    }

    [Test]
    public void Broadcast_subscribers_run_by_order_and_then_in_the_order_they_subscribed() {
        var bus = new EntityEventBus();
        bus.Subscribe(3, (ref Rained args) => args.Seen!.Add("late"));
        bus.Subscribe(1, (ref Rained args) => args.Seen!.Add("early"));
        bus.Subscribe(3, (ref Rained args) => args.Seen!.Add("late, second"));
        bus.Subscribe(2, (ref Rained args) => args.Seen!.Add("middle"));

        var rained = new Rained { Seen = [] };
        bus.Raise(ref rained);

        Assert.That(rained.Seen, Is.EqualTo(new[] { "early", "middle", "late", "late, second" }));
    }

    [Test]
    public void A_directed_event_reaches_only_the_subscribers_for_components_its_entity_holds_and_they_change_them_in_place() {
        var bus = new EntityEventBus();
        bus.Subscribe(1, (Entity<Crop> crop, ref Harvest args) => {
            args.Seen!.Add("crop " + crop.Comp.Stage);
            crop.Comp.Stage++;
        });
        bus.Subscribe(1, (Entity<Crop> crop, ref Harvest args) => args.Seen!.Add("next " + crop.Comp.Stage));
        bus.Subscribe(2, (Entity<Tap> _, ref Harvest args) => args.Seen!.Add("tap"));
        bus.Subscribe(3, (ref Harvest args) => args.Seen!.Add("broadcast"));
        var pool = new Pool();
        var crop = pool.CreateEntity();
        crop.Add(new Crop { Stage = 4 });
        pool.CreateEntity().Add(new Crop { Stage = 9 });

        var harvest = new Harvest { Seen = [] };
        bus.Raise(crop, ref harvest);

        Assert.That(harvest.Seen, Is.EqualTo(new[] { "crop 4", "next 5" }), "not the tap's subscriber, the broadcast one or the other crop");
        Assert.That(crop.Read<Crop>().Stage, Is.EqualTo(5));
    }

    [Test]
    public void An_attempt_stops_at_the_first_subscriber_that_cancels_it() {
        var bus = new EntityEventBus();
        bus.Subscribe(1, (Entity<Crop> _, ref HarvestAttempt args) => args.Seen!.Add("ripe"));
        bus.Subscribe(2, (Entity<Crop> crop, ref HarvestAttempt args) => {
            args.Seen!.Add("owner");
            if (crop.Read.Stage < 3) args.Reason = "not ripe";
        });
        bus.Subscribe(3, (Entity<Crop> _, ref HarvestAttempt args) => args.Seen!.Add("zone"));
        var pool = new Pool();
        var ripe = pool.CreateEntity();
        ripe.Add(new Crop { Stage = 3 });
        var green = pool.CreateEntity();
        green.Add(new Crop { Stage = 1 });

        var allowed = new HarvestAttempt { Seen = [] };
        Assert.That(bus.TryRaise(ripe, ref allowed), Is.True, "an attempt nobody cancels goes through");
        Assert.That(allowed.Seen, Is.EqualTo(new[] { "ripe", "owner", "zone" }));

        var refused = new HarvestAttempt { Seen = [] };
        Assert.That(bus.TryRaise(green, ref refused), Is.False);
        Assert.That(refused.Reason, Is.EqualTo("not ripe"));
        Assert.That(refused.Seen, Is.EqualTo(new[] { "ripe", "owner" }));
    }

    [Test]
    public void A_subscriber_that_releases_the_entity_ends_the_raise() {
        var bus = new EntityEventBus();
        var pool = new Pool();
        bus.Subscribe(1, (Entity<Crop> crop, ref Harvest args) => {
            args.Seen!.Add("uproot");
            pool.RecycleEntity(crop);
        });
        bus.Subscribe(2, (Entity<Crop> _, ref Harvest args) => args.Seen!.Add("after"));
        var crop = pool.CreateEntity();
        crop.Add(new Crop());

        var harvest = new Harvest { Seen = [] };
        bus.Raise(crop, ref harvest);

        Assert.That(harvest.Seen, Is.EqualTo(new[] { "uproot" }));
        Assert.That(() => bus.Raise(crop, ref harvest), Throws.ArgumentException, "a released entity takes no events");
    }

    [Test]
    public void A_broadcast_attempt_stops_at_cancellation() {
        var bus = new EntityEventBus();
        bus.Subscribe(1, (ref HarvestAttempt args) => args.Reason = "first");
        bus.Subscribe(2, (ref HarvestAttempt args) => args.Reason = "second");
        var attempt = new HarvestAttempt();
        Assert.That(bus.TryRaise(ref attempt), Is.False);
        Assert.That(attempt.Reason, Is.EqualTo("first"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Release_fails_an_attempt_even_if_the_object_is_immediately_reused(bool hasNext) {
        var pool = new Pool();
        var crop = pool.CreateEntity().Add(new Crop());
        var bus = new EntityEventBus();
        bus.Subscribe(1, (Entity<Crop> target, ref HarvestAttempt _) => {
            pool.RecycleEntity(target);
            pool.CreateEntity().Add(new Crop());
        });
        if (hasNext) bus.Subscribe(2, (Entity<Crop> _, ref HarvestAttempt args) => args.Reason = "wrong target");

        var attempt = new HarvestAttempt();
        Assert.That(bus.TryRaise(crop, ref attempt), Is.False);
        Assert.That(attempt.Reason, Is.Null);
    }

    [Test]
    public void A_released_target_is_invalid_even_without_subscribers() {
        var bus = new EntityEventBus();
        var crop = new Pool().CreateEntity();
        crop.Destroy();
        var attempt = new HarvestAttempt();
        Assert.Throws<ArgumentException>(() => bus.TryRaise(crop, ref attempt));
    }

    [Test]
    public void Sealing_keeps_existing_handlers_and_refuses_both_subscription_kinds() {
        var bus = new EntityEventBus();
        var crop = new Pool().CreateEntity().Add(new Crop());
        bus.Subscribe(1, (ref int value) => value++);
        bus.Subscribe(1, (Entity<Crop> _, ref int value) => value *= 2);
        bus.Seal();
        Assert.Throws<InvalidOperationException>(() => bus.Subscribe(2, (ref int _) => { }));
        Assert.Throws<InvalidOperationException>(() => bus.Subscribe(2, (Entity<Crop> _, ref int _) => { }));
        var total = 2;
        bus.Raise(ref total);
        bus.Raise(crop, ref total);
        Assert.That(total, Is.EqualTo(6));
    }

    [Test]
    public void Nested_dispatch_sees_new_subscriptions_without_changing_the_outer_raise() {
        var bus = new EntityEventBus();
        bus.Subscribe(1, (ref int depth) => {
            if (depth != 0) return;
            bus.Subscribe(2, (ref int value) => value++);
            depth++;
            bus.Raise(ref depth);
        });
        var count = 0;
        bus.Raise(ref count);
        Assert.That(count, Is.EqualTo(2));
    }

    [Test]
    public void Nested_handlers_restore_the_callers_access_even_after_a_failure() {
        var checker = new SystemAccessChecker();
        var pool = new Pool { AccessChecker = checker };
        var bus = new EntityEventBus { AccessChecker = checker };
        var crop = pool.CreateEntity().Add(new Crop());
        var outer = SystemDeclaration.Create("outer", [], []);
        var inner = SystemDeclaration.Create("inner", [typeof(Crop)], []);
        bus.Subscribe(1, (Entity<Crop> target, ref Harvest _) => target.Comp.Stage++, inner);
        bus.Subscribe(1, (ref Rained _) => {
            var harvest = new Harvest();
            var denied = Assert.Throws<UndeclaredAccessException>(() => bus.Raise(crop, ref harvest));
            Assert.That(denied!.System, Is.SameAs(inner));
            Assert.That(denied.IsWrite, Is.True);
            crop.Read<Crop>();
        }, outer);

        var rain = new Rained();
        var failure = Assert.Throws<UndeclaredAccessException>(() => bus.Raise(ref rain));
        Assert.That(failure!.System, Is.SameAs(outer));
        Assert.That(crop.Read<Crop>().Stage, Is.Zero);
    }

    [Test]
    public void Nested_removal_cannot_redirect_a_write_to_the_component_moved_into_the_hole() {
        var pool = new Pool();
        var crop = pool.CreateEntity().Add(new Crop());
        var other = pool.CreateEntity().Add(new Crop { Stage = 2 });
        var bus = new EntityEventBus();
        bus.Subscribe(1, (ref Rained _) => crop.Remove<Crop>());
        bus.Subscribe(1, (Entity<Crop> target, ref Harvest _) => {
            var rain = new Rained();
            bus.Raise(ref rain);
            target.Comp.Stage = 99;
        });

        var harvest = new Harvest();
        Assert.Throws<Exceptions.ComponentNotRegisteredException>(() => bus.Raise(crop, ref harvest));
        Assert.That(other.Read<Crop>().Stage, Is.EqualTo(2));
    }

    [Test]
    public void A_handler_cannot_read_a_recycled_target_after_nested_dispatch() {
        var pool = new Pool();
        var crop = pool.CreateEntity().Add(new Crop());
        var bus = new EntityEventBus();
        bus.Subscribe(1, (ref Rained _) => {
            pool.RecycleEntity(crop);
            var next = pool.CreateEntity().Add(new Crop());
            Assert.That(next.Handle.Index, Is.EqualTo(crop.Handle.Index));
            Assert.That(next.Handle.Generation, Is.Not.EqualTo(crop.Handle.Generation));
        });
        bus.Subscribe(1, (Entity<Crop> target, ref Harvest _) => {
            var rain = new Rained();
            bus.Raise(ref rain);
            Assert.Fail($"Read the replacement crop at stage {target.Read.Stage}.");
        });

        var harvest = new Harvest();
        Assert.Throws<InvalidOperationException>(() => bus.Raise(crop, ref harvest));
    }

    [Test]
    public void A_read_only_handler_sees_the_component_after_it_moves() {
        var checker = new SystemAccessChecker();
        var pool = new Pool { AccessChecker = checker };
        var other = pool.CreateEntity().Add(new Crop());
        var crop = pool.CreateEntity().Add(new Crop { Stage = 3 });
        var bus = new EntityEventBus { AccessChecker = checker };
        bus.Subscribe(1, (ref Rained _) => other.Remove<Crop>(), SystemDeclaration.Unchecked("remove"));
        bus.Subscribe(1, (Entity<Crop> target, ref Harvest _) => {
            var rain = new Rained();
            bus.Raise(ref rain);
            Assert.That(target.Read.Stage, Is.EqualTo(3));
        }, SystemDeclaration.Create("inspect", [typeof(Crop)], []));

        var harvest = new Harvest();
        bus.Raise(crop, ref harvest);
    }

    [Test]
    public void A_handler_cannot_bypass_order_maintenance_through_a_component_reference() {
        var pool = new Pool();
        pool.OrderBy<Serial>();
        var entity = pool.CreateEntity().Add(new Serial(1));
        var bus = new EntityEventBus();
        bus.Subscribe(1, (Entity<Serial> target, ref Harvest _) => {
            Assert.That(target.Read.Value, Is.EqualTo(1));
            target.Comp = new Serial(2);
        });
        var harvest = new Harvest();
        Assert.Throws<InvalidOperationException>(() => bus.Raise(entity, ref harvest));
        Assert.That(entity.Read<Serial>().Value, Is.EqualTo(1));
    }

    [Test]
    public void Raising_allocates_nothing() {
        var checker = new SystemAccessChecker();
        var bus = new EntityEventBus { AccessChecker = checker };
        var access = SystemDeclaration.Create("grow", [typeof(Crop)], [typeof(Crop)]);
        var count = 0;
        bus.Subscribe(1, (Entity<Crop> crop, ref Harvest _) => crop.Comp.Stage++, access);
        bus.Subscribe(1, (ref Rained _) => count++, access);
        var crop = new Pool { AccessChecker = checker }.CreateEntity();
        crop.Add(new Crop());
        var harvest = new Harvest();
        var rained = new Rained();
        bus.Raise(crop, ref harvest);
        bus.Raise(ref rained);

        var attempt = new HarvestAttempt();
        bus.Subscribe(1, (ref HarvestAttempt _) => count++);
        bus.Subscribe(1, (Entity<Crop> crop, ref HarvestAttempt _) => crop.Comp.Stage++);
        bus.TryRaise(ref attempt);
        bus.TryRaise(crop, ref attempt);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) {
            bus.Raise(crop, ref harvest);
            bus.Raise(ref rained);
            bus.TryRaise(ref attempt);
            bus.TryRaise(crop, ref attempt);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That((crop.Read<Crop>().Stage, count), Is.EqualTo((202, 202)));
        Assert.That(allocated, Is.Zero);
    }
}
