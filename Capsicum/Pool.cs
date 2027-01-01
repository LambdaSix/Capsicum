using System;
using System.Collections;
using System.Collections.Generic;
using Capsicum.Events;
using Capsicum.Exceptions;
using Capsicum.Interfaces;
using Capsicum.Systems;

namespace Capsicum {
    /// <summary>
    /// Owns a set of entities and one sparse-set store per component type they use.
    /// </summary>
    /// <remarks>
    /// Released slot indices are reused first-in first-out with their generation incremented, so a stale
    /// <see cref="EntityHandle"/> never resolves to the new occupant. Only indices are recycled.
    /// A pool is not thread-safe. Removing callbacks may change other entities. Recursive release or structural
    /// changes to the departing entity throw InvalidOperationException. If a callback interrupts teardown before
    /// the slot is freed, the entity remains live for retry; components already removed stay removed.
    /// Creation throws InvalidOperationException if a callback releases the new entity before it can be returned.
    /// If a creation observer or setup throws, the incomplete entity is released without removal notifications.
    /// Changes the callback made to other entities are retained.
    /// </remarks>
    public sealed class Pool : IEnumerable<Entity> {
        private const int MinimumSlotCapacity = 4;

        private static readonly Comparison<Entity> ByHandleIndex = (left, right) => left.Handle.Index.CompareTo(right.Handle.Index);

        [Flags]
        private enum Slot : byte { Free = 0, Live = 1, Listed = 2, Releasing = 4 }

        private enum ReleaseReason { Destroy, Remove, FailedCreation }

        private readonly Queue<int> _freeIndices = new Queue<int>();
        private Slot[] _slots;
        private int[] _generations;
        private int _nextIndex;
        private ComponentStore[] _stores = Array.Empty<ComponentStore>();
        private EntityOrder[] _orders = Array.Empty<EntityOrder>();

        /// <summary>Raised after an entity is created, before any initial components are added.</summary>
        public event EventHandler<PoolChanged> OnEntityCreated;

        /// <summary>Raised before <see cref="RemoveEntity"/> releases an entity.</summary>
        public event EventHandler<PoolChanged> OnEntityRemoving;

        /// <summary>Raised before an entity's components are released, with no event object, so a steady churn of entities allocates nothing.</summary>
        public event Action<Entity> EntityRemoving;

        /// <summary>Raised after <see cref="RemoveEntity"/> has released an entity.</summary>
        public event EventHandler<PoolChanged> OnEntityRemoved;

        /// <summary>Creates a pool.</summary>
        /// <param name="capacity">Initial slot capacity; the pool grows past it as needed.</param>
        /// <param name="creationIndex">First slot index to hand out; values below 1 start at 1.</param>
        public Pool(int capacity = 16, int creationIndex = 0) {
            _nextIndex = Math.Max(1, creationIndex);
            var slots = Math.Max(MinimumSlotCapacity, Math.Max(capacity, _nextIndex + 1));
            _slots = new Slot[slots];
            _generations = new int[slots];
            _freeIndices.EnsureCapacity(slots);
        }

        /// <summary>
        /// Checks component access against the declaration of the system a <see cref="SystemSchedule{TContext}"/>
        /// is running; null, the default, checks nothing.
        /// </summary>
        public SystemAccessChecker AccessChecker { get; set; }

        /// <summary>Number of live entities enumerated by this pool.</summary>
        public int Count { get; private set; }

        internal int SlotLimit => _nextIndex;

        internal int SlotVersion { get; private set; }

        internal Entity SlotAt(int index) => new Entity(this, new EntityHandle(index, _generations[index]));

        internal bool IsListed(int index) => (_slots[index] & Slot.Listed) != 0;

        internal bool IsReleasing(int index) => (_slots[index] & Slot.Releasing) != 0;

        /// <summary>
        /// Create a new entity in this pool
        /// </summary>
        /// <param name="addToPool">False keeps the entity out of enumeration, queries and <see cref="Count"/>.</param>
        public Entity CreateEntity(bool addToPool = true) => Create(addToPool);

        /// <summary>Create a new entity in this pool with a prefilled list of components.</summary>
        public Entity CreateEntity(IEnumerable<IComponent> components, bool addToPool = true) {
            ArgumentNullException.ThrowIfNull(components);
            return Create(addToPool, components);
        }

