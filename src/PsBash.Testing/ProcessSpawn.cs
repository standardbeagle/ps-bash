using System.Diagnostics;

namespace PsBash.Testing;

/// <summary>
/// The single, unified process-spawn primitive for every test suite
/// (REFACTOR-3). Replaces the four near-duplicate spawn loops that previously
/// lived in ProcessRunHelper, ModeRunner, and BashOracleFixture.
///
/// RELIABILITY CONTRACT (the reason this is consolidated — QA rubric
/// Directive 13, "process spawn without timeout + kill-tree" is a known-bad):
///
///   1. stdout/stderr are drained with ReadToEndAsync started BEFORE
///      WaitForExitAsync — never block on WaitForExit while a full pipe
///      buffer wedges the child.
///   2. stdin is written (if any) then ALWAYS closed, even if the write
///      throws — a child blocked on stdin EOF must be released.
///   3. The whole wait is bounded by a CancellationTokenSource timeout.
///   4. On timeout: partial stdout/stderr are collected (bounded 5 s each),
///      then SpawnTimeoutException is thrown carrying that partial output.
///   5. Kill(entireProcessTree: true) runs in a finally block so a hung
///      child never orphans its process tree — fires even when the await is
///      cancelled or an exception unwinds.
///   6. The drain that follows a NORMAL exit is bounded too (see
///      <see cref="DrainGrace"/>). ReadToEndAsync completes on pipe EOF, not on
///      child exit, so a surviving GRANDCHILD holding the write end blocks it
///      forever — past the timeout, which has already been satisfied. That is
///      the "test harness hangs after another suite" failure mode: a persisted
///      ps-bash-host that inherited the launcher's stdout keeps the pipe open
///      after the launcher exits.
///
/// Every behaviour knob a suite needs (timeout, env, stdin) is a parameter
/// here; suites do not re-implement the loop.
/// </summary>
public static class ProcessSpawn
{
    /// <summary>
    /// How long to wait for stdout/stderr EOF AFTER the child has already exited.
    /// The child's own writes are flushed into the pipe by the time it exits, so
    /// this only ever waits on some OTHER process holding the write handle —
    /// generous is fine, unbounded is not. Override with
    /// <c>PSBASH_TEST_DRAIN_GRACE_SEC</c>.
    /// </summary>
    private static readonly System.Text.Encoding Utf8NoBom = new System.Text.UTF8Encoding(false);

    internal static TimeSpan DrainGrace =>
        int.TryParse(Environment.GetEnvironmentVariable("PSBASH_TEST_DRAIN_GRACE_SEC"), out var s) && s > 0
            ? TimeSpan.FromSeconds(s)
            : HangGuard.Limit;

