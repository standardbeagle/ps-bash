using System.Management.Automation.Runspaces;
using System.Runtime.CompilerServices;

namespace PsBash.Cmdlets;

/// <summary>
/// Test-visible count of the children started through <see cref="ChildStdio.Start"/>, the spawn every cmdlet child
/// goes through (<see cref="BashRuntime.RunChildProcess(System.Diagnostics.ProcessStartInfo, System.TimeSpan?, string?)"/>
/// and <see cref="BashRuntime.StartChildProcessStreaming"/>, so every <c>stat</c>/<c>getent</c>/<c>id</c> fallback).
/// A test asserts that a command starts no child per entry by counting, never by timing it.
///
/// <para>Scoped so parallel tests never see each other's spawns: <see cref="Watch(Runspace)"/> counts the spawns made
/// while that runspace runs a pipeline (<see cref="Runspace.DefaultRunspace"/> on the pipeline thread), and
/// <see cref="WatchThisFlow"/> those made on the caller's own execution flow (a direct call from a test). Nothing is
/// counted, and nothing but one volatile read is paid per spawn, while no scope is open.</para>
/// </summary>
internal static class ChildSpawnCount
{
    private sealed class Counter
    {
        public int Value;
    }

    private static readonly ConditionalWeakTable<Runspace, Counter> s_byRunspace = new();
    private static readonly AsyncLocal<Counter?> s_flow = new();
    private static int s_open;

    /// <summary>Called once per child started; a no-op unless a scope is open.</summary>
    internal static void Record()
    {
        if (Volatile.Read(ref s_open) == 0) return;
        if (s_flow.Value is { } flow) Interlocked.Increment(ref flow.Value);
        if (Runspace.DefaultRunspace is { } rs && s_byRunspace.TryGetValue(rs, out var mine))
            Interlocked.Increment(ref mine.Value);
    }

    /// <summary>Count the children started by pipelines <paramref name="runspace"/> runs until the scope is disposed.</summary>
    internal static Scope Watch(Runspace runspace)
    {
        ArgumentNullException.ThrowIfNull(runspace);
        var c = new Counter();
        s_byRunspace.AddOrUpdate(runspace, c);
        Interlocked.Increment(ref s_open);
        return new Scope(c, () => s_byRunspace.Remove(runspace));
    }

    /// <summary>Count the children started on this execution flow (and the tasks it starts) until disposed.</summary>
    internal static Scope WatchThisFlow()
    {
        var c = new Counter();
        var previous = s_flow.Value;
        s_flow.Value = c;
        Interlocked.Increment(ref s_open);
        return new Scope(c, () => s_flow.Value = previous);
    }

    internal sealed class Scope : IDisposable
    {
        private readonly Counter _counter;
        private Action? _close;

        internal Scope(object counter, Action close)
        {
            _counter = (Counter)counter;
            _close = close;
        }

        /// <summary>Children started since the scope opened.</summary>
        public int Count => Volatile.Read(ref _counter.Value);

        public void Dispose()
        {
            var close = Interlocked.Exchange(ref _close, null);
            if (close is null) return;
            close();
            Interlocked.Decrement(ref s_open);
        }
    }
}
