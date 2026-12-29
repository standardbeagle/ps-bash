using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Management.Automation;
using PsBash.Core;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// The one pipe a stdin cursor's input is in while a program reads it (<see cref="CursorPipe"/>, through
/// <see cref="NativeStdinBridge.ForChild"/>): the shell's reads and its programs' share ONE position, and the input keeps
/// its order across holders. ps-bash's own surface (the cursor and the pipe); the behavior against bash is Differential
/// <c>JobStdinDifferentialTests</c> and Shell.Tests <c>JobStdinEndToEndTests</c> (qa-rubric Directive 1).
/// </summary>
public class CursorPipeTests
{
    private static StdinCursor Lines(params string[] lines)
    {
        var cursor = new StdinCursor();
        foreach (var line in lines) cursor.Enqueue(line);
        return cursor;
    }

    private static List<string> ReadAll(StdinCursor cursor)
    {
        var all = new List<string>();
        while (cursor.TryDequeue(out var record)) all.Add(BashRuntime.GetBashText(record));
        return all;
    }

    // REGRESSION: `printf 'a\nb\nc\n' | while read x; do /usr/bin/sleep 1 & echo "$x"; done` printed a, b: the program's
    // pump had taken the rest into its pipe, and the shell's next read found the cursor empty and done. The shell reads the
    // pipe while a program holds it, and the rest is back once the program is gone.
    [Fact]
    public void TheShellsRead_WhileAProgramHoldsThePipe_ReadsThePipe()
    {
        var cursor = Lines("a", "b", "c");
        var program = NativeStdinBridge.ForChild(cursor);
        Assert.NotNull(program);
        Assert.True(cursor.TryDequeue(out var first));
        Assert.Equal("a", BashRuntime.GetBashText(first));
        program!.Exit();
        Assert.Equal(["b", "c"], ReadAll(cursor));
    }

    [Fact]
    public void PushFrontAndCount_WhileAProgramHoldsThePipe_ComeBeforeThePipe()
    {
        var cursor = Lines("a", "b", "c");
        var program = NativeStdinBridge.ForChild(cursor);
        Assert.NotNull(program);
        Assert.Equal(1, cursor.Count);
        Assert.True(cursor.TryDequeue(out var first));
        Assert.Equal("a", BashRuntime.GetBashText(first));
        cursor.PushFront(["x"]);
        Assert.True(cursor.TryDequeue(out var back));
        Assert.Equal("x", BashRuntime.GetBashText(back));
        cursor.PushFront(["y"]);
        program!.Exit();
        Assert.Equal(["y", "b", "c"], ReadAll(cursor));
    }

