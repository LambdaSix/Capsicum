using System;
using System.Collections.Generic;
using System.Diagnostics;
using Capsicum.Exceptions;
using Capsicum.Interfaces;
using Capsicum.Systems;

namespace Capsicum {
    /// <summary>
    /// The identity of one generation of a slot in its issuing pool. Copies stay bound to that generation.
    /// </summary>
    /// <remarks>
    /// The default value is invalid. A retained value keeps the pool alive, but does not keep a component
    /// reference valid. Reacquire references after structural changes or callbacks. During release, callbacks
    /// may inspect the entity but cannot release it again or change its component structure. Fluent operations
    /// throw InvalidOperationException if a callback releases their target.
    /// </remarks>
    [DebuggerDisplay("{DebuggerDisplay,nq}")]
    [DebuggerTypeProxy(typeof(Entity.DebugView))]
    public readonly record struct Entity {
        /// <summary>Creates a live entity in a private pool. Array elements and default(Entity) remain invalid.</summary>
        public Entity() => this = new Pool(capacity: 1).CreateEntity();

        internal Entity(Pool pool, EntityHandle handle) {
            Pool = pool;
            Handle = handle;
        }

        /// <summary>True until this generation is released, including while live but unlisted.</summary>
        public bool IsEnabled => Pool != null && Pool.IsAlive(Handle);

        /// <summary>The issuing pool, or null for the default value.</summary>
        public Pool Pool { get; }

        /// <summary>The original slot and generation, even after release.</summary>
        public EntityHandle Handle { get; }

        /// <summary>Shallow-copy a struct component. Returns false and default if absent or released.</summary>
        public bool TryRead<T>(out T value) where T : struct, IComponent {
            if (IsEnabled) return Pool.TryRead(Handle.Index, out value);
            value = default;
            return false;
        }

        internal void ThrowIfReleasing() {
            if (IsEnabled && Pool.IsReleasing(Handle.Index))
                throw new InvalidOperationException($"Entity_{Handle} is being released.");
        }

        // Fluent methods call this on a copy. A callback can overwrite the variable backing the struct receiver.
        internal Entity RequireCurrent() {
            if (!IsEnabled) throw new InvalidOperationException($"Entity_{Handle} has been released.");
            return this;
        }

        internal int CreationIndex => Handle.Index;

        /// <summary>
        /// Returns the <seealso cref="IComponent"/> of the requested type.
        /// </summary>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        public T GetComponent<T>() where T : class, IComponent =>
            GetComponentOf<T>() ?? throw new ComponentNotRegisteredException(this,
                $"Component of type '{typeof(T).Name}' was not registered");

        /// <summary>
        /// Try and get the specified component from this Entity.
        /// </summary>
        /// <returns>The instance of the component if it was found, otherwise null</returns>
        public T GetComponentOf<T>() where T : class, IComponent =>
            IsEnabled ? Pool.Get<T>(Handle.Index) : null;

        /// <summary>Gets the component of type <typeparamref name="T"/> if the entity has one.</summary>
        public bool TryGetComponent<T>(out T componentOut) where T : class, IComponent {
            componentOut = GetComponentOf<T>();
            return componentOut != null;
        }

        /// <summary>
        /// Determine if this entity contains any components of the specified type.
        /// </summary>
        public bool HasComponent<T>() where T : IComponent => IsEnabled && Pool.Has<T>(Handle.Index);

        /// <summary>Returns a snapshot of this entity's components.</summary>
        public IEnumerable<IComponent> GetComponents() {
            var components = new List<IComponent>();
            if (!IsEnabled) return components;

            foreach (var store in Pool.Stores) {
                if (store == null || !store.Has(Handle.Index)) continue;
                Pool.AccessChecker?.Read(store.TypeId);
                components.Add(store.GetUntyped(Handle.Index));
            }

            return components;
        }

        /// <summary>
        /// Add a <seealso cref="IComponent"/> instance to this entity, stored under its runtime type.
        /// </summary>
        /// <exception cref="ComponentAlreadyRegisteredException">The entity already contains this Component</exception>
        /// <exception cref="InvalidOperationException">The entity has been released.</exception>
        /// <returns>This entity for further chaining</returns>
        public Entity AddComponent<T>(T component) where T : class, IComponent {
            ThrowIfReleasing();
            var original = this;
            ArgumentNullException.ThrowIfNull(component);
            RequireCurrent();

            if (component.GetType() == typeof(T)) {
                Pool.CheckWrite<T>();
                Pool.Store<T>().Add(this, component, notify: true);
            }
            else Pool.AddUntyped(this, component, notify: true);

            return original.RequireCurrent();
        }

        /// <summary>
        /// Remove a <seealso cref="IComponent"/> from this entity.
        /// </summary>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        /// <returns>This entity for further chaining</returns>
        public Entity RemoveComponent<T>() where T : class, IComponent {
            ThrowIfReleasing();
            var original = this;
            Pool?.CheckWrite<T>();
            if (!IsEnabled || !Pool.Contains<T>(Handle.Index)) {
                throw new ComponentNotRegisteredException(this,
                    $"Component type '{typeof(T).Name}' is not registered");
            }

            Pool.Store<T>().Remove(this, notify: true);
            return original.RequireCurrent();
        }

        /// <summary>Removes every component from this entity.</summary>
        /// <param name="notify">Raise each store's <c>Removed</c> event.</param>
        public Entity RemoveAllComponents(bool notify = false) {
            if (!IsEnabled) return this;

            ThrowIfReleasing();
            var original = this;
            Pool.CheckWriteOfEach(Pool.Stores, original.Handle.Index);
            foreach (var store in Pool.Stores) {
                if (store == null || !store.Has(original.Handle.Index)) continue;
                store.Remove(original, notify);
                original.RequireCurrent();
            }

            return original;
        }

        /// <summary>Swaps the entity's <typeparamref name="T"/> for <paramref name="newComponentInstance"/>.</summary>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        public Entity ReplaceComponent<T>(T newComponentInstance) where T : class, IComponent {
            ThrowIfReleasing();
            var original = this;
            ArgumentNullException.ThrowIfNull(newComponentInstance);
            Pool?.CheckWrite<T>();
            if (!IsEnabled || !Pool.Contains<T>(Handle.Index)) {
                throw new ComponentNotRegisteredException(this,
                    $"Component '{typeof(T).Name}' is not registered");
            }

            Pool.Store<T>().Replace(this, newComponentInstance);
            return original.RequireCurrent();
        }

