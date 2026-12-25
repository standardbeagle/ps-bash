using System.Collections.Concurrent;
using System.Text;
using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// One bash word is one argument: about 3,400 joined words, given to a ps-bash command and to a program, against bash's own
/// answers (<c>bash-answers.txt</c>, recorded; no bash runs here). A word cut in two makes a command act on a name the script
/// never wrote: <c>xargs -I{} rm -rf {}/build</c> removed <c>/build</c>.
/// <para>
/// <c>known-differences.txt</c> names every word that still differs, with the reason. The list only shrinks: a word on it
/// that matches bash again fails the test until its line is deleted, and more arguments than bash (a cut) passes only under
/// the kind <c>expanded</c>.
/// </para>
/// <para>Record the answers again (new piece, new bash): <c>PSBASH_ORACLE_RECORD=1</c> with this class as the filter.</para>
/// </summary>
public class WordShapeTests
{
    private const int WordsPerScript = 120;
    private static readonly string Dir = Path.Combine(OracleCassette.CassettesDir, "..", "WordShapes");
    private static readonly string AnswersFile = Path.Combine(Dir, "bash-answers.txt");
    private static readonly string KnownFile = Path.Combine(Dir, "known-differences.txt");

    /// <summary>One comparison: its words, the folder and variables they are printed with, bash's answers and the known
    /// differences.</summary>
    private sealed record Shapes(IReadOnlyList<string> Words, Lazy<string> Folder, string Setup, string AnswersFile, string KnownFile);

    private static readonly Shapes Joined = new(WordShapes.All, new(() => NewDir()), WordShapes.Setup, AnswersFile, KnownFile);

    private static readonly Shapes InFolder = new(WordShapes.InFolder, new(() => NewDir(WordShapes.FolderFiles)), WordShapes.FolderSetup,
        Path.Combine(Dir, "bash-answers-in-folder.txt"), Path.Combine(Dir, "known-differences-in-folder.txt"));

    [SkippableFact]
    public Task JoinedWords_ToACommand_AreBashsArguments() => Compare(Joined, "command", "printf");

    /// <summary>
    /// Quoted text beside unquoted text, in a folder whose files a quoted pattern would match if it were one. The words are
    /// only printed: what a command that deletes would get is what <c>printf</c> gets.
    /// </summary>
    [SkippableFact]
    public Task QuotedTextIsNoPattern_ToACommand() => Compare(InFolder, "command", "printf");

    [SkippableFact]
    public Task QuotedTextIsNoPattern_ToAProgram()
    {
        Skip.If(OperatingSystem.IsWindows(), "no /usr/bin/printf");
        return Compare(InFolder, "program", "/usr/bin/printf");
    }

    [SkippableFact]
    public Task JoinedWords_ToAProgram_AreBashsArguments()
    {
        Skip.If(OperatingSystem.IsWindows(), "no /usr/bin/printf");
        return Compare(Joined, "program", "/usr/bin/printf");
    }