    // REGRESSION: `seq 50000 | { /usr/bin/true & /usr/bin/true; /usr/bin/true; wait; read a; read b; }` gave a=2 b=1: a
    // program that started while the last one's pipe was being put back opened a second pipe and took the records behind
    // it first. Holders come and go from several threads; the input keeps its order.
    [Fact]
    public async Task ProgramsComingAndGoing_OnSeveralThreads_KeepTheOrder()
    {
        var want = Enumerable.Range(1, 5000).Select(i => i.ToString()).ToArray();
        for (int round = 0; round < 20; round++)
        {
            var cursor = Lines(want);
            var holders = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < 25; i++) NativeStdinBridge.ForChild(cursor)?.Exit();
            })).ToArray();
            await Task.WhenAll(holders).WaitAsync(TimeSpan.FromSeconds(60)); // TimeoutException: a holder never finished
            Assert.Equal(want, ReadAll(cursor));
        }
    }

    // REGRESSION: `seq 5 | { /bin/sleep 1 & read a; read b; }` gave a= b=1 (bash: a=1 b=2): the read saw no pipe, the
    // background program's pipe came and took the records, and the read then found the cursor empty and done. The source
    // here is that moment: while the read waits for it, the pipe attaches and has the input.
    [Fact]
    public void ARead_WhosePipeComesWhileItLooks_ReadsThePipe()
    {
        var source = new SourceMovedIntoAPipe();
        var cursor = new StdinCursor(source);
        source.Cursor = cursor;
        Assert.True(cursor.TryDequeue(out var record), "end of input, with the input in the pipe");
        Assert.Equal("1", record);
    }

    [Fact]
    public void ACount_WhosePipeComesWhileItLooks_CountsThePipe()
    {
        var source = new SourceMovedIntoAPipe();
        var cursor = new StdinCursor(source);
        source.Cursor = cursor;
        Assert.Equal(1, cursor.Count);
    }

    // A read that waits its turn at the source behind the pump: when its turn comes the record is in the pipe, and the
    // source may stay silent for good (`{ echo 1; sleep 100; } | { prog & read a; }`).
    [Fact]
    public void ARead_WhoseTurnAtTheSourceComesAfterThePump_ReadsThePipe()
    {
        var source = new SourceThePumpIsAt();
        var cursor = new StdinCursor(source);
        object? record = null;
        var read = new Thread(() => cursor.TryDequeue(out record)) { IsBackground = true };
        source.WhileThePumpPulls = () =>
        {
            read.Start();
            Assert.True(SpinWait.SpinUntil(() => read.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(30)),
                "the read never waited for its turn at the source");
            Assert.True(cursor.TryAttachTap(new SourceMovedIntoAPipe()));
        };
        Assert.Throws<OperationCanceledException>(() => cursor.TryTakeUpstream(CancellationToken.None, out _));
        Assert.True(read.Join(TimeSpan.FromSeconds(30)), "the read did not end");
        Assert.False(source.AskedAgain, "the read waited for the source's next record, with one in the pipe");
        Assert.Equal("1", record);
    }

    // The pump does not leave the source between two records: with the first in the pipe it is back there at once, and the
    // source may stay silent for good. The read must not need its turn to find the pipe.
    [Fact]
    public void ARead_WaitingBehindAPumpThatStaysAtTheSource_ReadsThePipe()
    {
        using var stop = new CancellationTokenSource();
        var source = new SilentSource();
        var cursor = new StdinCursor(source);
        var pump = InThread(() => cursor.TryTakeUpstream(stop.Token, out _));
        Assert.True(source.Asked.Wait(TimeSpan.FromSeconds(30)), "the pump never came to the source");
        object? record = null;
        var read = InThread(() => cursor.TryDequeue(out record));
        AssertWaits(read);
        Assert.True(cursor.TryAttachTap(new SourceMovedIntoAPipe()));
        Assert.True(read.Join(TimeSpan.FromSeconds(30)), "the read waits for the source, with its record in the pipe");
        Assert.Equal("1", record);
        Assert.True(pump.IsAlive, "the pump left the source: the test shows nothing");
        stop.Cancel();
        Assert.True(pump.Join(TimeSpan.FromSeconds(30)), "the pump did not stop");
    }

    // The end of a program's pipe stops its pump and waits for it: also when another reader is at the silent source.
    [Fact]
    public void ATake_WaitingBehindAnotherReader_CanBeCancelled()
    {
        using var stopReader = new CancellationTokenSource();
        using var stopPump = new CancellationTokenSource();
        var source = new SilentSource();
        var cursor = new StdinCursor(source);
        var reader = InThread(() => cursor.TryDequeue(stopReader.Token, out _));
        Assert.True(source.Asked.Wait(TimeSpan.FromSeconds(30)), "the reader never came to the source");
        var pump = InThread(() => cursor.TryTakeUpstream(stopPump.Token, out _));
        AssertWaits(pump);
        stopPump.Cancel();
        Assert.True(pump.Join(TimeSpan.FromSeconds(30)), "the pump waits on, although it was cancelled");
        Assert.True(reader.IsAlive, "the reader left the source: the test shows nothing");
        stopReader.Cancel();
        Assert.True(reader.Join(TimeSpan.FromSeconds(30)), "the reader did not stop");
    }

    private static Thread InThread(Action body)
    {
        var thread = new Thread(() => { try { body(); } catch (OperationCanceledException) { } }) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static void AssertWaits(Thread thread) =>
        Assert.True(SpinWait.SpinUntil(() => thread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(30)),
            "the thread never waited for its turn at the source");

    // The same with the real pipe and a program that comes at any moment.
    [Fact]
    public async Task ReadsBesideAStartingProgram_KeepTheOrder()
    {
        for (int round = 0; round < 3000; round++)
        {
            var cursor = Lines("1", "2", "3", "4", "5");
            using var start = new Barrier(2);
            var program = Task.Run(() =>
            {
                start.SignalAndWait();
                return NativeStdinBridge.ForChild(cursor);
            });
            start.SignalAndWait();
            var got = new List<string>();
            for (int i = 0; i < 3; i++)
                got.Add(cursor.TryDequeue(out var record) ? BashRuntime.GetBashText(record) : "<end>");
            (await program.WaitAsync(TimeSpan.FromSeconds(60)))!.Exit();
            got.AddRange(ReadAll(cursor));
            Assert.True(got.SequenceEqual(["1", "2", "3", "4", "5"]), $"round {round}: {string.Join(' ', got)}");
        }
    }

    // `printf 'a\nb\nc\n' | { prog & read x; ... }`: the program starts while the read divides the record of several lines
    // (the text getter is that moment). REGRESSION: the rest was put back in front of the pipe, where only the shell reads,
    // and the program got the record behind it.
    [Fact]
    public void ALineOfALongerRecord_AsAProgramStarts_LeavesTheRestToTheProgram()
    {
        var cursor = new StdinCursor();
        NativeStdinBridge? program = null;
        int asked = 0; // the program's own pump asks for the text too
        var record = new PSObject();
        record.Properties.Add(new PSTextProperty("BashText", () =>
        {
            if (Interlocked.Increment(ref asked) == 1) program = NativeStdinBridge.ForChild(cursor);
            return "a\nb\nc";
        }));
        cursor.Enqueue(record);
        cursor.Enqueue("d");

        Assert.True(SharedStdin.TryDequeueLine(cursor, out var line, out _));
        Assert.Equal("a", line);
        Assert.NotNull(program);
        // Not disposed: the handle is the pipe's own.
        var stdin = new AnonymousPipeClientStream(PipeDirection.In, program!.ChildStdin);
        Assert.Equal('b', stdin.ReadByte());
        Assert.Equal('\n', stdin.ReadByte());
        program.Exit();
        Assert.Equal(["c", "d"], ReadAll(cursor));
    }

    // What the shell puts back while a program holds the pipe is read a line at a time, as the pipe is.
    [Fact]
    public void ARecordOfSeveralLines_PutBackBesideAProgram_IsTakenLineByLine()
    {
        var cursor = Lines("d");
        var program = NativeStdinBridge.ForChild(cursor);
        cursor.PushFront(["a\nb", "c"]);
        Assert.True(SharedStdin.TryDequeueLine(cursor, out var first, out _));
        Assert.Equal("a", first);
        Assert.True(cursor.TryDequeue(out var second));
        Assert.Equal("b", BashRuntime.GetBashText(second));
        program!.Exit();
        Assert.Equal(["c", "d"], ReadAll(cursor));
    }

    // A reader waits in the pipe, another puts a line back, and then the input ends: that line is still to be read.
    // The sleep only makes sure the first reader is there; a late one passes too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALinePutBackWhileAnotherReaderWaits_IsNotLostAtTheEndOfInput(bool count)
    {
        var source = new SourceFedByTheTest();
        var cursor = new StdinCursor(source);
        var program = NativeStdinBridge.ForChild(cursor);
        int? counted = null;
        object? record = null;
        var reader = InThread(() =>
        {
            if (count) counted = cursor.Count;
            else cursor.TryDequeue(out record);
        });
        Thread.Sleep(200);
        cursor.PushFront(["x"]);
        source.Records.CompleteAdding();
        Assert.True(reader.Join(TimeSpan.FromSeconds(30)), "the reader did not end");
        if (count)
        {
            Assert.Equal(1, counted);
            Assert.True(cursor.TryDequeue(out record));
        }
        Assert.Equal("x", BashRuntime.GetBashText(record));
        program!.Exit();
        Assert.False(cursor.TryDequeue(out _));
    }

    // A job's `cat` waits at the silent source, and a foreground program comes and goes: its pump waits behind the `cat`
    // and must not keep the program's end waiting for the next record.
    [Fact]
    public void AProgramsEnd_WhileAnotherReaderIsAtTheSilentSource_DoesNotWait()
    {
        var source = new SourceFedByTheTest();
        var cursor = new StdinCursor(source);
        object? record = null;
        var cat = InThread(() => cursor.TryDequeue(out record));
        Assert.True(source.Asked.Wait(TimeSpan.FromSeconds(30)), "the reader never came to the source");
        var program = NativeStdinBridge.ForChild(cursor);
        var exit = InThread(() => program!.Exit());
        Assert.True(exit.Join(TimeSpan.FromSeconds(30)), "the program's end waits for the source's next record");
        Assert.True(cat.IsAlive, "the reader left the source: the test shows nothing");
        source.Records.Add("a");
        Assert.True(cat.Join(TimeSpan.FromSeconds(30)), "the reader did not get the record");
        Assert.Equal("a", record);
    }

    // Count pulls a record, and a program attaches, takes it and is gone again: there is more input, so Count is not 0.
    [Fact]
    public void ACount_WhoseRecordAProgramTook_CountsTheNext()
    {
        var source = new SourceWhoseFirstRecordAProgramTakes();
        var cursor = new StdinCursor(source);
        source.Cursor = cursor;
        Assert.Equal(1, cursor.Count);
        Assert.Equal("1", source.TakenByTheProgram);
        Assert.True(cursor.TryDequeue(out var record));
        Assert.Equal("2", record);
        Assert.Equal(0, cursor.Count);
    }

    private sealed class PSTextProperty(string name, Func<string> text) : PSNoteProperty(name, null)
    {
        public override object Value { get => text(); set => throw new NotSupportedException(); }
        public override PSMemberInfo Copy() => new PSTextProperty(Name, text);
    }

    // What the test adds; the end once it completes the adding.
    private sealed class SourceFedByTheTest : IStdinRecordSource
    {
        public BlockingCollection<object> Records { get; } = new();
        public ManualResetEventSlim Asked { get; } = new();

        public bool TryReadNext(CancellationToken ct, out object? record)
        {
            Asked.Set();
            return Records.TryTake(out record, Timeout.Infinite, ct);
        }

        public void Dispose() { }
    }

    // As the first record is pulled a program's pipe attaches; asked for it, the pipe has the record taken and ends.
    private sealed class SourceWhoseFirstRecordAProgramTakes : IStdinRecordSource, IStdinTap
    {
        private int _pulls;
        public StdinCursor? Cursor { get; set; }
        public object? TakenByTheProgram { get; private set; }

        public bool TryReadNext(CancellationToken ct, out object? record)
        {
            if (++_pulls == 1) Assert.True(Cursor!.TryAttachTap(this));
            record = _pulls.ToString();
            return _pulls <= 2;
        }

        public bool? HasNext()
        {
            Assert.True(Cursor!.TryTakeUpstream(CancellationToken.None, out var taken));
            TakenByTheProgram = taken;
            Cursor.DetachTap(this);
            return null;
        }

        public bool? TryTake(out object? record) => throw new InvalidOperationException("only counted here");

        public bool TryPushFront(IList<object> items) => throw new InvalidOperationException("only counted here");

        public void Dispose() { }
    }

    // Nothing comes, until the wait is cancelled.
    private sealed class SilentSource : IStdinRecordSource
    {
        public ManualResetEventSlim Asked { get; } = new();

        public bool TryReadNext(CancellationToken ct, out object? record)
        {
            record = null;
            Asked.Set();
            ct.WaitHandle.WaitOne();
            throw new OperationCanceledException(ct);
        }

        public void Dispose() { }
    }

    // The first pull is the pump's; it ends with the source's turn free, nothing buffered and the source not done.
    private sealed class SourceThePumpIsAt : IStdinRecordSource
    {
        private bool _pulled;
        public Action? WhileThePumpPulls { get; set; }
        public bool AskedAgain { get; private set; }

        public bool TryReadNext(CancellationToken ct, out object? record)
        {
            record = null;
            if (_pulled)
            {
                AskedAgain = true;
                return false;
            }
            _pulled = true;
            WhileThePumpPulls!();
            throw new OperationCanceledException();
        }

        public void Dispose() { }
    }

    private sealed class SourceMovedIntoAPipe : IStdinRecordSource, IStdinTap
    {
        public StdinCursor? Cursor { get; set; }

        public bool TryReadNext(CancellationToken ct, out object? record)
        {
            Assert.True(Cursor!.TryAttachTap(this));
            record = null;
            return false;
        }

        public bool? TryTake(out object? record)
        {
            record = "1";
            return true;
        }

        public bool? HasNext() => true;

        public bool TryPushFront(IList<object> items) => true;

        public void Dispose() { }
    }

    // Two programs reading one stdin read one pipe: what the first left is the second's, the rest goes back after both.
    // REGRESSION: `echo hi | { /usr/bin/cat & wait; }` printed nothing (the job's program kept the process stdin).
    [SkippableFact]
    public void TwoPrograms_OneStdin_ReadOnePipe()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX: /bin/dd bs=1 count=1 reads one byte; the pipe itself is the same on Windows");
        var cursor = new StdinCursor();
        cursor.Enqueue(BashRuntime.TextRecord("abc", unterminated: true));
        var first = NativeStdinBridge.ForChild(cursor);
        var second = NativeStdinBridge.ForChild(cursor);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Same(first!.ChildStdin, second!.ChildStdin);

        Assert.Equal("a", ReadOneByte(first));
        first.Exit();
        Assert.Equal("b", ReadOneByte(second));
        second.Exit();
        Assert.True(cursor.TryDequeue(out var rest));
        Assert.Equal("c", BashRuntime.GetBashText(rest));
        Assert.False(cursor.TryDequeue(out _));
    }

    // dd bs=1 count=1 issues a single 1-byte read(0, buf, 1) on both Linux and macOS (BSD head -c1 uses buffered
    // stdio and drains the entire pipe before printing 1 byte).
    private static string ReadOneByte(NativeStdinBridge bridge)
    {
        var dd = File.Exists("/bin/dd") ? "/bin/dd" : "/usr/bin/dd";
        var psi = new ProcessStartInfo(dd) { ArgumentList = { "bs=1", "count=1" } };
        using var child = ChildStdio.Start(psi, new ChildStdioMode(Stdin: bridge.ChildStdin));
        string output = child.StandardOutput.ReadToEnd();
        Assert.True(child.WaitForExit(30_000), "dd never exited");
        return output;
    }
}
