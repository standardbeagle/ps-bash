using PsBash.Core;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>xUnit collection for classes that use the descriptor table of code with no runspace (the test thread's).</summary>
[CollectionDefinition(Name)]
public sealed class FdTableCollection
{
    public const string Name = "fd-table";
}

/// <summary>
/// The shell's descriptor table (<see cref="BashFdTable"/>, docs/specs/shell-fds-and-bash-source.md "The descriptor
/// table"). Hand-written: the table is ps-bash's model of bash's per-process descriptors (bash has no API for it); the
/// bash-visible behavior is <c>FdTableDifferentialTests</c>.
/// </summary>
[Collection(FdTableCollection.Name)]
public class BashFdTableTests : IClassFixture<SharedPwshFixture>, IDisposable
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _dir;

    public BashFdTableTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), $"psb-fdt-{Guid.NewGuid():N}".Substring(0, 20));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        BashFdTable.CloseAll();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string F(string name) => Path.Combine(_dir, name);

    private static string Q(string s) => s.Replace("'", "''");

    // `exec 3>f1; exec 4>&3; exec 3>f2`: fd 4 is a COPY of what 3 named then (dup2), not a name for "fd 3".
    [Fact]
    public void Dup_CopiesTheEntry_ALaterChangeOfTheSourceDoesNotMoveIt()
    {
        Assert.Null(BashFdTable.Open(3, F("f1"), ">"));
        Assert.Null(BashFdTable.Dup(4, 3));
        Assert.Null(BashFdTable.Open(3, F("f2"), ">"));
        Assert.Equal(0, BashFdTable.Write(4, "a\n"));
        Assert.Equal(0, BashFdTable.Write(3, "b\n"));
        BashFdTable.CloseAll();
        Assert.Equal("a\n", File.ReadAllText(F("f1")));
        Assert.Equal("b\n", File.ReadAllText(F("f2")));
    }

    // `cmd 5>f2` after `exec 5>f1`: the command's own fd 5 is put back afterwards (it was closed, losing f1).
    [Fact]
    public void SaveFds_RestoreFds_PutsBackWhatTheDescriptorNamedBefore()
    {
        Assert.Null(BashFdTable.Open(5, F("f1"), ">"));
        var saved = BashFdTable.SaveFds([5, 6]);
        Assert.Null(BashFdTable.Open(5, F("f2"), ">"));
        Assert.Null(BashFdTable.Open(6, F("f3"), ">"));
        BashFdTable.RestoreFds(saved);
        Assert.Equal(0, BashFdTable.Write(5, "c\n"));
        Assert.False(BashFdTable.IsOpen(6));
        BashFdTable.CloseAll();
        Assert.Equal("c\n", File.ReadAllText(F("f1")));
        Assert.Equal("", File.ReadAllText(F("f2")));
    }

    // A closed fd 1 fails a write; an fd 1 / 2 with no entry is the shell's original stream (the caller writes it).
    [Fact]
    public void Write_ClosedStdoutThrows_AnOriginalOneIsTheCallers()
    {
        Assert.Equal(1, BashFdTable.Write(1, "x\n"));
        Assert.Equal(2, BashFdTable.Write(2, "x\n"));
        Assert.True(BashFdTable.Close(1));
        Assert.Throws<InvalidOperationException>(() => BashFdTable.Write(1, "x\n"));
        Assert.Throws<InvalidOperationException>(() => BashFdTable.Write(7, "x\n"));
    }

    // `( exec >&-; echo x )`: a write that reaches the shell's closed fd 1 is counted on the writing thread, so the
    // builtin that wrote it fails (bash: `echo: write error: Bad file descriptor`, status 1). It was dropped silently.
    [Fact]
    public void Divert_AWriteToAClosedShellStdout_IsCountedForTheWriter()
    {
        Assert.True(BashFdTable.Close(1));
        int before = BashFdTable.ClosedStdoutWrites;
        Assert.True(PsBash.Core.Stdio.ShellStdio.TryDivert(1, ""));
        Assert.Equal(before, BashFdTable.ClosedStdoutWrites);
        Assert.True(PsBash.Core.Stdio.ShellStdio.TryDivert(1, "x\n"));
        Assert.Equal(before + 1, BashFdTable.ClosedStdoutWrites);
        Assert.True(PsBash.Core.Stdio.ShellStdio.TryDivert(2, "e\n") is false);
        BashFdTable.CloseAll();
        Assert.False(PsBash.Core.Stdio.ShellStdio.TryDivert(1, "x\n"));
    }

    // `fx() { exec >log; }; fx; cat log`: cat's output is the file it reads. It read what it wrote and never ended (the
    // exec used to end with the function, so cat wrote the terminal); GNU cat refuses it, status 1.
    [Fact]
    public void Cat_OfTheFileTheShellsStdoutNames_IsRefused()
    {
        File.WriteAllText(F("log"), "a\n");
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            $"Invoke-BashExecFd 1 '>>' '{Q(F("log"))}'; Invoke-BashCat '{Q(F("log"))}'");
        r.AssertFailed(1, "input file is output file");
        Assert.Empty(r.Lines);
    }

    // `exec 3>/nonexist/f`: bash names the target as the script wrote it. The table opened the provider path and named
    // that (`C:\nonexist\f` on Windows; OperandDisplay rewrites only a path under the working directory).
    [Fact]
    public void Open_ATargetThatCannotBeOpened_IsNamedAsTheScriptWroteIt()
    {
        Assert.Equal("/nonexist/f: No such file or directory", BashFdTable.Open(3, F("nodir/f"), ">", shown: "/nonexist/f"));
        Assert.Equal("nodir/f: No such file or directory", BashFdTable.Open(1, F("nodir/f"), ">>", shown: "nodir/f"));
        Assert.False(BashFdTable.IsOpen(3));
    }

    [Fact]
    public void ExecFd_ATargetThatCannotBeOpened_IsNamedAsTheScriptWroteIt()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(), "Invoke-BashExecFd 3 '>' /nonexist-psb/f");
        r.AssertFailed(1, "/nonexist-psb/f: No such file or directory");
        Assert.DoesNotContain(@"nonexist-psb\f", r.Stderr);
    }

    // `{ exec >log; echo e >&2; } 2>&1`: fd 2 is copied from fd 1 BEFORE the body runs (dup2), so the exec moves fd 1
    // only and e still goes where fd 1 was. fd 2 followed the exec into log (the merge read fd 1 at write time).
    [Fact]
    public void RegisterMerge_CopiesFd2BeforeTheBody_AnExecInsideMovesFd1Only()
    {
        var passed = new System.Text.StringBuilder();
        var (o, e) = BashFdTable.RegisterMerge(s => passed.Append(s));
        Assert.Null(BashFdTable.Open(1, F("log"), ">"));
        Assert.Equal(0, BashFdTable.Write(2, "err\n"));
        Assert.Equal(0, BashFdTable.Write(1, "out\n"));
        Assert.True(BashFdTable.Moved(o, out var to) && to is not null);
        Assert.False(BashFdTable.Moved(e, out _));
        BashFdTable.Unregister(e);
        BashFdTable.Unregister(o);
        // bash: the exec inside the group stays in force after it (fd 1 is still log).
        Assert.Equal(0, BashFdTable.Write(1, "after\n"));
        Assert.Equal(2, BashFdTable.Write(2, "x\n"));
        BashFdTable.CloseAll();
        Assert.Equal("err\n", passed.ToString());
        Assert.Equal("out\nafter\n", File.ReadAllText(F("log")));
    }

    // The same through the stages the emitter writes for `{ exec 3>&1; exec >log; echo out; echo err >&2; echo t >&3; } 2>&1`
    // (PsBuild.MergeStderrIntoStdout, StdoutToStderrStage): the command's stderr is the stage's output, and so is what
    // it writes to a copy of the merge's fd 1 made before the exec; its stdout is the file the exec opened.
    [Fact]
    public void MergeStage_ExecInsideTheBody_StderrStillPassesOn()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            $"& {{ Invoke-BashExecFd 3 '>&' 1; Invoke-BashExecFd 1 '>' '{Q(F("log"))}'; Invoke-BashEcho out; "
            + "Invoke-BashEcho err | Write-BashHostStderr; Invoke-BashEcho t | Write-BashFd 3; Invoke-BashExecFd 3 '>&' '-' } 2>&1 "
            + "| Invoke-BashRedirect -MergeErrors; Invoke-BashExecFd 1 '>&' '-'").AssertSuccess();
        Assert.Equal(["err", "t"], r.Lines);
        Assert.Equal("out\n", File.ReadAllText(F("log")));
    }

    // ---- Stage order: PowerShell begins every stage of a pipeline before any runs, upstream (inner) first. ----------
    // GUARD: a merge's target (the capture, the next pipe's merge) must stay what the merge passes on, and what the
    // shell's fd 1 / 2 name after the pipeline must be what they named before it. Pushed in begin order, the capture
    // of `x=$(cmd 2>&1)` sat ABOVE the merge, the merge's end put its prior back over it, and the capture's end left the
    // finished merge as the shell's fd 1: everything after was written nowhere. In `f |& f |& tr` the first merge's end
    // reset fd 2 under the second, whose input then went to the terminal.

    private static readonly Func<object, object, bool> InnerFeedsOuter =
        (from, to) => (string)from == "inner" && (string)to == "outer";

    // `x=$(cmd 2>&1)`: cmd 2>&1 | Invoke-BashRedirect -MergeErrors (inner, begins first) | ConvertTo-BashCapture (outer).
    [Fact]
    public void Register_ADownstreamStageThatBeginsLater_IsBelowTheEarlierOne()
    {
        var merged = new System.Text.StringBuilder();
        var captured = new System.Text.StringBuilder();
        var (o, e) = BashFdTable.RegisterMerge(s => merged.Append(s), "inner", InnerFeedsOuter);
        var c = BashFdTable.Register(1, BashFdTable.ForCapture(s => captured.Append(s)), "outer", InnerFeedsOuter);
        // While cmd runs its fd 1 and fd 2 are the merge's stream, not the capture.
        Assert.Equal(0, BashFdTable.Write(1, "o\n"));
        Assert.Equal(0, BashFdTable.Write(2, "e\n"));
        Assert.False(BashFdTable.Moved(o, out _));
        Assert.False(BashFdTable.Moved(c, out _));
        BashFdTable.Unregister(o);
        BashFdTable.Unregister(e);
        // The merge ended: fd 1 is the capture, fd 2 the original again.
        Assert.Equal(0, BashFdTable.Write(1, "c\n"));
        Assert.Equal(2, BashFdTable.Write(2, "x\n"));
        BashFdTable.Unregister(c);
        Assert.Equal(1, BashFdTable.Write(1, "x\n"));
        Assert.Equal(2, BashFdTable.Write(2, "x\n"));
        Assert.Equal("o\ne\n", merged.ToString());
        Assert.Equal("c\n", captured.ToString());
    }

    // `f |& f |& tr`: the second merge (outer, downstream) begins before the first stage runs; the first merge's end
    // leaves fd 1 and fd 2 on the second merge, and the second's end on the original.
    [Fact]
    public void RegisterMerge_TwoPipesInOnePipeline_EachEndHandsTheDescriptorToTheNext()
    {
        var first = new System.Text.StringBuilder();
        var second = new System.Text.StringBuilder();
        var (o1, e1) = BashFdTable.RegisterMerge(s => first.Append(s), "inner", InnerFeedsOuter);
        var (o2, e2) = BashFdTable.RegisterMerge(s => second.Append(s), "outer", InnerFeedsOuter);
        Assert.Equal(0, BashFdTable.Write(2, "a\n"));
        BashFdTable.Unregister(e1);
        BashFdTable.Unregister(o1);
        Assert.Equal(0, BashFdTable.Write(2, "b\n"));
        Assert.Equal(0, BashFdTable.Write(1, "c\n"));
        Assert.False(BashFdTable.Moved(e2, out _));
        BashFdTable.Unregister(e2);
        BashFdTable.Unregister(o2);
        Assert.Equal(1, BashFdTable.Write(1, "x\n"));
        Assert.Equal(2, BashFdTable.Write(2, "x\n"));
        Assert.Equal("a\n", first.ToString());
        Assert.Equal("b\nc\n", second.ToString());
    }

    // A stage that ends while one inside it is still registered (stopped first) leaves the chain: the inner stage keeps
    // the descriptor, and its end puts back what was below both.
    [Fact]
    public void Unregister_AnOuterStageFirst_KeepsTheInnerOne()
    {
        var merged = new System.Text.StringBuilder();
        var (o, e) = BashFdTable.RegisterMerge(s => merged.Append(s), "inner", InnerFeedsOuter);
        var c = BashFdTable.Register(1, BashFdTable.ForCapture(_ => { }), "outer", InnerFeedsOuter);
        BashFdTable.Unregister(c);
        Assert.Equal(0, BashFdTable.Write(1, "o\n"));
        BashFdTable.Unregister(o);
        BashFdTable.Unregister(e);
        Assert.Equal(1, BashFdTable.Write(1, "x\n"));
        Assert.Equal("o\n", merged.ToString());
    }

    // A stage of a pipeline that starts inside a running one (a function's, an eval's) is inside every stage registered
    // before it, whatever the walk says, unless the earlier stage feeds it.
    [Fact]
    public void Register_AStageTheEarlierOneDoesNotFeed_GoesOnTop()
    {
        var outer = new System.Text.StringBuilder();
        var inner = new System.Text.StringBuilder();
        var c = BashFdTable.Register(1, BashFdTable.ForCapture(s => outer.Append(s)), "outer", InnerFeedsOuter);
        var (o, e) = BashFdTable.RegisterMerge(s => inner.Append(s), "inner", InnerFeedsOuter);
        Assert.Equal(0, BashFdTable.Write(1, "i\n"));
        BashFdTable.Unregister(o);
        BashFdTable.Unregister(e);
        Assert.Equal(0, BashFdTable.Write(1, "c\n"));
        BashFdTable.Unregister(c);
        Assert.Equal("i\n", inner.ToString());
        Assert.Equal("c\n", outer.ToString());
    }

    // The same through the stages the emitter writes, in a runspace: the pipeline walk (StderrMerge.Feeds) orders them.
    // `x=$(echo o 2>&1); echo "[$x]"; exec 3>&1; echo after >&3`: after the capture, fd 1 is the original stdout again.
    [Fact]
    public void CaptureOfAMerge_LeavesTheShellsStdoutAsItWas()
    {
        using var pwsh = PwshTestFixture.Create();   // a runspace whose table no earlier test moved
        var r = CmdResult.Run(pwsh,
            "$x = Invoke-BashEcho o 2>&1 | Invoke-BashRedirect -MergeErrors | ConvertTo-BashCapture -Join; \"[$x]\"; "
            + "Invoke-BashExecFd 3 '>&' 1; Invoke-BashEcho after | Write-BashFd 3; Invoke-BashExecFd 3 '>&' '-'").AssertSuccess();
        Assert.Equal(["[o]", "after"], r.Lines);
    }

    // `f() { echo e >&2; }; f |& f |& tr e E`: the second f's stderr goes down the second pipe (bash prints E).
    [Fact]
    public void PipeAmp_TwoMergesInOnePipeline_TheSecondStderrReachesItsPipe()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            "& { Invoke-BashEcho e | Write-BashHostStderr } 2>&1 | Invoke-BashRedirect -MergeErrors "
            + "| & { $input | Out-Null; Invoke-BashEcho e | Write-BashHostStderr } 2>&1 | Invoke-BashRedirect -MergeErrors "
            + "| Invoke-BashTr e E").AssertSuccess();
        Assert.Equal(["E"], r.Lines);
    }

    // `eval 'cmd 2>&1' >o 2>e`: the merge, then the file stage after it in the same pipeline. The merged stderr is in o,
    // e is empty, and the shell's fd 1 / 2 are the originals afterwards.
    [Fact]
    public void MergeUnderAFileStage_InOnePipeline_WritesTheFileAndPutsTheShellBack()
    {
        using var pwsh = PwshTestFixture.Create();   // a runspace whose table no earlier test moved
        var r = CmdResult.Run(pwsh,
            "& { Invoke-BashEcho out; Invoke-BashEcho err | Write-BashHostStderr } 2>&1 | Invoke-BashRedirect -MergeErrors 2>&1 "
            + $"| Invoke-BashRedirect -Path '{Q(F("o"))}' -ErrorPath '{Q(F("e"))}'; "
            + "Invoke-BashExecFd 3 '>&' 1; Invoke-BashEcho after | Write-BashFd 3; Invoke-BashExecFd 3 '>&' '-'").AssertSuccess();
        Assert.Equal(["after"], r.Lines);
        Assert.Equal("out\nerr\n", File.ReadAllText(F("o")));
        Assert.Equal("", File.ReadAllText(F("e")));
    }

    // What reaches the host while a stage is registered came out of that stage (or a pipe stage after it), which routed
    // it already: it goes where the descriptor was below the first stage, not where an exec inside moved it. Before, it
    // went to Low[1], so `cmd 2>&1 >f` put the merged stderr into f and `{ exec >g; ...; } 2>&1` re-routed into g.
    [Fact]
    public void Divert_WhileAStageIsRegistered_UsesTheDescriptorBelowIt()
    {
        var passed = new System.Text.StringBuilder();
        var (o, e) = BashFdTable.RegisterMerge(s => passed.Append(s));
        Assert.Null(BashFdTable.Open(1, F("g"), ">"));
        // The host's fd 1 is the original terminal below the merge: not diverted anywhere.
        Assert.False(PsBash.Core.Stdio.ShellStdio.TryDivert(1, "host\n"));
        BashFdTable.Unregister(e);
        BashFdTable.Unregister(o);
        BashFdTable.CloseAll();
        Assert.Equal("", File.ReadAllText(F("g")));
    }

    // `fx() { exec >log; }; fx; sed p log`: a reader of the shell's own output file reads it as it was when opened. Each
    // line written as it was made landed after what the reader had left, and the read never ended.
    [Fact]
    public void OpenRead_TheShellsStdoutFile_EndsAtItsLengthWhenOpened()
    {
        File.WriteAllText(F("log"), "a\n");
        Assert.Null(BashFdTable.Open(1, F("log"), ">>"));
        using (var s = BashFileSystem.OpenRead(F("log")))
        {
            using (var w = new FileStream(F("log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                w.Write("b\n"u8);
            Assert.Equal(2, s.Length);
            using var reader = new StreamReader(s);
            Assert.Equal("a\n", reader.ReadToEnd());
        }
        // Another file is read to its end (starts empty so WorkspaceCache bypasses it and opens a live FileStream).
        File.WriteAllText(F("other"), "");
        using (var s = BashFileSystem.OpenRead(F("other")))
        {
            using (var w = new FileStream(F("other"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                w.Write("y\n"u8);
            using var reader = new StreamReader(s);
            Assert.Equal("y\n", reader.ReadToEnd());
        }
    }

    // GNU grep refuses an input that is also its output (status 2), unless it writes nothing per line (-q, -c, -l, -L)
    // or at most one match (-m 1).
    [Fact]
    public void Grep_OfTheFileTheShellsStdoutNames_IsRefusedUnlessQuiet()
    {
        File.WriteAllText(F("log"), "a\n");
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            $"Invoke-BashExecFd 1 '>>' '{Q(F("log"))}'; Invoke-BashGrep a '{Q(F("log"))}'");
        r.AssertFailed(2, "input file is also the output");
        Assert.Empty(r.Lines);

        var q = CmdResult.Run(_fixture.AcquireFresh(),
            $"Invoke-BashExecFd 1 '>>' '{Q(F("log"))}'; Invoke-BashGrep -q a '{Q(F("log"))}'");
        q.AssertSuccess();
    }

    // `cat < log` after `exec >log`: the stdin cat reads is the file (RegularStdin carries its path). GNU: "cat: -: input
    // file is output file", status 1.
    [Fact]
    public void Cat_OfAStdinThatIsTheShellsStdoutFile_IsRefused()
    {
        File.WriteAllText(F("log"), "a\n");
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            $"Invoke-BashExecFd 1 '>>' '{Q(F("log"))}'; Invoke-BashCat '{Q(F("log"))}' -RawStdinBytes | Invoke-BashCat");
        r.AssertFailed(1, "cat: -: input file is output file");
        Assert.Empty(r.Lines);
    }

    // One table per shell: a descriptor this (runspace-less) code opened is not open in a runspace's shell. The table was
    // process-wide, so an in-process job's or a parallel runspace's redirection stage took over the other's fd 1.
    [Fact]
    public void Table_IsPerShell_ARunspaceDoesNotSeeAnotherShellsDescriptor()
    {
        Assert.Null(BashFdTable.Open(9, F("mine"), ">"));
        var r = CmdResult.Run(_fixture.AcquireFresh(), "Invoke-BashEcho x | Write-BashFd 9");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("9: Bad file descriptor", r.Stderr);
        BashFdTable.CloseAll();
        Assert.Equal("", File.ReadAllText(F("mine")));
    }

    // A redirection stage is fd 1 of the command under it: `{ exec 3>&1; } >f; echo x >&3` writes x to f.
    [Fact]
    public void RedirectStage_IsFd1OfItsCommand_ACopyMadeInsideOutlivesIt()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            $"& {{ Invoke-BashExecFd 3 '>&' 1 }} | Invoke-BashRedirect -Path '{Q(F("f"))}'; "
            + "Invoke-BashEcho x | Write-BashFd 3; Invoke-BashExecFd 3 '>&' '-'").AssertSuccess();
        Assert.Empty(r.Lines);
        Assert.Equal("x\n", File.ReadAllText(F("f")));
    }

    // `x=$(exec >f; echo a)`: an exec inside a capture moves what the capture would have received.
    [Fact]
    public void Capture_IsFd1OfItsCommand_AnExecInsideMovesTheOutput()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(),
            $"$v = & {{ Invoke-BashExecFd 1 '>' '{Q(F("g"))}'; Invoke-BashEcho a }} | ConvertTo-BashCapture; \"[$v]\"").AssertSuccess();
        Assert.Equal("[]", r.Lines[^1]);
        Assert.Equal("a\n", File.ReadAllText(F("g")));
    }

    private static T On<T>(System.Management.Automation.Runspaces.Runspace shell, Func<T> code)
    {
        var previous = System.Management.Automation.Runspaces.Runspace.DefaultRunspace;
        System.Management.Automation.Runspaces.Runspace.DefaultRunspace = shell;
        try { return code(); }
        finally { System.Management.Automation.Runspaces.Runspace.DefaultRunspace = previous; }
    }

    // `bash -c 'x=$(cmd); echo a' > f; echo b`, in the order that lost output: the nested shell's $( ) is open when the
    // caller's `> f` stage registers, and ends while it is registered.
    // GUARDS: BashFdTable.AttachNested. With one table for both, the $( ) put its older copy back over the caller's stage (a went
    // past f), and the stage's end left the finished capture as the caller's fd 1 (b, and all after it, written nowhere).
    [Fact]
    public void AttachNested_ASubstitutionThatEndsUnderTheCallersStage_LeavesTheCallersFd1Alone()
    {
        using var child = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        child.Open();
        BashFdTable.AttachNested(child, (_, _) => true);
        var captured = new System.Text.StringBuilder();
        var toFile = new System.Text.StringBuilder();
        var (capture, saved) = On(child, () =>
            (BashFdTable.Register(1, BashFdTable.ForCapture(s => captured.Append(s))), BashFdTable.Save()));
        var stage = BashFdTable.Register(1, BashFdTable.ForCapture(s => toFile.Append(s)));
        On(child, () => { BashFdTable.Restore(saved); BashFdTable.Unregister(capture); return 0; });
        Assert.False(BashFdTable.Moved(stage, out _));
        Assert.Equal(0, BashFdTable.Write(1, "a\n"));
        BashFdTable.Unregister(stage);
        Assert.Equal(1, BashFdTable.Write(1, "b\n"));
        Assert.Equal("a\n", toFile.ToString());
        Assert.Equal("", captured.ToString());
    }

    // What a child process gets: the caller's descriptors from 3 up as they are now; what it opens or closes is its own.
    [Fact]
    public void AttachNested_HasACopyOfTheCallersDescriptors()
    {
        Assert.Null(BashFdTable.Open(3, F("f"), ">"));
        using var child = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        child.Open();
        BashFdTable.AttachNested(child, (_, _) => true);
        On(child, () =>
        {
            Assert.Equal(0, BashFdTable.Write(3, "child\n"));
            Assert.Null(BashFdTable.Open(3, F("g"), ">"));
            Assert.Null(BashFdTable.Open(4, F("h"), ">"));
            return 0;
        });
        Assert.Equal(0, BashFdTable.Write(3, "caller\n"));
        Assert.False(BashFdTable.IsOpen(4));
        BashFdTable.Release(child);
        Assert.Equal(0, BashFdTable.Write(3, "after\n"));
        BashFdTable.CloseAll();
        Assert.Equal("child\ncaller\nafter\n", File.ReadAllText(F("f")));
    }

    // `bash -c '{ seq 3 | { read a; echo $a; }; echo b; } > f'`: the lazy producer's runspace shares the nested shell's table and
    // closes while that shell runs on. GUARDS: BashFdTable.ReleaseLocked (the owner's end closes the table, no one else's).
    [Fact]
    public void AttachNested_AProducerThatEnds_LeavesTheShellsDescriptorsOpen()
    {
        using var child = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        child.Open();
        BashFdTable.AttachNested(child, (_, _) => true);
        var toFile = new System.Text.StringBuilder();
        On(child, () =>
        {
            Assert.Null(BashFdTable.Open(3, F("f"), ">"));
            var stage = BashFdTable.Register(1, BashFdTable.ForCapture(s => toFile.Append(s)));
            using (var producer = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace())
            {
                producer.Open();
                BashFdTable.ShareWith(producer);
                producer.Close();
                // The close is reported from another thread; the release itself is what matters.
                BashFdTable.Release(producer);
            }
            Assert.False(BashFdTable.Moved(stage, out _));
            Assert.Equal(0, BashFdTable.Write(3, "x\n"));
            Assert.Equal(0, BashFdTable.Write(1, "b\n"));
            BashFdTable.Unregister(stage);
            return 0;
        });
        BashFdTable.Release(child);
        Assert.Equal("x\n", File.ReadAllText(F("f")));
        Assert.Equal("b\n", toFile.ToString());
    }

    // `bash -c '{ echo x >&3; } 3>&1'`: a copy of the nested shell's own stdout / stderr is its command's output, not the host's.
    [Fact]
    public void AttachNested_ACopyOfItsStdout_IsItsCommandsOutput()
    {
        using var child = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        child.Open();
        var own = new List<(int, string)>();
        BashFdTable.AttachNested(child, (fd, text) => { own.Add((fd, text)); return true; });
        On(child, () =>
        {
            Assert.Null(BashFdTable.Dup(3, 1));
            Assert.Null(BashFdTable.Dup(4, 2));
            Assert.Equal(0, BashFdTable.Write(3, "o\n"));
            Assert.Equal(0, BashFdTable.Write(4, "e\n"));
            return 0;
        });
        Assert.Equal([(1, "o\n"), (2, "e\n")], own);
        Assert.False(BashFdTable.IsOpen(3));
    }

    // `exec 3>&2` in the caller, `exec 2>&3` in a file its `bash -c ... 2>f` sources: fd 3 is the host's stderr, not the nested
    // shell's own. It was taken for the original, so the text followed the caller's redirection.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AttachNested_ACopyOfTheHostsStream_OnTheSameFd_IsNotTheNestedShellsOwn(int fd)
    {
        using var child = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        child.Open();
        Assert.Null(BashFdTable.Dup(3, fd));
        var own = new List<string>();
        BashFdTable.AttachNested(child, (_, text) => { own.Add(text); return true; });
        On(child, () => { Assert.Null(BashFdTable.Dup(fd, 3)); return 0; });
        var host = new List<(int, string)>();
        var before = PsBash.Core.Stdio.ShellStdio.Terminal;
        PsBash.Core.Stdio.ShellStdio.Terminal = (to, text) => { lock (host) host.Add((to, text)); };
        try { Assert.True(BashFdTable.TryDivertNested(child, fd, () => "marker-host\n")); }
        finally { PsBash.Core.Stdio.ShellStdio.Terminal = before; }
        Assert.Contains((fd, "marker-host\n"), host);
        Assert.Empty(own);
    }

    // A job a nested shell left behind: the caller's later `exec >log` does not move the job's stdout.
    [Fact]
    public void AttachCopy_InANestedShell_KeepsTheStdoutOfThatMoment()
    {
        using var child = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        using var job = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        child.Open();
        job.Open();
        BashFdTable.AttachNested(child, (_, _) => true);
        On(child, () => { BashFdTable.AttachCopy(job); return 0; });
        Assert.Null(BashFdTable.Open(1, F("log"), ">"));
        Assert.NotNull(On(child, BashFdTable.StdoutFilePath));
        Assert.Null(On(job, BashFdTable.StdoutFilePath));
    }

    // The shell ends between two lines of one write: the line it took is not written a second time.
    [Theory]
    [InlineData("a\nb\nc\n", 1, true, "b\nc\n")]
    [InlineData("a\n\nc", 2, true, "c")]
    [InlineData("a\nb\n", 0, false, null)]
    [InlineData("a\nb", 2, true, null)]
    public void NestedShell_AWriteCutShort_HandsOnOnlyTheRest(string text, int room, bool done, string? rest)
    {
        string? late = null;
        Assert.Equal(done, NestedShell.PutLines(text, _ => room-- > 0, r => late = r));
        Assert.Equal(rest, late);
    }
}