        /// <summary>Adds the struct component <paramref name="component"/>, stored inline in its store.</summary>
        /// <exception cref="ComponentAlreadyRegisteredException">The entity already has a <typeparamref name="T"/>.</exception>
        /// <exception cref="InvalidOperationException">The entity has been released.</exception>
        /// <exception cref="ArgumentException">An order keyed by <typeparamref name="T"/> already holds its key.</exception>
        /// <returns>This entity for further chaining</returns>
        public Entity Add<T>(in T component) where T : struct, IComponent {
            ThrowIfReleasing();
            var original = this;
            RequireCurrent();
            Pool.CheckWrite<T>();
            Pool.StructStore<T>().Add(this, component, notify: true);
            return original.RequireCurrent();
        }

        /// <summary>
        /// The entity's <typeparamref name="T"/>, by reference, to read and change in place. It is valid until the next add or remove of a <typeparamref name="T"/> on any entity.
        /// </summary>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        /// <exception cref="InvalidOperationException"><typeparamref name="T"/> is an <see cref="IOrderKey"/>; change it with <see cref="Replace{T}"/>, which keeps its order in step.</exception>
        public ref T Ref<T>() where T : struct, IComponent {
            if (OrderKeyType<T>.IsKey)
                throw new InvalidOperationException($"'{typeof(T).Name}' orders entities, so it changes only through Replace, which moves the entity in its order.");
            Pool?.AccessChecker?.Read(ComponentType<T>.Id);
            Pool?.CheckWrite<T>();
            return ref StructSlot<T>();
        }

