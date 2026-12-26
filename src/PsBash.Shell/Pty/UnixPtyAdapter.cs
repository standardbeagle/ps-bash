using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PsBash.Shell.Pty;

/// <summary>
/// POSIX pseudo-terminal adapter using the explicit
/// <c>posix_openpt</c> -&gt; <c>grantpt</c> -&gt; <c>unlockpt</c> -&gt; <c>ptsname</c>
/// pathway. Chosen over <c>forkpty</c> because the launcher does not fork
/// for the host process — the child is spawned by PTY-2 via
/// <c>posix_spawn</c> / <c>fork+exec</c>, and the slave fd is dup2'd in the
/// child.
///
/// <para><b>Controlling terminal:</b> This adapter does <i>not</i> call
/// <c>ioctl(TIOCSCTTY)</c>. That call belongs in the child after
/// <c>setsid()</c> and is PTY-2's responsibility — the slave must become
/// the controlling tty of the child, not the launcher.</para>
///
/// <para><b>Dispose order:</b> The slave fd is closed first, then the
/// master. Closing the master first would SIGHUP any process whose
/// controlling terminal is the slave.</para>
///
/// <para><b>A pending read ends first:</b> on macOS <c>close()</c> waits, with no limit, for a read of the same handle
/// that is still going on, and that read ends only when nobody holds the slave any more. A program that outlived its
/// shell therefore hung whoever closed the terminal; on Linux the close returned and the read stayed. So
/// <see cref="Output"/> is a <see cref="MasterReader"/>, and dispose ends its read before it closes the master.</para>
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed partial class UnixPtyAdapter : IPty
{
    private readonly FileStream _masterStream;
    private readonly MasterReader _reader;
    private readonly int _masterFd;
    private readonly string _slaveName;
    private int _slaveFd;
    private bool _disposed;

    private UnixPtyAdapter(int masterFd, int slaveFd, string slaveName, FileStream masterStream, MasterReader reader)
    {
        _reader = reader;
        _masterFd = masterFd;
        _slaveFd = slaveFd;
        _slaveName = slaveName;
        _masterStream = masterStream;
    }

    public Stream Input => _masterStream;
    public Stream Output => _reader;
    public IntPtr SlaveHandle => IntPtr.Zero;
    public int SlaveFileDescriptor => _slaveFd;
    public string? SlaveName => _slaveName;

    public static ValueTask<IPty> AllocateAsync(short cols, short rows)
    {
        int masterFd = NativeMethods.posix_openpt(NativeMethods.PosixOpenPtFlags);
        if (masterFd < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException(
                $"posix_openpt failed (errno={err}): {Marshal.GetPInvokeErrorMessage(err)}");
        }

        int slaveFd = -1;
        try
        {
            NativeMethods.KeepFromChildren(masterFd);
            if (NativeMethods.grantpt(masterFd) != 0)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException(
                    $"grantpt failed (errno={err}): {Marshal.GetPInvokeErrorMessage(err)}");
            }

            if (NativeMethods.unlockpt(masterFd) != 0)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException(
                    $"unlockpt failed (errno={err}): {Marshal.GetPInvokeErrorMessage(err)}");
            }

            // ptsname_r is the thread-safe variant. Allocate 256 bytes — POSIX
            // does not specify a max but real implementations stay well under
            // 64 bytes ("/dev/pts/<n>").
            var nameBuf = new byte[256];
            int rc;
            unsafe
            {
                fixed (byte* p = nameBuf)
                {
                    rc = NativeMethods.ptsname_r(masterFd, p, (nuint)nameBuf.Length);
                }
            }
            if (rc != 0)
            {
                throw new InvalidOperationException(
                    $"ptsname_r failed (rc={rc}): {Marshal.GetPInvokeErrorMessage(rc)}");
            }

            int nameLen = Array.IndexOf(nameBuf, (byte)0);
            if (nameLen <= 0)
            {
                throw new InvalidOperationException("ptsname_r returned an empty slave name");
            }
            string slaveName = System.Text.Encoding.UTF8.GetString(nameBuf, 0, nameLen);

            slaveFd = NativeMethods.open(slaveName, NativeMethods.PosixOpenSlaveFlags, 0);
            if (slaveFd < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException(
                    $"open({slaveName}) failed (errno={err}): {Marshal.GetPInvokeErrorMessage(err)}");
            }
            NativeMethods.KeepFromChildren(slaveFd);

            // Wrap the master fd in a FileStream. ownsHandle=false so we
            // control the close order in DisposeAsync (slave before master).
            var masterHandle = new SafeFileHandle((IntPtr)masterFd, ownsHandle: false);
            var masterStream = new FileStream(masterHandle, FileAccess.ReadWrite);

            // Set the initial window size via the master fd before the adapter
            // takes ownership. If this fails we have not yet handed ownership
            // to the adapter, so the outer catch can clean up safely.
            SetWinsize(masterFd, cols, rows);

            return ValueTask.FromResult<IPty>(new UnixPtyAdapter(masterFd, slaveFd, slaveName, masterStream, new MasterReader(masterFd)));
        }
        catch
        {
            // Single ownership boundary: the adapter has not been constructed
            // yet on any failure path, so we own both fds here. Close slave
            // first, then master, per the documented dispose order.
            if (slaveFd >= 0) NativeMethods.close(slaveFd);
            NativeMethods.close(masterFd);
            throw;
        }
    }

    private static void SetWinsize(int masterFd, short cols, short rows)
    {
        if (!PsBash.Core.Platform.TerminalIoctl.TrySetWindowSize(masterFd, (ushort)cols, (ushort)rows, out int err))
        {
            throw new InvalidOperationException(
                $"ioctl(TIOCSWINSZ) failed (errno={err}): {Marshal.GetPInvokeErrorMessage(err)}");
        }
    }

    public void Resize(short cols, short rows)
    {
        if (_disposed) return;
        SetWinsize(_masterFd, cols, rows);
    }

    public void CloseSlave()
    {
        int slaveFd = System.Threading.Interlocked.Exchange(ref _slaveFd, -1);
        if (slaveFd >= 0) NativeMethods.close(slaveFd);
    }

    public ValueTask DisposeAsync()
    {
        DisposeCore();
        return ValueTask.CompletedTask;
    }

    private void DisposeCore()
    {
        if (_disposed) return;
        _disposed = true;

        // Order: slave first, master last. Closing master before slave can
        // SIGHUP a child whose controlling tty is the slave.
        CloseSlave();

        _reader.Dispose(); // returns once no read is going on
        try { _masterStream.Dispose(); } catch { /* swallow — fd already closed */ }
        NativeMethods.close(_masterFd);
    }

    /// <summary>
    /// Reads the master. A read waits for output or for <see cref="Dispose(bool)"/>, whichever comes first, so it can be
    /// ended from outside: it then returns 0, the end of the stream. One read at a time; the handle is not owned.
    /// </summary>
    private sealed class MasterReader(int masterFd) : Stream
    {
        // .NET opens both ends close-on-exec. One byte in it means: stop.
        private readonly System.IO.Pipes.AnonymousPipeServerStream _stop = new(System.IO.Pipes.PipeDirection.Out);
        private readonly object _reading = new();
        private int _stopped;

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            lock (_reading)
            {
                Span<NativeMethods.PollFd> wait = stackalloc NativeMethods.PollFd[2];
                while (Volatile.Read(ref _stopped) == 0)
                {
                    wait[0] = new() { Fd = masterFd, Events = NativeMethods.POLLIN };
                    wait[1] = new() { Fd = (int)_stop.ClientSafePipeHandle.DangerousGetHandle(), Events = NativeMethods.POLLIN };
                    if (NativeMethods.poll(ref wait[0], 2, -1) < 0) { ThrowUnlessInterrupted("poll"); continue; }
                    if (wait[1].Revents != 0) break;
                    if (wait[0].Revents == 0) continue;
                    // Output, or the end: Linux says EIO then, macOS 0.
                    nint n = NativeMethods.read(masterFd, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length);
                    if (n >= 0) return (int)n;
                    ThrowUnlessInterrupted("read");
                }
                return 0;
            }
        }

        private static void ThrowUnlessInterrupted(string call)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err != PsBash.Core.Platform.OsSignals.EINTR)
                throw new IOException($"{call} of the terminal failed (errno={err}): {Marshal.GetPInvokeErrorMessage(err)}");
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        // As before on a FileStream: the token is looked at before the read, not during it.
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => ct.IsCancellationRequested ? ValueTask.FromCanceled<int>(ct) : new(Task.Run(() => Read(buffer.Span), CancellationToken.None));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
            _stop.WriteByte(1);
            lock (_reading) _stop.Dispose();
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // libc PInvoke. libSystem.B.dylib on macOS, libc.so.6 / libc on Linux.
    // .NET's NativeLibrary resolver handles the soname differences; we use the
    // generic "libc" alias.
    private static partial class NativeMethods
    {
        private const string LibC = "libc";

        // Linux: O_RDWR=2, O_NOCTTY=0x100, O_NONBLOCK=0x800.
        // macOS:  O_RDWR=2, O_NOCTTY=0x20000, O_NONBLOCK=0x4.
        // FreeBSD same as macOS for these flags.
        // Linux adds O_CLOEXEC=0x80000, so that there is no moment in which a program started on another thread gets the
        // handle; macOS's posix_openpt knows no such flag (KeepFromChildren sets it right after).
        public static int PosixOpenPtFlags =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                ? 0x002 | 0x100 | 0x80000     // O_RDWR | O_NOCTTY | O_CLOEXEC
                : 0x002 | 0x20000;            // macOS / FreeBSD

        /// <summary>
        /// Close-on-exec: no program this process starts gets the handle. The spawned shell opens the terminal itself, by
        /// its name (PosixPtySpawner). Without it a shell inherited the controlling end of its own terminal, and of every
        /// other one its parent had open; an inherited handle keeps a terminal alive after its own shell has ended.
        /// </summary>
        public static void KeepFromChildren(int fd)
        {
            const int F_SETFD = 2, FD_CLOEXEC = 1;
            if (fcntl(fd, F_SETFD, FD_CLOEXEC, FD_CLOEXEC, FD_CLOEXEC, FD_CLOEXEC, FD_CLOEXEC, FD_CLOEXEC, FD_CLOEXEC) == 0) return;
            int err = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException($"fcntl(F_SETFD) failed (errno={err}): {Marshal.GetPInvokeErrorMessage(err)}");
        }

        // fcntl is variadic: Linux reads the third argument from the third register, Apple arm64 the first variadic one
        // from the stack, which is the ninth argument of a fixed call (see TerminalIoctl). The same value goes in both.
        [LibraryImport(LibC, SetLastError = true)]
        private static partial int fcntl(int fd, int cmd, nint arg, nint pad3, nint pad4, nint pad5, nint pad6, nint pad7, nint onStack);

        public static int PosixOpenSlaveFlags => PosixOpenPtFlags;

        [LibraryImport(LibC, SetLastError = true)]
        public static partial int posix_openpt(int flags);

        [LibraryImport(LibC, SetLastError = true)]
        public static partial int grantpt(int fd);

        [LibraryImport(LibC, SetLastError = true)]
        public static partial int unlockpt(int fd);

        [LibraryImport(LibC, SetLastError = true)]
        public static unsafe partial int ptsname_r(int fd, byte* buf, nuint buflen);

        [LibraryImport(LibC, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int open(string path, int flags, uint mode);

        [LibraryImport(LibC, SetLastError = true)]
        public static partial int close(int fd);

        public const short POLLIN = 1; // the same on Linux and macOS

        [StructLayout(LayoutKind.Sequential)]
        public struct PollFd { public int Fd; public short Events; public short Revents; }

        // nfds_t is 64 bits on Linux and 32 on macOS; a small count is the same in the register.
        [LibraryImport(LibC, SetLastError = true)]
        public static partial int poll(ref PollFd fds, nuint count, int timeoutMs);

        [LibraryImport(LibC, SetLastError = true)]
        public static partial nint read(int fd, ref byte buffer, nuint count);
    }
}
