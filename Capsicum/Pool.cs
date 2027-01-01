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
    /// <see cref="EntityHandle"/> never resolves to the new occupant. An <see cref="Entity"/> object released by
    /// <see cref="RemoveEntity"/> or <see cref="Entity.Destroy"/> is never reused; one released by
    /// <see cref="RecycleEntity"/> is handed out again, first-in first-out, by a later <c>CreateEntity</c>.
    /// A pool is not thread-safe. Removing callbacks may change other entities. Recursive release or structural
    /// changes to the departing entity throw InvalidOperationException. If a callback interrupts teardown before
    /// the slot is freed, the entity remains live for retry; components already removed stay removed.
    /// Creation throws InvalidOperationException if a callback releases the new entity before it can be returned.
    /// </remarks>
    public sealed class Pool : IEnumerable<Entity> {
        private const int MinimumSlotCapacity = 4;

        private static readonly Comparison<Entity> ByHandleIndex = (left, right) => left.Handle.Index.CompareTo(right.Handle.Index);

        private readonly Queue<int> _freeIndices = new Queue<int>();
        private readonly Queue<Entity> _recycled = new Queue<Entity>();
        private Entity[] _slots;
        private int[] _generations;
        private bool[] _listed;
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
            _slots = new Entity[slots];
            _generations = new int[slots];
            _listed = new bool[slots];
            EnsureFreeCapacity(slots);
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

        internal Entity SlotAt(int index) => _slots[index];

        internal bool IsListed(int index) => _listed[index];

        /// <summary>
        /// Create a new entity in this pool
        /// </summary>
        /// <param name="addToPool">False keeps the entity out of enumeration, queries and <see cref="Count"/>.</param>
        public Entity CreateEntity(bool addToPool = true) {
            var entity = _recycled.Count > 0 ? _recycled.Dequeue() : new Entity(this);
            Attach(entity, addToPool);
            return entity;
        }

        /// <summary>
        /// Create a new entity in this pool with a prefilled list of components
        /// </summary>
        public Entity CreateEntity(IEnumerable<IComponent> components, bool addToPool = true) {
            ArgumentNullException.ThrowIfNull(components);
            var entity = CreateEntity(false);
            var original = entity.Handle;
            foreach (var component in components) {
                AddUntyped(entity.RequireCurrent(original), component, notify: false);
            }

            entity.RequireCurrent(original);
            if (addToPool) List(original.Index);
            return entity;
        }

        /// <summary>Create a new entity in this pool and let <paramref name="aspect"/> compose it.</summary>
        public Entity CreateEntity(IEntityAspect aspect, bool addToPool = true) {
            ArgumentNullException.ThrowIfNull(aspect);
            var entity = CreateEntity(false);
            var original = entity.Handle;
            aspect.Setup(entity);

            entity.RequireCurrent(original);
            if (addToPool) List(original.Index);
            return entity;
        }

        /// <summary>Release an entity this pool enumerates.</summary>
        /// <param name="notifyComponents">Raise each store's <c>Removed</c> event for the components released with it.</param>
        /// <exception cref="EntityNotInPoolException">The entity is not live and enumerated in this pool.</exception>
        public void RemoveEntity(Entity entity, bool notifyComponents = false) {
            ArgumentNullException.ThrowIfNull(entity);
            if (!HasEntity(entity))
                throw new EntityNotInPoolException(entity, "Could not remove entity");

            Release(entity, notifyComponents, raiseRemoving: true);
            OnEntityRemoved?.Invoke(this, new PoolChanged(this, entity));
        }

        /// <summary>
        /// Release an entity this pool enumerates, as <see cref="RemoveEntity"/> does, and let a later
        /// <c>CreateEntity</c> reuse its object so steady creation and release allocate nothing.
        /// </summary>
        /// <remarks>
        /// Until it is reused the object reports itself released, as after <see cref="RemoveEntity"/>. Once reused it is
        /// the new entity, so any reference kept past this call acts on that entity without error. Recycle only an
        /// entity nothing else references; code that must outlive the entity keeps its <see cref="Entity.Handle"/> and
        /// checks it with <see cref="IsAlive"/> or <see cref="TryGetEntity"/>.
        /// </remarks>
        /// <param name="notifyComponents">Raise each store's <c>Removed</c> event for the components released with it.</param>
        /// <exception cref="EntityNotInPoolException">The entity is not live and enumerated in this pool.</exception>
        public void RecycleEntity(Entity entity, bool notifyComponents = false) {
            RemoveEntity(entity, notifyComponents);
            _recycled.Enqueue(entity);
        }

        /// <summary>Release every entity this pool enumerates.</summary>
        public void RemoveAllEntities() {
            for (var index = 1; index < _nextIndex; index++) {
                if (_listed[index] && !_slots[index].IsReleasing) RemoveEntity(_slots[index]);
            }
        }

        /// <summary>True when <paramref name="entity"/> is live and enumerated in this pool.</summary>
        public bool HasEntity(Entity entity) =>
            entity != null && entity.Pool == this && IsAlive(entity.Handle) && _listed[entity.Handle.Index];

        /// <summary>True when <paramref name="handle"/> still names a live entity of this pool.</summary>
        public bool IsAlive(EntityHandle handle) =>
            handle.Index > 0 && handle.Index < _nextIndex && _slots[handle.Index] != null &&
            _generations[handle.Index] == handle.Generation;

        /// <summary>Resolve a handle to its live entity.</summary>
        public bool TryGetEntity(EntityHandle handle, out Entity entity) {
            entity = IsAlive(handle) ? _slots[handle.Index] : null;
            return entity != null;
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
        public void QueryInto(Query query, List<Entity> buffer) {
            ArgumentNullException.ThrowIfNull(buffer);
            if (query.Pool != this) throw new ArgumentException("The query belongs to another pool.", nameof(query));

            buffer.Clear();
            foreach (var entity in query) {
                buffer.Add(entity);
            }

            buffer.Sort(ByHandleIndex);
        }

        /// <summary>Collect checked matches in ascending slot order for use across callbacks. Reuses the supplied buffer.</summary>
        public void QueryRefsInto(Query query, List<EntityRef> buffer) {
            ArgumentNullException.ThrowIfNull(buffer);
            if (query.Pool != this) throw new ArgumentException("The query belongs to another pool.", nameof(query));

            buffer.Clear();
            foreach (var entity in query) buffer.Add(entity.Capture());
            buffer.Sort(static (left, right) => left.Handle.Index.CompareTo(right.Handle.Index));
        }

        /// <summary>Returns an allocation-free enumerator over the enumerated entities in handle index order.</summary>
        public Enumerator GetEnumerator() => new Enumerator(this);

        IEnumerator<Entity> IEnumerable<Entity>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>The enumerated entities of this pool.</summary>
        public IEnumerable<Entity> GetAllEntities() => this;

        internal void Attach(Entity entity, bool addToPool) {
            var index = _freeIndices.Count > 0 ? _freeIndices.Dequeue() : _nextIndex++;
            EnsureSlotCapacity(index);

            entity.Handle = new EntityHandle(index, _generations[index]);
            entity.IsEnabled = true;
            _slots[index] = entity;
            SlotVersion++;
            if (addToPool) List(index);

            if (OnEntityCreated is not { } created) return;
            var original = entity.Handle;
            var args = new PoolChanged(this, entity);
            foreach (var handler in Delegate.EnumerateInvocationList(created)) {
                handler(this, args);
                entity.RequireCurrent(original);
            }
        }

        internal void Release(Entity entity, bool notifyComponents, bool raiseRemoving = false) {
            if (!entity.IsEnabled || entity.Pool != this) return;
            entity.ThrowIfReleasing();
            entity.IsReleasing = true;
            try {
                if (raiseRemoving) {
                    EntityRemoving?.Invoke(entity);
                    OnEntityRemoving?.Invoke(this, new PoolChanged(this, entity));
                }
                ReleaseSlot(entity, notifyComponents);
            }
            finally {
                // If a subscriber throws, the still-live slot can be released again.
                entity.IsReleasing = false;
            }
        }

        private void ReleaseSlot(Entity entity, bool notifyComponents) {
            var index = entity.Handle.Index;
            var stores = _stores;
            CheckWriteOfEach(stores, index);
            for (var id = 0; id < stores.Length; id++) {
                var store = stores[id];
                if (store != null && store.Has(index)) store.Remove(entity, notifyComponents);
            }

            if (_listed[index]) {
                _listed[index] = false;
                Count--;
            }

            _slots[index] = null;
            _generations[index]++;
            _freeIndices.Enqueue(index);
            SlotVersion++;
            entity.IsEnabled = false;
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
            if (_listed[index]) return;
            _listed[index] = true;
            Count++;
            SlotVersion++;
        }

        private void EnsureSlotCapacity(int index) {
            if (index < _slots.Length) return;
            var size = Math.Max(index + 1, _slots.Length * 2);
            Array.Resize(ref _slots, size);
            Array.Resize(ref _generations, size);
            Array.Resize(ref _listed, size);
            EnsureFreeCapacity(size);
        }

        // Every slot can be free at once, so sizing the free queues with the slots keeps a release from growing them.
        private void EnsureFreeCapacity(int slots) {
            _freeIndices.EnsureCapacity(slots);
            _recycled.EnsureCapacity(slots);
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
                Current = null;
            }

            /// <inheritdoc />
            public Entity Current { get; private set; }

            object IEnumerator.Current => Current;

            /// <inheritdoc />
            public bool MoveNext() {
                if (_pool.SlotVersion != _slotVersion)
                    throw new InvalidOperationException("The pool changed during enumeration; copy its entities before creating or removing any.");

                while (++_index < _pool._nextIndex) {
                    if (_pool._listed[_index]) {
                        Current = _pool._slots[_index];
                        return true;
                    }
                }

                Current = null;
                return false;
            }

            /// <inheritdoc />
            public void Reset() {
                _index = 0;
                Current = null;
            }

            /// <inheritdoc />
            public void Dispose() { }
        }
    }
}
