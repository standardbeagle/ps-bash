using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace PsBash.Host.Runtime;

/// <summary>What a command finds of the shell around it: a new shell for each launcher request, or the one that is there.</summary>
public sealed partial class SdkWorker
{
    /// <summary>
    /// True for a durable named session's host (set once at startup): the environment and cwd persist
    /// between commands instead of being reset to the launcher's. See <see cref="ApplyControlEnvironment"/>.
    /// </summary>
    internal static bool StatefulSession { get; set; }

    private static int s_shellVariablesSeeded;

    /// <summary>
    /// The environment, the shell's own variables and the frames, before a command runs.
    /// </summary>
    private void PrepareShell(IReadOnlyList<KeyValuePair<string, string>>? environment)
    {
        // R06: reset the process environment to the caller's block BEFORE running.
        // The environment is process-global and shared by every pooled runspace,
        // so this is only safe because the host's execution lease serialises command
        // execution in this process (see _lock's comment in SdkWorker.cs): no other command
        // is running while we swap the environment. A null block means the caller
        // does not manage the environment (in-process interactive/legacy paths) —
        // leave it untouched for back-compat.
        // A ps-bash this command spawns (nested `bash -c`, awk `"cmd" | getline`, xargs ...) finds this
        // host's execution lease taken, is told "busy" and runs on another executor slot; nothing in
        // the environment marks the nesting (docs/specs/executor-slots.md).

        // A shell whose environment is not reset per command (a stateful session, the in-process interactive shell)
        // starts once: bash's own variables are bound before its first command.
        if ((environment is null || StatefulSession) && Interlocked.Exchange(ref s_shellVariablesSeeded, 1) == 0)
        {
            PsBash.Core.ShellVariables.SeedShellStart();
            PsBash.Core.ShellTmp.Fix();
            StartShellClock();
        }
        if (environment is not null)
        {
            // A stateful session owns its environment: the launcher's block only carries PSBASH_*
            // control variables in (compact output, path mode, ...), never wipes `export`s made by an
            // earlier call or replaces PATH.
            if (StatefulSession) ApplyControlEnvironment(environment);
            else
            {
                ResetEnvironment(environment);
                // Before any line of the script: /tmp is where this caller's environment puts it, whatever the script does to TEMP.
                PsBash.Core.ShellTmp.Fix();
                ClearReadonlyNames();
                // A new shell: what the launcher handed over is what it inherited, so all of it is exported.
                PsBash.Core.ShellExports.Reset();
                // ... and bash binds its own variables (IFS, PPID, SHLVL, OPTIND, ...: one table, ShellVariables).
                PsBash.Core.ShellVariables.SeedShellStart();
                // $SECONDS counts from this shell's start, not the warm runspace's load (BashRuntime.Seconds).
                StartShellClock();
            }
            SyncHomeToEnvironment();
        }
        ResetVarFrames(_ps.Runspace);
    }

