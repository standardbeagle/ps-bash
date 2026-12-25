using System.Diagnostics;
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
/// <para>
/// <b>A folder that is gone stays the session's.</b> PowerShell refuses to go back to a folder that was removed or renamed,
/// and its location then stays wherever a child or a subshell took it. Whatever goes back to a folder, or starts work in
/// one, asks <see cref="ReturnLocation"/> or <see cref="StayIn"/>: relative names there fail, as in bash, until
/// <c>cd</c> leaves it or a folder of that name is there again.
/// REGRESSION: <c>( cd /b; GONE ); echo n > f</c> wrote <c>/b/f</c> when GONE took away the folder the shell was in.
/// </para>
/// </summary>
internal static class SessionDirectory
{
    /// <param name="Entered">The folder <c>cd</c> went to.</param>
    /// <param name="LocationBefore">Where the location stayed.</param>
    /// <param name="Follows">The folder the emitted <c>cd</c>'s own <c>Set-Location</c> is still to take the location to
    /// (<c>x/y</c> for <c>x\y</c>, when it exists): the one move that does not end the entry.</param>
    private sealed record Unfollowed(string Entered, string? LocationBefore, string? Follows = null);

    // Off Windows PowerShell's location cannot enter a folder whose own name holds a `\` (ProviderPaths): `cd` moves the
    // process and `pwd` there and the location stays behind. That one move is remembered, so the shell's folder is still
    // known, until the location moves again (LocationHook).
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
    /// <param name="followed">The caller sends the location after it with <c>Set-Location</c> (the emitted <c>cd</c>).</param>
    public static string? Enter(string path, SessionState session, bool followed = false)
    {
        if (WorkingDirectory.TryEnter(path) is { } refused) return refused;
        if (OperatingSystem.IsWindows() || Runspace.DefaultRunspace is not { } rs) return null;
        if (!ProviderPaths.FoldsBackslash(path)) { Left.Remove(rs); return null; }
        var folded = path.Replace('\\', '/');
        Note(session, path, followed && Directory.Exists(folded) ? folded : null);
        return null;
    }

    /// <summary>
    /// <c>cd</c> has entered <paramref name="folder"/> and PowerShell's location did not follow: the folder disappeared in
    /// between, or PowerShell may not read it. The session is there all the same, as in bash, and never in the folder before.
    /// A name with a <c>\</c> is <see cref="Enter"/>'s, which has noted it.
    /// </summary>
    internal static void LocationRefused(SessionState session, string folder)
    {
        if (!OperatingSystem.IsWindows() && ProviderPaths.FoldsBackslash(folder)) return;
        StayIn(session, folder);
    }

    /// <summary>
    /// A subshell's end: puts its parent back in <paramref name="folder"/>; null, or why the OS refused. A folder the
    /// location cannot enter stays the parent's also when <see cref="Enter"/> is refused: a relative name must not mean the
    /// folder the location is in.
    /// </summary>
    public static string? Return(string folder, SessionState session)
    {
        if (Enter(folder, session) is not { } refused) return null;
        if (Runspace.DefaultRunspace is not { } rs) return refused;
        if (ProviderPaths.FoldsBackslash(folder)) { Note(session, folder); return null; }
        Left.Remove(rs);
        return refused;
    }

    private static void Note(SessionState session, string folder, string? follows = null)
    {
        if (Runspace.DefaultRunspace is { } rs) Left.AddOrUpdate(rs, new Unfollowed(folder, LocationOf(session), follows));
        TakeOverPrograms(session);
    }

    /// <summary>
    /// The folder a program of this session starts in; null when the session has none (no file system location): it
    /// inherits the process's. Throws when there is no such folder: the program must not
    /// start in another one. Null also when the process is shown to stand in that very folder, removed: a program inherits it
    /// as in bash, finds no names there, and its <c>..</c> is the session's. Another removed folder holds no names
    /// either, but <c>../f</c> from there is a file the session never meant.
    /// </summary>
    public static string? ForProgram(SessionState session)
    {
        if ((Ahead(session) ?? LocationOf(session)) is not { Length: > 0 } folder) return null;
        if (Directory.Exists(folder)) return folder;
        return ProcessStandsIn(folder) ? null : throw new FolderGoneException(folder);
    }

    /// <summary>
    /// The same for a program that is ps-bash itself. It is told its folder by name, so it never runs in one that is gone, also
    /// where the process stands in that folder: throws then. Left to the started ps-bash, the refusal is only an exit status and no
    /// output, which <c>sed -i e</c> took for the command's output and wrote over the file.
    /// </summary>
    internal static string? ForPsBash(SessionState session)
        => (Ahead(session) ?? LocationOf(session)) is { Length: > 0 } folder && !Directory.Exists(folder)
            ? throw new FolderGoneException(folder) : ForProgram(session);

    /// <summary>Makes the program start where <see cref="ForProgram"/> says, or <see cref="ForPsBash"/> when it is ps-bash; throws
    /// as they do.</summary>
    internal static void StartIn(ProcessStartInfo psi, SessionState session, bool psBash = false)
        => StartIn(psi, psBash ? ForPsBash(session) : ForProgram(session));

