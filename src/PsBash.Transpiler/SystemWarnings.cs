namespace PsBash.Core;

/// <summary>
/// Warnings about a system setting that makes ps-bash work around something or fail (docs/specs/system-warnings.md).
/// Every such setting gets one, also when the workaround is complete; a workaround with no downside is the default
/// behaviour, never a setting. <c>PSBASH_NO_WARN</c> hides all of them (<c>1</c>, <c>all</c>) or the ids it lists.
/// The one list of ids; the text always ends with how to hide it.
/// </summary>
public static class SystemWarnings
{
    public const string DisableVariable = "PSBASH_NO_WARN";

    /// <summary>The runtime directory leaves no room for the full socket names, so they are shortened.</summary>
    public const string LongTempPath = "long-temp-path";

    /// <summary>Windows refused a symbolic link: no Developer Mode and no elevated session.</summary>
    public const string SymlinkPrivilege = "symlink-privilege";

    /// <summary>Windows refuses a path past MAX_PATH as a working directory or a program file.</summary>
    public const string WindowsPathLimit = "windows-path-limit";

    public static bool IsEnabled(string id) => IsEnabled(id, Environment.GetEnvironmentVariable(DisableVariable));

    internal static bool IsEnabled(string id, string? setting)
    {
        foreach (var word in (setting ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (word.ToLowerInvariant() is "1" or "true" or "yes" or "on" or "all"
                || word.Equals(id, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    public static string Format(string id, string text)
        => $"ps-bash: warning: {text} (hide this warning: {DisableVariable}={id})";

    /// <summary>The line to print after a symbolic link failed for want of the Windows privilege; null when hidden.</summary>
    public static string? SymlinkPrivilegeLine() => IsEnabled(SymlinkPrivilege)
        ? Format(SymlinkPrivilege, "Windows allows symbolic links only with Developer Mode on "
            + "(Settings > System > For developers) or in an elevated session")
        : null;

    /// <summary>The line to print after Windows refused a directory or program for its length; null when hidden.</summary>
    public static string? WindowsPathLimitLine() => IsEnabled(WindowsPathLimit)
        ? Format(WindowsPathLimit, "Windows cannot use a directory path over 258 characters as the current directory, or start "
            + "a program whose path is over 259; commands given the long path (cat, cp, grep) still work")
        : null;

    /// <summary>
    /// True for the first caller to show <paramref name="id"/> with <paramref name="stateDirectory"/>: one marker file
    /// per id there. False when the marker cannot be written, because the warning would then repeat on every command.
    /// </summary>
    public static bool ClaimFirstShow(string id, string stateDirectory)
    {
        var marker = Path.Combine(stateDirectory, "warned-" + id);
        try
        {
            if (File.Exists(marker)) return false;
            using var _ = new FileStream(marker, FileMode.CreateNew, FileAccess.Write);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
