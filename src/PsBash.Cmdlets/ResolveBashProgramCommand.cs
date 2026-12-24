using System.Management.Automation;
using PsBash.Core.Parser;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>&amp; (Resolve-BashProgram COMMAND $splat...) @splat</c>: what to call for COMMAND with arguments known only at run
/// time. COMMAND itself, unless it is a program and PowerShell would rewrite one of the arguments
/// (<see cref="ProgramArguments"/>): then the stand-in that starts it through <c>Invoke-BashNative</c>, the one the
/// command-lookup hook uses. The emitter writes it for a program's splatted operands.
/// </summary>
[Cmdlet(VerbsDiagnostic.Resolve, "BashProgram")]
[OutputType(typeof(object))]
public sealed class ResolveBashProgramCommand : BashCmdlet
{
    [Parameter(Mandatory = true, Position = 0)]
    [AllowNull]
    [AllowEmptyString]
    public object? Command { get; set; }

    [Parameter(Position = 1, ValueFromRemainingArguments = true)]
    [AllowNull]
    [AllowEmptyString]
    [AllowEmptyCollection]
    public object?[]? Arguments { get; set; }

    protected override void EndProcessing() => WriteObject(Target());

    private object? Target()
    {
        var command = Command is PSObject pso ? pso.BaseObject : Command;
        if (command is not string { Length: > 0 } name) return Command;
        if (!ProgramArguments.Rewritten(this, InvokeBashNativeCommand.FlattenArguments(Arguments))) return Command;
        // One that cannot be started as it is stays a word: the lookup hook answers it (ProgramPaths).
        if (ProgramPaths.Own(SessionState, name) is { } own)
            return ProgramPaths.StandIn(own, name) is null ? ScriptBlock.Create(PsBuild.NativeProgramStandIn(own)) : Command;
        CommandInfo? info;
        try { info = PsBash.Core.CommandLookupRaw.Run(() => InvokeCommand.GetCommand(name, CommandTypes.All)); }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex)) { return Command; }
        return info is ApplicationInfo app && PsBash.Core.ProgramFile.Plan(app.Path) is null
            ? ScriptBlock.Create(PsBuild.NativeProgramStandIn(app.Path))
            : Command;
    }
}