    /// <summary>The same for a view that keeps the folder it was opened in (<see cref="ForProgram"/>'s answer then): it can be
    /// gone since. The OS would report it as a program that cannot be found.</summary>
    internal static void StartIn(ProcessStartInfo psi, string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return;
        if (!Directory.Exists(folder)) throw new FolderGoneException(folder);
        psi.WorkingDirectory = folder;
    }

    /// <summary>A program was not started, because the folder it belongs in is gone. A command says so and ends with
    /// <see cref="Status"/>, bash's for what is there and cannot be run.</summary>
    internal sealed class FolderGoneException(string folder)
        : DirectoryNotFoundException($"{Says}{folder}: No such file or directory")
    {
        public const int Status = 126;

        /// <summary>What comes before the folder. <see cref="OperandDisplay"/> leaves that folder its full name: <c>.</c> would
        /// not say which one is gone.</summary>
        public const string Says = "the current folder is gone: ";
    }

    /// <summary>Whether the folder PowerShell's location names is gone.</summary>
    internal static bool IsGone(SessionState session) => LocationOf(session) is { Length: > 0 } folder && !Directory.Exists(folder);

    /// <summary>
    /// Whether PowerShell would start this session's programs in another folder: its location is gone, and it then lets
    /// them inherit the process's.
    /// </summary>
    internal static bool WouldStartElsewhere(SessionState session) => IsGone(session) && !ProcessStandsIn(LocationOf(session)!);

    private static bool ProcessStandsIn(string folder)
    {
        try { _ = Environment.CurrentDirectory; return false; }
        catch (IOException) { /* its name is gone, the process still stands in it (never on Windows) */ }
        return IsRemovedFolderOfProcess(folder);
    }

    /// <summary>Whether <paramref name="link"/>, the kernel's name for the folder the process stands in, says that it is
    /// <paramref name="folder"/> and was removed.</summary>
    internal static bool IsRemoved(string? link, string folder)
    {
        const string removed = " (deleted)";
        return link is not null && link.EndsWith(removed, StringComparison.Ordinal)
            && string.Equals(link[..^removed.Length], PsBash.Core.PhysicalPath.Of(folder), StringComparison.Ordinal);
    }

