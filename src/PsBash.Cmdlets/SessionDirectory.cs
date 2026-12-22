using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Runtime.CompilerServices;

namespace PsBash.Cmdlets;

/// <summary>
/// THE answer to "which folder is this shell in": the session's own (its PowerShell location), never the process's.
/// <para>
/// <b>Invariant.</b> The process's current folder is WRITTEN when a shell moves (<see cref="WorkingDirectory"/>: a program
/// that inherits it starts there) and never READ BACK as the shell's folder. A program can host several shells in one
/// process, and a background job is a runspace of the same process: all of them write that one folder, so it belongs to
/// whichever moved last. Guard: <c>SessionDirectoryGuardTests</c>.
/// </para>
/// <para>
/// <b>The location alone is not the answer either.</b> Off Windows PowerShell's location cannot enter a folder whose own
/// name holds a <c>\</c>, so after <c>cd 'x\y'</c> it still names the folder before. Work that starts from the location asks
/// <see cref="StartOf"/>, and what it starts in another runspace gets the folder through <see cref="Stand"/> or
/// <see cref="StandIn"/>. REGRESSION: <c>cd 'x\y'; bash -c 'echo n > f'</c> wrote into the previous folder.
/// </para>
/// </summary>
internal static class SessionDirectory
{
    private sealed record Unfollowed(string Entered, string? LocationBefore);

    // Off Windows PowerShell's location cannot enter a folder whose own name holds a `\` (ProviderPaths): `cd` moves the
    // process and `pwd` there and the location stays behind. That one move is remembered, so the shell's folder is still known.
    private static readonly ConditionalWeakTable<Runspace, Unfollowed> Left = new();

    /// <summary>
    /// The folder a relative name of this session means: the path <c>cd</c> went by, links kept, while it still names the
    /// session's location, else the location (moved by <c>Set-Location</c>, or by the program hosting the session).
    /// The process's folder only where there is no session or it has no file system location at all.
    /// </summary>
    public static string Of(SessionState? session)
    {
        if (session is null) return Environment.CurrentDirectory;
        var logical = LogicalOf(session);
        var location = LocationOf(session);
        if (location is null) return logical is { Length: > 0 } && Path.IsPathRooted(logical) ? logical : Environment.CurrentDirectory;
        return IsUnfollowed(logical, location) ? logical! : BashRuntime.CdBase(logical, location);
    }

    /// <summary>
    /// The folder this session's work starts in: PowerShell's location, or the folder <c>cd</c> entered where the location
    /// could not follow (<see cref="Ahead"/>). Throws what reading the location throws (no file system location).
    /// </summary>
    public static string StartOf(SessionState session) => Ahead(session) ?? session.Path.CurrentFileSystemLocation.ProviderPath;

    /// <summary>The same as text to show: PowerShell's own spelling of the location, on any provider (<c>HKLM:\...</c>).</summary>
    public static string Shown(SessionState session) => Ahead(session) ?? session.Path.CurrentLocation.Path;

    /// <summary>
    /// The folder <c>cd</c> entered while PowerShell's location stayed behind; null when the location is right. Not checked
    /// to exist: a relative name there must not mean one in the old folder.
    /// </summary>
    public static string? Ahead(SessionState? session)
        => session is not null && EntryOf(Runspace.DefaultRunspace) is { } left
           && LocationOf(session) is { } location && IsUnfollowed(LogicalOf(session), location)
            ? left.Entered : null;

    /// <summary>
    /// Whether this runspace may be in a folder its location could not follow, for code with no session at hand (a lookup
    /// hook). True too often costs nothing: what runs because of it asks <see cref="StartOf"/>.
    /// </summary>
    public static bool MayBeAhead => EntryOf(Runspace.DefaultRunspace) is not null;

    private static Unfollowed? EntryOf(Runspace? runspace)
        => !OperatingSystem.IsWindows() && runspace is not null && Left.TryGetValue(runspace, out var left) ? left : null;

    /// <summary><c>$global:__PsBashCwd</c>, what <c>pwd</c> prints; null before the first move.</summary>
    internal static string? LogicalOf(SessionState session)
    {
        var value = session.PSVariable.GetValue("global:__PsBashCwd");
        return (value is PSObject wrapped ? wrapped.BaseObject : value) as string;
    }

    /// <summary><paramref name="path"/> as a full path: a relative one from this session's folder. An unusable one is returned
    /// as it is, so that the file access that follows reports it.</summary>
    public static string FullPath(SessionState session, string path)
    {
        if (path.Length == 0 || Path.IsPathFullyQualified(path)) return path;
        try { return Path.GetFullPath(path, Of(session)); }
        catch (ArgumentException) { return path; }
    }

