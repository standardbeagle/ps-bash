using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PsBash.Core;
using PsBash.Core.Parser;

namespace PsBash.Cmdlets;

/// <summary>
/// A program named by its path (<c>./prog</c>, <c>bin/prog</c>, <c>/x\y/prog</c>) whose path PowerShell's command lookup
/// would misread: relative, while the shell is in a folder PowerShell's location could not enter
/// (<see cref="SessionDirectory.Ahead"/>), or holding a <c>\</c> it folds to <c>/</c>. PowerShell answers such a name with
/// the program of the same name in the folder <c>cd</c> left, so ps-bash finds and starts it itself.
/// </summary>
internal static class ProgramPaths
{
    /// <summary>The file <paramref name="name"/> means when PowerShell would look elsewhere; null when its lookup is right.</summary>
    public static string? Own(SessionState session, string? name)
        => !string.IsNullOrEmpty(name) && name.Contains('/') && ProviderPaths.Misreads(session, name)
            ? ProviderPaths.Unresolved(session, name) : null;

    /// <summary>
    /// The script that runs in place of <paramref name="own"/> when the OS cannot start it as it is: bash's message for a
    /// missing file or a folder, else <see cref="ProgramFile"/>'s stand-in; null when it starts as it is.
    /// </summary>
    public static string? StandIn(string own, string shown)
    {
        if (Directory.Exists(own)) return Refusal(shown + ": Is a directory", 126);
        // Asked first: ProgramFile takes a file whose mode it cannot read, a missing one too, for one that runs.
        if (!File.Exists(own)) return Refusal(shown + ": No such file or directory", 127);
        return ProgramFile.Plan(own)?.StandInScript(ProgramFile.Shown(shown, own));
    }

    private static string Refusal(string message, int status)
        => PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote(message)) + "; $global:LASTEXITCODE = " + status;

    /// <summary>
    /// From here on ps-bash starts this foreground session's programs, in the folder the shell is in: PowerShell starts one
    /// in its own location and looks <c>./prog</c> up there. A job runspace has its hooks from its opening.
    /// </summary>
    /// <param name="executionContext">The session's <c>$ExecutionContext</c>.</param>
    public static void TakeOver(object? executionContext)
    {
        if (Engine(executionContext) is not { } engine) return;
        HostTerminalLookup.Install(engine.InvokeCommand, engine.SessionState);
        Install(engine);
    }

    /// <summary>The lookup hook for such names and the watch on the location, for a job runspace:
    /// <see cref="JobProgramLookup"/> starts the rest.</summary>
    public static void Install(object? executionContext)
    {
        if (Engine(executionContext) is { } engine) Install(engine);
    }

    // Before the lookup, not after as the others: after it, a name PowerShell does not find has gone to "command not found".
    // Whatever hook is there runs first (the host's GetVerbFallbackGuard).
    private static void Install(EngineIntrinsics engine)
    {
        if (OperatingSystem.IsWindows()) return;
        SessionDirectory.WatchLocation(engine.InvokeCommand);
        var previous = engine.InvokeCommand.PreCommandLookupAction;
        if (previous?.Target is Hook) return;
        engine.InvokeCommand.PreCommandLookupAction = new Hook(previous, engine.SessionState).Run;
    }

    private static EngineIntrinsics? Engine(object? value)
        => (value is PSObject wrapped ? wrapped.BaseObject : value) as EngineIntrinsics;

    // The session is kept: a lookup names none, and the runspace's own proxy throws while a pipeline runs.
    private sealed class Hook(EventHandler<CommandLookupEventArgs>? previous, SessionState session)
    {
        public void Run(object? sender, CommandLookupEventArgs e)
        {
            previous?.Invoke(sender, e);
            // Every lookup comes here. In a folder PowerShell can enter, its own answer stands.
            if (e.CommandScriptBlock is not null || !SessionDirectory.MayBeAhead) return;
            Answer(e);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void Answer(CommandLookupEventArgs e)
        {
            if (CommandLookupRaw.Active || Own(session, e.CommandName) is not { } own) return;
            e.CommandScriptBlock = ScriptBlock.Create(StandIn(own, e.CommandName)
                ?? (ScalarOverlay.CurrentJob is null ? PsBuild.NativeProgramStandIn(own) : JobProgramLookup.StandIn(own)));
        }
    }
}
