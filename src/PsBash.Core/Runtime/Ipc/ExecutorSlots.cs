using System.Diagnostics;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// The executor slots of a session (docs/specs/executor-slots.md): which host endpoint this launcher's command goes to.
/// Slot 0 is the endpoint the launcher resolved, a busy host sends the command on to slot k, past the last one to an
/// overflow slot of our own ticket, and past that to a private host. Getting a host at the chosen endpoint is
/// <see cref="HostConnector"/>'s work.
/// </summary>
internal sealed class ExecutorSlots : IDisposable
{
    private readonly HostConnector _host;
    private readonly string _baseEndpoint;

    private int _busyBackoffMs = 5;

    // Pause between rounds over a session's busy slots (a launcher waiting for one: no overflow ticket, or inside the grace).
    private int _roundBackoffMs = 10;

    // Held while this launcher's command runs on an overflow host (the per-session bound on extra hosts).
    private ExecOverflowTicket? _overflowTicket;

    public ExecutorSlots(HostConnector host)
    {
        _host = host;
        _baseEndpoint = host.Endpoint;
    }

    /// <summary>
    /// Set when the endpoint came from the enclosing host (<see cref="IpcTransportFactory.ResolveEndpoint(string)"/>): this
    /// launcher runs inside a command of that host's session, so a BUSY slot is (or may be) one of its ancestors and must
    /// never be waited on.
    /// </summary>
    public bool InsideEnclosingHost { get; set; }

    /// <summary>Test seam: slot endpoints are served by scripted hosts already listening, so skip discovery/spawn.</summary>
    internal bool AssumeSlotHostsReachableForTest { get; set; }

    private static int SpillDelayMs()
        => int.TryParse(Environment.GetEnvironmentVariable("PSBASH_EXEC_SPILL_MS"), out var ms) && ms >= 0 ? ms : 250;

    private void MoveToSlot(int slot)
        => _host.MoveToSlot(slot, IpcTransportFactory.ResolveSlotEndpoint(_host.Scheme, _baseEndpoint, slot));

    /// <summary>
    /// Settles on an endpoint where a host of our build answers, starting one where none does. A slot whose host is of
    /// another build or protocol and runs someone's command is passed over: that host finishes, a later launcher retires
    /// it, and our command is never sent there (it could be idle by then, and an older protocol reads a request
    /// differently). Past the last slot: an overflow slot of our own ticket, and past that a private host.
    /// </summary>
    public async Task EnsureHostReachableAsync(CancellationToken ct)
    {
        while (!await _host.TryReachHostAsync(ct).ConfigureAwait(false))
        {
            if (_overflowTicket is not null)
            {
                await _host.MoveToPrivateHostAsync(ct).ConfigureAwait(false);
                return;
            }
            if (_host.Slot >= IpcTransportFactory.MaxExecSlots)
            {
                await MoveToOverflowOrPrivateHostAsync(ct).ConfigureAwait(false);
                return;
            }
            MoveToSlot(_host.Slot + 1);
        }
    }