    /// <summary>
    /// A new invocation starts with nothing `readonly`. The Cmdlets assembly is not referenced by the host (it is
    /// loaded into the runspace), so the call goes through reflection and is a no-op until the assembly is loaded.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2075",
        Justification = "Best-effort lookup of a type in an assembly that is loaded into the runspace at run time; if it is trimmed away the call is a no-op.")]
    private static void ClearReadonlyNames()
    {
        try
        {
            AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "PsBash.Cmdlets")
                ?.GetType("PsBash.Cmdlets.BashShellState")
                ?.GetMethod("ClearReadonly")?.Invoke(null, null);
        }
        catch (Exception) { /* best effort: a stale readonly name only makes a later `unset` refuse */ }
    }

    /// <summary>
    /// A command starts at function depth 0 with no local/temp-binding frames (VarFrameStack), whatever an interrupted
    /// earlier command left. Same reflection route as <see cref="ClearReadonlyNames"/>; the runspace is passed because
    /// this thread is not the one the pipeline runs on.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2075",
        Justification = "Best-effort lookup of a type in an assembly that is loaded into the runspace at run time; if it is trimmed away the call is a no-op.")]
    private static void ResetVarFrames(Runspace runspace)
    {
        try
        {
            AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "PsBash.Cmdlets")
                ?.GetType("PsBash.Cmdlets.VarFrameStack")
                ?.GetMethod("ResetFor")?.Invoke(null, new object[] { runspace });
        }
        catch (Exception) { /* best effort: a stale frame only changes what a later `unset` reveals */ }
    }

    /// <summary>
    /// Stateful hosts take only the launcher's <c>PSBASH_*</c> control variables (set, never removed),
    /// minus the host-nesting markers, which the host owns.
    /// </summary>
    private static void ApplyControlEnvironment(IReadOnlyList<KeyValuePair<string, string>> environment)
    {
        foreach (var entry in environment)
        {
            if (!entry.Key.StartsWith("PSBASH_", StringComparison.Ordinal)) continue;
            // Through the shell's store: a stateful session keeps its variables, exact values included, between commands.
            PsBash.Core.ProcessScalars.Set(entry.Key, entry.Value);
        }
    }

    /// <summary>A new shell starts in this (warm) runspace: <c>$SECONDS</c> counts from now (ShellVariables.ShellStartGlobal).</summary>
    private void StartShellClock()
    {
        var variables = _ps.Runspace.SessionStateProxy.PSVariable;
        variables.Set("global:" + PsBash.Core.ShellVariables.ShellStartGlobal, DateTime.UtcNow);
        variables.Remove("global:" + PsBash.Core.ShellVariables.SecondsClockGlobal);
    }

    /// <summary>
    /// R06: replace the process environment with EXACTLY <paramref name="environment"/>.
    /// Every variable currently set that is not in the block is removed, so a var
    /// unset in the launcher reads as unset here, and every entry in the block is
    /// set to the launcher's value (empty string is set-to-empty, distinct from
    /// absent). Must be called while holding the host's execution lease — the
    /// environment is process-global and pooled runspaces share it.
    /// </summary>
    private static void ResetEnvironment(IReadOnlyList<KeyValuePair<string, string>> environment)
    {
        // R06: variable names are case-insensitive on Windows, so compare the
        // keep-set the same way the OS does. An Ordinal set makes a launcher
        // entry whose casing differs from the daemon's existing instance look
        // stale, and the sweep below then deletes the value just set.
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        // Snapshot the current environment once (already required to find stale vars), then only call the
        // setter for entries whose value actually differs (or carries an escaped-byte marker that ProcessScalars
        // must keep beside the environment). A warm host serves back-to-back commands from the same launcher
        // environment, so nearly all values match and the per-var P/Invoke round-trips disappear from the `-c`
        // critical path.
        var current = new Dictionary<string, string?>(comparer);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            if (e.Key is string name)
                current[name] = e.Value as string;
        }
        var keep = new HashSet<string>(environment.Count, comparer);
        // An exact value kept beside the environment (ProcessScalars) belongs to the previous command. The block's own
        // values go in through it: a background job's host gets the shell's scalars this way (BashStateSnapshot), and
        // `s=$'\xff'; { t=$s; ...; } &` read U+FFFD for t's value there.
        PsBash.Core.ProcessScalars.Forget();
        foreach (var entry in environment)
        {
            keep.Add(entry.Key);
            if (!current.TryGetValue(entry.Key, out var existing)
                || !string.Equals(existing, entry.Value, StringComparison.Ordinal)
                || PsBash.Core.RawBytes.ContainsMarker(entry.Value))
            {
                PsBash.Core.ProcessScalars.Set(entry.Key, entry.Value);
            }
        }

        // Remove anything not in the launcher block (vars written by an earlier
        // invocation such as `export Y=leak`, and host-only vars the launcher
        // never saw).
        foreach (var name in current.Keys)
        {
            if (!keep.Contains(name))
                Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>
    /// R06: point this runspace's <c>$HOME</c> and the FileSystem provider's <c>~</c> at the
    /// launcher's home. Both are captured when the runspace is CREATED — from the daemon's
    /// environment, not the launcher's — and the emitter maps bash <c>$HOME</c> / <c>~</c> to
    /// them, so a launcher with its own HOME (a sandboxed agent, a test) read the home of
    /// whoever started the daemon. Same source PowerShell itself uses: HOME on Unix,
    /// USERPROFILE on Windows. Call after <see cref="ResetEnvironment"/>.
    /// </summary>
    private void SyncHomeToEnvironment()
    {
        var home = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        // No HOME in the launcher's environment: bash's `~` is then the account's home folder. Never leave what the caller
        // before this one had.
        // A relative USERPROFILE names no profile folder. HOME elsewhere is bash's own variable: used as it is.
        if (string.IsNullOrEmpty(home) || OperatingSystem.IsWindows() && !Path.IsPathFullyQualified(home))
            home = PsBash.Core.Platform.AccountNames.CurrentHomeFolder();
        // An account the system does not know: no home at all, and `~` is then an error (PsBuild.Home).
        home ??= "";
        // $HOME (bash `$HOME`, `~`) holds the script-visible shell form, C:/Users/x (docs/specs/paths.md);
        // the provider's Home (PowerShell's own `~`) stays native.
        var shellHome = PsBash.Core.BashPath.ToShell(home);
        var proxy = _sdkRunspace.Runspace.SessionStateProxy;
        if (string.Equals(proxy.GetVariable("HOME") as string, shellHome, StringComparison.Ordinal)) return;

        proxy.Provider.GetOne("FileSystem").Home = home;
        // $HOME is ReadOnly+AllScope: only -Force can replace it.
        // By type, not by the module-qualified name, which makes the engine import Microsoft.PowerShell.Utility
        // when the session did not load it as a module; under load that import can fail (see PsEmitter, HOME=).
        _ps.AddCommand(new System.Management.Automation.CmdletInfo("Set-Variable", typeof(Microsoft.PowerShell.Commands.SetVariableCommand)))
            .AddParameter("Name", "HOME").AddParameter("Value", shellHome)
            .AddParameter("Option", System.Management.Automation.ScopedItemOptions.ReadOnly
                                    | System.Management.Automation.ScopedItemOptions.AllScope)
            .AddParameter("Scope", "Global").AddParameter("Force", true);
        _ps.Invoke();
        _ps.Commands.Clear();
    }
}
