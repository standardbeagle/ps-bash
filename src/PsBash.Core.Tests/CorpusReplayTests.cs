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
    [InlineData("sed -n '10,20p;/foo/,+3{s|a/b|c|gp;d}' a.txt")]
    [InlineData("sed -E -e 's/(a|b)+/\\1/' -e '$d' a.txt")]
    [InlineData("a[1]=2; b=$((a[1] * (3 + 1))); echo $b")]
    [InlineData("cat <<X\n$(( (1 + 2) * 3 ))\nX")]
    [InlineData("awk -F: -v n=3 '$2 > n || /a|b/ {print $1, \"a > b\"}' a.txt 2>&1")]
    [InlineData("[[ $x =~ ^(a|b)$ ]] && f() { echo a; }; f")]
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
    [InlineData("PATH=.; cat a")]
    [InlineData("export PATH=.; cat a")]
    [InlineData("read PATH < a; cat a")]
    [InlineData("a[$(rm a)]=1")]
    [InlineData("cat <<X\n$((1+1)) $(rm a)\nX")]
    [InlineData("echo $(( $((1)) + $(rm a) ))")]
    [InlineData("echo ${x/$((1))/$(rm a)}")]
    [InlineData("case $x in $((1))$(rm a)) ;; esac")]
    [InlineData("echo {a,$((1))$(rm a)}")]
    [InlineData("find . -exec echo {} + -exec rm {} +")]
    [InlineData("rm() { :; }; find . -exec rm {} +")]
    [InlineData("rm() { :; }; command rm a")]
    [InlineData("sed -n -e 1p -e \"$script\" a.txt")]
    [InlineData("sed 's|a|date|e' a.txt")]
    [InlineData("sed 's|a|b|w out' a.txt")]
    [InlineData("sed 'e id' a.txt")]
    [InlineData("sed '1{e id\n}' a.txt")]
    [InlineData("sed -s -i.bak p a.txt")]
    [InlineData("git -ccore.pager=x log")]
    [InlineData("git --config-env=core.pager=X log")]
    [InlineData("git --exec-path=/tmp/case log")]
    [InlineData("git --git-dir=/tmp/case log")]
    [InlineData("cat < /dev/tcp/localhost/80")]
    [InlineData("tail -f a.log")]
    [InlineData("f() { rm a; }; f")]
    [InlineData("rm a; rm() { :; }")]
    [InlineData("cat <<X\n$((rm a) )\nX")]
    [InlineData("echo ${x/$((rm a) )/y}")]
    [InlineData("a[$((rm a) )]=1")]
    [InlineData("[[ 'a[$(rm a)]' -eq 0 ]]")]
    [InlineData("[[ x =~ `rm a` ]]")]
    [InlineData("x='a[$(rm a)]'; echo $((x))")]
    [InlineData("echo \"${!a[$(rm a)]}\"")]
    [InlineData("awk -v n=1 \"$script\" a.txt")]
    [InlineData("awk -F : \"$script\" a.txt")]
    [InlineData("awk -v f=/tmp/x '{print > f}' a.txt")]
    [InlineData("awk '{f=\"/tmp/x\"; print \"a;b\" > f}' a.txt")]
    [InlineData("awk '{print | c}' a.txt")]
    [InlineData("awk -f p.awk a.txt")]
    [InlineData("echo hi > 1")]
    [InlineData("cat a.txt >> 2")]
    [InlineData("echo hi > -")]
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
                Call("m4", "t4", "new-model", "cat \"$dir/secret/plan.md\"; exit 1"),
                Result("t4", string.Concat(Enumerable.Range(0, 400).Select(i => $"plain row {i} holds word{i}x\n")), failed: true),
                Call("m5", "t5", "new-model", "grep word150x a"), // a line that was left out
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
            Assert.Contains("calls of new-model: 4", printed);
            Assert.Contains("repeats of new-model: 6", printed);
            var events = Event.Read(Path.Combine(set, "events.jsonl.gz")).ToList();
            Assert.Equal(["t1", "t2", "t4", "t5"], events.Where(e => e.Kind == "call").Select(e => e.Id));
            var failure = Assert.Single(events, e => e.Kind == "out" && e.Id == "t2");
            Assert.Equal(3, failure.Code);
            Assert.DoesNotContain("hunter2", failure.Text);

            var repository = Directory.CreateDirectory(Path.Combine(work, "repo", "src", "A")).Parent!.Parent!.FullName;
            foreach (var name in new[] { "a.md", "src/A/b.cs" })
                File.WriteAllLines(Path.Combine(repository, name), Enumerable.Range(0, 200).Select(i => $"line number {i}"));
            PickLayer.Run(Path.Combine(set, "events.jsonl.gz"), work, repository);

            var chosen = File.ReadAllLines(Path.Combine(work, "cases.jsonl")).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("cmd").GetString()!).ToList();
            Assert.Equal("cat /repo/a.md | head -5", chosen[0]);
            Assert.DoesNotContain(chosen, c => c.Contains("secret"));
            Assert.Contains("program rm", File.ReadAllText(Path.Combine(work, "pick.txt")));

            CompactLayer.Run(Path.Combine(set, "events.jsonl.gz"), work);
            Assert.Contains("## new-model", File.ReadAllText(Path.Combine(work, "compact.txt")));
            var loss = Assert.Single(File.ReadAllLines(Path.Combine(work, "compact-losses.tsv")));
            Assert.StartsWith("t4\t", loss);
            Assert.EndsWith("\tname\tword150x", loss);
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
