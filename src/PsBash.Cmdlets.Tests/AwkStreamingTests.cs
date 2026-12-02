using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>awk</c> on a pipe feeds records to the machine as they arrive (BEGIN before the first, END
/// after the last) instead of collecting stdin. Streaming is proven by interleaving with the
/// producer: P<i>n</i> = producer emitted n, T<i>n</i> = awk's output reached the consumer.
/// </summary>
public class AwkStreamingTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;
    public AwkStreamingTests(SharedPwshFixture fixture) { _fixture = fixture; }

    private string Run(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript(script).Invoke();
        pwsh.Commands.Clear();
        return string.Join("|", result.Select(o => o?.ToString() ?? ""));
    }

    private const string Consumer =
        "ForEach-Object { $log.Add('T' + $_.ToString().Trim()) }; $log -join ' '";

    [Fact]
    public void Awk_PerRecordRules_EmitWhileProducerIsStillRunning()
    {
        var log = Run(
            "$log = [System.Collections.Generic.List[string]]::new(); " +
            "& { 1..3 | ForEach-Object { $log.Add(\"P$_\"); \"$_\" } } | Invoke-BashAwk '{ print $1 * 10 }' | " + Consumer);
        Assert.Equal("P1 T10 P2 T20 P3 T30", log);
    }

    [Fact]
    public void Awk_BeginRunsBeforeFirstRecord_EndAfterLast()
    {
        var log = Run(
            "$log = [System.Collections.Generic.List[string]]::new(); " +
            "& { 1..2 | ForEach-Object { $log.Add(\"P$_\"); \"$_\" } } | " +
            "Invoke-BashAwk 'BEGIN { print \"b\" } { s += $1 } END { print \"e\" s }' | " + Consumer);
        Assert.Equal("Tb P1 P2 Te3", log);
    }

    /// <summary>
    /// gawk reads no input after an <c>exit</c> in BEGIN: the producer is stopped at its first record (the earliest a
    /// push-driven cmdlet gets control) instead of being drained to its end. REGRESSION: it was drained ("Tonly P1 P2").
    /// </summary>
    [Fact]
    public void Awk_ExitInBegin_ConsumesNothing_AndSkipsRules()
    {
        var log = Run(
            "$log = [System.Collections.Generic.List[string]]::new(); " +
            "& { 1..2 | ForEach-Object { $log.Add(\"P$_\"); \"$_\" } } | " +
            "Invoke-BashAwk 'BEGIN { print \"only\"; exit } { print \"rule\" }' | " + Consumer);
        Assert.Equal("Tonly P1", log);
    }

    /// <summary>
    /// A program with only BEGIN rules has no use for input (gawk never reads it): the producer is stopped at its first
    /// record. REGRESSION: the cmdlet drained it, so <c>yes | awk 'BEGIN{print 1}'</c> never ended.
    /// </summary>
    [Fact]
    public void Awk_BeginOnly_StopsTheProducer()
    {
        var log = Run(
            "$log = [System.Collections.Generic.List[string]]::new(); " +
            "& { 1..1000 | ForEach-Object { $log.Add(\"P$_\"); \"$_\" } } | " +
            "Invoke-BashAwk 'BEGIN { print \"b\" }' | " + Consumer);
        Assert.Equal("Tb P1", log);
    }

    /// <summary><c>exit</c> in a main rule stops the producer; END still runs and sees the records read so far.</summary>
    [Fact]
    public void Awk_ExitInRule_StopsTheProducer_AndRunsEnd()
    {
        var log = Run(
            "$log = [System.Collections.Generic.List[string]]::new(); " +
            "& { 1..1000 | ForEach-Object { $log.Add(\"P$_\"); \"$_\" } } | " +
            "Invoke-BashAwk 'NR == 2 { exit } { print \"r\" $1 } END { print \"e\" NR }' | " + Consumer);
        Assert.Equal("P1 Tr1 P2 Te2", log);
    }

    /// <summary>
    /// File operands: awk never reads the pipe (gawk), so the producer is stopped, and the files, END and the status
    /// still come (PowerShell does not run EndProcessing on the command that stops its upstream).
    /// </summary>
    [Fact]
    public void Awk_FileOperands_StopTheProducer_AndStillReadTheFiles()
    {
        var file = Path.Combine(Path.GetTempPath(), "awk-op-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(file, "x\ny\n");
        try
        {
            var log = Run(
                "$log = [System.Collections.Generic.List[string]]::new(); " +
                "& { 1..1000 | ForEach-Object { $log.Add(\"P$_\"); \"$_\" } } | " +
                $"Invoke-BashAwk '{{ print \"f\" $0 }} END {{ print \"e\" NR }}' '{file}' | " + Consumer);
            Assert.Equal("P1 Tfx Tfy Te2", log);
        }
        finally { File.Delete(file); }
    }

    /// <summary>The statement after a stopped producer still runs (the stop ends only the commands before awk).</summary>
    [Fact]
    public void Awk_BeginOnly_AfterStop_TheNextStatementRuns()
    {
        var o = Run("1..1000 | Invoke-BashAwk 'BEGIN { print 42 }' | ForEach-Object { $_.ToString().Trim() }; 'after'");
        Assert.Equal("42|after", o);
    }

    [Fact]
    public void Awk_NrAndFields_UnchangedOverManyRecords()
    {
        var o = Run("1..100000 | ForEach-Object { \"a $_\" } | Invoke-BashAwk 'END { print NR, $2 }' | ForEach-Object { $_.ToString().Trim() }");
        Assert.Equal("100000 100000", o);
    }
}
