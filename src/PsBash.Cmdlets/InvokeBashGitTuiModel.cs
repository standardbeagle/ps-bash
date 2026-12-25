using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// The terminal-free half of <c>gtui</c>: read the working tree's status, and stage / unstage a row. Kept apart from
/// the Strata render loop (<see cref="StyledInteractiveSession"/>) and free of any Strata reference, so the parser,
/// the keymap and the git commands are unit-tested without a terminal or a Strata build.
/// </summary>
/// <remarks>
/// <para><b>Parsing.</b> Status is read with <c>git status --porcelain=v1 -z --branch</c>: NUL-terminated records,
/// names never C-quoted, so a name with spaces, non-ASCII letters or a newline arrives as itself. A rename or copy is
/// two records, the new name first, then the old one.</para>
/// <para><b>Staging</b> (git-gui / lazygit semantics): <c>s</c> stages the row's working-tree changes
/// (<c>git add -A</c>: new, changed and deleted alike), <c>u</c> unstages its index changes, Space toggles: a row
/// with anything unstaged (or untracked) is staged, a row that is fully staged is unstaged. So Space on an <c>MM</c>
/// row stages the rest and never throws away what was already staged. Paths are passed as <c>:(top,literal)</c>
/// pathspecs: relative to the repository root as git reports them (gtui may run from a subdirectory), and never
/// read as a glob (<c>a[1].txt</c>).</para>
/// </remarks>
internal static class GitTuiModel
{
    /// <summary>A key's meaning in gtui (navigation keys are <see cref="TuiList.NavOf"/>'s).</summary>
    public enum GitTuiAction { None, Stage, Unstage, ToggleStage, ToggleExpand, Refresh, Quit }

    /// <summary>One status entry as git reported it.</summary>
    public readonly record struct Entry(char X, char Y, string Path, string? OrigPath);

    /// <summary>The status rows, or why there are none to show.</summary>
    public sealed record StatusResult(List<PSObject> Rows, string? Error);

    /// <summary>Map a keystroke to an action (pure — unit-tested; the loop wiring is not).</summary>
    public static GitTuiAction Decide(ConsoleKey key, char ch) => (key, ch) switch
    {
        (ConsoleKey.Q, _) or (ConsoleKey.Escape, _) => GitTuiAction.Quit,
        (ConsoleKey.Spacebar, _) => GitTuiAction.ToggleStage,
        (_, 's') => GitTuiAction.Stage,
        (_, 'u') => GitTuiAction.Unstage,
        (_, 'r') => GitTuiAction.Refresh,
        (ConsoleKey.Enter, _) => GitTuiAction.ToggleExpand,
        _ => GitTuiAction.None,
    };

    /// <summary>
    /// Parse <c>git status --porcelain=v1 -z --branch</c> output: the branch header (null when absent) and the
    /// entries in git's order.
    /// </summary>
    public static (string? Branch, List<Entry> Entries) ParsePorcelainZ(string? stdout)
    {
        var entries = new List<Entry>();
        string? branch = null;
        if (string.IsNullOrEmpty(stdout))
        {
            return (branch, entries);
        }

        var records = stdout.Split('\0');
        for (var i = 0; i < records.Length; i++)
        {
            var rec = records[i];
            if (rec.Length == 0)
            {
                continue;
            }

            if (rec.StartsWith("## ", StringComparison.Ordinal))
            {
                branch = rec.Substring(3);
                continue;
            }

            if (rec.Length < 4 || rec[2] != ' ')
            {
                continue;
            }

            char x = rec[0], y = rec[1];
            string? orig = null;
            if ((x is 'R' or 'C' || y is 'R' or 'C') && i + 1 < records.Length)
            {
                orig = records[++i];
            }

            entries.Add(new Entry(x, y, rec.Substring(3), orig));
        }

        return (branch, entries);
    }

    /// <summary>The status as typed <c>PsBash.GitStatusEntry</c> rows (branch header first), or git's error.</summary>
    public static StatusResult FetchStatus(string? workingDir)
    {
        var rows = new List<PSObject>();
        BashRuntime.ChildProcessResult r;
        try
        {
            r = InvokeBashGitCommand.RunGitCapture(workingDir, new[] { "status", "--porcelain=v1", "-z", "--branch" });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new StatusResult(rows, "git is not installed or not on PATH");
        }
        catch (SessionDirectory.FolderGoneException ex)
        {
            return new StatusResult(rows, ex.Message);
        }

        if (r.TimedOut)
        {
            return new StatusResult(rows, "git status timed out");
        }

        if (r.ExitCode != 0)
        {
            return new StatusResult(rows, FirstLine(r.Stderr) ?? $"git status exited {r.ExitCode}");
        }

        var (branch, entries) = ParsePorcelainZ(r.Stdout);
        if (branch is not null)
        {
            rows.Add(InvokeBashGitCommand.MakeStatus(branch, ' ', ' ', branch, "branch", "branch", false, "## " + branch));
        }

        foreach (var e in entries)
        {
            rows.Add(ToRow(e));
        }

        return new StatusResult(rows, null);
    }

