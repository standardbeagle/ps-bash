using System.Management.Automation;
using System.Reflection;

namespace PsBash.Cmdlets;

/// <summary>
/// Stops the upstream pipeline from inside a streaming consumer (<c>head -n 1</c>, <c>grep -q</c>,
/// <c>grep -m N</c>) — the early-exit a real pipe gets from SIGPIPE. PowerShell's internal
/// <c>StopUpstreamCommandsException</c> is the mechanism <c>Select-Object -First N</c> uses; it is internal,
/// so it is reached via reflection. A consumer must produce all its output and set its exit code BEFORE
/// calling <see cref="Throw"/>. If the exception cannot be built the call returns and the cmdlet simply
/// ignores the rest of its input (output stays correct; only the early stop is missed).
/// </summary>
internal static class UpstreamStop
{
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2026",
        Justification = "StopUpstreamCommandsException is an internal SMA type that is " +
            "always present in the PowerShell host runspace where this cmdlet executes " +
            "(the non-AOT ps-bash-host); it is never trimmed away.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2075",
        Justification = "The SMA assembly and the resolved exception type are present at " +
            "runtime in the host; reflecting over its constructors is safe.")]
    public static void Throw(Cmdlet cmdlet)
    {
        if (Create(cmdlet) is { } ex) throw ex;
    }

    /// <summary>The request, naming the command that runs now in <paramref name="cmdlet"/>'s runspace (for code a cmdlet
    /// calls directly, that cmdlet); null when the engine's type is not found.</summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2026",
        Justification = "As Throw.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2075",
        Justification = "As Throw.")]
    public static Exception? Create(Cmdlet cmdlet)
    {
        var t = typeof(PSObject).Assembly.GetType(
            "System.Management.Automation.StopUpstreamCommandsException");
        if (t == null) return null;
        var ctor = t.GetConstructors(
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .FirstOrDefault();
        if (ctor == null) return null;
        try
        {
            return (Exception)ctor.Invoke(new object[] { cmdlet });
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// <see cref="Throw"/> for the script block running now in <paramref name="context"/>. A cmdlet's exception is noted in
    /// its pipeline by the engine, which then finds the request there; one that leaves a script block is not, and the bare
    /// request ended the whole script. So it is noted here, and the pipeline is told that it is stopping, as the engine
    /// does for a cmdlet. Returns when the engine's members are not found: the stages before it then run to their end.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2075",
        Justification = "As Throw; a missing member is null.")]
    public static void ThrowFromScript(EngineIntrinsics context, Exception stop)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var engine = context.GetType().GetField("_context", any)?.GetValue(context);
        var processor = engine?.GetType().GetProperty("CurrentCommandProcessor", any)?.GetValue(engine);
        var runtime = processor?.GetType().GetProperty("CommandRuntime", any)?.GetValue(processor);
        var pipeline = runtime?.GetType().GetProperty("PipelineProcessor", any)?.GetValue(runtime);
        var command = processor?.GetType().GetProperty("Command", any)?.GetValue(processor);
        var record = pipeline?.GetType().GetMethod("RecordFailure", any);
        if (record is null || record.GetParameters().Length != 2) return;
        record.Invoke(pipeline, [stop, command]);
        throw new PipelineStoppedException();
    }

    /// <summary>
    /// The command that raised <paramref name="ex"/> when it is an upstream stop (<see cref="Throw"/>, <c>Select-Object
    /// -First</c>); null for any other exception. The engine stops the commands BEFORE that command in the pipeline it
    /// belongs to, and completes it and the ones after.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2075",
        Justification = "StopUpstreamCommandsException and CommandProcessorBase are SMA types present in the host; " +
            "reading their non-public properties is safe.")]
    public static object? RequestedBy(Exception ex)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e.GetType().FullName != "System.Management.Automation.StopUpstreamCommandsException") continue;
            var processor = e.GetType().GetProperty("RequestingCommandProcessor", flags)?.GetValue(e);
            return processor?.GetType().GetProperty("Command", flags)?.GetValue(processor);
        }
        return null;
    }
}
