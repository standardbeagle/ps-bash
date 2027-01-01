using System.Diagnostics;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// Watches the host PROCESS while a command runs on it, so that a dead host ends the exchange instead of hanging it: a
/// killed peer's socket does not reliably report a reset (Windows AF_UNIX).
/// </summary>
internal static class HostLivenessWatchdog
{
    /// <summary>
    /// Resolve the PID the host-liveness watchdog should watch for THIS exchange.
    /// Fixes the stale-PID watchdog race: <see cref="HostConnector.CachedHostPid"/> is resolved BEFORE
    /// <c>ConnectAsync</c>; if a concurrent launcher replaces the daemon (kills the
    /// cached PID, spawns a new host) between that resolution and the connect
    /// completing, the connection lands on the NEW host while the watchdog would
    /// have opened the OLD (now-dead) PID — <c>GetProcessById</c> throws almost
    /// immediately, the watchdog trips <c>hostDeadCts</c>, and the in-flight read on
    /// the perfectly-healthy new host is aborted as a false
    /// <see cref="HostExchange.HostProcessExitedException"/>.
    ///
    /// <para><see cref="Lifetime.PerInvocation"/> never races: the PID is the
    /// process WE spawned and own, so it always corresponds to the connection.</para>
    ///
    /// <para><see cref="Lifetime.Daemon"/>: the common case reuses
    /// <paramref name="cachedHostPid"/> (avoids a per-command sidecar re-read,
    /// (B) above) as long as it is STILL ALIVE at this point — <paramref name="cachedPidIsAlive"/>
    /// is a cheap in-memory <c>Process.GetProcessById</c> probe, no file I/O. A
    /// cached PID that has already exited is exactly the race signal: something
    /// replaced the daemon since it was cached, so the cache can no longer be
    /// trusted. In that case <paramref name="readFreshMetadata"/> re-reads the
    /// sidecar — taken AFTER the successful connect, so it reflects whichever host
    /// is actually serving this connection — and the resolved PID is gated on
    /// <see cref="HostOwnership.ExecutableMatches"/> against
    /// <paramref name="hostBinaryPath"/> so a recycled/foreign PID (or a
    /// mid-write/garbled sidecar) is never handed to the watchdog. Returns 0 (skip
    /// the watchdog, fall back to the idle-timeout backstop) whenever no PID can be
    /// trusted — a live command is never sacrificed to an unresolved watchdog PID.</para>
    /// </summary>
    public static int ResolveWatchdogPid(
        Lifetime lifetime,
        int ownedHostId,
        int cachedHostPid,
        Func<bool> cachedPidIsAlive,
        Func<HostMetadata?> readFreshMetadata,
        string? hostBinaryPath,
        Func<int, (bool Alive, string? ExecutablePath)> probeProcess)
    {
        if (lifetime == Lifetime.PerInvocation)
            return ownedHostId;

        if (cachedHostPid > 0 && cachedPidIsAlive())
            return cachedHostPid;

        // Cached PID is gone (or was never cached) — re-resolve from a fresh
        // sidecar read taken post-connect, then gate on the executable actually
        // matching the host binary before trusting it.
        var fresh = readFreshMetadata();
        if (fresh is null || fresh.Pid <= 0) return 0;

        var (alive, exe) = probeProcess(fresh.Pid);
        if (!alive) return 0;
        if (!string.IsNullOrEmpty(hostBinaryPath) && !HostOwnership.ExecutableMatches(exe, hostBinaryPath))
            return 0; // PID recycled to (or sidecar mid-write named) an unrelated process

        return fresh.Pid;
    }

    /// <summary>
    /// The PID-reuse gate applied right where the watchdog opens its process
    /// handle (see <see cref="Start"/>): a resolved PID —
    /// however it was resolved — can still be recycled by the OS in the window
    /// between resolution and this handle-open. When <paramref name="hostBinaryPath"/>
    /// is unset there is nothing to gate against (treat as a match). Otherwise
    /// delegate to <see cref="HostOwnership.ExecutableMatches"/>, which already
    /// treats an unreadable running-executable path (permission denied / 32-64
    /// bridge) as a match so a platform quirk never disables the watchdog.
    /// Extracted as a pure seam so the branch is unit-testable without a real
    /// process handle.
    /// </summary>
    public static bool ShouldWatchProcess(string? runningExecutablePath, string? hostBinaryPath)
    {
        if (string.IsNullOrEmpty(hostBinaryPath)) return true;
        return HostOwnership.ExecutableMatches(runningExecutablePath, hostBinaryPath);
    }

