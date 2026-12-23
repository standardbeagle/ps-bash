using System.Runtime.InteropServices;

namespace PsBash.Testing;

/// <summary>
/// The 8.3 spelling Windows gives a folder (<c>C:\Users\RUNNER~1\…</c>), as TEMP is spelled on GitHub's machines and for an
/// account with a long name. A volume can be told to make none; a test then skips with <see cref="None"/>.
/// </summary>
public static class ShortPath
{
    /// <summary>The reason to skip with when <see cref="Of"/> answers null.</summary>
    public const string None = "this Windows volume makes no short names";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetShortPathNameW")]
    private static extern uint GetShortPathName(string longPath, char[] shortPath, uint size);

    /// <summary>The short spelling of <paramref name="folder"/>, which must exist; null when it has none.</summary>
    /// <exception cref="InvalidOperationException">It has none on GitHub's machines: a skip there would go unnoticed, and no
    /// other run covers the short spelling.</exception>
    public static string? Of(string folder)
    {
        var buffer = new char[1024];
        var length = GetShortPathName(folder, buffer, (uint)buffer.Length);
        var answer = length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : folder;
        if (!answer.Equals(folder, StringComparison.OrdinalIgnoreCase)) return answer;
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is { Length: > 0 }) throw new InvalidOperationException(None);
        return null;
    }
}
