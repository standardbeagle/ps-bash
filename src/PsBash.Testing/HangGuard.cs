namespace PsBash.Testing;

/// <summary>
/// The one bound a test may put on a wait that should end: a HANG GUARD. It exists only so a hang fails one test
/// instead of blocking the run, never to judge speed, so it is far above anything load can cause (a run that is merely
/// slow on a busy box never gets near it). A test that wants to know "did X happen before Y" synchronises on an event,
/// a gate or a count instead; a test that wants "it took at least N" checks the delay that was requested.
/// <para>Every test project uses this value (no per-test seconds): a wait that needs a different one is either testing
/// speed (make it deterministic) or not a hang guard.</para>
/// </summary>
public static class HangGuard
{
    /// <summary>How long a wait that should end may take before the test calls it a hang.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    /// <summary>Same as <see cref="Limit"/>, in milliseconds, for APIs that take an int.</summary>
    public static int LimitMs => (int)Limit.TotalMilliseconds;

    /// <summary>
    /// Same as <see cref="Limit"/>, in whole seconds, for a script's <c>timeout N</c> that ends a hang. Differential
    /// oracle scripts carry it, and a cassette is keyed by its script: changing <see cref="Limit"/> re-keys those
    /// cassettes (derive them from the old ones; bash's answer does not depend on a timeout that never fires).
    /// </summary>
    public static int Seconds => (int)Limit.TotalSeconds;

    /// <summary>Spins until <paramref name="condition"/> holds; false only when it never did within <see cref="Limit"/>.</summary>
    public static bool SpinUntil(Func<bool> condition) => SpinWait.SpinUntil(condition, Limit);

    /// <summary>
    /// Waits for <paramref name="condition"/>, but calls it a hang only when <paramref name="progress"/> (a counter that
    /// grows while work is being done: bytes read, records produced, CPU time) has not moved for <see cref="Limit"/>.
    /// A slow run keeps moving it; a stuck one does not.
    /// </summary>
    public static bool WaitWithProgress(Func<bool> condition, Func<long> progress)
    {
        var last = progress();
        var quietSince = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            var now = progress();
            if (now != last) { last = now; quietSince.Restart(); }
            else if (quietSince.Elapsed > Limit) return condition();
            Thread.Sleep(10);
        }
        return true;
    }
}