        /// <summary>The entity's <typeparamref name="T"/>, by read-only reference; valid until the next add or remove of a <typeparamref name="T"/> on any entity.</summary>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        public ref readonly T Read<T>() where T : struct, IComponent {
            Pool?.AccessChecker?.Read(ComponentType<T>.Id);
            return ref StructSlot<T>();
        }

        /// <summary>Swaps the entity's <typeparamref name="T"/> for <paramref name="component"/>, raising <c>Replaced</c> and moving the entity in an order its key changed.</summary>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        /// <exception cref="ArgumentException">An order keyed by <typeparamref name="T"/> already holds the new key.</exception>
        public Entity Replace<T>(in T component) where T : struct, IComponent {
            ThrowIfReleasing();
            Pool?.CheckWrite<T>();
            if (!IsEnabled || !Pool.Contains<T>(Handle.Index))
                throw new ComponentNotRegisteredException(this, $"Component '{typeof(T).Name}' is not registered");
            var original = this;
            Pool.StructStore<T>().Replace(original, component);
            return original.RequireCurrent();
        }

        /// <summary>Removes the entity's struct component <typeparamref name="T"/>.</summary>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        /// <returns>This entity for further chaining</returns>
        public Entity Remove<T>() where T : struct, IComponent {
            ThrowIfReleasing();
            var original = this;
            Pool?.CheckWrite<T>();
            if (!IsEnabled || !Pool.Contains<T>(Handle.Index))
                throw new ComponentNotRegisteredException(this, $"Component type '{typeof(T).Name}' is not registered");
            Pool.StructStore<T>().Remove(this, notify: true);
            return original.RequireCurrent();
        }

        /// <summary>Raises the store's <c>Changed</c> for the entity's <typeparamref name="T"/>, after a change made in place through <see cref="Ref{T}"/>.</summary>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        public void Dirty<T>() where T : struct, IComponent => RaiseChanged<T>(null);

        /// <summary>Raises the store's <c>Changed</c> for the entity's <typeparamref name="T"/>, naming <paramref name="field"/> as the one member that changed.</summary>
        /// <exception cref="ArgumentException"><paramref name="field"/> is null or empty.</exception>
        /// <exception cref="ComponentNotRegisteredException">The entity has no <typeparamref name="T"/>.</exception>
        public void DirtyField<T>(string field) where T : struct, IComponent {
            ArgumentException.ThrowIfNullOrEmpty(field);
            RaiseChanged<T>(field);
        }

        private void RaiseChanged<T>(string field) where T : struct, IComponent {
            Pool?.CheckWrite<T>();
            if (!IsEnabled || !Pool.Contains<T>(Handle.Index))
                throw new ComponentNotRegisteredException(this, $"Component '{typeof(T).Name}' is not registered");
            Pool.StructStore<T>().Dirty(this, field);
        }

        private ref T StructSlot<T>() where T : struct, IComponent {
            if (!IsEnabled || !Pool.Contains<T>(Handle.Index))
                throw new ComponentNotRegisteredException(this, $"Component of type '{typeof(T).Name}' was not registered");
            return ref Pool.StructStore<T>().Ref(Handle.Index);
        }

        /// <summary>
        /// Release this entity and its components. Only the slot can be reused.
        /// </summary>
        /// <param name="notify">Raise each store's <c>Removed</c> event for the released components.</param>
        public void Destroy(bool notify = false) => Pool?.Release(this, notify);

        /// <inheritdoc />
        public override string ToString() => $"Entity_{Handle}";

        private string DebuggerDisplay {
            get {
                var state = Pool switch {
                    null => "default",
                    var pool when pool.HasEntity(this) => "live listed",
                    _ => IsEnabled ? "live unlisted" : "stale"
                };
                return $"Entity (slot {Handle.Index}, generation {Handle.Generation}, {state})";
            }
        }

        private sealed class DebugView(Entity entity) {
            public Pool Pool => entity.Pool;
            public EntityHandle Handle => entity.Handle;

            public object Components {
                get {
                    if (!entity.IsEnabled) return Array.Empty<IComponent>();

                    try {
                        return entity.GetComponents();
                    }
                    catch (UndeclaredAccessException) {
                        return "Components unavailable (restricted access)";
                    }
                }
            }
        }
    }
}
