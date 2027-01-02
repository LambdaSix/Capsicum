# Capsicum

[![CI](https://github.com/LambdaSix/Capsicum/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/LambdaSix/Capsicum/actions/workflows/ci.yml)
![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

A small, allocation-conscious Entity Component System for .NET.

Capsicum stores each component type in its own sparse set, so component lookups, queries and iteration
allocate nothing in steady state. It's meant for game loops and simulation ticks, where garbage-collection
pauses matter.

## Table of Contents

- [Features](#features)
- [Getting Started](#getting-started)
- [Usage](#usage)
- [Design Notes](#design-notes)
- [Building and Testing](#building-and-testing)
- [Contributing](#contributing)
- [License](#license)

## Features

- **O(1) component access.** Each `Pool` keeps one sparse-set store per component type. Get, has, add and remove are array lookups.
- **Allocation-free queries.** `pool.Query().With<A>().Without<B>()` is a struct with a struct enumerator. It walks the smallest store it requires.
- **Struct components with `ref` access.** A struct component lives inline in its store; `entity.Ref<T>()` changes it in place and `entity.Read<T>()` reads it without a copy. Class and struct components mix in one entity and one query.
- **Pooled side store for variable-size data.** A `RunStore<T>` hands out runs of elements reached by a `RunHandle` kept in a struct component, read and written as a `Span<T>`, with a fixed capacity and no growth once warm.
- **Deterministic ordering when you need it.** An `EntityOrder` walks entities by a key component (a spawn serial) without sorting per walk; `Pool.QueryInto` fills a reused list sorted by entity index or a caller-supplied comparison.
- **Generational handles.** An `EntityHandle` names a slot plus the generation it was created on, so a stale handle never resolves to the slot's new occupant.
- **Safe iteration.** Adding or removing a component type a query depends on while it runs throws, instead of skipping or repeating entities.
- **Typed events.** Each component type has its own `Added`, `Removed` and `Replaced` events, with no per-entity subscriptions.
- **Ordered systems with declared access.** A `SystemSchedule` runs systems in the order you list them and reports where a reader is placed before a writer. An optional checker throws on any access a running system didn't declare.
- **Per-system observer hook** for timing, allocation and entities visited, without Capsicum reading a clock.
- **Bounded event buffers.** Same-run delivery, a fixed capacity that refuses instead of growing, and a count of events left unread.
- **Binary serialization** for components that implement `ISerializableComponent`.
- **[Optional registered serialization](Serialization.md)** for stable names, typed payloads and positional field patches.

## Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

### Installation

Capsicum isn't published to NuGet. Add it as a git submodule and reference the project:

```sh
git submodule add https://github.com/LambdaSix/Capsicum lib/Capsicum
dotnet add reference lib/Capsicum/Capsicum/Capsicum.csproj
```

## Usage

### Components

A component is any class that implements the `IComponent` marker interface:

```csharp
using Capsicum;
using Capsicum.Interfaces;

public sealed class Position : IComponent {
    public int X { get; set; }
    public int Y { get; set; }
}

public sealed class Velocity : IComponent {
    public int Dx { get; set; }
    public int Dy { get; set; }
}

public sealed class Frozen : IComponent {}
```

### Entities

```csharp
var pool = new Pool();

var player = pool.CreateEntity()
    .AddComponent(new Position { X = 1, Y = 2 })
    .AddComponent(new Velocity { Dx = 1 });

var rock = pool.CreateEntity(new IComponent[] { new Position { X = 5, Y = 5 } });

var position = player.GetComponent<Position>();             // throws if missing
var velocity = rock.GetComponentOf<Velocity>();             // null if missing
if (player.TryGetComponent<Velocity>(out var v)) { /* ... */ }
bool moving = player.HasComponent<Velocity>();

player.ReplaceComponent(new Velocity { Dx = 0, Dy = 1 });
player.RemoveComponent<Velocity>();

pool.RemoveEntity(rock);                                    // releases its slot and components
```

Lookups match the exact runtime type a component was added as, not base classes or interfaces.

### Queries

```csharp
foreach (var entity in pool.Query().With<Position>().With<Velocity>().Without<Frozen>()) {
    var p = entity.GetComponent<Position>();
    var v = entity.GetComponent<Velocity>();
    p.X += v.Dx;
    p.Y += v.Dy;
}
```

A query takes up to four `With` and four `Without` clauses. Direct enumeration follows each store's
internal order, which depends on add/remove history. If order matters, or you need to change the stores
you're querying, collect the matches first:

```csharp
private readonly List<Entity> _buffer = new();

void Tick(Pool pool) {
    pool.QueryInto(pool.Query().With<Velocity>(), _buffer);    // sorted by handle index
    foreach (var entity in _buffer)
        entity.AddComponent(new Frozen());                     // safe: not enumerating a store
}
```

Pass a cached `Comparison<Entity>` as the third argument to sort the same buffer in a custom order,
for example `pool.QueryInto(pool.Query().With<Velocity>(), _buffer, byPriority)`. For deterministic
results, break ties with a unique key. The sort is unstable. During comparison, leave the buffer and
the pool's structure unchanged. A collected entity can become stale after release or recycling.

Changing a store the running query names, or creating or releasing entities during a query with no
`With` clause, throws `InvalidOperationException`. Changing unrelated component types is allowed.

### Struct components

```csharp
public struct Health : IComponent { public int Points; }

var goblin = pool.CreateEntity().Add(new Health { Points = 30 });

goblin.Ref<Health>().Points -= 12;              // in place, no copy
int left = goblin.Read<Health>().Points;        // ref readonly
goblin.Replace(new Health { Points = 50 });     // raises Replaced
goblin.Remove<Health>();

var store = pool.StructComponents<Health>();
store.Added += (Entity e, in Health h) => Console.WriteLine($"{e} has {h.Points}");
```

A `ref` is valid until the next add or remove of that component type, which may move the store's array. Queries take
struct and class components alike: `pool.Query().With<Health>().With<Position>()`.

With a `SystemAccessChecker`, `Ref<T>` needs `T` in both the system's reads and writes, and `Read<T>` needs it in its reads.
Walking an order reads its key component, so a system that walks one declares the key too.

### Collecting identities by struct value

Use `CollectWhere` to keep only the identities that pass a struct predicate. Reuse an `EntityBuffer` per
consumer. A scan replaces its contents in direct query order and only allocates if storage needs to grow
after warmup.

```csharp
var pending = new EntityBuffer(capacity: 256);
var low = new Below(10);
pool.Query().Without<Frozen>().CollectWhere<Health, Below>(pending, ref low);

readonly struct Below(int threshold) : IReadPredicate<Health> {
    public bool Match(scoped in Health value) => value.Points < threshold;
}
```

The typed arguments add one or two required stores, just like appending `With<T>()` or `With<T>().With<U>()`.
For a pair implement `IReadPredicate<T, U>` and call `CollectWhere<T, U, TPredicate>`. The smallest required
store drives, with the first winning ties. Declare reads for all named components, including exclusions.

The predicate receives shallow snapshots for that call. Referenced objects remain shared. Replacing a
value leaves the current snapshots intact and later visits read the new values. Adding or removing a
named type during a callback invalidates the scan, including through nested operations. A failed scan
empties its buffer. Callback effects remain. Use a separate buffer for each nested scan on the caller thread.

Between ticks keep the buffer and a cursor. Before using `pending[i]`, recheck `pool.HasEntity(entity)`,
required values with `TryRead`, exclusions and the predicate. Entries keep the original pool alive until
you clear or refill the buffer. `Clear()` retains capacity.

### Run stores

A struct component can't hold an array, because copies of the struct would share it. Data whose size varies by entity,
such as a table sized by the entity's type, goes in a `RunStore<T>` instead, and the component keeps the `RunHandle`:

```csharp
public struct Cooldowns : IComponent { public RunHandle Run; }

var runs = new RunStore<int>(new RunStoreOptions(runLength: 16, capacity: 4096));

if (!runs.TryAllocate(type.SpecialCount, out var run)) return SpawnRefused.Full;   // full: nothing changed
var monster = pool.CreateEntity().Add(new Cooldowns { Run = run });

Span<int> cooldowns = runs.Get(monster.Read<Cooldowns>().Run);                      // read and write in place
cooldowns[0] = 3;

runs.Free(monster.Read<Cooldowns>().Run);                                           // on despawn; clears the run
pool.RemoveEntity(monster);
```

Every run reserves `RunLength` elements, and a run of length zero is `RunHandle.None`, which takes no slot. A new run
reads as zeroes, and freeing clears it, so a reused slot never shows an earlier owner's data. Freed slots are reused
before the store grows, so once the live count has peaked nothing allocates. A full store refuses without changing
anything; check `Available` before a change that needs several runs. A freed handle goes stale and `Get` or `Free`
on it throws. The store isn't tied to a pool, so whoever removes the owning component frees the run. Never save a
handle: save the elements with the owning component, and allocate them again on restore.

### Ordered iteration

A struct component that implements `IOrderKey` can order the entities that hold it:

```csharp
public readonly struct SpawnSerial(long value) : IComponent, IOrderKey {
    public long OrderKey { get; } = value;
}

var bySerial = pool.OrderBy<SpawnSerial>();          // one per key type, kept in step from now on
foreach (var entity in bySerial) { /* ascending serial */ }
foreach (var entity in bySerial.Where(pool.Query().With<Health>())) { /* matches, in serial order */ }

using (bySerial.BeginBulkLoad()) {                  // a restore: append unsorted, sort once at the end
    foreach (var saved in records) pool.CreateEntity().Add(new SpawnSerial(saved.Serial));
}
```

The highest key so far appends; any other add, and a `Replace` that changes the key, is placed by binary search. A
remove keeps the order of the rest. A key changes only through `Replace`: `Ref<T>` refuses a key component, since a key edited
in place would leave the order holding a stale one. Keys are unique, and a duplicate is refused before the component is stored, so
the walk is a pure function of the keys. Walking skips entities the pool doesn't list, and changing the order or the
pool's entities while walking throws.

### Handles

```csharp
EntityHandle handle = player.Handle;            // { Index, Generation }

if (pool.TryGetEntity(handle, out var live)) {
    // still the same entity
}

pool.IsAlive(handle);                           // false once the entity is released
```

An `Entity` holds its issuing pool and its original handle. Copy it directly across callbacks.
Release permanently invalidates every copy, even if the slot is reused. The pool reuses slots in FIFO
order with the generation incremented and retires a slot at the generation limit.
`RecycleEntity` is an alias for `RemoveEntity`. Use `Destroy` to release a live unlisted entity.

```csharp
var original = player;
RunCallbacks();
if (original.TryRead<Health>(out var health)) Console.WriteLine(health.Points);
```

`TryRead` makes a shallow copy. Reacquire borrowed component references after callbacks or structural
changes. Keep an `EntityHandle` for compact storage within one pool. A retained `Entity` keeps its pool
reachable, even after release. Use the application's identity translation for persistence.

#### Migrating from the class API

Rebuild all consumers, including event subscribers and serializers. This is a binary breaking change.

- Replace `EntityRef` and `Capture()` with ordinary `Entity` values and `QueryRefsInto` with `QueryInto`.
  Use `IsEnabled` to check liveness, including unlisted entities. Check pool ownership separately.
- Use `==` for identity. Reference comparisons box values. Use typed delegates and generic collections
  to avoid boxing. `Entity?` now means a nullable value type.
- Failed `TryGetEntity` and `EntityIndex.TryGet` calls return `false` and `default(Entity)`. This invalid
  sentinel also appears in zero-initialized arrays. Explicit `new Entity()` still creates a live entity
  in its own pool.
- A fluent operation throws if a callback releases its target. Optional reads then fail, and required
  component access reports a missing component.

### Entity indexes

Use an `EntityIndex<TKey>` to find live entities by application keys in one pool.

```csharp
var players = new EntityIndex<string>(pool, capacity: 64, comparer: StringComparer.OrdinalIgnoreCase);
players.Add("Ada", player);
if (players.TryGet("ada", out var current)) Console.WriteLine(current.Handle);
players.Remove("Ada"); // leaves the entity alive
```

Use `TryGet` to resolve a live entity. Use `TryGetHandle` to compare the original registration even after release.
The unordered `Keys` and `Handles` views enumerate all registrations without allocating.
Each key contributes one handle, so multiple keys can yield the same handle.
Release leaves `Count` and `ContainsKey` unchanged. Remove the key or clear the index before reusing it.
For duplicate keys, `Add` throws and `TryAdd` returns false. Both reject foreign or released entities.

### Events

```csharp
var positions = pool.Components<Position>();

positions.Added    += (entity, component) => Console.WriteLine($"{entity} placed");
positions.Removed  += (entity, component) => Console.WriteLine($"{entity} lifted");
positions.Replaced += (entity, previous, current) => Console.WriteLine($"{entity} moved");

pool.OnEntityCreated += (sender, e) => Console.WriteLine($"created {e.Entity}");
```

Components added through `CreateEntity(components)` don't raise `Added`. Releasing an entity raises
`Removed` only when you ask: `pool.RemoveEntity(entity, notifyComponents: true)`.

Directed event handlers receive an `Entity<T>`. Use `target.Read` for read-only access and `target.Comp`
for edits. Checked edits require both read and write access. Change order keys with `target.Owner.Replace`.
Each access resolves the original target, even after nested dispatch. A released target throws.
Reacquire any local component reference after adding or removing that component type on any entity.

### Aspects

An `IEntityAspect` packages a reusable composition:

```csharp
public sealed class Projectile : IEntityAspect {
    public void Setup(Entity entity) =>
        entity.AddComponent(new Position()).AddComponent(new Velocity { Dx = 4 });
}

var bullet = pool.CreateEntity(new Projectile());
```

### Systems

A system declares what it reads and writes and returns how many entities it visited. The context type is
whatever your host passes each run:

```csharp
using Capsicum.Systems;

public sealed class Movement : ISystem<GameTick> {
    public SystemDeclaration Declaration { get; } =
        SystemDeclaration.Create("movement", reads: [typeof(Position), typeof(Velocity)], writes: [typeof(Position)]);

    public int Run(in GameTick tick) {
        var visited = 0;
        foreach (var entity in tick.Pool.Query().With<Position>().With<Velocity>()) {
            var p = entity.GetComponent<Position>();
            var v = entity.GetComponent<Velocity>();
            p.X += v.Dx;
            visited++;
        }

        return visited;
    }
}

var schedule = new SystemSchedule<GameTick>([new Input(), new Movement(), new Collision()], observer);
foreach (var finding in schedule.Findings) Console.WriteLine(finding);   // e.g. a reader placed before its writer
schedule.Run(tick);
```

The schedule never reorders. `Findings` lists every system that reads a type a later system writes. A system that
updates a type in place lists it in both reads and writes, so it is reported against later writers too. Some findings
are intended (a pass that reads last run's value), so the host decides which to accept. Two systems may not share a
name, because observers key on it.

An `ISystemObserver` is called before and after each system with its position and declaration, and after with
the entities it visited. Use it for timing and allocation counts.

#### Checking declared access

```csharp
var checker = new SystemAccessChecker();
pool.AccessChecker = checker;
var schedule = new SystemSchedule<GameTick>(systems, observer, checker);
```

While a system runs, any component or event access its declaration doesn't allow throws
`UndeclaredAccessException`. Reads and writes are checked separately, so a write doesn't allow a read. Getting a
component and enumerating a query (for each type it names, even if the query was built earlier) are reads;
adding, removing or replacing one, releasing an entity, and emitting or clearing events are writes. A class component handed
out by a read can still be mutated, which the checker can't see. Access outside a running system isn't checked. A schedule run from inside a system checks the inner systems, and the
outer declaration applies again when it returns.

Code that runs in a schedule's order but isn't a system yet can be listed under `SystemDeclaration.Unchecked(name)`:
the entry names no access, adds no findings, and nothing it touches is checked, though a schedule it runs is.

### Event buffers

```csharp
using Capsicum.Events;

var deaths = new EventBuffer<Died>(capacity: 256);
var corpses = deaths.CreateReader();        // one reader per consuming system, created once

deaths.TryEmit(new Died(monster));          // false when full; the refusal is counted
foreach (ref readonly var died in corpses.Read()) { /* ... */ }

EventBufferTally tally = deaths.Clear();    // at end of run: Emitted, Unread, Refused
```

A reader sees every event emitted before it reads in the same run, so put readers after their emitters (the
schedule's findings show it when they aren't). Each reader has its own position. `Clear` empties the buffer and
reports events that at least one reader never read. With no readers, every event counts as unread. Emitting and
reading allocate nothing.

### Serialization

Components that implement `ISerializableComponent` can be written and read with the binary
`EntityWriter` and `EntityReader` in `Capsicum.Serialization.Binary`:

```csharp
byte[] data = new EntityWriter().Serialize(pool);
var restored = new EntityReader().ReadFrom(data, components => newPool.CreateEntity(components)).ToList();
```

The format names components by assembly-qualified type name. That makes it useful for tooling and tests, but
not for durable saves that must survive refactoring.

## Design Notes

| Concern | Approach |
|---|---|
| Storage | One sparse set per component type in each pool: a sparse index array, a dense component array and a dense index array. Removal swaps the last entry into the hole. |
| Type lookup | A static generic cache (`ComponentType<T>.Id`) indexes the pool's store array, with no dictionary on the hot path. |
| Identity | `EntityHandle` = slot index + generation. Index 0 is never issued. |
| Hashing | `Entity` hashes the issuing pool identity and handle for in-process use only. `EntityHandle` uses a fixed combination of index and generation, never a per-process seed. |
| Ordering | Stores iterate in insertion/removal order. `QueryInto` defaults to handle index order, as used by `Pool` enumeration. An `EntityOrder` is in key order. |
| Struct storage | A struct store keeps components in a dense `T[]`; `ref` access points into it. Class and struct stores sit side by side. |
| Systems | An explicit ordered list; declarations are validated, never used to reorder. No threading. |
| Run stores | One `T[]` of `Capacity` slots of `RunLength` elements, grown by doubling; a free stack reuses slots; a handle is slot + generation + length. |
| Events | One fixed-capacity buffer per event type, cleared by the host each run. Overflow is a counted refusal. |
| Threading | A pool isn't thread-safe. Use it from one thread, or put your own synchronisation around it. |

Component type ids are assigned in first-use order within a process, so `Entity.GetComponents()` is not
ordered consistently across runs.

## Building and Testing

```sh
dotnet restore Capsicum.sln
dotnet build Capsicum.sln --configuration Release --no-restore
dotnet test Capsicum.sln --configuration Release --no-build
```

The test suite includes allocation tests that assert zero bytes allocated (via
`GC.GetAllocatedBytesForCurrentThread`) for lookups, queries, `QueryInto`, pool enumeration and component churn.

## Contributing

1. Fork the repository and create a branch from `develop`.
2. Add tests for any behaviour you change. Hot-path changes need an allocation test.
3. Make sure `dotnet test Capsicum.sln` passes.
4. Open a pull request against `develop`.

## License

Distributed under the MIT License. See [`LICENSE`](LICENSE) for details.
