#nullable enable
using System;
using System.Collections.Generic;
using Capsicum.Interfaces;
using Capsicum.Systems;

namespace Capsicum.Events;

/// <summary>Handles a broadcast event.</summary>
public delegate void BroadcastEventHandler<TEvent>(ref TEvent args) where TEvent : struct;

/// <summary>Handles an event raised on an entity that holds <typeparamref name="TComponent"/>, which it receives by reference.</summary>
public delegate void DirectedEventHandler<TComponent, TEvent>(Entity<TComponent> entity, ref TEvent args)
    where TComponent : struct, IComponent where TEvent : struct;

/// <summary>An event any subscriber may cancel; raising one stops at the first subscriber that does.</summary>
public interface ICancellableEvent {
    /// <summary>Whether a subscriber cancelled the event.</summary>
    bool Cancelled { get; }
}

/// <summary>
/// Dispatches events synchronously to their subscribers, in ascending subscription order, before the raise returns. A broadcast event reaches every subscriber
/// to its type; a directed event, raised on an entity, reaches the subscribers to its type for a component the entity holds.
/// </summary>
/// <remarks>
/// Subscribers with the same order run in the order they subscribed. A subscriber given a declaration runs under it while <see cref="AccessChecker"/> is set, not
/// under the raiser's. Raising allocates nothing.
/// </remarks>
public sealed class EntityEventBus {
    private readonly Dictionary<Type, object> _broadcast = new();
    private readonly Dictionary<Type, object> _directed = new();
    private bool _sealed;

    /// <summary>Holds each subscriber to its declaration while it runs; null, the default, checks nothing.</summary>
    public SystemAccessChecker? AccessChecker { get; set; }

    /// <summary>Refuses every later subscription, so the subscribers stay those made before.</summary>
    public void Seal() => _sealed = true;

    /// <summary>Subscribes <paramref name="handler"/> to every <typeparamref name="TEvent"/> raised without an entity.</summary>
    /// <exception cref="InvalidOperationException">The bus is sealed.</exception>
    public void Subscribe<TEvent>(int order, BroadcastEventHandler<TEvent> handler, SystemDeclaration? declaration = null) where TEvent : struct {
        ArgumentNullException.ThrowIfNull(handler);
        ThrowIfSealed();
        _broadcast[typeof(TEvent)] = Insert(Broadcasts<TEvent>(), new BroadcastSubscription<TEvent>(order, declaration, handler));
    }

    /// <summary>Subscribes <paramref name="handler"/> to every <typeparamref name="TEvent"/> raised on an entity holding a <typeparamref name="TComponent"/>.</summary>
    /// <exception cref="InvalidOperationException">The bus is sealed.</exception>
    public void Subscribe<TComponent, TEvent>(int order, DirectedEventHandler<TComponent, TEvent> handler, SystemDeclaration? declaration = null)
        where TComponent : struct, IComponent where TEvent : struct {
        ArgumentNullException.ThrowIfNull(handler);
        ThrowIfSealed();
        _directed[typeof(TEvent)] = Insert(Directed<TEvent>(), new DirectedSubscription<TComponent, TEvent>(order, declaration, handler));
    }

    /// <summary>Raises <paramref name="args"/> to every broadcast subscriber.</summary>
    public void Raise<TEvent>(ref TEvent args) where TEvent : struct {
        foreach (var subscription in Broadcasts<TEvent>()) Invoke(subscription, ref args);
    }

    /// <summary>Raises <paramref name="args"/> on <paramref name="entity"/>, stopping if a subscriber releases it.</summary>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is not alive.</exception>
    public void Raise<TEvent>(Entity entity, ref TEvent args) where TEvent : struct {
        var handle = Live(entity);
        foreach (var subscription in Directed<TEvent>()) {
            if (!entity.Pool.IsAlive(handle)) return;
            if (entity.Pool.Holds(subscription.ComponentTypeId, handle.Index)) Invoke(subscription, entity, ref args);
        }
    }

    /// <summary>Raises the attempt <paramref name="args"/> to the broadcast subscribers until one cancels it.</summary>
    /// <returns>Whether no subscriber cancelled it.</returns>
    public bool TryRaise<TEvent>(ref TEvent args) where TEvent : struct, ICancellableEvent {
        foreach (var subscription in Broadcasts<TEvent>()) {
            Invoke(subscription, ref args);
            if (args.Cancelled) return false;
        }
        return true;
    }

