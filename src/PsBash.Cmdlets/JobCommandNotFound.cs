using System.Management.Automation;
using PsBash.Core.Parser;

namespace PsBash.Cmdlets;

/// <summary>
/// bash's "command not found" in a job runspace (<see cref="BashJobRunspaces"/>): a background job's and a nested shell's
/// (<see cref="NestedShell"/>). The shell's own runspace has the host's handler (SdkRunspaceSetup.ps1,
/// <c>CommandNotFoundAction</c>); a job runspace had none, so a missing command there was PowerShell's terminating
/// CommandNotFoundException with no status: <c>bash -c 'nosuch'; echo $?</c> printed 0, bash 127. The same substitute as the
/// host's, without its module auto-load: the message on the redirectable error stream (<c>2&gt;/dev/null</c> silences it),
/// status 127 set first (also as the pipe stage's), a slash-named word reported as the exec error bash gives
/// (<see cref="CommandNotFoundReport"/>).
/// </summary>
internal static class JobCommandNotFound
{
    public static void Install(CommandInvocationIntrinsics invoke)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        invoke.CommandNotFoundAction = static (_, e) =>
        {
            if (e.StopSearch || string.IsNullOrEmpty(e.CommandName)) return;
            e.CommandScriptBlock = ScriptBlock.Create(Substitute(e.CommandName));
            e.StopSearch = true;
        };
    }

    /// <summary>The script that runs in place of the missing command <paramref name="commandName"/>.</summary>
    internal static string Substitute(string commandName)
    {
        // PowerShell retries a verb-less word with Get- (`ll` -> `Get-ll`): the message names the word as typed.
        var name = commandName.StartsWith("Get-", StringComparison.OrdinalIgnoreCase) ? commandName[4..] : commandName;
        var n = PsBuild.SingleQuote(name);
        // The prefix (`bash: line 1: ` under -c, `s.sh: line 5: ` in a file) is ShellDiagnostic's, as the host handler's.
        return "$__psbash_p = 'bash: '; try { $__psbash_p = [PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) } catch { }; $__psbash_m = $__psbash_p + " + n + " + ': command not found'; $__psbash_s = 127; "
            + (name.IndexOfAny(['/', '\\']) >= 0
                ? "try { $__psbash_r = [PsBash.Cmdlets.CommandNotFoundReport]::DescribeIn(" + n
                  + ", $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath); $__psbash_m = $__psbash_p + [string]$__psbash_r[0]; $__psbash_s = [int]$__psbash_r[1] } catch { }; "
                : "")
            + "$global:LASTEXITCODE = $__psbash_s; try { [PsBash.Cmdlets.InvokeBashPipeStageCommand]::NoteStatus($__psbash_s) } catch { }; "
            + "Write-Error -Message $__psbash_m -Category ObjectNotFound -TargetObject " + n + " -ErrorAction Continue";
    }
}
