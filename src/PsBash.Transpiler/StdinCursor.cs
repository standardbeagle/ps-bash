namespace PsBash.Core;

/// <summary>
/// The shared standard input of a command (<c>$global:__BashStdIn</c>): a cursor over a LAZY record
/// source plus a pushback buffer. Every stdin-reading command inside the scope pulls records through
/// the same cursor, which is what makes <c>{ read x; sort; }</c> sort the REST.
/// <para>
/// The surface is deliberately a <see cref="Queue{T}"/> look-alike (<see cref="Count"/>,
/// <see cref="Dequeue"/>, <see cref="Enqueue"/>, <see cref="TryDequeue(out object?)"/>) because the emitted PowerShell
/// (<c>PsBuild.StdinFeed</c>: <c>while ($q.TryDequeue([ref]$r)) { $r }</c>) also runs against a plain queue. A reader
/// takes with <see cref="TryDequeue(out object?)"/> only: the cursor can be shared with a background job, and
/// <see cref="Count"/> then <see cref="Dequeue"/> is a check-then-act race.
/// <see cref="Count"/> is the one non-queue member: it PULLS one record from the source when nothing is
/// buffered (blocking until one arrives or the source ends) and reports 0 only at end of input, so
/// <c>Count -gt 0</c> means "another record exists" without ever draining the source ahead of its consumer.
/// That laziness is what lets a reader that stops early (<c>head -n1</c>) leave the rest unread, and what
/// lets the launcher's own stdin (an unbounded, possibly never-ending pipe) back a command.
/// </para>
/// Lives in the Transpiler assembly (a leaf every layer references, like <see cref="RawBytes"/>) so the
/// host that builds the cursor and the cmdlets that consume it share one type.
/// </summary>
public sealed class StdinCursor
{
    private readonly IEnumerator<object>? _source;
    private readonly IStdinRecordSource? _waitable;
    private readonly LinkedList<object> _buffer = new();
    // A background job (`cmd &`) inherits the stdin of the compound command that started it, so the job's runspace
    // and the shell's may read one cursor at once (bash: two processes on one pipe). _gate guards the buffer
    // and is never held across a pull, so a put-back or an enqueue cannot wait behind a reader blocked on a silent source.
    // One thread pulls at a time (_pulling, under _gate). The others wait ON _gate, not for a lock the puller holds: what
    // they wait for can also come another way (a pipe, a put-back, the end, their cancellation), and each of these pulses.
    private readonly object _gate = new();
    private bool _pulling;
    private volatile bool _sourceDone;

    /// <summary>
    /// True for the SHELL's own stdin (the launcher's forwarded stdin), false for the stdin of a compound command
    /// (a pipe, <c>&lt; file</c>, a here-doc). bash gives a background job the latter but not the former: with job
    /// control off, <c>cmd &amp;</c> at the top of a script reads <c>/dev/null</c>.
    /// </summary>
    public bool IsShellStdin { get; init; }

    // While a program reads this input, it is in a pipe (IStdinTap, `CursorPipe`) and every take reads that pipe.
    // Set and cleared under _gate, so that "no pipe" and what is then done to the buffer are ONE step (Take).
    private IStdinTap? _tap;

    /// <summary>
    /// The pipe this input is in while a program reads it, or null. Its owner (<c>CursorPipe</c>) moves the records
    /// into it with <see cref="TryTakeUpstream"/> and, when the last reader is done, puts what nobody read back with
    /// <see cref="PushFrontUpstream"/> before it detaches. Meanwhile every take (<see cref="TryDequeue(out object?)"/>,
    /// <see cref="Count"/>, <see cref="PushFront"/>) goes through it: ONE reading position for the shell and its
    /// programs, as bash's readers share one file description (docs/specs/stdio-messaging.md §4.7).
    /// </summary>
    public IStdinTap? Tap => Volatile.Read(ref _tap);

