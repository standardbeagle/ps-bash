using PsBash.Core.Runtime;

namespace PsBash.Host.Runtime;

/// <summary>
/// A HOME PowerShell can start with. When a runspace opens, PowerShell creates its cache and module folders under HOME and
/// only gets over "access denied": on a read-only file system, or under a path that is no folder, creating them fails with
/// another error and no runspace opens at all. bash does not care whether HOME exists.
/// <para>So a host whose HOME is like that uses a private folder of its own for itself. The commands it runs do not see
/// that: each request brings its own environment, HOME as the user set it included.</para>
/// <para>REGRESSION (since 0.15.8): <c>HOME=/nonexistent bash -i</c> inside a script on macOS, where <c>/</c> is read-only,
/// ended with "worker failure: Read-only file system". Before, the nested shell reused a host that was already running.</para>
/// </summary>
internal static class UsableHome
{
    private const string Prefix = "home-";
    private static string? _own;

    /// <summary>
    /// Call before the first runspace opens, on a host that serves requests. POSIX only. The folder is this process's
    /// (0700, in the user's runtime directory) and goes with it (<see cref="Remove"/>); PowerShell keeps its module cache
    /// there. What a host left that was killed is removed by the next one that needs such a folder.
    /// </summary>
    public static void Ensure()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("HOME") is not { Length: > 0 } home) return;
        if (CanHoldPowerShellsFolders(home)) return;
        var runtime = PsBashRuntimeDirectory.EnsureDirectory();
        foreach (var left in Directory.GetDirectories(runtime, Prefix + "*"))
            if (int.TryParse(Path.GetFileName(left).AsSpan(Prefix.Length), out var pid) && !IsRunning(pid)) Delete(left);
        _own = Path.Combine(runtime, Prefix + Environment.ProcessId);
        Delete(_own); // an earlier process with this pid
        PrivateUserFiles.EnsureDirectory(_own);
        Environment.SetEnvironmentVariable("HOME", _own);
    }

    /// <summary>The host ends: its private folder, when it has one, is removed.</summary>
    public static void Remove()
    {
        if (Interlocked.Exchange(ref _own, null) is { } own) Delete(own);
    }

    private static bool IsRunning(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static void Delete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not there, or the next host's turn */ }
    }

    /// <summary>
    /// Creates what PowerShell itself creates at start (its Platform.SelectProductNameForDirectory: the cache and the user's
    /// modules, unless the XDG variables name other places). False when that fails in a way PowerShell does not handle.
    /// </summary>
    internal static bool CanHoldPowerShellsFolders(string home)
    {
        try
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XDG_CACHE_HOME")))
                Directory.CreateDirectory(Path.Combine(home, ".cache", "powershell"));
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XDG_DATA_HOME")))
                Directory.CreateDirectory(Path.Combine(home, ".local", "share", "powershell", "Modules"));
            return true;
        }
        catch (UnauthorizedAccessException) { return true; } // the one PowerShell expects
        catch (IOException) { return false; }
    }
}
