using System.Diagnostics;
using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// gtui's terminal-free half (<see cref="GitTuiModel"/>): porcelain <c>-z</c> parsing, the keymap, the git command each
/// action plans, and staging against a real throwaway repository (skipped without git). The interactive loop is
/// covered by the PTY tests. Oracle note (qa-rubric Directive 1): the expected index states are what git itself reports
/// after the equivalent <c>git add -A</c> / <c>git reset</c>, read back with <c>git status --porcelain=v1 -z</c>.
/// </summary>
public class GitTuiModelTests
{
    // ── parsing ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParsePorcelainZ_NamesArriveUnquoted()
    {
        var z = "## main\0 M a b.txt\0?? ünïcödé.txt\0?? new\nline.txt\0R  new name.txt\0old name.txt\0MM staged.txt\0";
        var (branch, entries) = GitTuiModel.ParsePorcelainZ(z);

        Assert.Equal("main", branch);
        Assert.Equal(5, entries.Count);
        Assert.Equal(new GitTuiModel.Entry(' ', 'M', "a b.txt", null), entries[0]);
        Assert.Equal("ünïcödé.txt", entries[1].Path);
        Assert.Equal("new\nline.txt", entries[2].Path);
        Assert.Equal(new GitTuiModel.Entry('R', ' ', "new name.txt", "old name.txt"), entries[3]);
        Assert.Equal(new GitTuiModel.Entry('M', 'M', "staged.txt", null), entries[4]);
    }

    [Fact]
    public void ToRow_Rename_ShowsBothNamesAndKeepsTheNewPath()
    {
        var row = GitTuiModel.ToRow(new GitTuiModel.Entry('R', ' ', "new name.txt", "old name.txt"));
        Assert.Equal("new name.txt", row.Properties["Path"].Value);
        Assert.Equal("old name.txt", row.Properties["OrigPath"].Value);
        Assert.Equal("R  old name.txt -> new name.txt", row.Properties["BashText"].Value);
        Assert.Equal("new name.txt", GitTuiModel.KeyOf(row));
    }

    // ── keys ──────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(ConsoleKey.Q, 'q', GitTuiModel.GitTuiAction.Quit)]
    [InlineData(ConsoleKey.Escape, '\0', GitTuiModel.GitTuiAction.Quit)]
    [InlineData(ConsoleKey.S, 's', GitTuiModel.GitTuiAction.Stage)]
    [InlineData(ConsoleKey.U, 'u', GitTuiModel.GitTuiAction.Unstage)]
    [InlineData(ConsoleKey.Spacebar, ' ', GitTuiModel.GitTuiAction.ToggleStage)]
    [InlineData(ConsoleKey.Enter, '\r', GitTuiModel.GitTuiAction.ToggleExpand)]
    [InlineData(ConsoleKey.R, 'r', GitTuiModel.GitTuiAction.Refresh)]
    [InlineData(ConsoleKey.X, 'x', GitTuiModel.GitTuiAction.None)]
    internal void Decide_SeparatesStageUnstageAndToggle(ConsoleKey key, char ch, GitTuiModel.GitTuiAction expected)
    {
        Assert.Equal(expected, GitTuiModel.Decide(key, ch));
    }

    // ── what each action runs ─────────────────────────────────────────────────────────────────

    private static PSObject Row(char x, char y, string path, string? orig = null)
        => GitTuiModel.ToRow(new GitTuiModel.Entry(x, y, path, orig));

    [Fact]
    public void Toggle_OnPartlyStagedFile_StagesTheRest()
    {
        // MM: staged and unstaged changes. Space must stage the rest, never drop the staged part.
        Assert.Equal(new[] { "add", "-A", "--", ":(top,literal)staged.txt" },
            GitTuiModel.PlanFor(GitTuiModel.GitTuiAction.ToggleStage, Row('M', 'M', "staged.txt"), unborn: false));
    }

    [Fact]
    public void Toggle_OnFullyStagedFile_Unstages()
    {
        Assert.Equal(new[] { "reset", "-q", "--", ":(top,literal)a.txt" },
            GitTuiModel.PlanFor(GitTuiModel.GitTuiAction.ToggleStage, Row('M', ' ', "a.txt"), unborn: false));
    }