    /// <summary>Raises the attempt <paramref name="args"/> on <paramref name="entity"/> until a subscriber cancels it.</summary>
    /// <returns>Whether no subscriber cancelled it; false too when a subscriber released the entity.</returns>
    /// <exception cref="ArgumentException"><paramref name="entity"/> is not alive.</exception>
    public bool TryRaise<TEvent>(Entity entity, ref TEvent args) where TEvent : struct, ICancellableEvent {
        var handle = Live(entity);
        foreach (var subscription in Directed<TEvent>()) {
            if (!entity.Pool.IsAlive(handle)) return false;
            if (!entity.Pool.Holds(subscription.ComponentTypeId, handle.Index)) continue;
            Invoke(subscription, entity, ref args);
            if (args.Cancelled) return false;
        }
        return true;
    }

    private void Invoke<TEvent>(BroadcastSubscription<TEvent> subscription, ref TEvent args) where TEvent : struct {
        if (AccessChecker is not { } checker || subscription.Declaration is not { } declaration) {
            subscription.Handler(ref args);
            return;
        }
        var outer = checker.Enter(declaration);
        try {
            subscription.Handler(ref args);
        } finally {
            checker.Exit(outer);
        }
    }

    private void Invoke<TEvent>(DirectedSubscription<TEvent> subscription, Entity entity, ref TEvent args) where TEvent : struct {
        if (AccessChecker is not { } checker || subscription.Declaration is not { } declaration) {
            subscription.Invoke(entity, ref args);
            return;
        }
        var outer = checker.Enter(declaration);
        try {
            subscription.Invoke(entity, ref args);
        } finally {
            checker.Exit(outer);
        }
    }

    private void ThrowIfSealed() {
        if (_sealed) throw new InvalidOperationException("The event bus is sealed; subscribe before it is.");
    }

    private static EntityHandle Live(Entity entity) {
        ArgumentNullException.ThrowIfNull(entity);
        return entity.Pool.IsAlive(entity.Handle) ? entity.Handle : throw new ArgumentException("An event is raised on a live entity.", nameof(entity));
    }

    private BroadcastSubscription<TEvent>[] Broadcasts<TEvent>() where TEvent : struct =>
        _broadcast.TryGetValue(typeof(TEvent), out var found) ? (BroadcastSubscription<TEvent>[])found : [];

    private DirectedSubscription<TEvent>[] Directed<TEvent>() where TEvent : struct =>
        _directed.TryGetValue(typeof(TEvent), out var found) ? (DirectedSubscription<TEvent>[])found : [];

    // A new array each time, so a subscription made while an event is being raised does not change that raise.
    private static T[] Insert<T>(T[] existing, T subscription) where T : Subscription {
        var at = existing.Length;
        while (at > 0 && existing[at - 1].Order > subscription.Order) at--;
        var next = new T[existing.Length + 1];
        Array.Copy(existing, next, at);
        next[at] = subscription;
        Array.Copy(existing, at, next, at + 1, existing.Length - at);
        return next;
    }

    private abstract class Subscription(int order, SystemDeclaration? declaration) {
        public int Order { get; } = order;
        public SystemDeclaration? Declaration { get; } = declaration;
    }

    private sealed class BroadcastSubscription<TEvent>(int order, SystemDeclaration? declaration, BroadcastEventHandler<TEvent> handler)
        : Subscription(order, declaration) where TEvent : struct {
        public BroadcastEventHandler<TEvent> Handler { get; } = handler;
    }

    private abstract class DirectedSubscription<TEvent>(int order, SystemDeclaration? declaration, int componentTypeId) : Subscription(order, declaration) where TEvent : struct {
        public int ComponentTypeId { get; } = componentTypeId;

        public abstract void Invoke(Entity entity, ref TEvent args);
    }

    private sealed class DirectedSubscription<TComponent, TEvent>(int order, SystemDeclaration? declaration, DirectedEventHandler<TComponent, TEvent> handler)
        : DirectedSubscription<TEvent>(order, declaration, ComponentType<TComponent>.Id) where TComponent : struct, IComponent where TEvent : struct {
        public override void Invoke(Entity entity, ref TEvent args) =>
            handler(new Entity<TComponent>(entity, ref entity.Pool.StructStore<TComponent>().Ref(entity.Handle.Index)), ref args);
    }
}
