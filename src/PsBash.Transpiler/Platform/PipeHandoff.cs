using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PsBash.Core.Platform;

/// <summary>
/// Hands the read end of a pipe this process holds to ANOTHER process that is already running, as that process's own
/// handle on the SAME pipe: one open pipe, two readers, as bash's fork gives a job the shell's stdin. A background job
/// that runs in a host process of its own (a warm spare, started long before the job) reads the compound's stdin this
/// way (docs/specs/stdio-messaging.md §4.7). The sender offers (<see cref="Lease.OfferTo"/>) and keeps holding its end
/// until the receiver is done; the receiver turns the token into its handle (<see cref="Accept"/>).
/// <list type="bullet">
/// <item>Windows: <c>DuplicateHandle</c> into the receiver (the sender may: the receiver is its own child). The token is
/// the handle's value THERE; it is inheritable, so the receiver can hand it on to a program through a handle list.</item>
/// <item>Linux: the receiver opens <c>/proc/&lt;sender&gt;/fd/&lt;fd&gt;</c>, which opens the same pipe. A pipe is a FIFO
/// to <c>open</c>: a read-only open BLOCKS while the pipe has no writer, and the sender's pump has closed its writer once
/// the input ended (<c>echo in | …</c>), so the open is non-blocking and the flag is cleared after. Close-on-exec: a
/// program gets it only by a <c>dup2</c> onto its fd 0.</item>
/// <item>macOS: one-shot Unix domain socket with <c>SCM_RIGHTS</c> (same-user verified via <c>getpeereid</c>); the
/// sender duplicates the read end and serves it once on a background task, closing and unlinking as soon as accepted or
/// on timeout.</item>
/// </list>
/// </summary>
public static class PipeHandoff
{
    private const string WindowsPrefix = "w:";
    private const string ProcPrefix = "p:";
    private const string UnixSocketPrefix = "u:";
    private static long _macSeq;

    /// <summary>
    /// The read end of a pipe the caller HOLDS for a receiver (a program, a job's host): <see cref="Dispose"/> once the
    /// receiver is done lets go of it, once.
    /// </summary>
    public sealed class Lease : IDisposable
    {
        private Action? _release;

        public Lease(SafeHandle readEnd, Action release)
        {
            ArgumentNullException.ThrowIfNull(readEnd);
            ArgumentNullException.ThrowIfNull(release);
            ReadEnd = readEnd;
            _release = release;
        }

        /// <summary>The read end (inheritable on Windows, close-on-exec on POSIX).</summary>
        public SafeHandle ReadEnd { get; }

        /// <summary>
        /// Make <see cref="ReadEnd"/> openable by the process <paramref name="targetPid"/>: the token it gives
        /// <see cref="Accept"/>, or null when this OS has no way or the OS refused. The lease must outlive the receiver's use.
        /// </summary>
        public string? OfferTo(int targetPid) => Offer(ReadEnd, targetPid);

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    /// <summary>See <see cref="Lease.OfferTo"/>.</summary>
    public static string? Offer(SafeHandle readEnd, int targetPid)
    {
        ArgumentNullException.ThrowIfNull(readEnd);
        if (targetPid <= 0 || readEnd.IsInvalid || readEnd.IsClosed) return null;
        bool added = false;
        try
        {
            readEnd.DangerousAddRef(ref added);
            var handle = readEnd.DangerousGetHandle();
            if (OperatingSystem.IsWindows()) return OfferWindows(handle, targetPid);
            if (OperatingSystem.IsLinux())
                return ProcPrefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ":"
                    + handle.ToInt64().ToString(CultureInfo.InvariantCulture);
            if (OperatingSystem.IsMacOS()) return OfferMacOS(handle);
            return null;
        }
        catch (ObjectDisposedException) { return null; }
        finally
        {
            if (added) readEnd.DangerousRelease();
        }
    }