    [Fact]
    public void Stage_OnFullyStagedFile_DoesNothing()
    {
        Assert.Null(GitTuiModel.PlanFor(GitTuiModel.GitTuiAction.Stage, Row('A', ' ', "a.txt"), unborn: false));
    }

    [Fact]
    public void Unstage_OnUntrackedFile_DoesNothing()
    {
        Assert.Null(GitTuiModel.PlanFor(GitTuiModel.GitTuiAction.Unstage, Row('?', '?', "junk.txt"), unborn: false));
    }

    [Fact]
    public void Stage_UnstagedDeletion_UsesAddAll()
    {
        Assert.Equal(new[] { "add", "-A", "--", ":(top,literal)gone.txt" },
            GitTuiModel.PlanFor(GitTuiModel.GitTuiAction.Stage, Row(' ', 'D', "gone.txt"), unborn: false));
    }

    [Fact]
    public void Unstage_Rename_GivesBothNamesBack()
    {
        Assert.Equal(new[] { "reset", "-q", "--", ":(top,literal)new.txt", ":(top,literal)old.txt" },
            GitTuiModel.PlanFor(GitTuiModel.GitTuiAction.Unstage, Row('R', ' ', "new.txt", "old.txt"), unborn: false));
    }

    [Fact]
    public void Unstage_InARepositoryWithNoCommit_RemovesFromTheIndex()
    {
        Assert.Equal(new[] { "rm", "--cached", "-r", "-q", "--", ":(top,literal)a.txt" },
            GitTuiModel.PlanFor(GitTuiModel.GitTuiAction.Unstage, Row('A', ' ', "a.txt"), unborn: true));
    }

    [Fact]
    public void BranchHeader_IsNeverActedOn()
    {
        var header = InvokeBashGitCommand.MakeStatus("main", ' ', ' ', "main", "branch", "branch", false, "## main");
        Assert.Null(GitTuiModel.PlanFor(GitTuiModel.GitTuiAction.ToggleStage, header, unborn: false));
    }

    // ── against real git ──────────────────────────────────────────────────────────────────────

    [SkippableFact]
    public void Stage_QuotedNames_StageAndFetchBack()
    {
        Skip.IfNot(GitAvailable(), "git is not installed");
        var repo = NewRepo();
        try
        {
            var names = new List<string> { "a b.txt", "ünïcödé.txt", "a[1].txt" };
            if (!OperatingSystem.IsWindows())
            {
                names.Add("new\nline.txt"); // not a legal Windows file name
            }

            foreach (var n in names)
            {
                File.WriteAllText(Path.Combine(repo, n), "x\n");
            }

            var status = GitTuiModel.FetchStatus(repo);
            Assert.Null(status.Error);
            foreach (var n in names)
            {
                var row = status.Rows.Single(r => GitTuiModel.KeyOf(r) == n);
                var (ok, message) = GitTuiModel.Apply(repo, GitTuiModel.GitTuiAction.Stage, row, unborn: false);
                Assert.True(ok, message);
            }

            var after = GitTuiModel.FetchStatus(repo).Rows;
            foreach (var n in names)
            {
                var row = after.Single(r => GitTuiModel.KeyOf(r) == n);
                Assert.Equal("A", row.Properties["Index"].Value);
            }
        }
        finally { Cleanup(repo); }
    }

    [SkippableFact]
    public void Toggle_OnMM_KeepsTheStagedChangeAndStagesTheRest()
    {
        Skip.IfNot(GitAvailable(), "git is not installed");
        var repo = NewRepo();
        try
        {
            File.WriteAllText(Path.Combine(repo, "tracked.txt"), "a\nstaged\n");
            Git(repo, "add", "tracked.txt");
            File.WriteAllText(Path.Combine(repo, "tracked.txt"), "a\nstaged\nunstaged\n");
            var row = GitTuiModel.FetchStatus(repo).Rows.Single(r => GitTuiModel.KeyOf(r) == "tracked.txt");
            Assert.Equal("MM", $"{row.Properties["Index"].Value}{row.Properties["Work"].Value}");

            Assert.True(GitTuiModel.Apply(repo, GitTuiModel.GitTuiAction.ToggleStage, row, unborn: false).Ok);

            var after = GitTuiModel.FetchStatus(repo).Rows.Single(r => GitTuiModel.KeyOf(r) == "tracked.txt");
            Assert.Equal("M", after.Properties["Index"].Value);
            Assert.Equal(string.Empty, after.Properties["Work"].Value);
            Assert.Equal("a\nstaged\nunstaged\n", GitOut(repo, "show", ":tracked.txt"));
        }
        finally { Cleanup(repo); }
    }