        /// <summary>Create a new entity in this pool and let <paramref name="aspect"/> compose it.</summary>
        public Entity CreateEntity(IEntityAspect aspect, bool addToPool = true) {
            ArgumentNullException.ThrowIfNull(aspect);
            return Create(addToPool, aspect: aspect);
        }

        private Entity Create(bool addToPool, IEnumerable<IComponent> components = null, IEntityAspect aspect = null) {
            var index = _freeIndices.Count > 0 ? _freeIndices.Dequeue() : _nextIndex++;
            EnsureSlotCapacity(index);

            _slots[index] = Slot.Live;
            var entity = SlotAt(index);
            SlotVersion++;
            // Plain entities are visible to creation observers. Composed entities stay unlisted until ready.
            var composing = components != null || aspect != null;
            if (addToPool && !composing) List(index);

            try {
                if (OnEntityCreated is { } created) {
                    var args = new PoolChanged(this, entity);
                    foreach (var handler in Delegate.EnumerateInvocationList(created)) {
                        handler(this, args);
                        entity.RequireCurrent();
                    }
                }

                if (!composing) return entity;
                if (components != null) {
                    foreach (var component in components)
                        AddUntyped(entity.RequireCurrent(), component, notify: false);
                } else {
                    aspect.Setup(entity);
                }

                entity.RequireCurrent();
                if (addToPool) List(index);
                return entity;
            } catch {
                // Release checks the captured generation. A callback may already have reused the slot.
                Release(entity, notifyComponents: false, ReleaseReason.FailedCreation);
                throw;
            }
        }

        /// <summary>Release an entity this pool enumerates.</summary>
        /// <param name="notifyComponents">Raise each store's <c>Removed</c> event for the components released with it.</param>
        /// <exception cref="EntityNotInPoolException">The entity is not live and enumerated in this pool.</exception>
        public void RemoveEntity(Entity entity, bool notifyComponents = false) {
            if (!HasEntity(entity))
                throw new EntityNotInPoolException(entity, "Could not remove entity");

            Release(entity, notifyComponents, ReleaseReason.Remove);
            OnEntityRemoved?.Invoke(this, new PoolChanged(this, entity));
        }

        /// <summary>Alias for <see cref="RemoveEntity"/>. Both release only the slot for reuse.</summary>
        public void RecycleEntity(Entity entity, bool notifyComponents = false) => RemoveEntity(entity, notifyComponents);

        /// <summary>Release every entity this pool enumerates.</summary>
        public void RemoveAllEntities() {
            for (var index = 1; index < _nextIndex; index++) {
                if (IsListed(index) && !IsReleasing(index)) RemoveEntity(SlotAt(index));
            }
        }

        /// <summary>True when <paramref name="entity"/> is live and enumerated in this pool.</summary>
        public bool HasEntity(Entity entity) =>
            entity.Pool == this && IsAlive(entity.Handle) && IsListed(entity.Handle.Index);

        /// <summary>True when <paramref name="handle"/> still names a live entity of this pool.</summary>
        public bool IsAlive(EntityHandle handle) =>
            handle.Index > 0 && handle.Index < _nextIndex && _slots[handle.Index] != Slot.Free &&
            _generations[handle.Index] == handle.Generation;

        /// <summary>Resolve a handle to its live entity.</summary>
        public bool TryGetEntity(EntityHandle handle, out Entity entity) {
            var alive = IsAlive(handle);
            entity = alive ? new Entity(this, handle) : default;
            return alive;
        }

        /// <summary>Returns this pool's store for <typeparamref name="T"/>, creating it on first use.</summary>
        public ComponentStore<T> Components<T>() where T : class, IComponent {
            AccessChecker?.Read(ComponentType<T>.Id);
            return Store<T>();
        }

        internal ComponentStore<T> Store<T>() where T : class, IComponent {
            var id = ComponentType<T>.Id;
            EnsureStoreCapacity(id);
            return (ComponentStore<T>)(_stores[id] ??= new ComponentStore<T>());
        }

        /// <summary>Returns this pool's store for the struct component <typeparamref name="T"/>, creating it on first use.</summary>
        public StructComponentStore<T> StructComponents<T>() where T : struct, IComponent {
            AccessChecker?.Read(ComponentType<T>.Id);
            return StructStore<T>();
        }

        internal StructComponentStore<T> StructStore<T>() where T : struct, IComponent {
            var id = ComponentType<T>.Id;
            EnsureStoreCapacity(id);
            return (StructComponentStore<T>)(_stores[id] ??= new StructComponentStore<T>());
        }

