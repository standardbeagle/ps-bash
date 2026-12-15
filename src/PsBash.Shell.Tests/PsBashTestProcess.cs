using System.Diagnostics;
using PsBash.Core.Runtime.Ipc;

namespace PsBash.Shell.Tests;

internal static class PsBashTestProcess
{
    public static ProcessStartInfo Create(
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string?>? env = null,
        bool isolatedIpc = true,
        string? ipcEndpoint = null)
    {
        var binary = InteractiveShellHarness.FindPsBashBinary()
            ?? throw new InvalidOperationException("ps-bash binary not found");

        var psi = new ProcessStartInfo
        {
            FileName = binary,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        ClearAmbientSettings(psi);
        if (workingDirectory is not null)
            psi.WorkingDirectory = workingDirectory;

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        if (env is not null)
        {
            foreach (var (key, value) in env)
                psi.Environment[key] = value;
        }
        if (env is null || !(env.ContainsKey("PSBASH_INSIDE_HOST") || env.ContainsKey("PSBASH_NEST_DEPTH")))
            ClearInheritedNesting(psi);

        // Warnings about the runner's own settings (a long TMPDIR) are not under test, and would mark the real home.
        SetUnlessCallerDid(psi, env, PsBash.Core.SystemWarnings.DisableVariable, "1");

        // Host lifetime. The launcher default is a shared daemon that idles for 600 s,
        // so every test endpoint left a dev-build host alive after the run, holding
        // memory and locking the bin DLLs for the next build.
        if (ipcEndpoint is not null)
        {
            // A class-shared endpoint stays a warm daemon across that class's
            // tests, then exits shortly after the last one instead of lingering.
            psi.Environment[IpcTransportFactory.EndpointEnvVar] = ipcEndpoint;
            SetUnlessCallerDid(psi, env, "PSBASH_HOST_IDLE_SECS", SharedHostIdleSecs);
        }
        else if (isolatedIpc)
        {
            // A single-use endpoint never benefits from a daemon: a private host
            // that dies with its launcher is the same isolation with no survivor.
            SetUnlessCallerDid(psi, env, "PSBASH_PER_INVOCATION", "1");
        }

        return psi;
    }

    /// <summary>
    /// Idle window for a class-shared test daemon: long enough to stay warm between
    /// that class's back-to-back tests, short enough not to outlive the suite.
    /// </summary>
    private const string SharedHostIdleSecs = "30";

    private static void SetUnlessCallerDid(
        ProcessStartInfo psi, IReadOnlyDictionary<string, string?>? env, string key, string value)
    {
        if (env is null || !env.ContainsKey(key))
            psi.Environment[key] = value;
    }

    // Harness knobs (timeouts, oracle mode, tman slots) are inputs to the run, not ambient shell state.
    private static readonly string[] HarnessPrefixes = ["PSBASH_TEST_", "PSBASH_ORACLE_", "PSBASH_TMAN_"];

    /// <summary>
    /// The launcher under test must not inherit the launching shell's ps-bash settings. A suite run from a
    /// shell with compact output on, a named session, or a pinned endpoint otherwise changes every result
    /// (115 end-to-end tests failed with <c>PSBASH_COMPACT_OUTPUT=1</c>). A test that needs a setting passes
    /// it through <c>env</c>, which is applied after this.
    /// </summary>
    public static void ClearAmbientSettings(ProcessStartInfo psi)
    {
        foreach (var name in psi.Environment.Keys.ToArray())
        {
            if (!name.StartsWith("PSBASH_", StringComparison.OrdinalIgnoreCase)) continue;
            if (HarnessPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            psi.Environment.Remove(name);
        }
    }

    /// <summary>
    /// Start the launcher top-level, as on CI. A suite run from inside a ps-bash command (tman
    /// from an OLDER installed ps-bash) inherits PSBASH_INSIDE_HOST / PSBASH_NEST_DEPTH. The current launcher
    /// ignores them (executor slots replaced nested hosts); they are cleared so the child env is canonical.
    /// </summary>
    public static void ClearInheritedNesting(ProcessStartInfo psi)
    {
        psi.Environment["PSBASH_INSIDE_HOST"] = null;
        psi.Environment["PSBASH_NEST_DEPTH"] = null;
    }

    public static string CreateEndpoint()
        => "unix:" + Path.Combine(Path.GetTempPath(), "ps-bash", "test-" + Guid.NewGuid().ToString("N") + ".sock");
}