    [SkippableFact]
    public void Unstage_FromASubdirectory_UsesTheRepositoryRelativePath()
    {
        Skip.IfNot(GitAvailable(), "git is not installed");
        var repo = NewRepo();
        try
        {
            Directory.CreateDirectory(Path.Combine(repo, "sub"));
            File.WriteAllText(Path.Combine(repo, "sub", "f.txt"), "x\n");
            Git(repo, "add", "sub/f.txt");
            var sub = Path.Combine(repo, "sub");

            var row = GitTuiModel.FetchStatus(sub).Rows.Single(r => GitTuiModel.KeyOf(r) == "sub/f.txt");
            var (ok, message) = GitTuiModel.Apply(sub, GitTuiModel.GitTuiAction.Unstage, row, unborn: false);
            Assert.True(ok, message);

            // Untracked again; git lists a wholly untracked directory as the directory (status.showUntrackedFiles=normal).
            var after = GitTuiModel.FetchStatus(sub).Rows;
            Assert.DoesNotContain(after, r => GitTuiModel.KeyOf(r) == "sub/f.txt");
            Assert.Equal("?", after.Single(r => GitTuiModel.KeyOf(r) == "sub/").Properties["Index"].Value);
        }
        finally { Cleanup(repo); }
    }

    [SkippableFact]
    public void FetchStatus_NotARepository_ReportsGitsError()
    {
        Skip.IfNot(GitAvailable(), "git is not installed");
        var dir = Path.Combine(Path.GetTempPath(), "psbash-nogit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // GIT_CEILING_DIRECTORIES is not set by RunGitCapture, so a temp dir inside a repo would be found; the
            // system temp dir is not inside one on CI or dev boxes.
            var status = GitTuiModel.FetchStatus(dir);
            Assert.Empty(status.Rows);
            Assert.Contains("not a git repository", status.Error ?? string.Empty);
        }
        finally { Cleanup(dir); }
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────

    private static string NewRepo()
    {
        var dir = Path.Combine(Path.GetTempPath(), "psbash-gtui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(dir, "tracked.txt"), "a\n");
        Git(dir, "add", "tracked.txt");
        Git(dir, "commit", "-m", "initial");
        return dir;
    }

    private static void Git(string repo, params string[] args) => GitOut(repo, args);

    private static string GitOut(string repo, params string[] args)
    {
        var psi = new ProcessStartInfo(GitExe)
        {
            WorkingDirectory = repo,
            UseShellExecute = false,
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_AUTHOR_NAME"] = "psbash-test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = "test@psbash.local";
        psi.Environment["GIT_COMMITTER_NAME"] = "psbash-test";
        psi.Environment["GIT_COMMITTER_EMAIL"] = "test@psbash.local";
        psi.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(repo, ".gitconfig-none");
        psi.Environment["GIT_CONFIG_SYSTEM"] = Path.Combine(repo, ".gitconfig-none");
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit(PsBash.Testing.HangGuard.LimitMs);
        return stdout;
    }

    private static readonly string GitExe = FindOnPath(OperatingSystem.IsWindows() ? "git.exe" : "git") ?? "git";

    private static string? FindOnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (Path.IsPathRooted(candidate) && File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static bool GitAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(GitExe, "--version")
            {
                UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
                RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            });
            if (p is null) return false;
            p.WaitForExit(PsBash.Testing.HangGuard.LimitMs);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void Cleanup(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
        catch { /* best effort */ }
    }
}
