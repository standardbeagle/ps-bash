using System.Diagnostics;

namespace PsBash.Differential.Tests.Oracle;

/// <summary>
/// Identifies the kind of bash available on the current host.
/// </summary>
public enum BashHostKind
{
    /// <summary>No bash found.</summary>
    None,

    /// <summary>Native bash found on PATH or via BASH env var.</summary>
    Native,

    /// <summary>Bash available via wsl.exe on Windows.</summary>
    Wsl,
}

/// <summary>
/// Describes an available bash interpreter.
/// </summary>
/// <param name="Kind">The source of this bash host.</param>
/// <param name="Path">
/// Executable path for <see cref="BashHostKind.Native"/>;
/// "wsl.exe" for <see cref="BashHostKind.Wsl"/>;
/// null for <see cref="BashHostKind.None"/>.
/// </param>
/// <param name="Version">Version string from <c>bash --version</c>; empty when unavailable.</param>
/// <param name="Locale">Locale string from <c>locale</c>; empty when unavailable.</param>
public sealed record BashHost(
    BashHostKind Kind,
    string? Path,
    string Version,
    string Locale)
{
    /// <summary>Singleton representing no bash.</summary>
    public static readonly BashHost None = new(BashHostKind.None, null, string.Empty, string.Empty);

    /// <summary>True when bash is available (Kind != None).</summary>
    public bool IsAvailable => Kind != BashHostKind.None;
}

/// <summary>
/// Probes the current host for a usable bash interpreter.
///
/// Probe order:
///   1. BASH environment variable (explicit override).
///   2. bash / bash.exe on PATH.
///   3. wsl.exe -e bash (Windows only).
///
/// Returns <see cref="BashHost.None"/> when nothing is found.
/// </summary>
public static class BashLocator
{
    // Started eagerly on class load so WSL has maximum warm-up time before
    // the first test calls Find(). All callers share this single probe task.
    private static Task<BashHost> _probeTask = Task.Run(Probe);

    /// <summary>
    /// Returns the best available bash host, probing once and caching the result.
    /// Thread-safe.
    /// </summary>
    public static BashHost Find() => _probeTask.GetAwaiter().GetResult();

    /// <summary>
    /// Resets the cached result. Intended for tests that need to re-probe
    /// after modifying environment variables.
    /// </summary>
    internal static void ResetCache() => _probeTask = Task.Run(Probe);

    private static BashHost Probe()
    {
        // 1. BASH env var override
        var envBash = Environment.GetEnvironmentVariable("BASH");
        if (!string.IsNullOrEmpty(envBash) && File.Exists(envBash))
        {
            var (version, locale) = QueryBash(envBash, "-c");
            if (!string.IsNullOrEmpty(version))
                return new BashHost(BashHostKind.Native, envBash, version, locale);
        }

        // 2. bash on PATH
        var pathBash = FindOnPath(OperatingSystem.IsWindows() ? "bash.exe" : "bash");
        if (pathBash is not null)
        {
            var (version, locale) = QueryBash(pathBash, "-c");
            if (!string.IsNullOrEmpty(version))
                return new BashHost(BashHostKind.Native, pathBash, version, locale);
        }

        // 3. wsl.exe -e bash (Windows only)
        // Check existence synchronously (instant), then fire a background warmup
        // so WSL is already initialized before the first oracle test runs.
        if (OperatingSystem.IsWindows())
        {
            var wslExe = FindOnPath("wsl.exe") ?? @"C:\Windows\System32\wsl.exe";
            if (File.Exists(wslExe))
            {
                // Warmup: boot WSL VM without blocking Find(). Tests pay cold-start
                // only if they start before the warmup completes (~5-8s on first run).
                _ = Task.Run(() => WarmupWsl(wslExe));
                // Resolve the REAL bash version (e.g. "5.2.21(1)-release"), not a
                // "wsl" placeholder — oracle cassettes embed this so a bash-version
                // bump produces a visible diff and forces a re-record. Falls back to
                // "wsl" if the query fails (does not block host availability).
                var (wslVersion, wslLocale) = QueryWslBash(wslExe);
                return new BashHost(
                    BashHostKind.Wsl,
                    "wsl.exe",
                    string.IsNullOrEmpty(wslVersion) ? "wsl" : wslVersion,
                    wslLocale);
            }
        }

        return BashHost.None;
    }

