using System;
using System.Collections.Generic;
using Capsicum.Events;
using Capsicum.Interfaces;
using Capsicum.Systems;
using NUnit.Framework;

namespace Capsicum.Test {
    [TestFixture]
    public class AllocationTests {
        private const int EntityCount = 64;
        private const int Iterations = 200;

        private readonly struct Tick : ISystemContext {
            public Tick(Pool pool, EventBuffer<int> hits) {
                Pool = pool;
                Hits = hits;
            }

            public Pool Pool { get; }
            public EventBuffer<int> Hits { get; }
        }

        private sealed class EmittingSystem : ISystem<Tick> {
            public SystemDeclaration Declaration { get; } = SystemDeclaration.Create("emit", new[] {typeof(FakeComponent)}, new[] {typeof(int)});

            public int Run(in Tick context) {
                var visited = 0;
                foreach (var entity in context.Pool.Query().With<FakeComponent>()) {
                    if (entity.GetComponentOf<FakeComponent>() != null) context.Hits.TryEmit(visited);
                    visited++;
                }

                return visited;
            }
        }

        private sealed class ReadingSystem : ISystem<Tick> {
            private readonly EventReader<int> _reader;

            public ReadingSystem(EventBuffer<int> hits) {
                _reader = hits.CreateReader();
            }

            public SystemDeclaration Declaration { get; } = SystemDeclaration.Create("read", new[] {typeof(int)}, Array.Empty<Type>());

            public int Total { get; private set; }

            public int Run(in Tick context) {
                var hits = _reader.Read();
                Total += hits.Length;
                return hits.Length;
            }
        }

        private sealed class CountingObserver : ISystemObserver {
            public int Finished { get; private set; }

            public void Starting(int position, SystemDeclaration system) { }

            void ISystemObserver.Finished(int position, SystemDeclaration system, int visited) => Finished++;
        }

        private Pool _pool;
        private Entity[] _entities;
        private List<Entity> _buffer;

        [SetUp]
        public void Setup() {
            _pool = new Pool();
            _entities = new Entity[EntityCount];
            for (var i = 0; i < EntityCount; i++) {
                _entities[i] = i % 2 == 0
                    ? _pool.CreateEntity(new IComponent[] {new FakeComponent(), new OtherComponent()})
                    : _pool.CreateEntity(new IComponent[] {new FakeComponent()});
            }

            _buffer = new List<Entity>(EntityCount);
        }

        private static long AllocatedBy(Action action) {
            action();
            var before = GC.GetAllocatedBytesForCurrentThread();
            action();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        [Test]
        public void RunAllocateWriteReadAndFreeAllocateNothingOnceWarm() {
            var runs = new RunStore<int>(new RunStoreOptions(runLength: 8, capacity: EntityCount));
            var handles = new RunHandle[EntityCount];
            long sum = 0;
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    for (var i = 0; i < handles.Length; i++) {
                        runs.TryAllocate(1 + i % 8, out handles[i]);
                        var run = runs.Get(handles[i]);
                        for (var e = 0; e < run.Length; e++) run[e] = n + e;
                    }

                    foreach (var handle in handles) {
                        foreach (var value in runs.Get(handle)) sum += value;
                        runs.Free(handle);
                    }
                }
            });

