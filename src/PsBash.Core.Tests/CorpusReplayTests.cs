using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using PsBash.Core.Parser;
using PsBash.CorpusReplay;
using Xunit;

namespace PsBash.Core.Tests;

/// <summary>tools/corpus-replay on a small transcript written for this test: what is counted, and what may run.</summary>
public class CorpusReplayTests
{
    [Theory]
    [InlineData("cat a.txt | grep -n foo | head -5")]
    [InlineData("cd src && ls -la && git log --oneline -5")]
    [InlineData("for f in *.cs; do wc -l \"$f\"; done 2>/dev/null")]
    [InlineData("find . -name '*.cs' -exec grep -l foo {} +")]
    [InlineData("grep foo a.txt > /tmp/case/f1 && cat /tmp/case/f1")]
    [InlineData("n=$(wc -l < a.txt); echo $((n + 1))")]
    [InlineData("show() { head -n \"$1\" a.txt; }; show 3")]
    [InlineData("git ls-files | xargs -n 1 basename")]
    [InlineData("awk '$1 > 3 {print $2}' a.txt")]
    public void ReadingCommand_MayRun(string command) => Assert.Null(Refusal(command));

    [Theory]
    [InlineData("rm -rf build")]
    [InlineData("cat a.txt; rm a.txt")]
    [InlineData("echo $(rm a.txt)")]
    [InlineData("echo ${x:-$(rm a.txt)}")]
    [InlineData("echo $(( $(rm a.txt) + 1 ))")]
    [InlineData("cat <(rm a.txt)")]
    [InlineData("cat <<X\n$(rm a.txt)\nX")]
    [InlineData("case $x in $(rm a)) ;; esac")]
    [InlineData("$cmd a.txt")]
    [InlineData("./run.sh")]
    [InlineData("bash -c 'cat a'")]
    [InlineData("eval cat a")]
    [InlineData("ssh host cat a")]
    [InlineData("curl http://localhost")]
    [InlineData("python3 -c 'print(1)'")]
    [InlineData("kill 1")]
    [InlineData("echo a > a.txt")]
    [InlineData("echo a > /tmp/case/../x")]
    [InlineData("cat a | tee a.txt")]
    [InlineData("cat a &")]
    [InlineData("sed -i s/a/b/ a.txt")]
    [InlineData("sed -ni s/a/b/p a.txt")]
    [InlineData("sed -n 'w out.txt' a.txt")]
    [InlineData("sed 's/a/date/e' a.txt")]
    [InlineData("sed -n \"$script\" a.txt")]
    [InlineData("awk '{system(\"rm a\")}' a.txt")]
    [InlineData("awk '{print | \"sh\"}' a.txt")]
    [InlineData("awk '{print > \"out\"}' a.txt")]
    [InlineData("sort -o a.txt a.txt")]
    [InlineData("find . -name x -delete")]
    [InlineData("find . -exec rm {} +")]
    [InlineData("ls | xargs rm")]
    [InlineData("ls | xargs -I {} sh -c 'cat {}'")]
    [InlineData("timeout 5 rm a")]
    [InlineData("command rm a")]
    [InlineData("git push")]
    [InlineData("git -C x commit -m a")]
    [InlineData("git branch new")]
    [InlineData("git branch -D old")]
    [InlineData("git stash")]
    [InlineData("git -c core.pager=x log")]
    [InlineData("git diff --output=x")]
    [InlineData("PATH=. cat a")]
    [InlineData("cat < /dev/tcp/localhost/80")]
    [InlineData("tail -f a.log")]
    [InlineData("f() { rm a; }; f")]
    public void AnythingElse_IsRefused(string command) => Assert.NotNull(Refusal(command));

    private static string? Refusal(string command) => AllowList.Refusal(BashParser.Parse(command)!, command);

    [SkippableFact]
    public void Transcript_EachCallCountsOnce_AndRefusedCommandsAreNotChosen()
    {
        Skip.If(OperatingSystem.IsWindows(), "the replay runs on Linux; Windows' python3 may be the Store stub");
        var work = Directory.CreateTempSubdirectory("psbash-corpus-").FullName;
        try
        {
            var transcripts = Directory.CreateDirectory(Path.Combine(work, "in", "project")).FullName;
            object Call(string message, string id, string model, string command) => new
            {
                type = "assistant", uuid = message, cwd = "/home/someone/project",
                message = new { id = message, model, content = new[] { new { type = "tool_use", id, name = "Bash", input = new { command } } } },
            };
            object Result(string id, string stdout, bool failed = false) => new
            {
                type = "user", uuid = "r" + id, toolUseResult = failed ? null : new { stdout, stderr = "" },
                message = new { content = new[] { new { type = "tool_result", tool_use_id = id, content = failed ? "Exit code 3\n" + stdout : stdout, is_error = failed } } },
            };
            var lines = new[]
            {
                Call("m1", "t1", "new-model", "cat /home/someone/project/notes.md | head -5"),
                Result("t1", "one\ntwo"),
                Call("m2", "t2", "new-model", "rm -rf /home/someone/project"),
                Result("t2", "password=hunter2hunter2", failed: true),
                new { type = "system", subtype = "compact_boundary" },
                Call("m2", "t2", "new-model", "rm -rf /home/someone/project"), // logged again
                Call("m3", "t3", "old-model", "ls"),
            };
            var text = string.Join('\n', lines.Select(l => JsonSerializer.Serialize(l))) + "\n";
            File.WriteAllText(Path.Combine(transcripts, "a.jsonl"), text);
            File.WriteAllText(Path.Combine(transcripts, "b.jsonl"), text); // a resumed session copies its history
            var set = Path.Combine(work, "set");

            var root = RepositoryRoot();
            using var python = Process.Start(new ProcessStartInfo("python3",
                ["-I", Path.Combine(root, "tools", "corpus-replay", "extract.py"), Path.Combine(work, "in"), set, "--model", "new-model"])
            { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 })!;
            var printed = python.StandardOutput.ReadToEnd();
            python.WaitForExit();

            Assert.Equal(0, python.ExitCode);
            Assert.Contains("calls of new-model: 2", printed);
            Assert.Contains("repeats of new-model: 4", printed);
            var events = Event.Read(Path.Combine(set, "events.jsonl.gz")).ToList();
            Assert.Equal(["t1", "t2"], events.Where(e => e.Kind == "call").Select(e => e.Id));
            var failure = Assert.Single(events, e => e.Kind == "out" && e.Id == "t2");
            Assert.Equal(3, failure.Code);
            Assert.DoesNotContain("hunter2", failure.Text);

            var repository = Directory.CreateDirectory(Path.Combine(work, "repo", "src", "A")).Parent!.Parent!.FullName;
            foreach (var name in new[] { "a.md", "src/A/b.cs" })
                File.WriteAllLines(Path.Combine(repository, name), Enumerable.Range(0, 200).Select(i => $"line number {i}"));
            PickLayer.Run(Path.Combine(set, "events.jsonl.gz"), work, repository);

            var chosen = Assert.Single(File.ReadAllLines(Path.Combine(work, "cases.jsonl")));
            Assert.Equal("cat /repo/a.md | head -5", JsonDocument.Parse(chosen).RootElement.GetProperty("cmd").GetString());
            Assert.Contains("program rm", File.ReadAllText(Path.Combine(work, "pick.txt")));

            CompactLayer.Run(Path.Combine(set, "events.jsonl.gz"), work);
            Assert.Contains("## new-model", File.ReadAllText(Path.Combine(work, "compact.txt")));
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ps-bash.sln"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