    /// <summary>
    /// Trips <paramref name="hostDeadCts"/> when the host process
    /// <paramref name="pid"/> exits, so a dead host aborts the pending read
    /// instead of hanging it (the Windows AF_UNIX killed-peer gap). EVENT-DRIVEN
    /// (D): opens the process handle once and awaits <see cref="Process.WaitForExitAsync"/>
    /// rather than polling <c>GetProcessById</c> every 150 ms. That removes the
    /// poll loop's per-iteration handle-open + <c>Task.Delay</c> allocation churn
    /// (GC + syscall pressure when many launchers run concurrently) AND detects
    /// host death immediately instead of up to 150 ms late. Bounded by
    /// <paramref name="stop"/>, which the exchange cancels on completion.
    /// Best-effort: any failure leaves the timeout backstops intact.
    ///
    /// <para>PID-reuse gate: <see cref="ResolveWatchdogPid"/> already gates its
    /// OWN fresh-sidecar-read path against <see cref="HostOwnership.ExecutableMatches"/>,
    /// but the cached-PID fast path (and the plain <see cref="Lifetime.PerInvocation"/>
    /// PID) reach here unverified, and — regardless of path — a resolved PID can
    /// still be recycled by the OS in the window between <see cref="ResolveWatchdogPid"/>
    /// returning and THIS handle-open. Re-verify the executable right here, at the
    /// point the handle is actually opened, before trusting
    /// <see cref="Process.WaitForExitAsync"/> on it — watching a foreign process
    /// would silently disable dead-host detection for the whole exchange instead
    /// of erroring loudly.</para>
    /// </summary>
    public static Task Start(
        int pid, string? hostBinaryPath, CancellationTokenSource hostDeadCts, CancellationToken stop,
        IpcWorker.HostObservation? observation = null)
        => Task.Run(async () =>
        {
            Process? proc = null;
            bool attached = false;
            try
            {
                proc = Process.GetProcessById(pid);
                if (proc.HasExited) { observation?.RecordExit(proc); try { hostDeadCts.Cancel(); } catch { } return; }

                string? exe = null;
                try { exe = proc.MainModule?.FileName; }
                catch { /* permission denied / 32-64 bridge; leave exe null (treated as match) */ }
                if (!ShouldWatchProcess(exe, hostBinaryPath))
                {
                    // Foreign process at this PID — skip the watchdog for
                    // this exchange rather than watch the wrong process; the
                    // idle-timeout backstop still applies.
                    return;
                }

                // Our host: the observation owns the handle from here (disposed with it), so the
                // diagnosis can read the exit code even if the reset outruns this watchdog.
                if (observation is not null) { observation.Attach(proc); attached = true; }
                await proc.WaitForExitAsync(stop).ConfigureAwait(false);
                // Returned without cancellation ⇒ the host PROCESS exited. The handle is still
                // open, so its exit code is readable (Windows; a non-child on Unix has none).
                observation?.RecordExit(proc);
                try { hostDeadCts.Cancel(); } catch { }
            }
            catch (OperationCanceledException) { /* exchange finished — normal stop */ }
            // No such process / already exited / no handle ⇒ host is gone.
            catch (ArgumentException) { observation?.RecordExit(null); try { hostDeadCts.Cancel(); } catch { } }
            catch (InvalidOperationException) { observation?.RecordExit(null); try { hostDeadCts.Cancel(); } catch { } }
            catch { /* never let the watchdog throw into the void */ }
            finally { if (!attached) proc?.Dispose(); }
        }, CancellationToken.None);

    /// <summary>
    /// True while process <paramref name="pid"/> is running. A gone PID (or a
    /// recycled one we can no longer open) reads as not-alive; when we cannot
    /// tell, we err toward alive so the watchdog never forces a false retry on a
    /// healthy host.
    /// </summary>
    public static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }        // no such process
        catch (InvalidOperationException) { return false; } // exited / no handle
        catch { return true; }                               // unsure ⇒ don't force a retry
    }
}
