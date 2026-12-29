using System.Text;

namespace PsBash.Testing;

/// <summary>
/// The source files of <c>PsEmitter</c> and <c>PsBuild</c>, for guards that read them. Each class is split over files by
/// subject (<c>PsEmitter.Arrays.cs</c>, <c>PsBuild.Variables.cs</c>), so a guard that opens one file by name stops looking
/// at whatever moves out of it.
/// </summary>
public static class EmitterSources
{
    /// <summary>Every file of <c>PsEmitter</c> under the repository <paramref name="root"/>, <c>PsEmitter.cs</c> first.</summary>
    public static IReadOnlyList<string> PsEmitterFiles(string root) => PartsOf(root, "PsEmitter");

    /// <summary>Every file of <c>PsBuild</c> under the repository <paramref name="root"/>, <c>PsBuild.cs</c> first.</summary>
    public static IReadOnlyList<string> PsBuildFiles(string root) => PartsOf(root, "PsBuild");

    /// <summary>Whether <paramref name="path"/> names a file of <c>PsBuild</c>.</summary>
    public static bool IsPsBuild(string path) => IsPartOf(path, "PsBuild");

    /// <summary>The text of <paramref name="files"/>, one after another. Latin-1, as <c>PsEmitter.cs</c> holds bytes that
    /// are not UTF-8: only the ASCII in it can be compared.</summary>
    public static string ReadAll(IEnumerable<string> files) =>
        string.Join("\n", files.Select(f => File.ReadAllText(f, Encoding.Latin1)));

    private static bool IsPartOf(string path, string type) =>
        Path.GetFileName(path) is var name && name.EndsWith(".cs", StringComparison.Ordinal)
        && name.StartsWith(type + ".", StringComparison.Ordinal);

    private static IReadOnlyList<string> PartsOf(string root, string type)
    {
        string first = type + ".cs";
        var files = Directory.EnumerateFiles(Path.Combine(root, "src", "PsBash.Transpiler", "Parser"), type + "*.cs")
            .Where(f => IsPartOf(f, type))
            .OrderBy(f => Path.GetFileName(f) != first).ThenBy(f => f, StringComparer.Ordinal).ToList();
        if (files.Count == 0 || Path.GetFileName(files[0]) != first)
            throw new InvalidOperationException(first + " not found under " + root);
        return files;
    }
}
