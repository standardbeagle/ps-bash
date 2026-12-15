namespace PsBash.Host.Server;

/// <summary>
/// <c>PSBASH_TRACE_STARTUP=1</c>: the host's cold-start phases, each a host-log line
/// <c>startup PHASE t=Nms tid=T</c>, N counted from this process's start. A daemon's stderr is detached, so the log is
/// the one place these lines reach. Off (the default) this costs one cached environment read.
/// </summary>
internal static class StartupTrace
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("PSBASH_TRACE_STARTUP") == "1";

    private static readonly DateTime ProcessStart = Enabled
        ? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()
        : default;

    private static int _firstCommandSeen;

    internal static void Mark(string phase)
    {
        if (!Enabled) return;
        HostLog.Write($"startup {phase} t={(DateTime.UtcNow - ProcessStart).TotalMilliseconds:F0}ms tid={Environment.CurrentManagedThreadId}");
    }

    /// <summary>Marks <paramref name="phase"/> until the first command has finished.</summary>
    internal static void MarkFirstCommand(string phase)
    {
        if (Enabled && Volatile.Read(ref _firstCommandSeen) == 0) Mark(phase);
    }

    /// <summary>The first command finished: later commands are not part of the start.</summary>
    internal static void FirstCommandDone()
    {
        if (Enabled && Interlocked.Exchange(ref _firstCommandSeen, 1) == 0) Mark("first-command-done");
    }
}