    /// <summary>
    /// Builds a <see cref="ProcessStartInfo"/> for <paramref name="executable"/>
    /// with the standard redirection flags already set, then appends
    /// <paramref name="arguments"/> via <see cref="ProcessStartInfo.ArgumentList"/>
    /// (no shell quoting pitfalls).
    /// </summary>
    public static ProcessStartInfo BuildPsi(string executable, params string[] arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            StandardInputEncoding = Utf8NoBom,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);
        return psi;
    }

    /// <summary>
    /// Runs <paramref name="executable"/> with <paramref name="arguments"/> and
    /// captures all output. Convenience overload that builds the PSI for you.
    /// </summary>
    public static Task<SpawnResult> RunAsync(
        string executable,
        string[] arguments,
        TimeSpan timeout,
        string? stdinContent = null,
        IReadOnlyDictionary<string, string>? env = null,
        bool canonicalizeEnv = false,
        TimeSpan? drainGrace = null,
        bool strictTimeout = false)
        => RunAsync(BuildPsi(executable, arguments), timeout, stdinContent, env, canonicalizeEnv, drainGrace, strictTimeout);

    /// <summary>
    /// Runs a process from a pre-built <see cref="ProcessStartInfo"/> and
    /// captures stdout, stderr, exit code, and wall time.
    /// </summary>
    /// <param name="psi">
    /// The start info. Redirection flags are forced on; the caller's
    /// FileName/ArgumentList/Environment are respected.
    /// </param>
    /// <param name="timeout">Hard cap on the run. On expiry the process tree is killed.</param>
    /// <param name="stdinContent">Optional stdin payload. stdin is always closed after.</param>
    /// <param name="env">
    /// Extra environment variables applied on top of the inherited (or, with
    /// <paramref name="canonicalizeEnv"/>, cleared) environment.
    /// </param>
    /// <param name="canonicalizeEnv">
    /// When true, the inherited environment block is cleared before
    /// <paramref name="env"/> is applied, so the child runs with a known,
    /// reproducible environment (no leakage from the test host's shell).
    /// When false (default), <paramref name="env"/> is layered on top of the
    /// inherited environment — matching the historical per-suite behaviour.
    /// </param>
    /// <param name="drainGrace">
    /// Overrides <see cref="DrainGrace"/> for this call — how long to wait for pipe
    /// EOF after the child has already exited. A parameter (not just the env var) so a
    /// test can drive the stalled-drain path without mutating process-global state that
    /// parallel tests would race on.
    /// </param>
    /// <param name="strictTimeout">
    /// Only for a test of this timeout itself: <paramref name="timeout"/> exactly, not floored at the hang guard and not
    /// extended while the machine is starved. Every other caller gets a hang guard.
    /// </param>
    /// <exception cref="SpawnTimeoutException">
    /// Thrown when the process does not exit within <paramref name="timeout"/>.
    /// </exception>
    /// <exception cref="SpawnDrainTimeoutException">
    /// Thrown when the process exits but its output pipes never reach EOF — a
    /// surviving grandchild is holding the write end.
    /// </exception>
    public static async Task<SpawnResult> RunAsync(
        ProcessStartInfo psi,
        TimeSpan timeout,
        string? stdinContent = null,
        IReadOnlyDictionary<string, string>? env = null,
        bool canonicalizeEnv = false,
        TimeSpan? drainGrace = null,
        bool strictTimeout = false)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        psi.UseShellExecute = false;
        // The child's text is UTF-8 (ps-bash and bash both write it). Unset, .NET on Windows decodes with the test
        // host's CONSOLE code page: under a 437 console `é` read back as `├⌐` and a correct run failed, so results
        // depended on the machine (AssociativeArrayTests.Order_NonAsciiKeys failed here, passed on the fleet host).
        psi.StandardOutputEncoding ??= Utf8NoBom;
        psi.StandardErrorEncoding ??= Utf8NoBom;
        psi.StandardInputEncoding ??= Utf8NoBom;

        if (canonicalizeEnv)
            psi.Environment.Clear();

        if (env is not null)
            foreach (var (k, v) in env)
                psi.Environment[k] = v;

        var stopwatch = Stopwatch.StartNew();
        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process: {psi.FileName}");

        // Drain both pipes concurrently, started BEFORE WaitForExit so a full
        // pipe buffer can never wedge the child.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            // Write stdin then ALWAYS close it — a child blocked on stdin EOF
            // must be released even if the write itself throws.
            try
            {
                if (stdinContent is not null)
                    await process.StandardInput.WriteAsync(stdinContent);
            }
            finally
            {
                process.StandardInput.Close();
            }

            // `timeout` is only a hang guard: never under HangGuard.Limit, whatever a caller asked for, so no run
            // fails for being slow (a caller's "30 s" predates the rule and named a healthy run's length). Past it the
            // wait still goes on while the machine is starved (ContentionProbe).
            if (!strictTimeout && timeout < HangGuard.Limit) timeout = HangGuard.Limit;
            if (!await ContentionProbe.WaitForExitAsync(process, timeout, extendWhenStarved: !strictTimeout))
            {
                // Kill first so the drain tasks can complete, then collect
                // whatever partial output made it through (bounded so a wedged
                // pipe does not hang the timeout path too).
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch { /* already exited or access denied */ }

                var partialStdout = string.Empty;
                var partialStderr = string.Empty;
                try { partialStdout = await stdoutTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                try { partialStderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

                throw new SpawnTimeoutException(
                    psi.FileName,
                    string.Join(" ", psi.ArgumentList),
                    timeout,
                    partialStdout,
                    partialStderr);
            }

            stopwatch.Stop();

            // The child has exited, so its own output is already in the pipe. A
            // drain that STILL does not see EOF means another process inherited
            // the write end and outlived it. Bound the wait and say so, rather
            // than hanging the whole test run with no diagnostic.
            var grace = drainGrace ?? DrainGrace;
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(grace);
            }
            catch (TimeoutException)
            {
                throw new SpawnDrainTimeoutException(
                    psi.FileName,
                    string.Join(" ", psi.ArgumentList),
                    process.ExitCode,
                    grace);
            }

            return new SpawnResult(
                process.ExitCode, await stdoutTask, await stderrTask, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { /* already exited */ }
            process.Dispose();
        }
    }
}
