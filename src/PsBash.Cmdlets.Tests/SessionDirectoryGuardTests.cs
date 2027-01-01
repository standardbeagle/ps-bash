using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// The process's current folder is never read as the shell's (<c>SessionDirectory</c>): every session and job of the process
/// writes it. A reader is listed here with why it means the process's own folder; anything else asks
/// <c>SessionDirectory.Of</c>.
/// PowerShell's location is not read as the shell's folder either: it cannot enter a folder whose name holds a <c>\</c>, and
/// after <c>cd 'a\b'</c> it is the folder before. <c>SessionDirectory.StartOf</c> answers where work starts, <c>Shown</c> what
/// to print (script text: <c>BashRuntime.StartFolder</c>, <c>ShownFolder</c>).
/// </summary>
public class SessionDirectoryGuardTests
{
    private static readonly Dictionary<string, (int Count, string Why)> Readers = new(StringComparer.Ordinal)
    {
        ["SessionDirectory.cs"] = (3, "the owner: code with no session, a session with no file system location, or whether the folder the process stands in was removed"),
        ["FileSystemHelpers.Destructive.cs"] = (1, "Windows: the process must leave a folder that is being removed"),
        ["ChildDirectory.cs"] = (1, "puts the process's folder back after one child"),
        ["NestedShell.cs"] = (1, "puts the process's folder back after a nested shell"),
    };

    private static readonly Dictionary<string, (int Count, string Why)> LocationReaders = new(StringComparer.Ordinal)
    {
        ["SessionDirectory.cs"] = (8, "the owner; three of them put the location back into a folder that is gone"),
        ["BashShellState.cs"] = (2, "a subshell puts the location itself back; __PsBashCwd is saved beside it"),
        ["BashJobRunspaces.cs"] = (1, "where a pooled runspace stands, to move it only when it must"),
        ["InvokeBashPushdCommand.cs"] = (2, "where Push-Location/Pop-Location went; LogicalLocation asks Ahead first"),
        ["InvokeBashPwdCommand.cs"] = (1, "`pwd -P`, on any provider; asks Ahead first"),
        ["FileSystemHelpers.Operands.cs"] = (1, "which provider the location is on; asks Ahead for the folder"),
        ["ProviderPaths.cs"] = (1, "picks a character the path does not hold; the folder is not used"),
        ["PsBash.psm1"] = (1, "the prompt hook's first value, set while the module loads"),
    };

    private static readonly Regex LocationRead = new(@"\bCurrent(?:FileSystem)?Location\b|\(Get-Location\)", RegexOptions.Compiled);

    private static readonly Regex Read = new(@"(?:\bEnvironment\.CurrentDirectory\b(?!\s*=[^=])|\bDirectory\.GetCurrentDirectory\(\))", RegexOptions.Compiled);

    [Fact]
    public void NoCmdletReadsTheProcessFolderAsTheShells() => Check(Read, Readers, "PsBash.Cmdlets");

    [Fact]
    public void NothingReadsPowerShellsLocationAsTheShellsFolder()
        => Check(LocationRead, LocationReaders, "PsBash.Cmdlets", "PsBash.Module", "PsBash.Host", "PsBash.Shell", "PsBash.Transpiler");

    private static readonly Dictionary<string, (int Count, string Why)> Starters = new(StringComparer.Ordinal)
    {
        ["SessionDirectory.cs"] = (1, "the owner, StartIn: a folder that is gone is refused with the reason"),
        ["ChildStdio.cs"] = (1, "passes on what the caller set"),
        ["DetachedProcess.cs"] = (1, "nohup's child; nohup asks ForProgram"),
    };

    private static readonly Regex Start = new(@"\bWorkingDirectory\s*=(?!=)", RegexOptions.Compiled);

    /// <summary>A cmdlet that starts a program asks <c>SessionDirectory.StartIn</c> for its folder.</summary>
    [Fact]
    public void NoCmdletPicksAProgramsFolderItself() => Check(Start, Starters, "PsBash.Cmdlets");

    /// <summary>A cmdlet that starts ps-bash refuses a folder that is gone itself: the started one's refusal looks like a command
    /// without output (<c>sed -i e</c> emptied the file).</summary>
    [Fact]
    public void WhoeverStartsAPsBash_AsksForItsFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "PsBash.Cmdlets"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var starters = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "PsBash.Cmdlets"), "*.cs")
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Where(f => f.Text.Contains("ResolvePsBashExecutable(")).ToList();
        Assert.Equal(["AwkInput.cs", "InvokeBashBashCommand.cs", "InvokeBashNohupCommand.cs", "SedFiles.cs"],
            starters.Select(f => f.Name).Order(StringComparer.Ordinal));
        Assert.All(starters, f => Assert.True(f.Text.Contains("psBash: ") || f.Text.Contains("SessionDirectory.ForPsBash("), f.Name));
    }

    private static void Check(Regex read, Dictionary<string, (int Count, string Why)> readers, params string[] projects)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "PsBash.Cmdlets"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in projects.SelectMany(p => Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", p), "*", SearchOption.AllDirectories)))
        {
            if (Path.GetExtension(file) is not (".cs" or ".ps1" or ".psm1")) continue;
            var sep = Path.DirectorySeparatorChar;
            if (file.Contains($"{sep}bin{sep}") || file.Contains($"{sep}obj{sep}")) continue;
            int n = File.ReadLines(file).Where(l => l.TrimStart() is var t && !t.StartsWith("//", StringComparison.Ordinal) && !t.StartsWith('#')).Sum(l => read.Count(l));
            if (n > 0) found[Path.GetFileName(file)] = found.GetValueOrDefault(Path.GetFileName(file)) + n;
        }
        Assert.Equal(readers.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}: {r.Value.Count}"),
            found.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}: {r.Value}"));
    }
}
