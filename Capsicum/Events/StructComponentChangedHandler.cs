#nullable enable
using Capsicum.Interfaces;

namespace Capsicum.Events;

/// <summary>Handles an entity's struct component of type <typeparamref name="T"/> having changed; <paramref name="field"/> names the one member that changed, or is null when any may have.</summary>
public delegate void StructComponentChangedHandler<T>(Entity entity, in T component, string? field) where T : struct, IComponent;