    /// <summary>
    /// A launcher started by a host's command (docs/specs/executor-slots.md, joining the enclosing session). That host
    /// is running the command that started us, and the slots below it were busy when its own launcher spilled past
    /// them, so asking any of them first only buys BUSY round trips: start at the slot after the enclosing host, or
    /// on a private host when that is past the last slot.
    /// </summary>
    public async Task StartPastEnclosingHostAsync(string enclosingHostEndpoint, CancellationToken ct)
    {
        int first = FirstSlotPastEnclosingHost(enclosingHostEndpoint);
        if (first > IpcTransportFactory.MaxExecSlots)
        {
            await MoveToOverflowOrPrivateHostAsync(ct).ConfigureAwait(false);
            return;
        }
        MoveToSlot(first);
        await EnsureHostReachableAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The first executor slot a launcher inside the host serving <paramref name="enclosingHostEndpoint"/> tries.</summary>
    internal static int FirstSlotPastEnclosingHost(string enclosingHostEndpoint)
        => IpcTransportFactory.SlotIndexOf(enclosingHostEndpoint) + 1;

    /// <summary>
    /// A nested launcher found every executor slot busy (they may be its own ancestor chain, so it must not wait on
    /// them): run on a warm overflow slot of the session when a ticket is free, else on a private host. A ticket is
    /// exclusive, so its slot is never an ancestor's: an ancestor on an overflow slot holds that slot's ticket.
    /// REGRESSION (private-host churn): a nested launcher (a script's `bash r.sh`, `awk system()`) went straight to a
    /// private host, ~3 CPU-seconds of cold start each; with ~7 agents keeping the slots busy that was most of the
    /// private hosts still started after overflow slots existed (15 of 25 in 25 minutes).
    /// </summary>
    private async Task MoveToOverflowOrPrivateHostAsync(CancellationToken ct)
    {
        if (ExecOverflowTicket.TryAcquire(_host.Scheme, _baseEndpoint, ExecOverflowTicket.Max()) is { } ticket)
        {
            if (ticket.Exclusive)
            {
                _overflowTicket = ticket;
                MoveToSlot(IpcTransportFactory.OverflowSlot(ticket.Index));
                if (!AssumeSlotHostsReachableForTest)
                    await EnsureHostReachableAsync(ct).ConfigureAwait(false);
                return;
            }
            ticket.Dispose();   // unguarded (no lock files): its slot could be an ancestor's
        }
        await _host.MoveToPrivateHostAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The current host refused the command because it is running another one (docs/specs/executor-slots.md).
    /// A launcher running INSIDE that command (a descendant of the host) can never wait for it, so it moves to
    /// the next executor slot at once, and to a private host when all slots are busy. An unrelated launcher
    /// backs off, then spills after <see cref="SpillDelayMs"/>; a stateful (pinned-runspace) host keeps its
    /// unrelated callers queued on it instead.
    /// </summary>
    public async Task YieldToAnotherSlotAsync(Stopwatch busyFor, CancellationToken ct)
    {
        // Our ticket's overflow slot: only the ticket holder sends it commands, so BUSY is the previous holder's command
        // still stopping (its launcher gone, the disconnect not yet seen). Wait for it rather than take a second ticket.
        if (_overflowTicket is not null)
        {
            await Task.Delay(_busyBackoffMs, ct).ConfigureAwait(false);
            _busyBackoffMs = Math.Min(_busyBackoffMs * 2, 40);
            return;
        }

        // Inside an enclosing host's command, every busy slot of the session counts as nested: slot hosts are spawned
        // detached, so the ancestor chain of a launcher started by slot k's command stops at slot k and never reaches
        // the host that is waiting on slot k (measured: ~300 ms of contended back-off per nested `bash -c`).
        var meta = InsideEnclosingHost ? null : HostMetadata.TryRead(_host.Scheme, _host.Endpoint);
        int busyPid = meta?.Pid ?? _host.CachedHostPid;
        bool nested = InsideEnclosingHost || (busyPid > 0 && ProcessAncestry.IsDescendantOf(busyPid));
        bool pinned = meta?.Stateful == true;

        if (!nested && (pinned || busyFor.ElapsedMilliseconds < SpillDelayMs()))
        {
            await Task.Delay(_busyBackoffMs, ct).ConfigureAwait(false);
            _busyBackoffMs = Math.Min(_busyBackoffMs * 2, 40);
            return;
        }

        _busyBackoffMs = 5;
        int next = _host.Slot + 1;
        if (next > IpcTransportFactory.MaxExecSlots)
        {
            // Every slot is busy. Nested: they may be our ancestor chain, so waiting on them is unsafe; an overflow slot
            // of our own ticket is not, and a private host is the last resort.
            if (nested)
            {
                await MoveToOverflowOrPrivateHostAsync(ct).ConfigureAwait(false);
                return;
            }
            // Contended: overflow once the slots stayed busy for the grace (short commands free one well inside it, so
            // a burst starts no host) and a ticket is free (at most ExecOverflowTicket.Max() extra hosts per session:
            // each is ~70-150 MB). Otherwise go round again. REGRESSION: going round was the only option, so with six
            // long builds in flight every further `bash -c` from an agent waited minutes.
            // The ticket's own overflow slot, a warm daemon like any slot. REGRESSION: the overflow went to a private
            // host started and killed for the one command, ~3 CPU-seconds each, 60-310 an hour under ~7 agents.
            if (busyFor.ElapsedMilliseconds >= SpillDelayMs() + ExecOverflowTicket.GraceMs()
                && ExecOverflowTicket.TryAcquire(_host.Scheme, _baseEndpoint, ExecOverflowTicket.Max()) is { } ticket)
            {
                _overflowTicket = ticket;
                next = IpcTransportFactory.OverflowSlot(ticket.Index);
            }
            else
            {
                await Task.Delay(_roundBackoffMs, ct).ConfigureAwait(false);
                _roundBackoffMs = Math.Min(_roundBackoffMs * 2, 250);
                next = 0;
            }
        }

        MoveToSlot(next);
        if (!AssumeSlotHostsReachableForTest)
            await EnsureHostReachableAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Gives the overflow ticket back. Call it after our host is gone.</summary>
    public void Dispose() => Interlocked.Exchange(ref _overflowTicket, null)?.Dispose();
}
