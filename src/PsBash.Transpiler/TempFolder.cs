namespace PsBash.Core;

/// <summary>
/// The one rule for "the folder for temporary files" an environment names. Bash's <c>/tmp</c> on Windows
/// (<see cref="ShellTmp"/>) and ps-bash's own scratch files (<see cref="HostTempPath"/>) both follow it.
/// <para>
/// A name counts only when it is a whole path and not the root of a drive or share: <c>/tmp/x</c> would otherwise be a file of
/// the working folder or <c>C:\x</c>. An empty variable is an absent one. (<see cref="Path.GetTempPath"/> must not be asked:
/// with <c>TMP</c> or <c>TEMP</c> set to nothing it returns text that is no path, and with neither set nor a
/// <c>USERPROFILE</c> the Windows folder. It also turned a short name, <c>C:\Users\RUNNER~1</c>, into the long one that the
/// system answers with once a command stands in the folder. <see cref="Find(Func{string, string?})"/> does that itself.)
/// </para>
/// <para>
/// Windows: <c>TEMP</c>, <c>TMP</c>, then the Temp folder of <c>LOCALAPPDATA</c>, of <c>USERPROFILE</c>, of the account, and
/// of Windows when it can be written. A folder the variable names need not exist (the command that uses it says so); one
/// that is only derived must. Elsewhere: <c>TMPDIR</c>, then <c>/tmp</c>.
/// </para>
/// </summary>
public static class TempFolder
{
    /// <summary>What a command that needs the folder says when there is none.</summary>
    public const string NoneMessage = "no folder for temporary files: set TEMP to a full path that is not the root of a drive";

    /// <summary>The folder this process's environment names, without a separator at the end, or null when there is none.</summary>
    public static string? Find() => Find(Environment.GetEnvironmentVariable);

    /// <inheritdoc cref="Find()"/>
    public static string? Find(Func<string, string?> get) => OperatingSystem.IsWindows()
        ? Whole(FindOnWindows(get, Directory.Exists, AccountFolder, CanWrite), Path.GetFullPath)
        : FindOnUnix(get);

    /// <summary><paramref name="folder"/> as the system spells it: long names, no <c>.</c> or <c>..</c>. Null when it has no
    /// such spelling or that is no folder below a root, never the text as it was.</summary>
    /// <param name="folder">What <see cref="FindOnWindows"/> found.</param>
    /// <param name="fullPath"><see cref="Path.GetFullPath(string)"/>. It also handles a folder that is not there yet.</param>
    internal static string? Whole(string? folder, Func<string, string> fullPath)
    {
        if (folder is null) return null;
        try { return WindowsFolder(fullPath(folder)); }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException
            or System.Security.SecurityException) { return null; }
    }

    internal static string FindOnUnix(Func<string, string?> get)
        => get("TMPDIR") is { Length: > 0 } dir && dir[0] == '/' && HasFolder(dir, 1) ? dir.TrimEnd('/') : "/tmp";

    /// <param name="get">The environment.</param>
    /// <param name="exists">Is this folder there?</param>
    /// <param name="account">A folder of the account or the system that no variable decides.</param>
    /// <param name="canWrite">Can a file be made in this folder?</param>
    internal static string? FindOnWindows(Func<string, string?> get, Func<string, bool> exists,
        Func<Environment.SpecialFolder, string> account, Func<string, bool> canWrite)
    {
        if (WindowsFolder(get("TEMP")) is { } temp) return temp;
        if (WindowsFolder(get("TMP")) is { } tmp) return tmp;
        if (Under(get("LOCALAPPDATA"), "Temp") is { } local && exists(local)) return local;
        if (Under(get("USERPROFILE"), @"AppData\Local\Temp") is { } profile && exists(profile)) return profile;
        if (Under(account(Environment.SpecialFolder.LocalApplicationData), "Temp") is { } own && exists(own)) return own;
        if (Under(account(Environment.SpecialFolder.Windows), "Temp") is { } system && exists(system) && canWrite(system)) return system;
        return null;
    }

    private static string? Under(string? folder, string rest) => WindowsFolder(folder) is { } f ? f + "\\" + rest : null;

    /// <summary><paramref name="value"/> in its native form when it is a whole Windows path that is not a root, else null.</summary>
    internal static string? WindowsFolder(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var path = WindowsPath.Backslashes(WindowsPath.Normalize(value));
        // \\?\C:\x and \\.\C:\x are C:\x to the rule below; \\?\UNC\server\share\x is a share.
        var at = path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? 4 : 0;
        int root;
        if (path.Length - at >= 3 && char.IsAsciiLetter(path[at]) && path[at + 1] == ':' && path[at + 2] == '\\')
            root = at + 3;
        else if (at == 0 && path.StartsWith(@"\\", StringComparison.Ordinal))
            root = AfterShare(path, 2);
        else if (at == 4 && path.AsSpan(4).StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
            root = AfterShare(path, 8);
        else return null;
        return root > 0 && HasFolder(path, root) ? path.TrimEnd('\\') : null;
    }

    // The index after `server\share\`, or -1 when nothing follows the share.
    private static int AfterShare(string path, int start)
    {
        var server = path.IndexOf('\\', start);
        if (server <= start) return -1;
        var share = path.IndexOf('\\', server + 1);
        return share <= server + 1 ? -1 : share + 1;
    }

    // Is a folder left once `.` and `..` are worked out? (`C:\Temp\..` is the root.) Windows drops the dots and spaces a name
    // ends with, so a name of nothing else is no folder either.
    private static bool HasFolder(string path, int start)
    {
        var depth = 0;
        foreach (var name in path[start..].Split('/', '\\'))
        {
            if (name == "..") depth = Math.Max(0, depth - 1);
            else if (name.TrimEnd('.', ' ').Length > 0) depth++;
        }
        return depth > 0;
    }

    private static string AccountFolder(Environment.SpecialFolder folder)
        => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    private static bool CanWrite(string folder)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(folder, "psb-" + Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>A command needs the folder for temporary files and there is none (<see cref="TempFolder.NoneMessage"/>).</summary>
public sealed class NoTempFolderException : IOException
{
    public NoTempFolderException(string what) : base(what + ": " + TempFolder.NoneMessage) { }
}
