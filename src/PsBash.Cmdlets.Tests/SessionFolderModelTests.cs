using System.Management.Automation;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using static PsBash.Cmdlets.Tests.SessionDirectoryTests;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Runs the scenarios of <c>models/races/session-folder.kdl</c> in a real session: each is one bash line, because a subshell
/// cannot stay open between two. The model holds what must be true of every order of steps; this shows that the session takes
/// the steps the model describes. <c>session-folder.feature</c> is generated (<c>session-folder.gen.sh</c>), so no test
/// needs statewalk. Oracle note (qa-rubric Directive 1): two sessions in one process have no counterpart in bash; the
/// expected results are the model's.
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public sealed class SessionFolderModelTests : IClassFixture<TwoSessionsFixture>, IDisposable
{
    private readonly PowerShell _ps;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psbash-model-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IDisposable _env = PsBash.Testing.ProcessEnv.PreserveAll();

    public SessionFolderModelTests(TwoSessionsFixture sessions)
    {
        _ps = sessions.A;
        foreach (var folder in OperatingSystem.IsWindows() ? "XB" : "XKB")
        {
            Directory.CreateDirectory(Dir(folder));
            File.WriteAllText(Path.Combine(Dir(folder), "zf"), Content(folder) + "\n");
        }
        Move(_ps, Dir('X'));
        // By full path, and not recursive: only the two things this class made there can go.
        PowerShellRuns(_ps, "function global:GoneNow { [IO.File]::Delete(\"$($args[0])/zf\"); [IO.Directory]::Delete($args[0], $false) }; "
            + "function global:MakeAgain { $null = [IO.Directory]::CreateDirectory($args[0]); [IO.File]::WriteAllText(\"$($args[0])/zf\", \"$($args[1])`n\") }; "
            + "function global:OtherSession { [Environment]::CurrentDirectory = $args[0] }");
    }

    public void Dispose()
    {
        SharedPwshFixture.RestoreProcessWorkingDirectory(Path.GetTempPath());
        PowerShellRuns(_ps, "Set-Location -LiteralPath $args[0]; $global:__PsBashCwd = $null; "
            + "Remove-Item function:GoneNow, function:MakeAgain, function:OtherSession -ErrorAction Ignore", Path.GetTempPath());
        _env.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // The model's folders, by the last letter of its states: x, k\y (which PowerShell's location cannot enter) and b.
    private string Dir(char folder) => Path.Combine(_root, folder switch { 'X' => "x", 'K' => @"k\y", _ => "b" });
    private static string Content(char folder) => "from-" + char.ToLowerInvariant(folder);
    private string Printed(char folder) => folder == 'K' ? Dir('K') : PsBash.Core.BashPath.ToShell(Dir(folder));

    private static string ModelFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CLAUDE.md"))) return File.ReadAllText(Path.Combine(dir.FullName, "models", "races", name)).Replace("\r", "");
        throw new InvalidOperationException("Repo root (the dir with CLAUDE.md) not found.");
    }

    private static TheoryData<string, string> Scenarios(bool remove)
    {
        var data = new TheoryData<string, string>();
        foreach (var scenario in ModelFile("session-folder.feature").Split("\nScenario: ").Skip(1))
        {
            var lines = scenario.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var steps = lines.Where(l => l.StartsWith("Do ")).Select(l => l.Split(' ')[1]).ToList();
            if (remove == steps.Any(s => s.StartsWith("remove"))) data.Add(lines[0], string.Join(' ', steps));
        }
        return data;
    }

    public static TheoryData<string, string> WithARemoval => Scenarios(remove: true);
    public static TheoryData<string, string> WithoutARemoval => Scenarios(remove: false);

    [Fact]
    public void TheScenariosAndTheStateDocument_AreOfThisModel()
    {
        string sum = "sha256 " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ModelFile("session-folder.kdl")))).ToLowerInvariant();
        foreach (var generated in new[] { "session-folder.feature", "session-folder.md" })
            Assert.True(ModelFile(generated).Split('\n')[0].Contains(sum), $"{generated} is of another model: run models/races/session-folder.gen.sh");
        Assert.True(WithARemoval.Count > 50 && WithoutARemoval.Count > 20, $"{WithARemoval.Count} scenarios with a removal, {WithoutARemoval.Count} without");
    }

    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [MemberData(nameof(WithARemoval))]
    public void AScenarioWithARemoval(string scenario, string steps)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Walk(scenario, steps);
    }

    [SkippableTheory]
    [MemberData(nameof(WithoutARemoval))]
    public void AScenarioInWhichNothingDisappears(string scenario, string steps) => Walk(scenario, steps);

    private void Walk(string scenario, string steps)
    {
        string program = OperatingSystem.IsWindows() ? "findstr from- zf" : "/bin/cat zf";
        var bash = new StringBuilder(":");
        var expected = new List<string>();
        char session = 'X', process = 'X', saved = '-';
        bool refused = false;

        void Work(string command, string result)
        {
            bash.Append($"; {command}; echo \"rc=$?\"");
            expected.Add(result);
        }
        void Pwd() { bash.Append("; pwd"); expected.Add(Printed(session)); }

        foreach (var step in steps.Split(' '))
        {
            char folder = step[^1];
            if (OperatingSystem.IsWindows())
            {
                Skip.If(step is "cdK" or "removeK" or "makeAgainK", "a name cannot hold a backslash on Windows");
                Skip.If(step == "removeX" && process == 'X', "a folder in use cannot be removed on Windows");
            }
            switch (step)
            {
                case "cdX" or "cdK" or "cdB":
                    bash.Append($"; cd '{Printed(folder)}'");
                    session = process = folder;
                    break;
                case "removeX" or "removeK": bash.Append($"; GoneNow '{Dir(folder)}'"); break;
                case "makeAgainX" or "makeAgainK": bash.Append($"; MakeAgain '{Dir(folder)}' {Content(folder)}"); break;
                case "otherSession":
                    bash.Append($"; OtherSession '{Dir('B')}'");
                    process = 'B';
                    break;
                case "begin":
                    bash.Append("; ( :");
                    saved = session;
                    break;
                case "endInPlace" or "endMoved" or "endGone":
                    bash.Append(" )");
                    if (step == "endMoved") process = saved;
                    (session, saved) = (saved, '-');
                    break;
                case "runInX" or "runInK" or "runInB": Work(program, Content(folder) + " rc=0"); break;
                case "findInX" or "findInK" or "findInB": Work("cat zf", Content(folder) + " rc=0"); break;
                case "runNowhere" when OperatingSystem.IsLinux(): Work(program, "failed"); break;
                case "refuse" or "runNowhere":   // elsewhere nothing shows which removed folder the process stands in
                    Work(program, "rc=126");
                    refused = true;
                    break;
                case "findNothing": Work("cat zf", "failed"); break;
                case "next": break;
                default: throw new InvalidOperationException($"the model has a step this test does not know: {step}");
            }
        }
        Pwd();
        if (saved != '-')
        {
            bash.Append(" )");
            session = saved;
            Pwd();
        }

        string output = Bash(_ps, bash.ToString());
        string errors = string.Concat(_ps.Streams.Error.Select(e => (e.Exception?.Message ?? e.ToString()) + "\n"));
        string shown = $"{scenario}\n{bash}\n{output}{errors}";
        var results = new List<string>();
        string printed = "";
        foreach (var line in output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("from-")) { printed = line + " "; continue; }
            bool failed = printed.Length == 0 && line.StartsWith("rc=") && line is not ("rc=0" or "rc=126");
            results.Add(failed ? "failed" : printed + line);
            printed = "";
        }
        Assert.True(expected.SequenceEqual(results), $"expected: {string.Join(" | ", expected)}\n{shown}");
        Assert.True(refused == (output + errors).Contains("the current folder is gone"), shown);
    }
}
