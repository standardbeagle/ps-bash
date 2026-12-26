using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Core.Tests;

/// <summary>
/// Inventory guard for docs/specs/background-jobs.md §5. A subshell (<c>BashShellState</c>) and a background
/// job (<c>BashStateSnapshot</c>) both copy the parent's shell state, and both go by one list:
/// <c>BashShellState.GlobalNames</c>. A new <c>$global:</c> the module or a cmdlet reads or writes must either be
/// in that list (so a subshell restores it and a job inherits it) or be named below as NOT shell state, with the
/// reason. Without this a new global silently leaks out of subshells and is missing from jobs.
/// Oracle note: repo-structure invariant with no bash equivalent, so a source scan is the justified oracle.
/// </summary>
public class ShellStateInventoryGuardTests
{
    /// <summary>Globals that are not per-shell state, each with why.</summary>
    private static readonly Dictionary<string, string> NotShellState = new(StringComparer.Ordinal)
    {
        ["COMPREPLY"] = "completion-function hand-off, reset before and read back by each compgen -F call",
        ["__BashExpansionFailed"] = "one-command hand-off: set by a failed expansion (bad ${!ref}, arithmetic error), read and cleared before the command runs",
        ["__BashFailGlob"] = "the line mark: cleared where an input line starts, set by a failglob error or bad substitution, read by the commands after it on the line; a subshell puts its own value back (BashShellState.LineMark), a job starts without one",
        ["LASTEXITCODE"] ="PowerShell's own; the status is carried by the command result, not copied",
        ["__psbashJobSignal"] = "one-job hand-off: set by ShellSignalTraps.Terminate in a job runspace, read once by the job wrapper's finally; EndJob drops it before the runspace is reused",
        ["PsBashVersion"] = "constant, set at module load",
        ["BashVersionInfo"] = "constant, set at module load",
        ["BASH_VERSINFO"] = "constant alias of BashVersionInfo, set at module load (so declare -p sees it)",
        ["BashVersion"] = "constant, set at module load",
        ["BashStartTime"] = "the shell's start (SECONDS base): set at module load and again by the host as each new shell starts; a script never writes it",
        ["__PsBashCwd"] = "host plumbing: the worker's working-directory request",
        ["PWD"] = "PowerShell's own: it writes it with every location change; SessionDirectory.StayIn writes it with the one Set-Location refuses",
        ["__psbashBgRunspace"] = "marks a background job's pooled runspace (set once there, never in a shell); BashShellState.Restore reads it",
        ["__psbashJobClock"] = "a background job's launch clock (JobClock), set by the job wrapper in the job's runspace only and removed with the job's globals",
        ["__BashOperandsExpanded"] = "runspace constant: the runspace runs transpiled bash, so cmdlets take operands literally (set by the host and the job wrapper)",
        ["__parentPid"] = "host plumbing: the owning process id",
        ["__BashStdIn"] = "per-command stdin plumbing, rebuilt for every command",
        ["__BashUnbound"] = "one-statement hand-off from Invoke-BashArith to the emitted nounset guard, cleared at once",
        ["__BashTestBad"] = "one-statement hand-off from Invoke-BashTestInt/[[ =~ ]] to the emitted status-2 wrapper, reset before each test",
        ["BashHookErrors"] ="diagnostic buffer, per runspace",
        ["__BashEvalDepth"] = "eval recursion counter; a job process starts at 0",
        ["__BashEvalReturn"] = "one-command hand-off: set by a return that eval text or a run-time command name ran, read and cleared by the check right after it",
        // Cleared by PsBuild.FcTakeRerun before Invoke-BashFc runs, set in its EndProcessing, taken and cleared by the next
        // statement of the same emitted text: nothing runs in between (a job or subshell starts only at a later statement).
        ["__BashFcRerun"] = "one-command hand-off: fc -s's command, from Invoke-BashFc to the emitted run-time call, cleared before and after",
        // Emitted only (PsBuild.GroupPassingReturn, not in a cmdlet): set before a redirect's block, cleared at its body's end,
        // read right after it and set again; a return that skips the body's end is all it carries.
        ["__PsBashGroupReturn"] = "one-construct hand-off: a return inside a redirect's script block, read right after the block",
        ["__BashBaselineFunctions"] = "names of the functions every host defines at startup; read by BashStateSnapshot",
        ["__BashJobOutput"] = "host plumbing: the running command's OutputMux (SdkWorker sets it per runspace); Invoke-BashBackground gives a live job a channel of it",
        ["__psbashBgJobTable"] = "module plumbing: the job table (BashBgJobTable) the psm1 builds at load; Invoke-BashBackground launches through it",
    };

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CLAUDE.md"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repo root (the dir with CLAUDE.md) not found.");
    }

    private static HashSet<string> DeclaredGlobals()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "PsBash.Cmdlets", "BashShellState.cs"));
        var block = Regex.Match(src, @"GlobalNames\s*=\s*\[(?<body>.*?)\];", RegexOptions.Singleline).Groups["body"].Value;
        return Regex.Matches(block, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<(string File, string Name)> UsedGlobals()
    {
        var root = RepoRoot();
        var files = new List<string> { Path.Combine(root, "src", "PsBash.Module", "PsBash.psm1") };
        files.AddRange(Directory.EnumerateFiles(Path.Combine(root, "src", "PsBash.Cmdlets"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")));
        foreach (var f in files)
            foreach (Match m in Regex.Matches(File.ReadAllText(f), @"[$""]global:([A-Za-z_][A-Za-z0-9_]*)"))
                yield return (Path.GetFileName(f), m.Groups[1].Value);
    }

    [Fact]
    public void EveryGlobalIsShellStateOrDeclaredNotShellState()
    {
        var declared = DeclaredGlobals();
        Assert.NotEmpty(declared);
        var unknown = UsedGlobals()
            .Where(u => !declared.Contains(u.Name) && !NotShellState.ContainsKey(u.Name))
            .Select(u => $"{u.Name} ({u.File})").Distinct().OrderBy(x => x).ToList();
        Assert.True(unknown.Count == 0,
            "New $global: state without a decision. Add it to BashShellState.GlobalNames (subshells restore it, jobs " +
            "inherit it; list it in BashStateSnapshot.NotInherited if a child must not) or to NotShellState here:\n  "
            + string.Join("\n  ", unknown));
    }

    [Fact]
    public void NotInheritedNamesAreAllDeclaredGlobals()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "PsBash.Cmdlets", "BashStateSnapshot.cs"));
        var block = Regex.Match(src, @"NotInherited\s*=\s*\[(?<body>.*?)\];", RegexOptions.Singleline).Groups["body"].Value;
        var names = Regex.Matches(block, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(names);
        var declared = DeclaredGlobals();
        Assert.All(names, n => Assert.Contains(n, declared));
    }
}