        /// <summary>The store for <typeparamref name="T"/> of either kind, creating it on first use; a query names stores this way.</summary>
        internal bool Holds(int typeId, int index) => typeId < _stores.Length && _stores[typeId] is { } store && store.Has(index);

        internal ComponentStore AnyStore<T>() where T : IComponent {
            var id = ComponentType<T>.Id;
            EnsureStoreCapacity(id);
            return _stores[id] ??= NewStore(typeof(T));
        }

        /// <summary>
        /// The order of the entities holding the struct component <typeparamref name="T"/>, by its <see cref="IOrderKey.OrderKey"/>, created on first use and kept in step
        /// with the component from then on. Entities that already hold one when it is created are sorted into it once.
        /// </summary>
        public EntityOrder OrderBy<T>() where T : struct, IComponent, IOrderKey {
            var id = ComponentType<T>.Id;
            if (id < _orders.Length && _orders[id] is { } existing) return existing;
            if (id >= _orders.Length) Array.Resize(ref _orders, Math.Max(id + 1, _orders.Length * 2));
            var order = new EntityOrder(this, id);
            var store = StructStore<T>();
            using (order.BeginBulkLoad()) {
                for (var position = 0; position < store.Count; position++) {
                    var index = store.IndexAt(position);
                    order.Insert(index, store.Ref(index).OrderKey);
                }
            }
            store.Observe(new EntityOrderObserver<T>(order));
            return _orders[id] = order;
        }

        /// <summary>Starts a query over this pool's enumerated entities.</summary>
        public Query Query() => new Query(this);

        /// <summary>
        /// Clears <paramref name="buffer"/> and fills it with the query's matches in ascending handle index, which
        /// does not depend on store history. Reuse the buffer to keep this allocation-free.
        /// </summary>
        public void QueryInto(Query query, List<Entity> buffer) => QueryInto(query, buffer, ByHandleIndex);

        /// <summary>
        /// Clears <paramref name="buffer"/>, collects the matches and sorts them in place using
        /// <paramref name="comparison"/>. Reuse the comparison and a sufficiently large buffer to avoid allocations.
        /// </summary>
        /// <remarks>
        /// For deterministic results supply a total order with a tie-breaker. Equal items may be reordered.
        /// The comparison must not modify the buffer or make structural changes to the pool.
        /// Collected entities can become stale if released or recycled.
        /// </remarks>
        public void QueryInto(Query query, List<Entity> buffer, Comparison<Entity> comparison) {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentNullException.ThrowIfNull(comparison);
            if (query.Pool != this) throw new ArgumentException("The query belongs to another pool.", nameof(query));

            buffer.Clear();
            foreach (var entity in query) {
                buffer.Add(entity);
            }

            buffer.Sort(comparison);
        }

        /// <summary>Returns an allocation-free enumerator over the enumerated entities in handle index order.</summary>
        public Enumerator GetEnumerator() => new Enumerator(this);

        IEnumerator<Entity> IEnumerable<Entity>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>The enumerated entities of this pool.</summary>
        public IEnumerable<Entity> GetAllEntities() => this;

        internal void Release(Entity entity, bool notifyComponents) => Release(entity, notifyComponents, ReleaseReason.Destroy);

        private void Release(Entity entity, bool notifyComponents, ReleaseReason reason) {
            if (!entity.IsEnabled || entity.Pool != this) return;
            entity.ThrowIfReleasing();
            var index = entity.Handle.Index;
            _slots[index] |= Slot.Releasing;
            try {
                if (reason == ReleaseReason.Remove) {
                    EntityRemoving?.Invoke(entity);
                    OnEntityRemoving?.Invoke(this, new PoolChanged(this, entity));
                }
                // A failed creation only undoes writes already checked at insertion. They may have
                // belonged to a nested system whose access scope ended before the exception reached us.
                if (reason != ReleaseReason.FailedCreation) CheckWriteOfEach(_stores, index);
                ReleaseSlot(entity, notifyComponents, reason);
            }
            finally {
                // If a subscriber throws, the still-live slot can be released again.
                _slots[index] &= ~Slot.Releasing;
            }
        }

