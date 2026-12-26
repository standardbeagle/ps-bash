using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// Windows: whether a process holds administrator rights. One user has two kinds of process there, with and without
/// them, and a host runs a launcher's command with its own. So a host is kept per user AND per rights
/// (<see cref="PsBashRuntimeDirectory"/>), and each end of a connection asks Windows who the other is
/// (<see cref="UnixSocketTransport"/>): names, files and the environment are the user's to change, the peer's token is not.
/// On POSIX other rights are another uid, which the owner-only runtime directory already keeps apart.
/// </summary>
internal static partial class ProcessRights
{
    /// <summary>Test seam: whether this process counts as an administrator's. Null = ask Windows.</summary>
    internal static Func<bool>? AdministratorOverride
    {
        get => s_administratorOverride.Value;
        set => s_administratorOverride.Value = value;
    }

    // Per async flow, like PsBashRuntimeDirectory.TempPathOverride, which it is set together with.
    private static readonly AsyncLocal<Func<bool>?> s_administratorOverride = new();

    private static readonly Lazy<bool> s_administrator = new(static () =>
        OperatingSystem.IsWindows() && (IsMember(IntPtr.Zero)   // 0: this process's own token, readable in a sandbox too
            ?? throw new HostUnavailableException("Windows did not say whether this process has administrator rights.")));

    /// <summary>True when this process holds administrator rights (always false on POSIX).</summary>
    public static bool Administrator => AdministratorOverride?.Invoke() ?? s_administrator.Value;

    /// <summary>
    /// May a host serve this launcher? <paramref name="peer"/> is null when Windows did not say. A host with
    /// administrator rights serves only a proven administrator. One without them has nothing a launcher could gain.
    /// </summary>
    internal static bool HostMayServe(bool self, bool? peer) => !self || peer == true;

    /// <summary>
    /// May a launcher give its command to this host? Only to one with its own rights: a command of an administrator run
    /// without them fails halfway, and one without them must not gain them.
    /// </summary>
    internal static bool LauncherMayUse(bool self, bool? peer) => self ? peer == true : peer != true;

    /// <summary>
    /// May a launcher shut down the host <paramref name="pid"/> and take its endpoint? Only one proven to have its own
    /// rights: Windows may refuse to say what an administrator's process is, so no answer counts as other rights.
    /// </summary>
    internal static bool MayReplace(int pid)
        // Asked in this order: a host that ended before the second question has nothing left to protect.
        => MayReplace(Administrator, OfProcess(pid), () => HostOwnership.ProbeProcess(pid).Alive);

    internal static bool MayReplace(bool self, bool? host, Func<bool> isAlive) => host is null ? !isAlive() : host == self;

    /// <summary>The rights of the process at the other end of <paramref name="socket"/>; null when Windows does not say.</summary>
    public static bool? OfPeer(Socket socket) => PeerPid(socket) is { } pid ? OfProcess(pid) : null;

    // SIO_AF_UNIX_GETPEERPID (afunix.h): the kernel's record of who is at the other end.
    private const int GetPeerPid = 0x58000100;

    private static int? PeerPid(Socket socket)
    {
        var answer = new byte[sizeof(int)];
        try
        {
            // The returned length is no use: Windows Server 2022 fills the answer in and says 0 bytes.
            socket.IOControl(GetPeerPid, null, answer);
            return BitConverter.ToInt32(answer) is > 0 and var pid ? pid : null;
        }
        catch (SocketException) { return null; }
    }

    /// <summary>Whether <paramref name="pid"/> holds administrator rights; null when its token cannot be read.</summary>
    internal static unsafe bool? OfProcess(int pid)
    {
        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, 0, pid);
        if (process == IntPtr.Zero) return null;
        IntPtr token = IntPtr.Zero, asked = IntPtr.Zero;
        try
        {
            // CheckTokenMembership takes an impersonation token; the duplicate serves only to ask, it is never applied.
            if (OpenProcessToken(process, TokenQuery | TokenDuplicate, &token) == 0) return null;
            if (DuplicateTokenEx(token, TokenQuery, IntPtr.Zero, SecurityIdentification, TokenImpersonation, &asked) == 0) return null;
            return IsMember(asked);
        }
        finally
        {
            if (asked != IntPtr.Zero) CloseHandle(asked);
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(process);
        }
    }

    /// <summary>Is BUILTIN\Administrators (S-1-5-32-544) enabled in the token? One that is there for denying only is not.</summary>
    private static unsafe bool? IsMember(IntPtr token)
    {
        byte* sid = stackalloc byte[] { 1, 2, 0, 0, 0, 0, 0, 5, 32, 0, 0, 0, 0x20, 2, 0, 0 };
        int member = 0;
        return CheckTokenMembership(token, sid, &member) == 0 ? null : member != 0;
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenDuplicate = 0x2;
    private const uint TokenQuery = 0x8;
    private const int SecurityIdentification = 1;
    private const int TokenImpersonation = 2;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint dwDesiredAccess, int bInheritHandle, int dwProcessId);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(IntPtr hObject);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int OpenProcessToken(IntPtr processHandle, uint desiredAccess, IntPtr* tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes,
        int impersonationLevel, int tokenType, IntPtr* newToken);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int CheckTokenMembership(IntPtr tokenHandle, byte* sidToCheck, int* isMember);
}