            Assert.That(sum, Is.GreaterThan(0));
            Assert.That(runs.Count, Is.EqualTo(0));
            Assert.That(bytes, Is.EqualTo(0));
        }

        private struct Accept : IReadPredicate<Health>, IReadPredicate<Health, Mood> {
            public bool Match(scoped in Health value) => true;
            public bool Match(scoped in Health value, scoped in Mood other) => true;
        }

        [Test]
        public void TypedCollectionReusesCapacityWithoutAllocating() {
            foreach (var entity in _entities) entity.Add(new Health(1)).Add(new Mood());
            var buffer = new EntityBuffer(EntityCount);
            var predicate = new Accept();
            var count = 0;
            var bytes = AllocatedBy(() => {
                count = 0;
                for (var i = 0; i < Iterations; i++) {
                    _pool.Query().CollectWhere<Health, Accept>(buffer, ref predicate);
                    count += buffer.Count;
                    _pool.Query().Without<OtherComponent>().CollectWhere<Health, Accept>(buffer, ref predicate);
                    count += buffer.Count;
                    _pool.Query().Without<OtherComponent>().CollectWhere<Health, Mood, Accept>(buffer, ref predicate);
                    count += buffer.Count;
                }
            });
            Assert.That(count, Is.EqualTo(Iterations * EntityCount * 2));
            Assert.That(bytes, Is.Zero);
        }

        [Test]
        public void ComponentLookupsAllocateNothing() {
            var found = 0;
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    foreach (var entity in _entities) {
                        if (entity.HasComponent<OtherComponent>()) found++;
                        if (entity.TryGetComponent<FakeComponent>(out _)) found++;
                        if (entity.GetComponentOf<OtherComponent>() != null) found++;
                        found += entity.GetComponent<FakeComponent>() != null ? 1 : 0;
                    }
                }
            });

            Assert.That(found, Is.GreaterThan(0));
            Assert.That(bytes, Is.EqualTo(0));
        }

        [Test]
        public void QueryEnumerationAllocatesNothing() {
            var matched = 0;
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    foreach (var entity in _pool.Query().With<FakeComponent>().Without<OtherComponent>()) matched++;
                }
            });

            Assert.That(matched, Is.GreaterThan(0));
            Assert.That(bytes, Is.EqualTo(0));
        }

        [Test]
        public void CheckedCollectionReadsAndNotificationsAllocateNothingOnceWarm() {
            var buffer = new List<Entity>(EntityCount);
            foreach (var entity in _entities) entity.Add(new Health(1));
            var changes = 0;
            _pool.StructComponents<Health>().Changed += (Entity e, in Health value, string field) => changes++;

            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    _pool.QueryInto(_pool.Query().With<FakeComponent>(), buffer);
                    foreach (var target in buffer) {
                        if (!target.TryRead<Health>(out var hp)) continue;
                        target.Ref<Health>().Points = hp.Points + 1;
                        target.Dirty<Health>();
                    }
                }
            });

            Assert.That(changes, Is.EqualTo(2 * EntityCount * Iterations));
            Assert.That(bytes, Is.Zero);
        }

        [Test]
        public void MultipleStructSubscribersAllocateNothingOnceWarm() {
            var entity = _entities[0];
            var store = _pool.StructComponents<Health>();
            var calls = 0;
            for (var i = 0; i < 2; i++) {
                store.Added += (Entity e, in Health hp) => calls++;
                store.Removed += (Entity e, in Health hp) => calls++;
                store.Replaced += (Entity e, in Health old, in Health current) => calls++;
                store.Changed += (Entity e, in Health hp, string field) => calls++;
            }

            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    entity.Add(new Health(1));
                    entity.Replace(new Health(2));
                    entity.Dirty<Health>();
                    entity.Remove<Health>();
                }
            });

            // Two passes, two subscribers, five events (Replace also raises Changed).
            Assert.That(calls, Is.EqualTo(2 * 2 * 5 * Iterations));
            Assert.That(bytes, Is.Zero);
        }

        [Test]
        public void MissingOptionalReadsDoNotAllocateAStore() {
            _entities[0].TryRead<Mood>(out _);
            var entity = new Entity();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var found = entity.TryRead<Mood>(out _);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(found, Is.False);
            Assert.That(bytes, Is.Zero);
        }

        [TestCase(64)]
        [TestCase(1024)]
        public void QueryIntoWithCachedComparisonAllocatesNothing(int count) {
            var pool = new Pool();
            for (var i = 0; i < count; i++) pool.CreateEntity(new IComponent[] {new FakeComponent()});
            var buffer = new List<Entity>(count);
            Comparison<Entity> descending = static (left, right) => right.Handle.Index.CompareTo(left.Handle.Index);

            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) pool.QueryInto(pool.Query().With<FakeComponent>(), buffer, descending);
            });

            Assert.That(buffer, Has.Count.EqualTo(count));
            Assert.That(bytes, Is.Zero);
        }

        [Test]
        public void QueryIntoAReusedBufferAllocatesNothing() {
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) _pool.QueryInto(_pool.Query().With<OtherComponent>(), _buffer);
            });

            Assert.That(_buffer.Count, Is.EqualTo(EntityCount / 2));
            Assert.That(bytes, Is.EqualTo(0));
        }

        [Test]
        public void PoolEnumerationAllocatesNothing() {
            var seen = 0;
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    foreach (var entity in _pool) seen++;
                }
            });

            Assert.That(seen, Is.GreaterThan(0));
            Assert.That(bytes, Is.EqualTo(0));
        }

        private sealed class HealthAspect : IEntityAspect {
            public void Setup(Entity entity) => entity.Add(new Health(1));
        }

        [Test]
        public void SuccessfulAspectCreationAllocatesNothingOnceWarm() {
            var aspect = new HealthAspect();
            var bytes = AllocatedBy(() => {
                for (var i = 0; i < Iterations; i++) _pool.RemoveEntity(_pool.CreateEntity(aspect));
            });
            Assert.That(bytes, Is.Zero);
        }

        [Test]
        public void RecyclingEntityChurnAllocatesNothingOnceWarm() {
            const int batch = 8;
            var churned = new Entity[batch];
            var component = new FakeComponent();
            long created = 0;
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    for (var i = 0; i < batch; i++) {
                        churned[i] = _pool.CreateEntity().Add(new Health(n));
                        if (i % 2 == 0) churned[i].AddComponent(component);
                        created++;
                    }

                    foreach (var entity in churned) _pool.RecycleEntity(entity);
                }
            });

            Assert.That(created, Is.EqualTo(2 * Iterations * batch));
            Assert.That(_pool.Count, Is.EqualTo(EntityCount));
            Assert.That(bytes, Is.EqualTo(0));
        }

        [Test]
        public void ComponentChurnAllocatesNothingOnceStoresHaveGrown() {
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    foreach (var entity in _entities) {
                        var component = entity.GetComponent<FakeComponent>();
                        entity.RemoveComponent<FakeComponent>();
                        entity.AddComponent(component);
                    }
                }
            });

            Assert.That(_pool.Components<FakeComponent>().Count, Is.EqualTo(EntityCount));
            Assert.That(bytes, Is.EqualTo(0));
        }
    
        [Test]
        public void ACheckedObservedScheduleRunAllocatesNothing() {
            var checker = new SystemAccessChecker();
            _pool.AccessChecker = checker;
            var hits = new EventBuffer<int>(EntityCount) {AccessChecker = checker};
            var reader = new ReadingSystem(hits);
            var observer = new CountingObserver();
            var schedule = new SystemSchedule<Tick>(new ISystem<Tick>[] {new EmittingSystem(), reader}, observer, checker);
            var tick = new Tick(_pool, hits);

            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    schedule.Run(tick);
                    hits.Clear();
                }
            });

            Assert.That(reader.Total, Is.EqualTo(2 * Iterations * EntityCount));
            Assert.That(observer.Finished, Is.EqualTo(2 * 2 * Iterations));
            Assert.That(bytes, Is.EqualTo(0));
        }
    
        private (Pool Pool, Entity[] Entities) StructPool() {
            var pool = new Pool();
            var order = pool.OrderBy<Serial>();
            var entities = new Entity[EntityCount];
            for (var i = 0; i < EntityCount; i++) {
                entities[i] = pool.CreateEntity().Add(new Serial(EntityCount - i)).Add(new Health(i));
                if (i % 2 == 0) entities[i].Add(new Mood());
            }

            Assert.That(order.Count, Is.EqualTo(EntityCount));
            return (pool, entities);
        }

        [Test]
        public void AStructQueryWalkWithRefChangesAllocatesNothing() {
            var (pool, _) = StructPool();
            var visited = 0;
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    foreach (var entity in pool.Query().With<Health>().Without<Mood>()) {
                        entity.Ref<Health>().Points++;
                        visited++;
                    }
                }
            });

            Assert.That(visited, Is.EqualTo(2 * Iterations * EntityCount / 2));
            Assert.That(bytes, Is.EqualTo(0));
        }

        [Test]
        public void AnOrderedWalkAllocatesNothing() {
            var (pool, _) = StructPool();
            var order = pool.OrderBy<Serial>();
            long sum = 0;
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    foreach (var entity in order) sum += entity.Read<Serial>().Value;
                    foreach (var entity in order.Where(pool.Query().With<Mood>())) sum += entity.Read<Health>().Points;
                }
            });

            Assert.That(sum, Is.GreaterThan(0));
            Assert.That(bytes, Is.EqualTo(0));
        }

        [Test]
        public void StructAndOrderChurnAllocatesNothingOnceGrown() {
            var (pool, entities) = StructPool();
            var bytes = AllocatedBy(() => {
                for (var n = 0; n < Iterations; n++) {
                    foreach (var entity in entities) {
                        var serial = entity.Read<Serial>();
                        entity.Remove<Serial>();
                        entity.Add(serial);
                        entity.Replace(new Health(n));
                    }
                }
            });

            Assert.That(pool.OrderBy<Serial>().Count, Is.EqualTo(EntityCount));
            Assert.That(bytes, Is.EqualTo(0));
        }

        [Test]
        public void FillingAPresizedPoolAllocatesNoEntityObjects() {
            var pool = new Pool(EntityCount + 1);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < EntityCount; i++) pool.CreateEntity();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(pool.Count, Is.EqualTo(EntityCount));
            Assert.That(bytes, Is.Zero);
        }

        [Test]
        public void ReleasingEveryEntityAtOnceAllocatesNothing() {
            // All live at once, then all released: the free lists fill to the slot count, which a fresh pool has never held.
            long Release(out Pool pool) {
                pool = new Pool();
                var entities = new Entity[EntityCount * 4];
                for (var i = 0; i < entities.Length; i++) entities[i] = pool.CreateEntity();
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < entities.Length / 2; i++) pool.RecycleEntity(entities[i]);
                for (var i = entities.Length / 2; i < entities.Length; i++) pool.RemoveEntity(entities[i]);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            Release(out _);
            var bytes = Release(out var released);

            Assert.That(released.Count, Is.Zero);
            Assert.That(bytes, Is.EqualTo(0));
        }

        [Test]
        public void ASubscriberToEntityRemovingSeesEachEntityBeforeReleaseAndAllocatesNothing() {
            var seen = new List<int>(EntityCount);
            long Release(Pool pool) {
                var entities = new Entity[EntityCount];
                for (var i = 0; i < entities.Length; i++) entities[i] = pool.CreateEntity().AddComponent(new FakeComponent());
                seen.Clear();
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < entities.Length; i++) pool.RecycleEntity(entities[i]);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            var pool = new Pool();
            pool.EntityRemoving += entity => {
                if (entity.HasComponent<FakeComponent>()) seen.Add(entity.Handle.Index);
            };
            Release(pool);
            var bytes = Release(pool);

            Assert.That(seen, Has.Count.EqualTo(EntityCount), "the components are still there when it is raised");
            Assert.That(bytes, Is.EqualTo(0));
        }
    }
}
