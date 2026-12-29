#nullable enable
namespace Capsicum.Systems;

/// <summary>
/// Debug check that holds the running system to its declaration. Attach one instance to the schedule and to every
/// <see cref="Pool"/> and <see cref="Events.EventBuffer{T}"/> its systems use.
/// </summary>
/// <remarks>
/// Access outside a running system, or while an <see cref="SystemDeclaration.Unchecked"/> entry runs, is not checked. A schedule run from inside a system is checked against the inner
/// system's declaration, and the outer one applies again when it returns. With class components a read hands out a mutable instance, so a
/// write through it is only seen as a read; adding, removing and replacing components, releasing entities and emitting
/// events are seen as writes.
/// </remarks>
public sealed class SystemAccessChecker {
    private SystemDeclaration? _running;

    internal Scope Enter(SystemDeclaration? system) {
        // A handler without a declaration inherits the caller's checks. Unchecked explicitly suspends them.
        if (system is null) return default;
        var outer = _running;
        _running = system.IsChecked ? system : null;
        return new Scope(this, outer);
    }

    internal readonly struct Scope(SystemAccessChecker? checker, SystemDeclaration? outer) : System.IDisposable {
        public void Dispose() {
            if (checker is not null) checker._running = outer;
        }
    }

    internal void Read(int typeId) {
        if (_running is { } system && !system.MayRead(typeId))
            throw new UndeclaredAccessException(system, ComponentType.TypeOf(typeId), write: false);
    }

    internal void Write(int typeId) {
        if (_running is { } system && !system.MayWrite(typeId))
            throw new UndeclaredAccessException(system, ComponentType.TypeOf(typeId), write: true);
    }
}
