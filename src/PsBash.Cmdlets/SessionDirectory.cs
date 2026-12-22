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
        if (ProviderPaths.FoldsBackslash(path) && Runspace.DefaultRunspace is { } rs) Left.AddOrUpdate(rs, new Unfollowed(path, before));
        return null;
    }

    private static bool IsUnfollowed(string? logical, string location)
        => ProviderPaths.FoldsBackslash(logical)
           && Runspace.DefaultRunspace is { } rs && Left.TryGetValue(rs, out var left)
           && string.Equals(left.Entered, logical, StringComparison.Ordinal)
           // The location is where it was, or where PowerShell's reading of the name (`\` as `/`) took it.
           && (string.Equals(location, left.LocationBefore, StringComparison.Ordinal)
               || string.Equals(location, logical!.Replace('\\', '/'), StringComparison.Ordinal))
           && Directory.Exists(logical);

    private static string? LocationOf(SessionState session)
    {
        try { return session.Path.CurrentFileSystemLocation?.ProviderPath; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Management.Automation.RuntimeException) { return null; }
    }
}