    /// <summary>
    /// The pipe <paramref name="token"/> names, as this process's own handle (the caller owns it), or null when the token
    /// is not for this OS or the pipe cannot be opened (the sender is gone or let go).
    /// </summary>
    public static SafePipeHandle? Accept(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        if (token.StartsWith(WindowsPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows()
                || !long.TryParse(token.AsSpan(WindowsPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value == 0) return null;
            return new SafePipeHandle(new IntPtr(value), ownsHandle: true);
        }
        if (token.StartsWith(ProcPrefix, StringComparison.Ordinal) && OperatingSystem.IsLinux())
        {
            var parts = token.Substring(ProcPrefix.Length).Split(':');
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var fd)) return null;
            return AcceptLinux(pid, fd);
        }
        if (token.StartsWith(UnixSocketPrefix, StringComparison.Ordinal) && OperatingSystem.IsMacOS())
            return AcceptMacOS(token.Substring(UnixSocketPrefix.Length));
        return null;
    }

    // ---- Windows ----

    private const uint ProcessDupHandle = 0x0040;
    private const uint DuplicateSameAccess = 0x2;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out IntPtr target,
        uint access, bool inheritHandle, uint options);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static string? OfferWindows(IntPtr handle, int targetPid)
    {
        var target = OpenProcess(ProcessDupHandle, false, targetPid);
        if (target == IntPtr.Zero) return null;
        try
        {
            // Inheritable in the receiver: it hands the pipe on to its programs through their handle lists.
            if (!DuplicateHandle(GetCurrentProcess(), handle, target, out var there, 0, true, DuplicateSameAccess)) return null;
            return WindowsPrefix + there.ToInt64().ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            CloseHandle(target);
        }
    }

    // ---- Linux (x86_64 and arm64 share these values) ----

