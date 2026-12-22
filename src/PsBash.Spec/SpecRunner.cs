namespace PsBash.Spec;

/// <summary>Runs one script and returns what it printed. The Phase 1 implementation spawns the launcher; the in-host executor replaces it.</summary>
public interface IScriptExecutor
{
    Task<ExecResult> RunAsync(string script, TimeSpan timeout, CancellationToken cancel);
}

/// <summary>Runs the cases of a spec file and judges each against its expectation (docs/specs/spec-suite.md sections 3, 5, 6).</summary>
public static class SpecRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The hang guard of a case expected to pass: its limit is never under this, whatever its <c>## timeout</c> says, so
    /// no case fails for being slow on a loaded box. The same value as <c>PsBash.Testing.HangGuard.Limit</c> (this
    /// assembly takes no repo references; SpecRunnerHangGuardTests pins the two equal). The in-host executor re-arms it
    /// on every chunk of output, so a case is called hung only after this long with no progress.
    /// </summary>
    public static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A known gap is only checked for "still fails / now passes"; a hang must not cost its whole timeout every run.
    /// These caps are the one short limit left, and deliberately: a case that runs out of one is judged XFAIL (its
    /// output does not match), the verdict it is expected to have, so a slow box can only hide an XPASS for a run, never
    /// fail one. They are exact (not raised to <see cref="HangGuard"/>, not re-armed on output).
    /// </summary>
    public static readonly TimeSpan KnownGapTimeout = TimeSpan.FromSeconds(3);

    /// <summary>A real-launcher case may have to cold-start a host (about 2-3 s), so a known-gap cap below that only measures start-up.</summary>
    public static readonly TimeSpan RealLauncherGapTimeout = TimeSpan.FromSeconds(12);

    /// <summary>
    /// What each nested shell (<c>$SH -c ...</c>) adds to a real-launcher case's limit (on top of a limit already at
    /// least <see cref="HangGuard"/>): a nested ps-bash takes about 1 s on an idle machine and several on a loaded one.
    /// </summary>
    public static readonly TimeSpan NestedShellAllowance = TimeSpan.FromSeconds(4);

    /// <summary>The status of a case the runner had to stop.</summary>
    public const int TimedOut = 124;

    /// <summary>How many times the script starts the shell under test (<c>$SH</c> / <c>${SH}</c>).</summary>
    public static int NestedShells(string script)
    {
        int n = 0;
        for (int i = script.IndexOf('$'); i >= 0; i = script.IndexOf('$', i + 1))
        {
            var rest = script.AsSpan(i + 1);
            if (rest.StartsWith("{SH}")) n++;
            else if (rest.StartsWith("SH") && (rest.Length == 2 || !(char.IsAsciiLetterOrDigit(rest[2]) || rest[2] == '_'))) n++;
        }
        return n;
    }

    public static TimeSpan TimeoutFor(SpecCase c)
    {
        var limit = c.Timeout ?? DefaultTimeout;
        var cap = c.RealLauncher ? RealLauncherGapTimeout : KnownGapTimeout;
        // A gap whose way of failing is recorded must be let finish: cut short on a slow machine it would look changed.
        bool finishes = c.Xfail?.Now is { } now && now.TryGetValue(XfailMark.Current, out var known) && known.Status != TimedOut;
        if (c.Xfail is not null && !finishes && limit > cap) return cap;
        if (limit < HangGuard) limit = HangGuard; // a case expected to pass: only a hang guard
        return c.RealLauncher ? limit + NestedShellAllowance * NestedShells(c.Script) : limit;
    }

    public static async Task<IReadOnlyList<CaseResult>> RunAsync(
        SpecFile file, IScriptExecutor executor, int parallelism = 4, CancellationToken cancel = default,
        IScriptExecutor? launcher = null)
    {
        var results = new CaseResult[file.Cases.Count];
        using var gate = new SemaphoreSlim(Math.Max(1, parallelism));
        // Launcher cases share one daemon endpoint and each nests another launcher: run concurrently they
        // fan out across executor slots, each a cold host, and the cold starts eat the case timeouts.
        using var launcherGate = new SemaphoreSlim(1);
        // A case that names a location every case shares (CaseIsolation.UsesSharedLocation) runs alone: it takes every
        // permit, one such case at a time, so it can neither see another case's files there nor have its own taken.
        int permits = Math.Max(1, parallelism);
        using var aloneGate = new SemaphoreSlim(1);
        var tasks = file.Cases.Select(async (c, index) =>
        {
            var viaLauncher = c.RealLauncher && launcher is not null;
            bool alone = CaseIsolation.UsesSharedLocation(c.Script);
            if (viaLauncher) await launcherGate.WaitAsync(cancel);
            try
            {
            if (alone) await aloneGate.WaitAsync(cancel);
            int held = 0;
            try
            {
                for (int need = alone ? permits : 1; held < need; held++) await gate.WaitAsync(cancel);
                ExecResult actual;
                // `## real-launcher`: the case needs a whole shell process (interactive shell, own stdin), not the shared in-host runspace.
                var runner = c.RealLauncher && launcher is not null ? launcher : executor;
                try { actual = await runner.RunAsync(c.Script, TimeoutFor(c), cancel); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    actual = new ExecResult(-1, "", "runner error: " + ex.Message);
                }
                results[index] = Judge(c, actual);
            }
            finally
            {
                if (held > 0) gate.Release(held);
                if (alone) aloneGate.Release();
            }
            }
            finally { if (viaLauncher) launcherGate.Release(); }
        });
        await Task.WhenAll(tasks);
        return results;
    }

    /// <summary>
    /// The file as <paramref name="system"/> runs it: a mark for other systems is not a mark here, so the case must pass.
    /// </summary>
    public static SpecFile For(SpecFile file, string system)
        => file with { Cases = file.Cases.Select(c => c.Xfail is { } x && !x.AppliesTo(system) ? c with { Xfail = null } : c).ToList() };

    /// <summary>
    /// Null when a known gap (<see cref="Verdict.XFail"/>) fails exactly as its <c>## NOW</c> line for
    /// <paramref name="system"/> says; otherwise what is wrong and the line that records what happened. A gap that starts
    /// to fail in another way may have become a worse fault, so it is not the known one.
    /// </summary>
    public static string? UnknownFailure(CaseResult r, string system)
    {
        if (r.Verdict != Verdict.XFail || r.Actual is not { } actual) return null;
        var today = new KnownOutcome(actual.ExitCode, Portable(actual));
        if (r.Case.Xfail!.Now is { } now && now.TryGetValue(system, out var known))
        {
            if (known == today) return null;
            return $"[Changed] {r.Case.Name}: the known gap fails in another way than recorded\n  recorded: {SpecParser.NowLine([system], known)}  now:      {SpecParser.NowLine([system], today)}";
        }
        return $"[Unrecorded] {r.Case.Name}: the mark does not say what ps-bash does on {system}; if that is acceptable, add\n{SpecParser.NowLine([system], today)}";
    }

    /// <summary>A run's stdout with the paths only that run had (case, home and temp directory) replaced by their names.</summary>
    public static string Portable(ExecResult actual)
    {
        string s = Normalize(actual.Stdout);
        foreach (var (path, label) in new[]
        {
            (actual.CaseDir is { } dir ? "/private" + dir : null, "{CASE}"), // macOS: /var is a link to /private/var
            (actual.CaseDir, "{CASE}"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "{HOME}"),
            (Path.GetTempPath().TrimEnd('/', '\\'), "{TMP}"),
        })
        {
            if (path is not { Length: > 1 }) continue;
            // bash's own text for the path (C:/x) and the system's (C:\x), as either may be printed.
            s = s.Replace(path.Replace('\\', '/'), label, StringComparison.Ordinal).Replace(path, label, StringComparison.Ordinal);
        }
        return s;
    }

    /// <summary>The verdict for one case: an XFAIL that passes is XPass (an error, so the gap list only shrinks).</summary>
    public static CaseResult Judge(SpecCase c, ExecResult actual)
    {
        bool ok = Matches(c.Primary, actual) || c.Alternatives.Any(a => Matches(a, actual));
        var verdict = (ok, c.Xfail is not null) switch
        {
            (true, false) => Verdict.Pass,
            (false, false) => Verdict.Fail,
            (false, true) => Verdict.XFail,
            (true, true) => Verdict.XPass,
        };
        return new CaseResult(c, verdict, actual, Describe(c, actual));
    }

    public static bool Matches(Expectation e, ExecResult actual)
        => (e.Stdout is null || Normalize(actual.Stdout) == e.Stdout)
           && (e.Status is null || actual.ExitCode == e.Status)
           && (e.Stderr is null || NormalizeStderr(actual.Stderr) == e.Stderr);

    /// <summary>Line endings are not part of a case; the launcher's stdout may carry CR LF on Windows.</summary>
    public static string Normalize(string s) => s.Replace("\r\n", "\n");

    /// <summary>Messages carry the shell name and script line, which differ by shell and are not behaviour.</summary>
    public static string NormalizeStderr(string s)
        => System.Text.RegularExpressions.Regex.Replace(Normalize(s), @"^(?:\S*/)?(?:ps-)?bash: (?:line \d+: )?", "", System.Text.RegularExpressions.RegexOptions.Multiline);

    private static string Describe(SpecCase c, ExecResult actual)
    {
        var e = c.Primary;
        var sb = new System.Text.StringBuilder();
        sb.Append("case: ").Append(c.Name).Append('\n');
        if (e.Stdout is not null) sb.Append("expected stdout: ").Append(Show(e.Stdout)).Append("\n  actual stdout: ").Append(Show(Normalize(actual.Stdout))).Append('\n');
        if (e.Status is not null) sb.Append("expected status: ").Append(e.Status).Append(", actual: ").Append(actual.ExitCode).Append('\n');
        if (e.Stderr is not null) sb.Append("expected stderr: ").Append(Show(e.Stderr)).Append("\n  actual stderr: ").Append(Show(NormalizeStderr(actual.Stderr))).Append('\n');
        else if (actual.Stderr.Length > 0) sb.Append("stderr: ").Append(Show(actual.Stderr)).Append('\n');
        sb.Append("script:\n").Append(c.Script);
        return sb.ToString();
    }

    private static string Show(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

    /// <summary>One summary line per file: <c>name pass=N xfail=N xpass=N fail=N</c>.</summary>
    public static string Summarize(SpecFile file, IReadOnlyList<CaseResult> results)
    {
        int Count(Verdict v) => results.Count(r => r.Verdict == v);
        return $"{Path.GetFileName(file.Path)} pass={Count(Verdict.Pass)} xfail={Count(Verdict.XFail)} xpass={Count(Verdict.XPass)} fail={Count(Verdict.Fail)}";
    }
}
