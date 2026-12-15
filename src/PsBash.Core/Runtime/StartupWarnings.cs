using PsBash.Core.Runtime.Ipc;

namespace PsBash.Core.Runtime;

/// <summary>
/// The <see cref="SystemWarnings"/> the launcher can tell from its own environment. <c>ps-bash host status</c> lists
/// those that apply now; a command prints each once per user (marker in <c>~/.psbash</c>), so a script's stderr does
/// not carry it on every call.
/// </summary>
public static class StartupWarnings
{
    /// <summary>The warnings that apply to this process's environment and are not hidden.</summary>
    public static IReadOnlyList<(string Id, string Line)> Active()
    {
        if (!SystemWarnings.IsEnabled(SystemWarnings.LongTempPath) || !(IpcTransportFactory.SocketsAreMoved() || IpcTransportFactory.RuntimeDirectoryIsLong())) return [];
        var dir = PsBashRuntimeDirectory.GetPath();
        var setting = OperatingSystem.IsWindows() ? "TEMP"
            : string.IsNullOrWhiteSpace(HostTempPath.XdgRuntimeDir()) ? "TMPDIR" : "XDG_RUNTIME_DIR";
        return [(SystemWarnings.LongTempPath, SystemWarnings.Format(SystemWarnings.LongTempPath,
            $"the runtime directory '{dir}' is long, so "
            + (IpcTransportFactory.SocketsAreMoved()
                ? $"the control sockets are in '{IpcTransportFactory.SocketDirectory()}' instead"
                : "socket names are shortened")
            + $" to fit the system's {IpcTransportFactory.UnixSocketPathBudget()}-character limit; a shorter {setting} avoids it"))];
    }

    /// <summary>Writes each active warning this user has not seen yet. Never fails a command.</summary>
    public static void ShowOnce(TextWriter stderr)
    {
        try
        {
            var active = Active();
            if (active.Count == 0) return;
            var home = Environment.GetEnvironmentVariable("PSBASH_HOME") is { Length: > 0 } configured
                ? configured : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (home.Length == 0) return;
            var state = Path.Combine(home, ".psbash");
            PrivateUserFiles.EnsureDirectory(state);
            foreach (var (id, line) in active)
                if (SystemWarnings.ClaimFirstShow(id, state)) stderr.WriteLine(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a warning is never worth the command */ }
    }
}