    private const int ORdOnly = 0, ONonBlock = 0x800, OCloExec = 0x80000;
    private const int FGetFl = 3, FSetFl = 4;

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int OpenPath(string path, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "fcntl")]
    private static extern int Fcntl(int fd, int command, int argument);

    [DllImport("libc", SetLastError = true, EntryPoint = "close")]
    private static extern int ClosePosix(int fd);

    private static SafePipeHandle? AcceptLinux(int pid, int fd)
    {
        // Non-blocking: the sender's writer may be closed already (the input ended), and a FIFO open waits for one.
        int mine = OpenPath($"/proc/{pid}/fd/{fd}", ORdOnly | ONonBlock | OCloExec);
        if (mine < 0) return null;
        int flags = Fcntl(mine, FGetFl, 0);
        if (flags < 0 || Fcntl(mine, FSetFl, flags & ~ONonBlock) < 0)
        {
            ClosePosix(mine);
            return null;
        }
        return new SafePipeHandle(new IntPtr(mine), ownsHandle: true);
    }

    // ---- macOS (Darwin arm64 and x86_64: AF_UNIX + SCM_RIGHTS) ----

    private const int AfUnix = 1, SockStream = 1;
    private const int SolSocketMac = 0xffff, SoNoSigPipeMac = 0x1022, ScmRightsMac = 1;
    private const int FSetFdMac = 2, FdCloExecMac = 1, EintrMac = 4;
    private const short PollInMac = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFdMac { public int Fd; public short Events; public short Revents; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVecMac { public IntPtr Base; public nuint Len; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsgHdrMac
    {
        public IntPtr MsgName;
        public uint MsgNameLen;
        public IntPtr MsgIov;
        public int MsgIovLen;
        public IntPtr MsgControl;
        public uint MsgControlLen;
        public int MsgFlags;
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "dup")]
    private static extern int DupPosix(int fd);

    [DllImport("libc", SetLastError = true, EntryPoint = "socket")]
    private static extern int SocketPosix(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true, EntryPoint = "bind")]
    private static extern int BindPosix(int sockfd, byte[] addr, uint addrlen);

    [DllImport("libc", SetLastError = true, EntryPoint = "listen")]
    private static extern int ListenPosix(int sockfd, int backlog);

    [DllImport("libc", SetLastError = true, EntryPoint = "accept")]
    private static extern int AcceptPosix(int sockfd, IntPtr addr, IntPtr addrlen);

    [DllImport("libc", SetLastError = true, EntryPoint = "connect")]
    private static extern int ConnectPosix(int sockfd, byte[] addr, uint addrlen);

    [DllImport("libc", SetLastError = true, EntryPoint = "poll")]
    private static extern int PollPosix(ref PollFdMac fds, uint nfds, int timeoutMs);

    [DllImport("libc", SetLastError = true, EntryPoint = "sendmsg")]
    private static extern nint SendMsgPosix(int sockfd, ref MsgHdrMac msg, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "recvmsg")]
    private static extern nint RecvMsgPosix(int sockfd, ref MsgHdrMac msg, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "setsockopt")]
    private static extern int SetSockOptIntPosix(int sockfd, int level, int optname, ref int optval, uint optlen);

    [DllImport("libc", SetLastError = true, EntryPoint = "chmod")]
    private static extern int ChmodPosix(string path, uint mode);

    [DllImport("libc", SetLastError = true, EntryPoint = "unlink")]
    private static extern int UnlinkPosix(string path);

    [DllImport("libc", SetLastError = true, EntryPoint = "getpeereid")]
    private static extern int GetPeerEidMac(int fd, out uint euid, out uint egid);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuidPosix();

    private static bool TryBuildSockAddrUnMac(string path, out byte[] addr, out uint len)
    {
        var pathBytes = System.Text.Encoding.UTF8.GetBytes(path);
        if (pathBytes.Length == 0 || pathBytes.Length >= 104)
        {
            addr = Array.Empty<byte>();
            len = 0;
            return false;
        }
        addr = new byte[106];
        len = (uint)(2 + pathBytes.Length + 1);
        addr[0] = (byte)len;
        addr[1] = AfUnix;
        Buffer.BlockCopy(pathBytes, 0, addr, 2, pathBytes.Length);
        return true;
    }

    private static string? OfferMacOS(IntPtr handle)
    {
        int dupFd = DupPosix((int)handle);
        if (dupFd < 0) return null;
        Fcntl(dupFd, FSetFdMac, FdCloExecMac);

        int listenFd = SocketPosix(AfUnix, SockStream, 0);
        if (listenFd < 0) { ClosePosix(dupFd); return null; }
        Fcntl(listenFd, FSetFdMac, FdCloExecMac);

        string sockPath = $"/tmp/psb-ph-{Environment.ProcessId}-{Interlocked.Increment(ref _macSeq)}.s";
        if (!TryBuildSockAddrUnMac(sockPath, out var addr, out var addrLen))
        {
            ClosePosix(listenFd);
            ClosePosix(dupFd);
            return null;
        }
        UnlinkPosix(sockPath);
        if (BindPosix(listenFd, addr, addrLen) < 0 || ChmodPosix(sockPath, 0x180) < 0 || ListenPosix(listenFd, 1) < 0)
        {
            ClosePosix(listenFd);
            UnlinkPosix(sockPath);
            ClosePosix(dupFd);
            return null;
        }

        _ = Task.Run(() => ServeMacOS(listenFd, dupFd, sockPath));
        return UnixSocketPrefix + sockPath;
    }

    private static void ServeMacOS(int listenFd, int dupFd, string sockPath)
    {
        try
        {
            var pfd = new PollFdMac { Fd = listenFd, Events = PollInMac };
            int ready;
            do { ready = PollPosix(ref pfd, 1, 30_000); }
            while (ready < 0 && Marshal.GetLastPInvokeError() == EintrMac);
            if (ready <= 0) return;

            int client;
            do { client = AcceptPosix(listenFd, IntPtr.Zero, IntPtr.Zero); }
            while (client < 0 && Marshal.GetLastPInvokeError() == EintrMac);
            if (client < 0) return;
            try
            {
                int one = 1;
                SetSockOptIntPosix(client, SolSocketMac, SoNoSigPipeMac, ref one, sizeof(int));
                if (GetPeerEidMac(client, out uint euid, out _) != 0 || euid != GetEuidPosix()) return;
                SendFdMacOS(client, dupFd);
            }
            finally { ClosePosix(client); }
        }
        finally
        {
            ClosePosix(listenFd);
            UnlinkPosix(sockPath);
            ClosePosix(dupFd);
        }
    }

    private static void SendFdMacOS(int clientFd, int fdToSend)
    {
        IntPtr dataBuf = IntPtr.Zero, iovBuf = IntPtr.Zero, ctrlBuf = IntPtr.Zero;
        try
        {
            dataBuf = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(dataBuf, 0, (byte)'P');
            iovBuf = Marshal.AllocHGlobal(Marshal.SizeOf<IoVecMac>());
            Marshal.StructureToPtr(new IoVecMac { Base = dataBuf, Len = 1 }, iovBuf, false);
            // Darwin __DARWIN_ALIGN32: sizeof(cmsghdr) == 12, CMSG_LEN(4) == CMSG_SPACE(4) == 16.
            ctrlBuf = Marshal.AllocHGlobal(16);
            Marshal.WriteInt32(ctrlBuf, 0, 16);
            Marshal.WriteInt32(ctrlBuf, 4, SolSocketMac);
            Marshal.WriteInt32(ctrlBuf, 8, ScmRightsMac);
            Marshal.WriteInt32(ctrlBuf, 12, fdToSend);

            var hdr = new MsgHdrMac
            {
                MsgIov = iovBuf,
                MsgIovLen = 1,
                MsgControl = ctrlBuf,
                MsgControlLen = 16,
            };
            nint sent;
            do { sent = SendMsgPosix(clientFd, ref hdr, 0); }
            while (sent < 0 && Marshal.GetLastPInvokeError() == EintrMac);
        }
        finally
        {
            if (ctrlBuf != IntPtr.Zero) Marshal.FreeHGlobal(ctrlBuf);
            if (iovBuf != IntPtr.Zero) Marshal.FreeHGlobal(iovBuf);
            if (dataBuf != IntPtr.Zero) Marshal.FreeHGlobal(dataBuf);
        }
    }

    private static SafePipeHandle? AcceptMacOS(string sockPath)
    {
        if (!TryBuildSockAddrUnMac(sockPath, out var addr, out var addrLen)) return null;
        int sock = SocketPosix(AfUnix, SockStream, 0);
        if (sock < 0) return null;
        Fcntl(sock, FSetFdMac, FdCloExecMac);
        try
        {
            int rc;
            do { rc = ConnectPosix(sock, addr, addrLen); }
            while (rc < 0 && Marshal.GetLastPInvokeError() == EintrMac);
            if (rc < 0) return null;

            int received = RecvFdMacOS(sock);
            if (received < 0) return null;
            Fcntl(received, FSetFdMac, FdCloExecMac);
            return new SafePipeHandle(new IntPtr(received), ownsHandle: true);
        }
        finally { ClosePosix(sock); }
    }

    private static int RecvFdMacOS(int sock)
    {
        const int ctrlSize = 64;
        IntPtr dataBuf = IntPtr.Zero, iovBuf = IntPtr.Zero, ctrlBuf = IntPtr.Zero;
        try
        {
            dataBuf = Marshal.AllocHGlobal(1);
            iovBuf = Marshal.AllocHGlobal(Marshal.SizeOf<IoVecMac>());
            Marshal.StructureToPtr(new IoVecMac { Base = dataBuf, Len = 1 }, iovBuf, false);
            ctrlBuf = Marshal.AllocHGlobal(ctrlSize);
            for (int i = 0; i < ctrlSize; i += 4) Marshal.WriteInt32(ctrlBuf, i, 0);

            var hdr = new MsgHdrMac
            {
                MsgIov = iovBuf,
                MsgIovLen = 1,
                MsgControl = ctrlBuf,
                MsgControlLen = ctrlSize,
            };
            nint n;
            do { n = RecvMsgPosix(sock, ref hdr, 0); }
            while (n < 0 && Marshal.GetLastPInvokeError() == EintrMac);
            if (n <= 0 || hdr.MsgControlLen < 16) return -1;

            int cmsgLen = Marshal.ReadInt32(ctrlBuf, 0);
            int cmsgLevel = Marshal.ReadInt32(ctrlBuf, 4);
            int cmsgType = Marshal.ReadInt32(ctrlBuf, 8);
            if (cmsgLen < 16 || cmsgLevel != SolSocketMac || cmsgType != ScmRightsMac) return -1;
            return Marshal.ReadInt32(ctrlBuf, 12);
        }
        finally
        {
            if (ctrlBuf != IntPtr.Zero) Marshal.FreeHGlobal(ctrlBuf);
            if (iovBuf != IntPtr.Zero) Marshal.FreeHGlobal(iovBuf);
            if (dataBuf != IntPtr.Zero) Marshal.FreeHGlobal(dataBuf);
        }
    }
}
