using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// What <c>Invoke-BashNative</c> and the stand-in script stepping it tell each other
/// (<see cref="PsBash.Core.Parser.PsBuild.SteppedProgram"/>): the program reads no more of its input.
/// </summary>
public sealed class SteppedProgram
{
    private Cmdlet? _cmdlet;

    /// <summary>The program ended, or closed its stdin, with input left; its output has been handed on.</summary>
    public bool StoppedReading => _cmdlet is not null;

    internal void Stopped(Cmdlet cmdlet) => _cmdlet = cmdlet;

    /// <summary>
    /// Called by the stand-in once it has passed the program's output on: ends the stepped pipeline, marks the stand-in
    /// failed when the program did, and asks the stages before it to stop, as the stand-in (the command running now).
    /// </summary>
    public void StopUpstream(SteppablePipeline stepped, EngineIntrinsics context)
    {
        ArgumentNullException.ThrowIfNull(stepped);
        ArgumentNullException.ThrowIfNull(context);
        if (_cmdlet is null) return;
        // Before the pipeline is disposed: the request is made from the cmdlet's own context.
        var stop = UpstreamStop.Create(_cmdlet);
        stepped.Dispose();
        if (context.SessionState.PSVariable.GetValue("global:LASTEXITCODE") is int status && status != 0)
            HostTerminalLookup.FailCommand(context);
        if (stop is not null) UpstreamStop.ThrowFromScript(context, stop);
    }
}
