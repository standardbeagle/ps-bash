namespace PsBash.Core;

/// <summary>
/// The folder bash's <c>/tmp</c> names in the command that runs now, and the folder for that shell's own scratch files
/// (process substitutions, <c>mktemp</c> without a template).
/// <para>
/// Both belong to the CALLER of the command and are fixed when it starts (<see cref="Fix"/>), as Git Bash fixes <c>/tmp</c>
/// when the shell starts: a script that empties or changes <c>TEMP</c> changes the variable its programs get, never where its
/// own <c>/tmp</c> is. They are not the shared host's (<see cref="HostTempPath"/>) nor the caller's before.
/// </para>
/// <para>
/// Windows: the folder <see cref="TempFolder"/> finds, for both. Elsewhere <c>/tmp</c> is <c>/tmp</c> and scratch files go to
/// <c>TMPDIR</c>. Kept in AppContext, not in a field: this assembly can be loaded more than once in a process, and the
/// module's scripts read it too. One value per process is enough because the host runs one command at a time; a shell inside
/// this process (a subshell, <c>eval</c>, a nested <c>bash -c</c>) has its parent's, and a job in a process of its own is
/// handed them (<see cref="Adopt"/>).
/// </para>
/// </summary>
public static class ShellTmp
{
    public const string TmpKey = "PsBash.ShellTmp";
    public const string ScratchKey = "PsBash.ShellScratch";

    /// <summary>A command starts: its <c>/tmp</c> is the one <paramref name="get"/> (default: this session's store or process environment) names.</summary>
    public static void Fix(Func<string, string?>? get = null)
    {
        var folder = TempFolder.Find(get ?? ScalarOverlay.SessionValue);
        Adopt(OperatingSystem.IsWindows() ? folder : "/tmp", folder);
    }

    /// <summary>Takes over the values of the shell that started this one. Null or empty: that shell had none.</summary>
    public static void Adopt(string? tmp, string? scratch)
    {
        AppContext.SetData(TmpKey, tmp ?? "");
        AppContext.SetData(ScratchKey, scratch ?? "");
    }

    /// <summary>The folder <c>/tmp</c> names, without a separator at the end; null when there is none.</summary>
    public static string? TryDir() => Read(TmpKey);

    /// <summary>The folder <c>/tmp</c> names.</summary>
    /// <exception cref="NoTempFolderException">There is none. Never answer with an empty text: <c>/tmp/x</c> is then <c>/x</c>.</exception>
    public static string Dir() => TryDir() ?? throw None("/tmp");

    /// <summary>The folder for this shell's scratch files; null when there is none.</summary>
    public static string? TryScratch() => Read(ScratchKey);

    /// <summary>The folder for this shell's scratch files.</summary>
    /// <exception cref="NoTempFolderException">There is none.</exception>
    public static string Scratch() => TryScratch() ?? throw None("ps-bash");

    /// <summary>
    /// Told when a command asked for a folder there is not, before the exception leaves: PsBash.Cmdlets sets the shell's status
    /// (<c>NoTempFolderStatus</c>). An exception alone ends the statement and leaves the status of the command before.
    /// An <see cref="Action"/> under this AppContext key, not a property: setting a property as the module loads would load
    /// this assembly with it, and importing the module must not.
    /// </summary>
    public const string OnNoneKey = "PsBash.ShellTmp.OnNone";

    private static NoTempFolderException None(string who)
    {
        (AppContext.GetData(OnNoneKey) as Action)?.Invoke();
        return new NoTempFolderException(who);
    }

    // Nothing fixed it: the module was imported into a PowerShell of the user's. Its first use fixes it.
    private static string? Read(string key)
    {
        if (AppContext.GetData(key) is not string value)
        {
            Fix();
            value = (string)AppContext.GetData(key)!;
        }
        return value.Length == 0 ? null : value;
    }
}