    /// <summary>The emitted <c>cd</c>, and a subshell's end putting its parent's folder back: moves the process to
    /// <paramref name="path"/>; null, or why the OS refused.</summary>
    public static string? Enter(string path, SessionState session)
    {
        var before = ProviderPaths.FoldsBackslash(path) ? LocationOf(session) : null;
        if (WorkingDirectory.TryEnter(path) is { } refused) return refused;
        if (OperatingSystem.IsWindows() || Runspace.DefaultRunspace is not { } rs) return null;
        if (!ProviderPaths.FoldsBackslash(path)) { Left.Remove(rs); return null; }
        Left.AddOrUpdate(rs, new Unfollowed(path, before));
        TakeOverPrograms(session);
        return null;
    }

    /// <summary>
    /// For the script text a started shell runs first: puts THIS session in <paramref name="folder"/>, which its
    /// <c>Set-Location</c> could not enter. Throws when the OS refuses it: the text after it must not run elsewhere.
    /// </summary>
    public static void StandIn(SessionState session, string folder)
    {
        if (Enter(folder, session) is { } refused) throw new InvalidOperationException($"{folder}: {refused}");
        session.PSVariable.Set("global:__PsBashCwd", folder);
    }

    /// <summary>
    /// Puts a runspace this session is about to start work in (a job, a nested shell) in <paramref name="folder"/>, which
    /// its location cannot enter. Done by the starter, not by the job's script: nothing there may call .NET before the
    /// body (<see cref="JobScript"/>). The runspace is pooled: <see cref="Forget"/> when the work ends.
    /// </summary>
    public static void Stand(Runspace runspace, string folder)
    {
        string? before;
        try { before = runspace.SessionStateProxy.Path.CurrentFileSystemLocation?.ProviderPath; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Management.Automation.RuntimeException) { before = null; }
        Left.AddOrUpdate(runspace, new Unfollowed(folder, before));
        runspace.SessionStateProxy.SetVariable("__PsBashCwd", folder);
    }

    /// <summary>Whether PowerShell's location cannot enter <paramref name="folder"/>, so a started runspace needs <see cref="Stand"/>.</summary>
    public static bool NeedsStand(string folder) => ProviderPaths.FoldsBackslash(folder);

    /// <summary>The next work of a pooled runspace starts where its own starter puts it.</summary>
    public static void Forget(Runspace runspace) => Left.Remove(runspace);

    /// <summary>The runspace's entry, to put back with <see cref="Restore"/> after one child ran elsewhere.</summary>
    internal static object? Save() => EntryOf(Runspace.DefaultRunspace);

    internal static void Restore(object? saved)
    {
        if (Runspace.DefaultRunspace is not { } rs) return;
        if (saved is Unfollowed left) Left.AddOrUpdate(rs, left);
        else Left.Remove(rs);
    }

    /// <summary>One child runs in <paramref name="folder"/> (<see cref="ChildDirectory"/>), whose name the location cannot follow.</summary>
    internal static void StandForChild(SessionState session, string folder)
    {
        if (Runspace.DefaultRunspace is { } rs) Left.AddOrUpdate(rs, new Unfollowed(folder, LocationOf(session)));
        TakeOverPrograms(session);
    }

    // PowerShell starts a program in its own location: from here on this session starts them (ProgramPaths). A job runspace
    // has its hooks from its opening.
    private static void TakeOverPrograms(SessionState session)
    {
        if (PsBash.Core.ScalarOverlay.Current is null) ProgramPaths.TakeOver(session.PSVariable.GetValue("ExecutionContext"));
    }

    private static bool IsUnfollowed(string? logical, string location)
        => ProviderPaths.FoldsBackslash(logical)
           && EntryOf(Runspace.DefaultRunspace) is { } left
           && string.Equals(left.Entered, logical, StringComparison.Ordinal)
           // The location is where it was, or where PowerShell's reading of the name (`\` as `/`) took it.
           && (string.Equals(location, left.LocationBefore, StringComparison.Ordinal)
               || string.Equals(location, logical!.Replace('\\', '/'), StringComparison.Ordinal));

    private static string? LocationOf(SessionState session)
    {
        try { return session.Path.CurrentFileSystemLocation?.ProviderPath; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Management.Automation.RuntimeException) { return null; }
    }
}
