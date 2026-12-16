using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// The one way <c>cd</c>, <c>pushd</c>, <c>popd</c> and <c>env -C</c> move the process into another directory. The OS
/// can refuse a directory that exists (no search permission; on Windows a path past <c>MAX_PATH</c>), so this move
/// comes FIRST and the rest of the shell's "where am I" (location, <c>pwd</c>, <c>$PWD</c>) follows only when it worked.
/// REGRESSION: <c>cd locked 2&gt;/dev/null; rm f</c> reported success, printed the new directory from <c>pwd</c>, and
/// removed <c>f</c> in the old one.
/// </summary>
internal static class WorkingDirectory
{
    private const int FilenameExceedsRange = unchecked((int)0x800700CE);

    /// <summary>Moves the process to <paramref name="fullPath"/>: null, or bash's reason when the OS refused (nothing moved).</summary>
    public static string? TryEnter(string fullPath)
    {
        try
        {
            Environment.CurrentDirectory = fullPath;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return Reason(ex);
        }
    }

    internal static string Reason(Exception ex) => ex switch
    {
        PathTooLongException or { HResult: FilenameExceedsRange } => "File name too long" + LongPathNote(),
        DirectoryNotFoundException or FileNotFoundException => "No such file or directory",
        UnauthorizedAccessException or System.Security.SecurityException => "Permission denied",
        _ => ex.Message,
    };

    /// <summary>The warning as a second line of the diagnostic, so it goes wherever the message goes; Windows only.</summary>
    private static string LongPathNote()
        => OperatingSystem.IsWindows() && SystemWarnings.WindowsPathLimitLine() is { } line ? "\n" + line : "";
}