    private static void WarmupWsl(string wslExe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = wslExe,
                RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
                RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("exit 0");
            using var proc = Process.Start(psi);
            proc?.WaitForExit(15000);
        }
        catch { }
    }

    private static string? FindOnPath(string executable)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(System.IO.Path.PathSeparator))
        {
            if (string.IsNullOrEmpty(dir)) continue;
            var candidate = System.IO.Path.Combine(dir, executable);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// Runs <c>bash -c 'echo $BASH_VERSION; locale'</c> (or the WSL equivalent)
    /// and returns (version, locale). Returns ("", "") on failure or when the
    /// process does not exit within 3 seconds.
    /// </summary>
    private static (string Version, string Locale) QueryBash(string executable, string firstArg)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
                RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
            };
            // Use a single -c invocation that emits BASH_VERSION on line 1 and
            // LANG (locale summary) on line 2 — avoids needing the `locale` command.
            psi.ArgumentList.Add(firstArg);
            psi.ArgumentList.Add("echo $BASH_VERSION; echo ${LANG:-}");

            using var proc = Process.Start(psi);
            if (proc is null) return (string.Empty, string.Empty);

            try
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                proc.StandardError.BaseStream.CopyToAsync(Stream.Null);

                if (!proc.WaitForExit(3000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return (string.Empty, string.Empty);
                }

                var output = stdoutTask.GetAwaiter().GetResult();
                var lines = output.Split('\n', StringSplitOptions.None);
                var version = lines.Length > 0 ? lines[0].Trim('\r').Trim() : string.Empty;
                var locale = lines.Length > 1 ? lines[1].Trim('\r').Trim() : string.Empty;

                // Bash version strings start with digits; reject if empty or clearly wrong.
                if (string.IsNullOrEmpty(version) || !char.IsDigit(version[0]))
                    return (string.Empty, string.Empty);

                return (version, locale);
            }
            finally
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>
    /// Runs <c>wsl.exe -e bash -c 'echo $BASH_VERSION; echo ${LANG:-}'</c> and
    /// returns (version, locale). Returns ("", "") on failure or a 5 s timeout.
    /// Separate from <see cref="QueryBash"/> because WSL needs the
    /// <c>-e bash -c</c> argument shape, not a bare <c>-c</c>.
    /// </summary>
    private static (string Version, string Locale) QueryWslBash(string wslExe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = wslExe,
                RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
                RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("echo $BASH_VERSION; echo ${LANG:-}");

            using var proc = Process.Start(psi);
            if (proc is null) return (string.Empty, string.Empty);

            try
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                proc.StandardError.BaseStream.CopyToAsync(Stream.Null);

                if (!proc.WaitForExit(5000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return (string.Empty, string.Empty);
                }

                var output = stdoutTask.GetAwaiter().GetResult();
                var lines = output.Split('\n', StringSplitOptions.None);
                var version = lines.Length > 0 ? lines[0].Trim('\r').Trim() : string.Empty;
                var locale = lines.Length > 1 ? lines[1].Trim('\r').Trim() : string.Empty;

                if (string.IsNullOrEmpty(version) || !char.IsDigit(version[0]))
                    return (string.Empty, string.Empty);

                return (version, locale);
            }
            finally
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>
    /// What the oracle bash runs: it closes descriptors 3..9 and execs <c>bash -c SCRIPT</c> (argv0 <c>bash</c>, so
    /// <c>$0</c>, <c>SHLVL</c>, <c>$LINENO</c> and the <c>bash: line N:</c> prefix are a plain <c>bash -c</c>'s). The
    /// script is the wrapper's <c>$0</c>, passed as its own argument: never spliced into the wrapper's text.
    /// <para>A row whose fd 5 or 7 is "not open" depends on what the oracle inherited: <c>wsl.exe</c> on the s24u gate
    /// host handed bash an open fd 7, so <c>{ true &gt;&amp;7; } 2&gt;/dev/null</c> recorded "open". ps-bash never starts
    /// with a descriptor above 2 (its table is empty), so neither does the oracle. Guard:
    /// <c>BashLocatorTests.BuildPsi_InheritedDescriptorAbove2_IsClosedBeforeTheScriptRuns</c>.</para>
    /// </summary>
    internal const string CloseInheritedDescriptors =
        "exec 3>&- 4>&- 5>&- 6>&- 7>&- 8>&- 9>&-; exec -a bash \"$BASH\" -c \"$0\"";

    /// <summary>
    /// Builds a <see cref="ProcessStartInfo"/> configured to run a bash script
    /// using the given <paramref name="host"/>. Returns null for Kind=None. The script runs with no descriptor above 2
    /// open (<see cref="CloseInheritedDescriptors"/>).
    /// </summary>
    /// <summary>The native launcher: re-exec the same bash (<c>$0</c>) as <c>bash -c "$1"</c> with argv[0] "bash".</summary>
    internal const string NativeArgv0Bash = "exec -a bash \"$0\" -c \"$1\"";

    public static ProcessStartInfo? BuildPsi(BashHost host, string script)
    {
        if (!host.IsAvailable) return null;

        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };

        if (host.Kind == BashHostKind.Wsl)
        {
            psi.FileName = host.Path!;
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(CloseInheritedDescriptors);
            psi.ArgumentList.Add(script);
        }
        else
        {
            // bash names itself by argv[0] in its messages ("/usr/bin/bash: line 1: ..."); started by path it would
            // print the path, where wsl.exe -e bash (and every recorded cassette, and ps-bash) prints "bash:".
            // exec -a gives the script's bash argv[0] "bash", so $0 and the message prefix match on every host.
            if (OperatingSystem.IsLinux())
            {
                // .NET ignores SIGPIPE and its children inherit that: `yes | head -1` then prints "Broken pipe", which
                // no terminal shows. env gives bash the default back. (Through wsl.exe the default is there already.)
                psi.FileName = "env";
                psi.ArgumentList.Add("--default-signal=PIPE");
                psi.ArgumentList.Add(host.Path!);
            }
            else
            {
                psi.FileName = host.Path!;
            }

            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(CloseInheritedDescriptors);
            psi.ArgumentList.Add(script);
        }

        return psi;
    }
}
