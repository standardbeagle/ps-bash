using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PsBash.Core.Parser;
using PsBash.Core.Transpiler;

namespace PsBash.CorpusReplay;

/// <summary>Layer 1: does ps-bash read what bash reads? Nothing is run.</summary>
internal static class ReadLayer
{
    public static void Run(string events, string output)
    {
        var rows = new ConcurrentBag<(string Id, string Model, string Verdict, string Cause)>();
        var done = 0;
        Parallel.ForEach(Event.Read(events).Where(e => e.Kind == "call"), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, e =>
        {
            var (verdict, cause) = Judge(e.Text);
            rows.Add((e.Id, e.Model, verdict, cause));
            if (Interlocked.Increment(ref done) % 20000 == 0) Console.Error.WriteLine($"read: {done} calls");
        });

        using (var tsv = new StreamWriter(Path.Combine(output, "read.tsv")))
            foreach (var r in rows.Where(r => r.Verdict is not ("read" or "both refuse")).OrderBy(r => r.Verdict).ThenBy(r => r.Cause))
                tsv.WriteLine($"{r.Id}\t{r.Model}\t{r.Verdict}\t{r.Cause}");

        var report = new StringBuilder();
        foreach (var model in rows.GroupBy(r => r.Model).OrderByDescending(g => g.Key))
        {
            report.AppendLine($"## {model.Key}: {model.Count()} calls");
            foreach (var v in model.GroupBy(r => r.Verdict).OrderByDescending(g => g.Count()))
                report.AppendLine($"{v.Count(),7}  {100.0 * v.Count() / model.Count(),6:F2}%  {v.Key}");
        }
        report.AppendLine("## causes");
        foreach (var c in rows.Where(r => r.Verdict is not ("read" or "both refuse")).GroupBy(r => (r.Verdict, r.Cause)).OrderByDescending(g => g.Count()))
            report.AppendLine($"{c.Count(),6}  {c.Key.Verdict}: {c.Key.Cause}  ({string.Join(", ", c.GroupBy(r => r.Model).OrderByDescending(g => g.Key).Select(g => $"{g.Key} {g.Count()}"))}; {c.First().Id})");
        File.WriteAllText(Path.Combine(output, "read.txt"), report.ToString());
    }

    /// <summary>The verdict on one command, with its PowerShell or the refusal: for cutting a fault down by hand.</summary>
    public static string Explain(string command)
    {
        var (verdict, cause) = Judge(command);
        string shown;
        try { shown = BashTranspiler.Transpile(command, TranspileContext.Default); }
        catch (ParseException ex) { shown = ex.Message; }
        return $"{verdict} {cause}\n{shown}";
    }

    private static (string Verdict, string Cause) Judge(string command)
    {
        var bash = BashReads(command);
        string powershell;
        try
        {
            // The overload with a context does not fall back to "run the lines before the error".
            powershell = BashTranspiler.Transpile(command, TranspileContext.Default);
        }
        catch (ParseException ex)
        {
            return bash ? ("ps-bash refuses", $"{ex.Rule}: {Anonymous(ex.Message)}") : ("both refuse", "");
        }
        catch (Exception ex) { return ("ps-bash crashes", ex.GetType().Name); }
        if (!bash) return ("only bash refuses", "");
        System.Management.Automation.Language.Parser.ParseInput(powershell, out _, out var errors);
        return errors.Length == 0 ? ("read", "") : ("bad PowerShell", errors[0].ErrorId);
    }

    /// <summary>A message without the recorded text it quotes.</summary>
    private static string Anonymous(string message) =>
        Regex.Replace(Regex.Replace(message.Split('\n')[0], @"'[^']*'|""[^""]*""|`[^`]*`", "'…'"), @"\d+", "N");

    private static bool BashReads(string command)
    {
        using var bash = Process.Start(new ProcessStartInfo("bash", ["--noprofile", "--norc", "-n"])
        { RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false), StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 })!;
        // No asynchronous read here: its thread comes from the pool that the parallel loop has filled.
        try { bash.StandardInput.Write(command); bash.StandardInput.Write('\n'); bash.StandardInput.Close(); }
        catch (IOException) { } // bash stopped reading at the error
        bash.StandardError.ReadToEnd();
        bash.WaitForExit();
        return bash.ExitCode == 0;
    }
}
