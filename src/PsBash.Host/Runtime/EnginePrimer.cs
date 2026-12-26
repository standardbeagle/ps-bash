using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PsBash.Host.Server;

namespace PsBash.Host.Runtime;

/// <summary>
/// A cold host's first runspace pays PowerShell's one-time start twice over on the way to the first command: opening
/// a runspace, and compiling and running its first script (the compiler, the binder, the script scanner). Those costs
/// are per process, not per runspace: a host's third runspace built in ~30 ms what its first took ~0.5 s for. The
/// primer pays them on a thread of its own, in an empty runspace, while the first pooled runspace builds the session
/// state (<see cref="RunspaceTemplate"/>), which needs none of them. Measured on Windows, 4 cores: first command
/// 1045 → 899 ms; on one core no change (docs/specs/host-lifecycle-contract.md "Cold start").
/// <para>
/// It changes nothing a command sees: a constant script in a runspace that is disposed at once. The process execution
/// policy is already pinned (<see cref="SdkRunspace.PinProcessExecutionPolicy"/>) before it opens, and the script is
/// scanned like any other. Where the computer's script policy keeps ps-bash from running, it runs nothing.
/// </para>
/// </summary>
internal static class EnginePrimer
{
    internal const string Script = "param($a) foreach ($i in 1..2) { $a = \"$a$i\" }; if ($a -is [string]) { $a.Length }";

    /// <summary>Run <see cref="Prime"/> on a background thread; never throws.</summary>
    public static void Start()
    {
        var thread = new Thread(static () => Prime()) { IsBackground = true, Name = "ps-bash engine primer" };
        thread.Start();
    }

    /// <summary>Open an empty runspace and run <see cref="Script"/> in it. True when the script ran cleanly.</summary>
    internal static bool Prime()
    {
        try
        {
            StartupTrace.Mark("primer begin");
            var iss = InitialSessionState.Create();
            SdkRunspace.RemoveForeignAliases(iss); // none in an empty state; every builder strips them (PowerShellAliasGuardTests)
            using var runspace = PsBash.Cmdlets.ScriptPolicy.CreateScriptRunspace(iss);
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;
            var result = ps.AddScript(Script).AddArgument("x").Invoke();
            StartupTrace.Mark("primer done");
            return !ps.HadErrors && result.Count == 1 && result[0]?.BaseObject is int n && n == 3;
        }
        catch (Exception ex)
        {
            // Best effort: the first runspace then pays these costs itself, as it did before.
            StartupTrace.Mark("primer failed " + ex.GetType().Name);
            return false;
        }
    }
}