    /// <summary>A status entry as a <c>PsBash.GitStatusEntry</c> row: <c>Path</c> is the current name, <c>OrigPath</c> a rename's source.</summary>
    public static PSObject ToRow(Entry e)
    {
        var (state, cls, staged) = InvokeBashGitCommand.ClassifyStatus(e.X, e.Y);
        var shown = e.OrigPath is null ? e.Path : $"{e.OrigPath} -> {e.Path}";
        var row = InvokeBashGitCommand.MakeStatus(null, e.X, e.Y, e.Path, state, cls, staged, $"{e.X}{e.Y} {shown}");
        if (e.OrigPath is not null)
        {
            row.Properties.Add(new PSNoteProperty("OrigPath", e.OrigPath));
        }

        return row;
    }

    /// <summary>The identity a row keeps across a re-fetch (its path), so the focus follows the file, not the index.</summary>
    public static string? KeyOf(PSObject row)
    {
        var cls = row.Properties["class"]?.Value?.ToString();
        return cls == "branch" ? "\0branch" : row.Properties["Path"]?.Value?.ToString();
    }

    /// <summary>Does this row have changes that <c>s</c> would stage (working tree differs, or untracked / conflicted)?</summary>
    public static bool HasUnstaged(PSObject row)
    {
        var (x, y) = Codes(row);
        return y != ' ' || x is '?' or 'U';
    }

    /// <summary>Does this row have index changes that <c>u</c> would unstage?</summary>
    public static bool HasStaged(PSObject row)
    {
        var (x, _) = Codes(row);
        return x is not ' ' and not '?' and not 'U';
    }

    /// <summary>The git arguments for an action on a row, or null when it has nothing to do (a fully staged row and
    /// <c>s</c>, the branch header). <paramref name="unborn"/>: the repository has no commit yet (no HEAD to reset to).</summary>
    public static string[]? PlanFor(GitTuiAction action, PSObject row, bool unborn)
    {
        var path = row.Properties["Path"]?.Value?.ToString();
        if (string.IsNullOrEmpty(path) || row.Properties["class"]?.Value?.ToString() == "branch")
        {
            return null;
        }

        if (action == GitTuiAction.ToggleStage)
        {
            action = HasUnstaged(row) ? GitTuiAction.Stage : GitTuiAction.Unstage;
        }

        var orig = row.Properties["OrigPath"]?.Value?.ToString();
        switch (action)
        {
            case GitTuiAction.Stage when HasUnstaged(row):
                return new[] { "add", "-A", "--", Spec(path) };
            case GitTuiAction.Unstage when HasStaged(row):
            {
                var args = unborn
                    ? new List<string> { "rm", "--cached", "-r", "-q", "--", Spec(path) }
                    : new List<string> { "reset", "-q", "--", Spec(path) };
                if (orig is not null && !unborn)
                {
                    args.Add(Spec(orig)); // a staged rename: give the old name back to the index as well
                }

                return args.ToArray();
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// Run <paramref name="action"/> (Stage / Unstage / ToggleStage) on a row. Returns the footer message: what was
    /// done, that there was nothing to do, or git's error.
    /// </summary>
    public static (bool Ok, string Message) Apply(string? workingDir, GitTuiAction action, PSObject row, bool unborn)
    {
        var plan = PlanFor(action, row, unborn);
        var name = row.Properties["Path"]?.Value?.ToString() ?? string.Empty;
        if (plan is null)
        {
            var what = action switch
            {
                GitTuiAction.Stage => "nothing to stage",
                GitTuiAction.Unstage => "nothing staged",
                _ => "nothing to do",
            };
            return (true, row.Properties["class"]?.Value?.ToString() == "branch" ? what : $"{what} in {name}");
        }

        try
        {
            var r = InvokeBashGitCommand.RunGitCapture(workingDir, plan);
            if (r.ExitCode != 0)
            {
                return (false, FirstLine(r.Stderr) ?? $"git {plan[0]} exited {r.ExitCode}");
            }

            return (true, (plan[0] == "add" ? "staged " : "unstaged ") + name);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, "git is not installed or not on PATH");
        }
        catch (SessionDirectory.FolderGoneException ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>Is the branch header one of a repository with no commit yet?</summary>
    public static bool IsUnborn(IReadOnlyList<PSObject> rows)
        => rows.Count > 0
           && rows[0].Properties["class"]?.Value?.ToString() == "branch"
           && (rows[0].Properties["Path"]?.Value?.ToString() ?? string.Empty).StartsWith("No commits yet", StringComparison.Ordinal);

    /// <summary>gtui's usage text (<c>gtui --help</c>).</summary>
    public const string Usage =
        "Usage: gtui\n" +
        "An interactive git status pane for the current repository.\n" +
        "  j/k, Up/Down     move            PgUp/PgDn, Home/End  page, first/last\n" +
        "  s                stage the file's changes (git add -A)\n" +
        "  u                unstage the file (git reset)\n" +
        "  Space            toggle: stage if anything is unstaged, else unstage\n" +
        "  Enter            show the row's detail\n" +
        "  r                refresh\n" +
        "  q, Esc, Ctrl+C   quit\n" +
        "Needs a terminal on stdin and stdout; for a static view use: psgit status | Format-Styled git";

    private static (char X, char Y) Codes(PSObject row)
    {
        var index = row.Properties["Index"]?.Value?.ToString();
        var work = row.Properties["Work"]?.Value?.ToString();
        return (string.IsNullOrEmpty(index) ? ' ' : index[0], string.IsNullOrEmpty(work) ? ' ' : work[0]);
    }

    /// <summary>A pathspec for exactly this repository-relative path: no glob, resolved from the repository root.</summary>
    private static string Spec(string path) => ":(top,literal)" + path;

    private static string? FirstLine(string? text)
        => (text ?? string.Empty).Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
}
