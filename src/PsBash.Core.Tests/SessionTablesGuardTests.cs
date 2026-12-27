using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Core.Tests;

/// <summary>
/// The host reuses sessions (runspaces) for nested shells and background jobs, one user after another. State kept in a
/// table beside the session is not put back with its variables, so SessionTables starts each such table at every
/// hand-out. This guard knows them all: a new table keyed by a session fails here until it is started there, or listed with the
/// reason why it need not be. REGRESSION: the shopt options were in such a table, and <c>nullglob</c> set in one nested shell
/// was on in another caller's.
/// Oracle note (qa-rubric Directive 1): a repo-structure invariant with no bash equivalent, so a source check is the
/// justified oracle.
/// </summary>
public class SessionTablesGuardTests
{
    private static readonly (string File, string Started, string Reason)[] Inventory =
    [
        ("InvokeBashShoptCommand.cs", "InvokeBashShoptCommand.StartFor(", "options"),
        ("InvokeBashUmaskCommand.cs", "InvokeBashUmaskCommand.StartFor(", "mask"),
        ("ShellReader.cs", "ShellReader.StartFor(", "command counter"),
        ("VarFrameStack.cs", "VarFrameStack.StartFor(", "function frames"),
        ("CommandHashTable.cs", "CommandHashTable.StartFor(", "the paths of commands already run"),
        ("BashJobRunspaces.cs", "", "the pool's own: each session's baseline, and the order of its jobs' first writes"),
        ("BashRuntime.cs", "", "$$ of a nested shell: attached for it and removed at its end (NestedShell)"),
        ("BashShellState.cs", "", "readonly names, attributes, namerefs: attached for a nested shell and removed at its end (NestedShell)"),
        ("NestedShell.cs", "", "how a nested shell reports its end: attached for it and removed at its end"),
        ("ScalarOverlay.cs", "", "variables and exports: a new store is attached at every start (NestedShell, NewJob)"),
        ("BashFdTable.cs", "", "descriptors: a table of its own (AttachNested, AttachCopy) or, for a lazy producer, the starter's (ShareWith); let go at its end (Release)"),
        ("SessionDirectory.cs", "", "the folder a cd entered that the location cannot: forgotten when the runspace is given back (BashJobRunspaces.Release)"),
        ("ChildSpawnCount.cs", "", "attached for one measurement and removed after it"),
        ("ShellSecrets.cs", "", "registered by an embedding app for its own sessions, never for a pooled one"),
        ("HostTerminal.cs", "", "registered by an embedding app for its own sessions, never for a pooled one"),
    ];

    private static readonly Regex Table = new(
        @"ConditionalWeakTable<\s*(?:System\.Management\.Automation\.Runspaces\.)?(?:Runspace|object)\s*,", RegexOptions.Compiled);

    [Fact]
    public void EveryTableKeyedByASession_IsStartedAtTheHandOut_OrSaysWhyNot()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (rel.Contains(".Tests/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal) || rel.Contains("/bin/", StringComparison.Ordinal)) continue;
            if (Table.IsMatch(File.ReadAllText(file))) found.Add(Path.GetFileName(file));
        }
        var owner = File.ReadAllText(Path.Combine(src, "PsBash.Cmdlets", "SessionTables.cs"));
        var unknown = found.Where(f => Inventory.All(e => e.File != f)).Order().ToList();
        var stale = Inventory.Where(e => !found.Contains(e.File)).Select(e => e.File).ToList();
        var missing = Inventory.Where(e => e.Started.Length > 0 && !owner.Contains(e.Started, StringComparison.Ordinal)).Select(e => e.Started).ToList();

        Assert.True(unknown.Count == 0, "A table keyed by a session that the hand-out does not know (start it in SessionTables, or list it here with the reason): " + string.Join(", ", unknown));
        Assert.True(stale.Count == 0, "No such table any more, remove it from the inventory: " + string.Join(", ", stale));
        Assert.True(missing.Count == 0, "SessionTables does not call: " + string.Join(", ", missing));
        Assert.Contains("SessionTables.StartFor(", File.ReadAllText(Path.Combine(src, "PsBash.Cmdlets", "BashJobRunspaces.cs")));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ps-bash.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("ps-bash.sln not found above the test binary");
    }
}