    // Not inlined: the assembly of ProcessInfo and PhysicalPath is loaded only where a folder is gone.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsRemovedFolderOfProcess(string folder)
    {
        try { return IsRemoved(PsBash.Core.Platform.ProcessInfo.OwnFolderLink(), folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Where the session is, to go back to with <see cref="GoBack"/> after the location moved.</summary>
    internal readonly record struct Place(string Location, string Folder, object? Stand, string? Logical);

    internal static Place Here(SessionState session)
    {
        var location = session.Path.CurrentLocation;
        return new(location.Path, location.ProviderPath, Save(), LogicalOf(session));
    }

    /// <summary>Back to <paramref name="place"/>: the location (also when it is gone), and the folder it could not follow <c>cd</c> into.</summary>
    internal static void GoBack(SessionState session, Place place)
    {
        try { ReturnLocation(session, place.Location, place.Folder); }
        finally
        {
            if (!string.Equals(LogicalOf(session), place.Logical, StringComparison.Ordinal)) session.PSVariable.Set("global:__PsBashCwd", place.Logical);
            Restore(place.Stand);
        }
    }

    /// <summary>
    /// Sends the location back to <paramref name="location"/>, read there earlier with its <paramref name="folder"/> (its
    /// <c>ProviderPath</c>). A folder that is gone in the meantime becomes the session's all the same (<see cref="StayIn"/>).
    /// </summary>
    internal static void ReturnLocation(SessionState session, string location, string folder)
    {
        // Tried first, not checked first: a folder can go between a check and the move.
        // A location on another provider (a registry key) is no folder: its error is the caller's.
        bool isFolder = Path.IsPathFullyQualified(folder);
        try { session.Path.SetLocation(WildcardPattern.Escape(location)); }
        // The second: PowerShell was there already when the user's location handler threw.
        catch (Exception) when (isFolder || string.Equals(session.Path.CurrentLocation.Path, location, StringComparison.Ordinal)) { }
        // Escape leaves a "`" as it is in some PowerShell versions, and SetLocation then means another name.
        if (!isFolder || string.Equals(Path.TrimEndingDirectorySeparator(LocationOf(session) ?? ""),
                Path.TrimEndingDirectorySeparator(folder),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
        StayIn(session, folder);
    }

    /// <summary>
    /// Puts the location in <paramref name="folder"/> (a full path) although it does not exist, which <c>Set-Location</c>
    /// refuses: the state PowerShell itself keeps when the folder it is in disappears. The process does not move.
    /// </summary>
    internal static void StayIn(SessionState session, string folder)
    {
        string root = Path.GetPathRoot(folder)!;
        // On Windows a share has no drive, and a drive can be gone itself: there the location names the provider only.
        bool noDrive = OperatingSystem.IsWindows() && (root.StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(root));
        // Nearly always the folder's drive is the current one. Else PowerShell is sent to it, which it does by way of a folder.
        if (noDrive || session.Drive.Current is not { Provider.Name: "FileSystem" } drive
            || !string.Equals(drive.Root, root, StringComparison.OrdinalIgnoreCase))
            Unannounced(session, () => session.Path.SetLocation(noDrive
                ? @"Microsoft.PowerShell.Core\FileSystem::" + WildcardPattern.Escape(Environment.SystemDirectory)
                : WildcardPattern.Escape(root)));
        session.Drive.Current.CurrentLocation = noDrive ? folder : folder[root.Length..];
        if (Runspace.DefaultRunspace is { } rs) Left.Remove(rs);   // as after every move of the location (LocationHook)
        session.PSVariable.Set("global:PWD", session.Path.CurrentLocation);
        session.PSVariable.Set("global:__PsBashCwd", folder);
    }

    /// <summary>
    /// Moves the location by way of folders that are not where it ends, with no location handler called: it can run commands,
    /// which would work there, and what it throws PowerShell lets out, which would leave the session there. Ours neither:
    /// the caller puts back what it keeps.
    /// </summary>
    internal static void Unannounced(SessionState session, Action moves)
    {
        var invoke = session.InvokeCommand;
        var handler = invoke.LocationChangedAction;
        invoke.LocationChangedAction = null;
        try { moves(); }
        finally { invoke.LocationChangedAction = handler; }
    }

    /// <summary>
    /// The first statements of a shell this session starts from script text: into <paramref name="quotedFolder"/> (a
    /// single-quoted full path), which is its folder also when it is gone by then (<see cref="StayIn"/>).
    /// </summary>
    internal static string MoveText(string quotedFolder)
        => $"Set-Location -LiteralPath {quotedFolder} -ErrorAction SilentlyContinue; "
           + $"if (-not $?) {{ [PsBash.Cmdlets.BashRuntime]::StayIn($ExecutionContext.SessionState, {quotedFolder}) }}; ";

    /// <summary>
    /// Ends the entry when the location moves again (<c>Set-Location</c>, <c>Push-Location dir</c>, <c>Pop-Location</c>):
    /// PowerShell was sent there, so relative names and <c>pwd</c> go there too. Comparing the location with the one before
    /// cannot see a move back to it. Installed with the program lookup hook (<see cref="ProgramPaths"/>).
    /// </summary>
    public static void WatchLocation(CommandInvocationIntrinsics invoke)
    {
        if (OperatingSystem.IsWindows() || invoke.LocationChangedAction?.Target is LocationHook) return;
        invoke.LocationChangedAction = new LocationHook(invoke.LocationChangedAction).Run;
    }

    private sealed class LocationHook(EventHandler<LocationChangedEventArgs>? previous)
    {
        public void Run(object? sender, LocationChangedEventArgs e)
        {
            // First: the other handler sees the session where it is, and cannot keep this from happening by throwing.
            Moved(sender as Runspace ?? Runspace.DefaultRunspace, e);
            previous?.Invoke(sender, e);
        }

        private static void Moved(Runspace? rs, LocationChangedEventArgs e)
        {
            if (EntryOf(rs) is not { } left) return;
            string? to = e.NewPath is { Provider.Name: "FileSystem" } path ? path.ProviderPath : null;
            if (left.Follows is { } follows && SameFolder(to, follows))
            {
                Left.AddOrUpdate(rs!, left with { Follows = null });
                return;
            }
            Left.Remove(rs!);
            // Not the new folder: with the entry gone, the next move of this kind is not seen, and pwd would print this one.
            e.SessionState.PSVariable.Set("global:__PsBashCwd", null);
        }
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
        Note(session, folder);
    }

    // PowerShell starts a program in its own location: from here on this session starts them (ProgramPaths). A job runspace
    // has its hooks from its opening. The same call watches the location.
    private static void TakeOverPrograms(SessionState session)
    {
        if (PsBash.Core.ScalarOverlay.CurrentJob is null) ProgramPaths.TakeOver(session.PSVariable.GetValue("ExecutionContext"));
    }

    private static bool IsUnfollowed(string? logical, string location)
        => ProviderPaths.FoldsBackslash(logical)
           && EntryOf(Runspace.DefaultRunspace) is { } left
           && string.Equals(left.Entered, logical, StringComparison.Ordinal)
           // The location is where it was, or where PowerShell's reading of the name (`\` as `/`) took it.
           && (string.Equals(location, left.LocationBefore, StringComparison.Ordinal)
               || SameFolder(location, logical!.Replace('\\', '/')));

    // `cd 'x\y/'` keeps the slash, the location has none.
    private static bool SameFolder(string? location, string folder)
        => string.Equals(location, folder.Length > 1 ? folder.TrimEnd('/') : folder, StringComparison.Ordinal);

    private static string? LocationOf(SessionState session)
    {
        try { return session.Path.CurrentFileSystemLocation?.ProviderPath; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Management.Automation.RuntimeException) { return null; }
    }
}
