namespace PsBash.Host.Runtime;

/// <summary>
/// The home and temporary folders a shared host opens its runspaces with: its own, never a caller's.
/// <para>PowerShell reads them from the process environment when a runspace OPENS (HOME and the XDG folders for its cache and
/// modules, the temporary folder for its <c>Temp:</c> drive), and that environment is the caller's while a command runs
/// (SdkWorker, docs/specs/environment-model.md). REGRESSION: nothing put the host's own back, so the spare runspaces for the
/// NEXT commands opened with what the last caller had. After a few commands with a HOME that cannot be created
/// (<c>HOME=/dev/null/x</c>) every other caller's command ended with "worker failure", and a temporary folder that did not
/// exist printed "The specified drive root ... does not exist" in a later command's output.</para>
/// <para>So: the host's values come back when a command ends (<see cref="Restore"/>, still under the execution lease), a spare
/// is opened only while they are in place, and one during whose opening they changed is thrown away (<see cref="WorkerPool{T}"/>).
/// Not covered: a command that sets one of them and puts it back, both while a spare opens.</para>
/// </summary>
internal static class HostFolders
{
    private static readonly string[] Names = OperatingSystem.IsWindows()
        ? ["USERPROFILE", "HOME", "TMP", "TEMP"]
        : ["HOME", "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "TMPDIR"];

    private static string?[]? _own;
    private static int _restores;

    /// <summary>Remember the present values as the host's. Once, before the first runspace opens; a host that never calls this
    /// (a stateful session, whose environment is its user's) is left alone by everything here.</summary>
    public static void Keep() => _own = Read();

    /// <summary>True while the process has the host's own folders, so a runspace may open for whoever comes next.</summary>
    public static bool InPlace => _own is not { } own || own.AsSpan().SequenceEqual(Read());

    /// <summary>How often a command's folders were replaced: a runspace whose opening saw this change is not to be used.</summary>
    public static int Restores => Volatile.Read(ref _restores);

    /// <summary>A command has ended: the host's own folders are back. Only under the execution lease.</summary>
    public static void Restore()
    {
        if (_own is not { } own || InPlace) return;
        Interlocked.Increment(ref _restores); // first: a runspace that is opening now has seen the caller's
        for (var i = 0; i < Names.Length; i++)
            Environment.SetEnvironmentVariable(Names[i], own[i]);
    }

    /// <summary>Tests only: nothing is kept any more.</summary>
    internal static void Forget() => _own = null;

    private static string?[] Read() => Array.ConvertAll(Names, Environment.GetEnvironmentVariable);
}