    /// <summary>
    /// What a real program is started with, on Windows too, where there is no <c>/usr/bin/printf</c>: the ps-bash launcher
    /// itself, run as an external program that prints its own arguments. One process per word, so a few words only.
    /// </summary>
    [SkippableTheory]
    [InlineData(@"\\*", @"$e\\*", @"""$e""\\*", @"$e\\*/x", @"\\\\srv\\share\\*", @"/\\*", @"$x\\*", @"'\'*")]
    [InlineData("{}/x", "{}.bak", "{}", "{}{}", @"$e\\*{}/x", @"\*", @"\~", "\"q r\"/")]
    public async Task Words_ToAStartedProgram_AreBashsArguments(params string[] words)
    {
        Skip.If(AssertOracle.PsBashPath is null, "ps-bash binary not built");
        Skip.If(OracleCassette.CurrentMode == OracleRunMode.Record, "the answers are recorded by the full comparison");
        string printer = "'" + AssertOracle.PsBashPath!.Replace('\\', '/') + "' -c 'f=$1; shift; printf \"$f\" \"$@\"' print-arguments";
        var bash = ReadAnswers(Joined);
        var numbered = words.Select((w, i) => (Id: i, Word: w)).ToList();
        var result = await AssertOracle.RunPsBashOnlyAsync(WordShapes.Script(Joined.Folder.Value, printer, numbered), TimeSpan.FromMinutes(2));
        var actual = WordShapes.Answers(result.Stdout);
        Assert.True(actual.Count == words.Length, $"{actual.Count} of {words.Length} words printed.\n{result.Stdout}\n{result.Stderr}");
        Assert.Equal(words.Select(w => w + "  " + bash[w]), numbered.Select(w => w.Word + "  " + actual[w.Id]));
    }

    /// <summary>The recorded answers cover exactly the shapes the generator makes.</summary>
    [Fact]
    public void RecordedAnswers_CoverEveryShape()
    {
        if (OracleCassette.CurrentMode == OracleRunMode.Record) return;
        foreach (var shapes in new[] { Joined, InFolder })
        {
            var recorded = ReadAnswers(shapes);
            Assert.Empty(shapes.Words.Where(w => !recorded.ContainsKey(w)));
            Assert.Empty(recorded.Keys.Except(shapes.Words));
        }
    }

    /// <summary>Where the scripts run: a new folder with only <paramref name="files"/>, which the test itself removes again,
    /// file by file, when the tests end. None: no pattern matches.</summary>
    private static string NewDir(params string[] files)
    {
        string dir = Directory.CreateTempSubdirectory("psb-words-").FullName;
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, file))!);
            File.WriteAllText(Path.Combine(dir, file), file + "\n");
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                foreach (var file in files) File.Delete(Path.Combine(dir, file));
                foreach (var sub in files.Select(f => Path.GetDirectoryName(f)!).Where(s => s.Length > 0).Distinct()) Directory.Delete(Path.Combine(dir, sub));
                Directory.Delete(dir);
            }
            catch { /* best effort */ }
        };
        return dir;
    }

    private static readonly SemaphoreSlim RecordGate = new(1, 1);

    private static async Task Compare(Shapes shapes, string context, string printf)
    {
        if (OracleCassette.CurrentMode == OracleRunMode.Record) await RecordAnswers(shapes);
        var bash = ReadAnswers(shapes);
        var known = ReadKnown(shapes, context);

        var actual = new ConcurrentDictionary<int, string>();
        var words = shapes.Words.Select((w, i) => (Id: i, Word: w)).ToList();
        await Parallel.ForEachAsync(words.Chunk(WordsPerScript), new ParallelOptions { MaxDegreeOfParallelism = 4 },
            async (chunk, _) => await RunPsBash(shapes, printf, chunk, actual));

        var wrong = new List<string>();
        foreach (var (id, word) in words)
        {
            string? got = actual.GetValueOrDefault(id);
            string want = bash[word];
            string? kind = got == want ? null
                : got is null ? "refused"
                : WordShapes.ArgumentCount(got) > WordShapes.ArgumentCount(want) ? "expanded"
                : WordShapes.ArgumentCount(got) < WordShapes.ArgumentCount(want) ? "joined" : "text";
            string? listed = known.GetValueOrDefault(word);
            if (kind == listed) continue;
            wrong.Add($"{context} {kind ?? "matches"} {WordShapes.Quote(word)}\t# bash {want}, ps-bash {got ?? "nothing"}"
                + (listed is null ? "" : $", listed as {listed}: " + (kind is null ? "delete its line" : "the kind changed")));
        }
        if (wrong.Count == 0) return;
        string report = Path.Combine(AppContext.BaseDirectory, $"word-shapes-{context}{(shapes == Joined ? "" : "-in-folder")}.txt");
        File.WriteAllLines(report, wrong);
        int cut = wrong.Count(l => l.StartsWith(context + " expanded", StringComparison.Ordinal));
        Assert.Fail($"{wrong.Count} words differ from bash or from {Path.GetFileName(shapes.KnownFile)}, {cut} of them cut or expanded into more arguments"
            + $" (all of them: {report}):\n" + string.Join('\n', wrong.OrderBy(l => l.Contains(" expanded ") ? 0 : 1).Take(40)));
    }

    /// <summary>Runs one script; a word that makes the whole script fail is found by halving, so it costs only itself.</summary>
    private static async Task RunPsBash(Shapes shapes, string printf, IReadOnlyList<(int Id, string Word)> words, ConcurrentDictionary<int, string> actual)
    {
        var result = await AssertOracle.RunPsBashOnlyAsync(WordShapes.Script(shapes.Folder.Value, printf, words, shapes.Setup), TimeSpan.FromMinutes(2));
        var answers = WordShapes.Answers(result.Stdout);
        if (answers.Count < words.Count && words.Count > 1)
        {
            int half = words.Count / 2;
            await RunPsBash(shapes, printf, words.Take(half).ToList(), actual);
            await RunPsBash(shapes, printf, words.Skip(half).ToList(), actual);
            return;
        }
        foreach (var (id, answer) in answers) actual[id] = answer;
    }

    private static async Task RecordAnswers(Shapes shapes)
    {
        await RecordGate.WaitAsync();
        try
        {
            var host = BashLocator.Find();
            Skip.If(!host.IsAvailable, "oracle: no bash available");
            var sb = new StringBuilder($"# bash {host.Version}: the word, then what printf '«%s»' S WORD prints. Setup: {shapes.Setup}\n");
            foreach (var chunk in shapes.Words.Select((w, i) => (Id: i, Word: w)).Chunk(WordsPerScript))
            {
                var psi = BashLocator.BuildPsi(host, WordShapes.Script(shapes.Folder.Value, "printf", chunk, shapes.Setup))!;
                var result = await BashOracleFixture.RunOnePsiAsync(psi, TimeSpan.FromMinutes(2));
                var answers = WordShapes.Answers(result.Stdout);
                Assert.True(answers.Count == chunk.Length, "bash itself stopped after " + chunk[Math.Min(answers.Count, chunk.Length - 1)].Word + ": " + result.Stderr);
                foreach (var (id, word) in chunk)
                    sb.Append(WordShapes.Quote(word)).Append('\t').Append(WordShapes.Quote(answers[id])).Append('\n');
            }
            File.WriteAllText(shapes.AnswersFile, sb.ToString());
        }
        finally { RecordGate.Release(); }
    }

    private static Dictionary<string, string> ReadAnswers(Shapes shapes) =>
        Lines(shapes.AnswersFile).Select(l => l.Split('\t')).ToDictionary(f => WordShapes.Unquote(f[0]), f => WordShapes.Unquote(f[1]));

    /// <summary>word → kind, for the lines <c>command|program|both KIND "word"</c>.</summary>
    private static Dictionary<string, string> ReadKnown(Shapes shapes, string context) =>
        Lines(shapes.KnownFile).Select(l => l.Split('\t')[0].Split(' ', 3)).Where(f => f[0] == context || f[0] == "both")
            .ToDictionary(f => WordShapes.Unquote(f[2]), f => f[1]);

    private static IEnumerable<string> Lines(string file) =>
        File.ReadAllLines(file).Where(l => l.Length > 0 && l[0] != '#');
}