    /// <summary>Make <paramref name="tap"/> this input's pipe; false when one is already attached.</summary>
    public bool TryAttachTap(IStdinTap tap)
    {
        lock (_gate)
        {
            if (_tap is not null) return false;
            Volatile.Write(ref _tap, tap);
            Monitor.PulseAll(_gate); // a read that waits its turn at the source reads the pipe instead
            return true;
        }
    }

    /// <summary>Detach <paramref name="tap"/> (after its unread rest is back in front); a no-op for another tap.</summary>
    public void DetachTap(IStdinTap tap)
    {
        lock (_gate)
            if (ReferenceEquals(_tap, tap)) Volatile.Write(ref _tap, null);
    }

    /// <summary>An empty cursor, filled by <see cref="Enqueue"/> (the eager compound-scope form).</summary>
    public StdinCursor()
    {
        _sourceDone = true;
    }

    /// <summary>A cursor over <paramref name="source"/>, enumerated one record at a time on demand.</summary>
    public StdinCursor(IEnumerator<object> source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>A cursor over <paramref name="source"/>, enumerated one record at a time on demand.</summary>
    public StdinCursor(IEnumerable<object> source) : this((source ?? throw new ArgumentNullException(nameof(source))).GetEnumerator())
    {
    }

    /// <summary>
    /// A cursor over a source whose wait for the next record can be CANCELLED (<see cref="TryDequeue(CancellationToken, out object?)"/>), so a
    /// background reader — the pump feeding a native program's stdin — can be stopped while the source is
    /// silent without losing or half-taking a record.
    /// </summary>
    public StdinCursor(IStdinRecordSource source)
    {
        _waitable = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>
    /// True when a wait for the next record can be cancelled (<see cref="TryDequeue(CancellationToken, out object?)"/> honours its token
    /// while blocked) — a cancellable source, or none left to wait on. An enumerator-backed cursor blocks in
    /// <c>MoveNext</c> regardless of the token.
    /// </summary>
    public bool CanCancelWait => _waitable is not null || _sourceDone || _source is null;

    /// <summary>
    /// Take the next record, waiting for one until <paramref name="ct"/> is cancelled. False at end of input.
    /// Cancellation throws <see cref="OperationCanceledException"/> and consumes nothing.
    /// </summary>
    public bool TryDequeue(CancellationToken ct, out object? record) => TryDequeue(cut: null, ct, out record);

    /// <summary>
    /// Take the first PART of the next record (<c>read</c>: one line of a record of several): <paramref name="cut"/> says
    /// what is taken and what stays (null: nothing). The rest stays in front in the SAME step as the take, so a program
    /// that starts beside the read finds it in its pipe. A pipe's records are single lines, and are taken whole.
    /// <paramref name="cut"/> runs outside the lock (a record's text can run a script) and can run more than once.
    /// </summary>
    public bool TryDequeuePart(Func<object, (object Taken, object? Left)> cut, out object? record)
        => TryDequeue(cut, CancellationToken.None, out record);

    private bool TryDequeue(Func<object, (object Taken, object? Left)>? cut, CancellationToken ct, out object? record)
    {
        // A tap that has ended has already put its rest back and detached, and one can come at any moment: look again.
        while (true)
        {
            if (Tap is { } tap)
            {
                if (tap.TryTake(out record) is { } read) return read;
            }
            else if (Take(pastTap: false, cut, ct, out record) is { } took) return took;
        }
    }

    /// <summary>
    /// <see cref="TryDequeue(CancellationToken, out object?)"/> past the tap: the records themselves. Only the tap's
    /// owner takes this way (the pump that fills its pipe); every other reader reads the pipe.
    /// </summary>
    public bool TryTakeUpstream(CancellationToken ct, out object? record) => Take(pastTap: true, cut: null, ct, out record)!.Value;

    /// <summary>
    /// Take the next record from the buffer, pulling from the source while it is empty: false at end of input. Null, and
    /// nothing taken, when the input is in a tap's pipe and <paramref name="pastTap"/> is false. REGRESSION: the tap was
    /// looked at first and the buffer taken from afterwards. A background program's pipe that came in between had
    /// already moved the records, and the shell's read found "end of input" with all of it unread
    /// (<c>seq 5 | { sleep 1 &amp; read a; read b; }</c> gave a= b=1). Model: models/races/stdin-tap.kdl.
    /// </summary>
    private bool? Take(bool pastTap, Func<object, (object Taken, object? Left)>? cut, CancellationToken ct, out object? record)
    {
        // The record `cut` has divided, and its parts: taken only while that record is still the first (a node is never
        // put back, so the same node is the same record). REGRESSION: the whole record was taken and its rest put back
        // afterwards. A program's pipe that came in between never got the rest: it read the records behind it.
        LinkedListNode<object>? divided = null;
        (object Taken, object? Left) parts = default;
        // Check-and-take is ONE step under the lock, and an empty buffer means end of input only once the source is
        // done: another reader (a background job shares the cursor) can take the record this thread just pulled, and
        // then this one pulls the next instead of reporting a false end of input. `Count` then `Dequeue` raced exactly
        // there (Dequeue threw "empty" at end of input). Guard: SharedStdinTakeGuardTests.
        while (true)
        {
            lock (_gate)
            {
                if (!pastTap && _tap is not null)
                {
                    record = null;
                    return null;
                }
                if (_buffer.First is { } first)
                {
                    if (cut is null || ReferenceEquals(first, divided))
                    {
                        record = cut is null ? first.Value : parts.Taken;
                        _buffer.RemoveFirst();
                        if (parts.Left is { } left) _buffer.AddFirst(left);
                        return true;
                    }
                    divided = first;
                }
                else if (_sourceDone)
                {
                    record = null;
                    return false;
                }
                else divided = null;
            }
            if (divided is not null)
            {
                parts = cut!(divided.Value);
                continue;
            }
            ct.ThrowIfCancellationRequested();
            FillOne(pastTap, ct);
        }
    }

    /// <summary>
    /// Take the next record atomically (waiting for one to arrive), or false at end of input. THE take for a reader that
    /// may share the cursor with another thread: never <see cref="Count"/> then <see cref="Dequeue"/>.
    /// </summary>
    public bool TryDequeue(out object? record) => TryDequeue(CancellationToken.None, out record);

    /// <summary>Number of records that can be read right now: 0 only at end of input, else the buffered count (at least 1).</summary>
    public int Count
    {
        get
        {
            while (true)
            {
                if (Tap is { } tap)
                {
                    if (tap.HasNext() is { } has) return has ? 1 : 0;
                    continue;
                }
                FillOne(pastTap: false);
                lock (_gate)
                    if (_tap is null && (_buffer.First is not null || _sourceDone)) return _buffer.Count;
            }
        }
    }

    // Under _gate. Whether a pull is still what the reader needs. A reader that waits its turn behind the pump may have its
    // record in the tap's pipe: it goes there, instead of waiting for the source's NEXT record (which may never come).
    private bool NeedsPull(bool pastTap) => !_sourceDone && _buffer.First is null && (pastTap || _tap is null);

    /// <summary>Take the next record. Throws <see cref="InvalidOperationException"/> at end of input (as <see cref="Queue{T}"/> does).</summary>
    public object Dequeue()
        => TryDequeue(out var item) ? item ?? "" : throw new InvalidOperationException("The stdin cursor is empty.");

    /// <summary>Append a record after everything buffered (eager fill; a lazy source still follows).</summary>
    public void Enqueue(object item)
    {
        lock (_gate)
        {
            _buffer.AddLast(item);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Put records back at the FRONT (what <c>read -n</c> or <c>read -d</c> took too much), in order.</summary>
    public void PushFront(IEnumerable<object> items)
    {
        var list = items as IList<object> ?? items.ToList();
        while (true)
        {
            if (Tap is { } tap)
            {
                if (tap.TryPushFront(list)) return;
                continue;
            }
            lock (_gate)
            {
                if (_tap is not null) continue;
                AddInFront(list);
                return;
            }
        }
    }

    /// <summary><see cref="PushFront"/> past the tap: the tap's owner putting the unread rest of its pipe back.</summary>
    public void PushFrontUpstream(IEnumerable<object> items)
    {
        var list = items as IList<object> ?? items.ToList();
        lock (_gate) AddInFront(list);
    }

    // Under _gate.
    private void AddInFront(IList<object> items)
    {
        for (int i = items.Count - 1; i >= 0; i--) _buffer.AddFirst(items[i]);
        Monitor.PulseAll(_gate);
    }

    /// <summary>Run when the owning scope ends (<see cref="Close"/>): stops a background producer feeding the source.</summary>
    public Action? OnClose { get; set; }

    /// <summary>End the scope: release the source and stop whatever produces it. Idempotent.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _sourceDone = true;
            _buffer.Clear();
            Monitor.PulseAll(_gate);
        }
        var close = OnClose;
        OnClose = null;
        try { close?.Invoke(); } catch { /* best effort */ }
        try { _source?.Dispose(); } catch { /* best effort */ }
        try { _waitable?.Dispose(); } catch { /* best effort */ }
    }

    private void FillOne(bool pastTap, CancellationToken ct = default)
    {
        if (!TakeTurn(pastTap, ct)) return;
        try
        {
            if (_waitable is not null)
            {
                // Cancellation propagates out before anything is taken.
                if (_waitable.TryReadNext(ct, out var record))
                {
                    Enqueue(record ?? "");
                    return;
                }
                _sourceDone = true;
                _waitable.Dispose();
                return;
            }
            if (_source is null) return;
            if (_source.MoveNext())
            {
                Enqueue(_source.Current);
                return;
            }
            _sourceDone = true;
            _source.Dispose();
        }
        finally
        {
            lock (_gate)
            {
                _pulling = false;
                Monitor.PulseAll(_gate);
            }
        }
    }

    // Wait until this thread may pull (true: it must give the turn back), or until no pull is needed any more (false).
    private bool TakeTurn(bool pastTap, CancellationToken ct)
    {
        using var wake = ct.UnsafeRegister(static gate => { lock (gate!) Monitor.PulseAll(gate); }, _gate);
        lock (_gate)
        {
            while (NeedsPull(pastTap))
            {
                ct.ThrowIfCancellationRequested();
                if (!_pulling) return _pulling = true;
                Monitor.Wait(_gate);
            }
            return false;
        }
    }
}

/// <summary>
/// The pipe a <see cref="StdinCursor"/>'s input is in while a program reads it (<see cref="StdinCursor.Tap"/>). The
/// shell's own reads go through it, so they read the same bytes, in the same order, as its programs.
/// </summary>
public interface IStdinTap
{
    /// <summary>Take the next line from the pipe (false: end of input); null when the tap has ended (take from the cursor).</summary>
    bool? TryTake(out object? record);

    /// <summary>Whether another record exists (waits for one); null when the tap has ended.</summary>
    bool? HasNext();

    /// <summary>Put <paramref name="items"/> back in front of the pipe's input; false when the tap has ended.</summary>
    bool TryPushFront(IList<object> items);
}

/// <summary>
/// A record source whose wait for the next record honours a <see cref="CancellationToken"/>: the backing of a
/// <see cref="StdinCursor"/> that a background reader must be able to abandon while the input is silent (the
/// launcher's forwarded stdin, a lazy producer).
/// </summary>
public interface IStdinRecordSource : IDisposable
{
    /// <summary>
    /// Block until the next record (true), end of input (false), or cancellation of <paramref name="ct"/>
    /// (<see cref="OperationCanceledException"/>, nothing consumed).
    /// </summary>
    bool TryReadNext(CancellationToken ct, out object? record);
}
