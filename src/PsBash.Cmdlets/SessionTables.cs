using System.Management.Automation.Runspaces;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// The shell state that is kept beside a session (a runspace), not in it: options, mask, counters. A pooled session
/// (<see cref="BashJobRunspaces"/>) is used by one shell after another, and putting its variables, functions and aliases
/// back does not touch these. So each of them starts here, at every hand-out. REGRESSION: a <c>shopt -s nullglob</c> in one
/// nested shell was still on in the next caller's.
/// <para>A table keyed by session that is not known here fails SessionTablesGuardTests.</para>
/// </summary>
internal static class SessionTables
{
    /// <summary>
    /// <paramref name="session"/> starts as a child of the shell on this thread: a background job is a copy of that shell
    /// (<c>cmd &amp;</c>); a nested shell (<c>bash -c</c>) begins with the defaults and inherits what a process does.
    /// </summary>
    public static void StartFor(Runspace session, bool nestedShell)
    {
        InvokeBashShoptCommand.StartFor(session, nestedShell);
        InvokeBashUmaskCommand.StartFor(session);
        ShellReader.StartFor(session);
        VarFrameStack.StartFor(session);
        CommandHashTable.StartFor(session);
    }
}
