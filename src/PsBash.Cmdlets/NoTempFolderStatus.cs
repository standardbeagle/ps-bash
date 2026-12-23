using System.Diagnostics.CodeAnalysis;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Runtime.CompilerServices;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// The status of a command that needs <c>/tmp</c> or a scratch file where there is no folder for it: 1.
/// <see cref="NoTempFolderException"/> is thrown from path mapping, below every cmdlet and also from emitted text
/// (<c>BashRuntime.MapPath</c>), and PowerShell leaves <c>$LASTEXITCODE</c> alone when a statement ends with an exception:
/// <c>cat $d/x; echo $?</c> printed the message and then 0. So the status is set at the one place that throws.
/// </summary>
internal static class NoTempFolderStatus
{
    /// <summary>
    /// How often this thread failed so. A cmdlet that set 0 as it started and failed later must not put the 0 back
    /// (<see cref="BashCmdlet"/>).
    /// </summary>
    [field: ThreadStatic]
    internal static int Count { get; private set; }

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Path mapping is called from cmdlets and from emitted text: no class is always used first.")]
    internal static void Install()
    {
        // The key is a const, so this does not load PsBash.Transpiler. Added, not replaced: each loaded copy of this assembly
        // has a Count of its own.
        AppContext.SetData(ShellTmp.OnNoneKey, (Action?)AppContext.GetData(ShellTmp.OnNoneKey) + Set);
    }

    private static void Set()
    {
        Count++;
        InvokeBashPipeStageCommand.NoteStatus(1);
        if (Runspace.DefaultRunspace is null) return; // the host's own code, not a command
        try { ScriptBlock.Create("$global:LASTEXITCODE = 1").Invoke(); }
        catch (Exception ex) when (ex is InvalidOperationException or RuntimeException) { /* torn-down runspace */ }
    }
}
