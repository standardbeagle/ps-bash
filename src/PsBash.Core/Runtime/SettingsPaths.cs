using PsBash.Core.Platform;

namespace PsBash.Core.Runtime;

/// <summary>
/// The settings that name a file or a folder. Each means one place for the launcher, its host and every shell they start,
/// whatever folder a script has gone to by then: a relative one is relative to the folder the first of them was started in.
/// </summary>
public static class SettingsPaths
{
    private const string SocketPrefix = "unix:";

    /// <summary>
    /// Writes the relative ones back as whole paths, so that whatever this process starts inherits those. Call it once, first
    /// thing in a process. <c>PSBASH_HOME</c> is the exception: settings paths must be absolute, so an empty or relative one
    /// is dropped and the default folder is used.
    /// </summary>
    public static void MakeAbsolute()
        => MakeAbsolute(CurrentFolder, File.Exists, Environment.GetEnvironmentVariable,
            (name, value) => Environment.SetEnvironmentVariable(name, value));

    internal static void MakeAbsolute(Func<string?> currentFolder, Func<string, bool> exists, Func<string, string?> get,
        Action<string, string?> set)
    {
        if (get("PSBASH_HOME") is { } home)
        {
            var whole = Whole(home);
            if (whole != home) set("PSBASH_HOME", whole);
        }

        foreach (var name in (string[])["PSBASH_TRACE", "PSBASH_HOST_LOG", "PSBASH_AI_CONFIG"])
            if (get(name) is { Length: > 0 } file) Set(name, file, Resolve(file));

        // A program without a folder is looked up in PATH, unless it is in the current folder.
        foreach (var name in (string[])["PSBASH_HOST", "PSBASH_NESTED_EXE"])
            if (get(name) is { Length: > 0 } program && Resolve(program) is { } path
                && (Path.GetFileName(program) != program || exists(path)))
                Set(name, program, path);

        if (get("PSBASH_STYLE_PATH") is { Length: > 0 } styles)
            Set("PSBASH_STYLE_PATH", styles, string.Join(Path.PathSeparator, styles
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(folder => Resolve(folder) ?? folder)));

        if (get("PSBASH_IPC_ENDPOINT") is { } endpoint && endpoint.Length > SocketPrefix.Length
            && endpoint.StartsWith(SocketPrefix, StringComparison.Ordinal)
            && Resolve(endpoint[SocketPrefix.Length..]) is { } socket)
            Set("PSBASH_IPC_ENDPOINT", endpoint, SocketPrefix + socket);

        // Null: relative, and the current folder is gone.
        string? Resolve(string value)
            => Whole(value) ?? (currentFolder() is { } folder ? Path.GetFullPath(value, folder) : null);

        void Set(string name, string old, string? value)
        {
            if (value is not null && value != old) set(name, value);
        }
    }

    /// <summary>The folder that holds <c>.psbash</c> and <c>.psbashrc</c>: <c>PSBASH_HOME</c> when it is a whole path, else the
    /// user's home. Null when there is none: nothing is read or kept then.</summary>
    public static string? HomeFolder() => Whole(Environment.GetEnvironmentVariable("PSBASH_HOME")) ?? UserFolder();

    /// <summary>The user's home as a whole path (a relative HOME is none), or null.</summary>
    public static string? UserFolder()
        => Whole(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? Whole(AccountNames.CurrentHomeFolder());

    /// <summary><paramref name="value"/>, in the system's own form, when it is a whole path; else null.</summary>
    public static string? Whole(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var path = OperatingSystem.IsWindows() ? WindowsPath.Normalize(value) : value;
        return Path.IsPathFullyQualified(path) ? path : null;
    }

    private static string? CurrentFolder()
    {
        try { return Environment.CurrentDirectory; }
        catch (IOException) { return null; }
    }
}