        private void ReleaseSlot(Entity entity, bool notifyComponents, ReleaseReason reason) {
            var index = entity.Handle.Index;
            var stores = _stores;
            for (var id = 0; id < stores.Length; id++) {
                var store = stores[id];
                if (store == null || !store.Has(index)) continue;
                if (reason == ReleaseReason.FailedCreation) store.RollbackCreation(entity);
                else store.Remove(entity, notifyComponents);
            }

            if (reason == ReleaseReason.FailedCreation) {
                // Removal can detach a component before its order key throws. Clean up by slot
                // even when the component is no longer in its store.
                foreach (var order in _orders) order?.RollbackCreation(index);
            }

            if (IsListed(index)) Count--;
            _slots[index] = Slot.Free;
            // Retire an exhausted slot rather than letting a generation wrap back to a retained identity.
            if (_generations[index] < int.MaxValue) {
                _generations[index]++;
                _freeIndices.Enqueue(index);
            }
            SlotVersion++;
        }

        internal bool TryRead<T>(int index, out T value) where T : struct, IComponent {
            var id = ComponentType<T>.Id;
            AccessChecker?.Read(id);
            var stores = _stores;
            if (id < stores.Length && stores[id] is StructComponentStore<T> store)
                return store.TryRead(index, out value);
            value = default;
            return false;
        }

        internal T Get<T>(int index) where T : class, IComponent {
            var id = ComponentType<T>.Id;
            AccessChecker?.Read(id);
            var stores = _stores;
            return id < stores.Length && stores[id] is ComponentStore<T> store ? store.Get(index) : null;
        }

        internal bool Has<T>(int index) {
            AccessChecker?.Read(ComponentType<T>.Id);
            return Contains<T>(index);
        }

        internal bool Contains<T>(int index) {
            var id = ComponentType<T>.Id;
            var stores = _stores;
            return id < stores.Length && stores[id] is { } store && store.Has(index);
        }

        internal ComponentStore[] Stores => _stores;

        internal void CheckWrite<T>() => AccessChecker?.Write(ComponentType<T>.Id);

        internal void CheckWriteOfEach(ComponentStore[] stores, int index) {
            if (AccessChecker == null) return;
            foreach (var store in stores) {
                if (store != null && store.Has(index)) AccessChecker.Write(store.TypeId);
            }
        }

        internal void AddUntyped(Entity entity, IComponent component, bool notify) {
            entity.ThrowIfReleasing();
            ArgumentNullException.ThrowIfNull(component);
            var type = component.GetType();
            var id = ComponentType.IdOf(type);
            AccessChecker?.Write(id);
            EnsureStoreCapacity(id);
            var store = _stores[id] ??= NewStore(type);
            store.AddUntyped(entity, component, notify);
        }

        private static ComponentStore NewStore(Type type) =>
            (ComponentStore)Activator.CreateInstance((type.IsValueType ? typeof(StructComponentStore<>) : typeof(ComponentStore<>)).MakeGenericType(type));

        private void List(int index) {
            if (IsListed(index)) return;
            _slots[index] |= Slot.Listed;
            Count++;
            SlotVersion++;
        }

        private void EnsureSlotCapacity(int index) {
            if (index < _slots.Length) return;
            var size = Math.Max(index + 1, _slots.Length * 2);
            Array.Resize(ref _slots, size);
            Array.Resize(ref _generations, size);
            _freeIndices.EnsureCapacity(size);
        }

        private void EnsureStoreCapacity(int id) {
            if (id >= _stores.Length) Array.Resize(ref _stores, Math.Max(id + 1, _stores.Length * 2));
        }

        /// <summary>Enumerates a pool's enumerated entities in handle index order.</summary>
        public struct Enumerator : IEnumerator<Entity> {
            private readonly Pool _pool;
            private readonly int _slotVersion;
            private int _index;

            internal Enumerator(Pool pool) {
                _pool = pool;
                _slotVersion = pool.SlotVersion;
                _index = 0;
                Current = default;
            }

            /// <inheritdoc />
            public Entity Current { get; private set; }

            object IEnumerator.Current => Current;

            /// <inheritdoc />
            public bool MoveNext() {
                if (_pool.SlotVersion != _slotVersion)
                    throw new InvalidOperationException("The pool changed during enumeration; copy its entities before creating or removing any.");

                while (++_index < _pool._nextIndex) {
                    if (_pool.IsListed(_index)) {
                        Current = _pool.SlotAt(_index);
                        return true;
                    }
                }

                Current = default;
                return false;
            }

            /// <inheritdoc />
            public void Reset() {
                _index = 0;
                Current = default;
            }

            /// <inheritdoc />
            public void Dispose() { }
        }
    }
}
