using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// The process's current folder is never read as the shell's (<c>SessionDirectory</c>): every session and job of the process
/// writes it. A reader is listed here with why it means the process's own folder; anything else asks
/// <c>SessionDirectory.Of</c>.
/// </summary>
public class SessionDirectoryGuardTests
{
    private static readonly Dictionary<string, (int Count, string Why)> Readers = new(StringComparer.Ordinal)
    {
        ["SessionDirectory.cs"] = (2, "the owner: code with no session, or a session with no file system location"),
        ["BashRuntime.cs"] = (2, "whether the process's folder still exists, before a spawn"),
        ["FileSystemHelpers.cs"] = (1, "Windows: the process must leave a folder that is being removed"),
        ["ChildDirectory.cs"] = (1, "puts the process's folder back after one child"),
        ["NestedShell.cs"] = (2, "puts the process's folder back after a nested shell"),
    };

    private static readonly Regex Read = new(@"(?:\bEnvironment\.CurrentDirectory\b(?!\s*=[^=])|\bDirectory\.GetCurrentDirectory\(\))", RegexOptions.Compiled);

    [Fact]
    public void NoCmdletReadsTheProcessFolderAsTheShells()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "PsBash.Cmdlets"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "PsBash.Cmdlets"), "*.cs", SearchOption.AllDirectories))
        {
            var sep = Path.DirectorySeparatorChar;
            if (file.Contains($"{sep}bin{sep}") || file.Contains($"{sep}obj{sep}")) continue;
            int n = File.ReadLines(file).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)).Sum(l => Read.Count(l));
            if (n > 0) found[Path.GetFileName(file)] = n;
        }
        Assert.Equal(Readers.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}: {r.Value.Count}"),
            found.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}: {r.Value}"));
    }
}
