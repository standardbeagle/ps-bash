using System.Diagnostics;
using System.Net.Sockets;
using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;

namespace PsBash.Shell;

internal static class HostCommands
{
    public static bool IsHostCommand(string[] args)
        => args.Length >= 1 && args[0] == "host";

    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        if (args.Length < 2)
        {
            PrintUsage();
            return 2;
        }

        var compactOutput = IsCompactOutput(args);
        return args[1] switch
        {
            "status" => await StatusAsync(compactOutput, ct).ConfigureAwait(false),
            "start" or "warm" => await StartAsync(ct).ConfigureAwait(false),
            "shutdown" => await ShutdownAsync(ParseDeadline(args.AsSpan(2)), waitForExit: true, ct).ConfigureAwait(false),
            "restart" => await RestartAsync(ParseDeadline(args.AsSpan(2)), ct).ConfigureAwait(false),
            "gc" => GcOrphans(ParseGcFlags(args.AsSpan(2))),
            "list" or "ls" => ListHosts(),
            "drain" => await DrainAsync(args.AsSpan(2).ToArray(), ct).ConfigureAwait(false),
            "-h" or "--help" or "help" => Help(),
            _ => Unknown(args[1]),
        };
    }

    private static async Task<int> StatusAsync(bool compactOutput, CancellationToken ct)
    {
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint();
        var meta = HostMetadata.TryRead(scheme, endpoint);

        var (exitCode, lines) = await SendControlRequestAsync(new Mode.Health(), ct).ConfigureAwait(false);
        foreach (var line in BuildStatusLines(scheme, endpoint, meta, exitCode, lines, compactOutput))
            Console.WriteLine(line);
        foreach (var (_, warning) in StartupWarnings.Active()) Console.Error.WriteLine(warning);
        return exitCode == 0 ? 0 : 1;
    }

    internal static IReadOnlyList<string> BuildStatusLines(
        string scheme,
        string endpoint,
        HostMetadata? meta,
        int? exitCode,
        IReadOnlyList<string> healthLines,
        bool compactOutput)
    {
        if (compactOutput)
        {
            var status = exitCode is null
                ? "stopped"
                : exitCode == 0 ? "running" : $"starting-or-unhealthy exit={exitCode}";
            var metaText = meta is null
                ? "metadata=absent"
                : $"metadata=present pid={meta.Pid} protocol={meta.ProtocolVersion} build={meta.BuildIdentity} owner={meta.Owner} startedAt={meta.StartedAt:O}";
            var healthText = healthLines.Count == 0
                ? ""
                : " health=\"" + string.Join(" | ", healthLines.Select(OneLine)) + "\"";
            return [$"ps-bash-host status: {status} endpoint={scheme}:{endpoint} {metaText}{healthText}"];
        }

        var result = new List<string> { $"endpoint: {scheme}:{endpoint}" };
        if (meta is null)
        {
            result.Add("metadata: absent");
        }
        else
        {
            result.Add("metadata: present");
            result.Add($"pid: {meta.Pid}");
            result.Add($"executable: {meta.ExecutablePath}");
            result.Add($"protocol: {meta.ProtocolVersion}");
            result.Add($"build: {meta.BuildIdentity}");
            result.Add($"owner: {meta.Owner}");
            result.Add($"startedAt: {meta.StartedAt:O}");
        }

        if (exitCode is null)
        {
            result.Add("status: stopped");
            return result;
        }

        result.AddRange(healthLines);
        result.Add(exitCode == 0 ? "status: running" : $"status: starting-or-unhealthy exit={exitCode}");
        return result;
    }

    private static async Task<int> ShutdownAsync(int deadlineMs, bool waitForExit, CancellationToken ct)
    {
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint();
        var meta = HostMetadata.TryRead(scheme, endpoint);
        var (exitCode, lines) = await SendControlRequestAsync(new Mode.Shutdown(deadlineMs), ct).ConfigureAwait(false);

        if (exitCode is null)
        {
            HostMetadata.Remove(scheme, endpoint);
            IpcTransportFactory.RetireEndpoint(scheme, endpoint);
            Console.WriteLine("ps-bash-host already stopped");
            return 0;
        }

        foreach (var line in lines) Console.WriteLine(line);
        if (exitCode != 0) return exitCode.Value;

        if (waitForExit)
            await WaitUntilStoppedAsync(meta, deadlineMs, ct).ConfigureAwait(false);

        HostMetadata.Remove(scheme, endpoint);
        IpcTransportFactory.RetireEndpoint(scheme, endpoint);
        return 0;
    }

    /// <summary>
    /// Enumerates running ps-bash-host processes and kills those whose parent
    /// launcher process is dead. Belt-and-suspenders cleanup for cases where
    /// (a) the launcher crashed before its <see cref="IpcWorker"/> DisposeAsync
    /// ran AND the host's ParentDeathWatcher poll has not yet fired, or
    /// (b) the Windows Job Object KillOnJobClose did not propagate
    /// (e.g. host was started outside a launcher's job).
    ///
    /// With <c>--force</c>, kills ALL ps-bash-host processes regardless of
    /// parent liveness. Without flags, only orphans (dead parent) are killed.
    /// </summary>
    /// <remarks>
    /// We identify orphan-vs-live by the host's OS-recorded parent PID, not by
    /// parsing <c>--launcher-pid</c> from argv. The launcher spawn path makes
    /// the launcher the host's direct parent, so the OS PPID is authoritative
    /// and avoids per-platform command-line parsing.
    /// </remarks>
    /// <summary>A host younger than this may not have written its sidecar yet (it writes it once it listens).</summary>
    internal static readonly TimeSpan GcMinAge = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether <c>host gc</c> stops a ps-bash-host. A shared daemon has no live parent by design (it outlives the
    /// launcher that started it), so a dead parent alone is not an orphan: a host is one only when no sidecar names
    /// it, nothing that started it is alive (an interactive host has no sidecar but a live launcher), and it is past
    /// start-up. <c>--force</c> stops every host.
    /// </summary>
    internal static bool ShouldGc(bool force, bool registered, bool parentAlive, TimeSpan age)
        => force || (!registered && !parentAlive && age >= GcMinAge);

    // ps-bash host list: every ps-bash-host on the machine, with what it serves and its memory.
    internal static int ListHosts()
    {
        var byPid = RegisteredHosts();
        long totalBytes = 0;
        int count = 0;
        var rows = new List<(DateTime Start, string Line)>();
        foreach (var p in Process.GetProcessesByName("ps-bash-host"))
        {
            try
            {
                var start = p.StartTime;
                long ws = p.WorkingSet64;
                totalBytes += ws;
                count++;
                string role = byPid.TryGetValue(p.Id, out var meta)
                    ? (meta.Stateful ? "session" : IpcTransportFactory.IsSlotEndpoint(meta.Endpoint) ? "slot" : "main")
                    : "unregistered";
                string endpoint = meta is null ? "-" : Path.GetFileName(meta.Endpoint);
                rows.Add((start, $"{p.Id,7}  {role,-12} {ws / (1024 * 1024),6} MB  {FormatAge(DateTime.Now - start),8}  {endpoint}"));
            }
            catch (Exception) { /* exited during enumeration */ }
            finally { p.Dispose(); }
        }
        Console.WriteLine("    PID  ROLE           MEMORY       AGE  ENDPOINT");
        foreach (var row in rows.OrderBy(static r => r.Start)) Console.WriteLine(row.Line);
        Console.WriteLine($"{count} host(s), {totalBytes / (1024 * 1024)} MB working set");
        return 0;
    }

    internal static string FormatAge(TimeSpan age)
        => age.TotalHours >= 1 ? $"{(int)age.TotalHours}h{age.Minutes:00}m"
            : age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes}m{age.Seconds:00}s"
            : $"{Math.Max(0, (int)age.TotalSeconds)}s";

    private static Dictionary<int, HostMetadata> RegisteredHosts()
    {
        var byPid = new Dictionary<int, HostMetadata>();
        foreach (var meta in HostMetadata.ReadAll(IpcTransportFactory.SocketDirectory()))
            byPid[meta.Pid] = meta;
        return byPid;
    }

    internal static int GcOrphans(GcFlags flags)
    {
        int killed = 0;
        int kept = 0;
        int errors = 0;
        var registered = RegisteredHosts();
        foreach (var p in Process.GetProcessesByName("ps-bash-host"))
        {
            try
            {
                int ppid = JobObjectWatchdog.GetParentProcessIdByPid(p.Id);
                bool parentAlive = ppid > 0 && ProcessExists(ppid);
                bool shouldKill = ShouldGc(flags.Force, registered.ContainsKey(p.Id), parentAlive, DateTime.Now - p.StartTime);

                if (flags.DryRun)
                {
                    var verdict = shouldKill ? "would-kill" : "live";
                    Console.WriteLine($"{verdict}: ps-bash-host pid={p.Id} ppid={ppid}");
                    if (shouldKill) killed++; else kept++;
                    continue;
                }

                if (shouldKill)
                {
                    try { p.Kill(entireProcessTree: true); killed++; }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"gc: failed to kill pid {p.Id}: {ex.Message}");
                        errors++;
                    }
                }
                else
                {
                    kept++;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"gc: error inspecting pid {p.Id}: {ex.Message}");
                errors++;
            }
            finally { p.Dispose(); }
        }
        var action = flags.DryRun ? "would-kill" : "killed";
        Console.WriteLine($"gc: {action}={killed} kept={kept} errors={errors}");
        return errors == 0 ? 0 : 1;
    }

    private static bool ProcessExists(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool IsCompactOutput(string[] args)
    {
        if (args.Contains("--no-compact-output", StringComparer.Ordinal))
            return false;
        if (args.Contains("--compact-output", StringComparer.Ordinal)
            || args.Contains("--caveman", StringComparer.Ordinal)
            || args.Contains("--wenyan", StringComparer.Ordinal))
            return true;
        var value = Environment.GetEnvironmentVariable("PSBASH_COMPACT_OUTPUT")?.Trim();
        return value is not null
            && (value.Equals("1", StringComparison.OrdinalIgnoreCase)
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || value.Equals("on", StringComparison.OrdinalIgnoreCase));
    }

    private static string OneLine(string value)
        => value.Replace("\r", " ").Replace("\n", " ").Trim();

    internal readonly record struct GcFlags(bool Force, bool DryRun);

    private static GcFlags ParseGcFlags(ReadOnlySpan<string> args)
    {
        bool force = false;
        bool dryRun = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--force": case "-f": force = true; break;
                case "--dry-run": case "-n": dryRun = true; break;
            }
        }
        return new GcFlags(force, dryRun);
    }

    // Warm-load the shared daemon: spawn it (and warm its runspace pool) if no
    // healthy host is already answering the canonical endpoint, otherwise reuse
    // the running one. Returns once the host is health-ready, so the NEXT `-c`
    // invocation reuses a hot host instead of paying the ~2 s cold start. Idempotent
    // — safe to run at shell login / session start. Unlike `restart`, it does NOT
    // retire a healthy running host.
    private static async Task<int> StartAsync(CancellationToken ct)
    {
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint();
        var existing = await SendControlRequestAsync(new Mode.Health(), ct).ConfigureAwait(false);
        if (existing.ExitCode == 0)
        {
            Console.WriteLine("ps-bash-host already warm");
            return 0;
        }

        var hostBinary = ResolveHostBinary()
            ?? throw new HostUnavailableException(
                "ps-bash-host binary not found. Set PSBASH_HOST=<path> or install alongside ps-bash.");

        // Lifetime.Daemon: spawn-if-absent on the canonical endpoint and LEAVE the
        // host running (do not kill on dispose) for subsequent launchers.
        await using var worker = await IpcWorker.StartAsync(
            hostBinary, lifetime: Lifetime.Daemon, ct: ct).ConfigureAwait(false);
        Console.WriteLine($"ps-bash-host warm ({scheme}:{endpoint})");
        return 0;
    }

    private static async Task<int> RestartAsync(int deadlineMs, CancellationToken ct)
    {
        var shutdownExit = await ShutdownAsync(deadlineMs, waitForExit: true, ct).ConfigureAwait(false);
        if (shutdownExit != 0) return shutdownExit;

        var hostBinary = ResolveHostBinary()
            ?? throw new HostUnavailableException(
                "ps-bash-host binary not found. Set PSBASH_HOST=<path> or install alongside ps-bash.");

        // `ps-bash host restart` explicitly manages this session's shared daemon —
        // start it on the canonical (per-session) endpoint and leave it running for subsequent
        // launchers. REFACTOR-7: must NOT use the PerInvocation default, which
        // would spawn a private host on a process-local socket and kill it on
        // dispose, leaving "restart" with nothing running.
        await using var worker = await IpcWorker.StartAsync(
            hostBinary, lifetime: Lifetime.Daemon, ct: ct).ConfigureAwait(false);
        Console.WriteLine("ps-bash-host restarted");
        return 0;
    }

    internal static async Task<(int? ExitCode, List<string> Lines)> SendControlRequestAsync(
        Mode mode,
        CancellationToken ct,
        string? endpointOverride = null)
    {
        var transport = IpcTransportFactory.CreateDefault(endpointOverride);
        await using (transport.ConfigureAwait(false))
        {
            Stream stream;
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromMilliseconds(750));
                stream = await transport.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }
            catch (SocketException) { return (null, []); }
            catch (IOException) { return (null, []); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, []); }

            await using (stream.ConfigureAwait(false))
            {
                var lines = new List<string>();
                try
                {
                    await HostProtocol.WriteRequestAsync(stream, mode, ct).ConfigureAwait(false);
                    var exitCode = await HostProtocol.ReadResponseAsync(stream, line => lines.Add(line), ct).ConfigureAwait(false);
                    return (exitCode, lines);
                }
                catch (SocketException) { return (null, lines); }
                catch (IOException) { return (null, lines); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, lines); }
            }
        }
    }

    private static async Task WaitUntilStoppedAsync(HostMetadata? metadata, int deadlineMs, CancellationToken ct)
    {
        var waitMs = Math.Max(deadlineMs, 500);
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(waitMs);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (metadata is not null)
            {
                var (alive, _) = HostOwnership.ProbeProcess(metadata.Pid);
                if (!alive) return;
            }

            var (exitCode, _) = await SendControlRequestAsync(new Mode.Health(), ct).ConfigureAwait(false);
            if (exitCode is null) return;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <c>host drain --host PID=unix:ENDPOINT ... [--anchored PID=ANCHOR_PID ...] [--deadline-ms N]</c>: retire each
    /// listed host as soon as it runs no command (HostDrain), waiting up to the deadline (default 10 minutes). A host
    /// named by <c>--anchored</c> exits with the host it is anchored on, so that one is held until it is gone. One line per host: retired, gone,
    /// replaced, busy or unresponsive. Exit 0 when none is left, 3 when some are still busy or unresponsive at the
    /// deadline (the caller decides whether to kill them). install-local.ps1 runs it after swapping the binaries.
    /// </summary>
    private static async Task<int> DrainAsync(string[] args, CancellationToken ct)
    {
        var targets = new List<HostDrain.Target>();
        var anchors = new Dictionary<int, int>();
        int deadlineMs = 600_000;
        for (int i = 0; i < args.Length; i++)
        {
            string? value = null;
            string? edge = null;
            if (args[i] is "--anchored" && i + 1 < args.Length) edge = args[++i];
            else if (args[i].StartsWith("--anchored=", StringComparison.Ordinal)) edge = args[i]["--anchored=".Length..];
            if (edge is not null)
            {
                int sep = edge.IndexOf('=');
                if (sep <= 0 || !int.TryParse(edge.AsSpan(0, sep), out var child) || !int.TryParse(edge.AsSpan(sep + 1), out var parent))
                {
                    Console.Error.WriteLine($"ps-bash host drain: --anchored takes PID=ANCHOR_PID, got '{edge}'");
                    return 2;
                }
                anchors[child] = parent;
                continue;
            }
            if (args[i] is "--host" && i + 1 < args.Length) value = args[++i];
            else if (args[i].StartsWith("--host=", StringComparison.Ordinal)) value = args[i]["--host=".Length..];
            else if (args[i] is "--deadline-ms" && i + 1 < args.Length && int.TryParse(args[i + 1], out var d)) { deadlineMs = d; i++; continue; }
            else if (args[i].StartsWith("--deadline-ms=", StringComparison.Ordinal) && int.TryParse(args[i]["--deadline-ms=".Length..], out var e)) { deadlineMs = e; continue; }
            else
            {
                Console.Error.WriteLine($"ps-bash host drain: unexpected argument '{args[i]}'");
                return 2;
            }

            int eq = value.IndexOf('=');
            if (eq <= 0 || !int.TryParse(value.AsSpan(0, eq), out var pid))
            {
                Console.Error.WriteLine($"ps-bash host drain: --host takes PID=scheme:endpoint, got '{value}'");
                return 2;
            }
            var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint(value[(eq + 1)..]);
            targets.Add(new HostDrain.Target(pid, scheme, endpoint));
        }

        targets = targets.ConvertAll(t => anchors.TryGetValue(t.Pid, out var a) ? t with { AnchorPid = a } : t);
        var results = await HostDrain.DrainAsync(
            targets, TimeSpan.FromMilliseconds(deadlineMs), TimeSpan.FromSeconds(1),
            pid => HostOwnership.ProbeProcess(pid).Alive, HostDrain.SidecarPid,
            r => Console.WriteLine($"{r.State.ToString().ToLowerInvariant()} pid={r.Target.Pid} endpoint={r.Target.Scheme}:{r.Target.Endpoint}"),
            ct).ConfigureAwait(false);
        return results.Any(r => r.State is HostDrain.State.Busy or HostDrain.State.Unresponsive) ? 3 : 0;
    }

    private static int ParseDeadline(ReadOnlySpan<string> args)
    {
        var deadlineMs = HostProtocol.DefaultShutdownDeadlineMs;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--deadline-ms" && i + 1 < args.Length && int.TryParse(args[i + 1], out var n))
            {
                deadlineMs = n;
                i++;
            }
            else if (args[i].StartsWith("--deadline-ms=", StringComparison.Ordinal)
                && int.TryParse(args[i]["--deadline-ms=".Length..], out var eq))
            {
                deadlineMs = eq;
            }
        }
        return deadlineMs;
    }

    private static int Help()
    {
        PrintUsage();
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"ps-bash: unknown host command '{command}'");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("usage: ps-bash host status");
        Console.Error.WriteLine("       ps-bash host start            # warm-load the daemon (alias: warm)");
        Console.Error.WriteLine("       ps-bash host shutdown [--deadline-ms N]");
        Console.Error.WriteLine("       ps-bash host restart [--deadline-ms N]");
        Console.Error.WriteLine("       ps-bash host list             # every host on this machine (alias: ls)");
        Console.Error.WriteLine("       ps-bash host gc [--force] [--dry-run]");
        Console.Error.WriteLine("       ps-bash host drain --host PID=unix:ENDPOINT ... [--anchored PID=ANCHOR_PID ...] [--deadline-ms N]  # retire each once idle");
    }

    private static string? ResolveHostBinary()
    {
        var overridePath = Environment.GetEnvironmentVariable("PSBASH_HOST");
        if (!string.IsNullOrEmpty(overridePath)) return overridePath;

        var sxs = Path.Combine(AppContext.BaseDirectory, IpcWorker.GetHostBinaryName());
        return File.Exists(sxs) ? sxs : null;
    }
}
