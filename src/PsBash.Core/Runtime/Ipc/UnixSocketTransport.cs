using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// AF_UNIX socket transport. Used on POSIX platforms (Linux/macOS) and
/// also on Windows 10 1803+ where AF_UNIX is supported, but the launcher's
/// fallback decision (T03) prefers the named-pipe transport on Windows.
/// </summary>
public sealed class UnixSocketTransport : IIpcTransport
{
    private readonly string _socketPath;
    private readonly bool _controlOnly;
    private Socket? _listener;
    private bool _listening;
    private int _disposed;

    public string Endpoint => _socketPath;
    public string Scheme => "unix";

    /// <param name="socketPath">The socket file.</param>
    /// <param name="controlOnly">
    /// The caller only signals or retires the host and gives it no command of the user's: an administrator may do that
    /// to a host without administrator rights (an install drains it), but never run a command there.
    /// </param>
    public UnixSocketTransport(string socketPath, bool controlOnly = false)
    {
        if (string.IsNullOrEmpty(socketPath)) throw new ArgumentException("socketPath required", nameof(socketPath));
        _socketPath = socketPath;
        _controlOnly = controlOnly;
    }

    public Task ListenAsync(CancellationToken ct = default)
    {
        if (_listening) throw new InvalidOperationException("Already listening");
        ThrowIfDisposed();

        // A socket file left by a crashed host is removed before bind, but only when nothing listens on it
        // (UnixSocketProbe): a live host's file deleted on POSIX left that host running unreachable.
        if (File.Exists(_socketPath))
        {
            if (!UnixSocketProbe.NothingListens(_socketPath)) throw new EndpointInUseException(_socketPath);
            try { File.Delete(_socketPath); } catch (IOException) { /* let bind surface the real error */ }
        }

        var dir = Path.GetDirectoryName(_socketPath);
        if (!string.IsNullOrEmpty(dir))
        {
            // The canonical socket lives in the per-user runtime directory:
            // validate owner + 0700 BEFORE bind so another local user cannot
            // pre-create the path or replace the socket. An explicit
            // PSBASH_IPC_ENDPOINT override is the user's own choice and is left
            // to plain creation.
            if (string.Equals(dir, IpcTransportFactory.SocketDirectory(), StringComparison.Ordinal))
                PsBashRuntimeDirectory.EnsureDirectory(dir);
            else
                Directory.CreateDirectory(dir);
        }

        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var ep = new UnixDomainSocketEndPoint(_socketPath);
        try { sock.Bind(ep); }
        catch (SocketException se) when (se.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            // Another host bound between the probe and here: it serves the endpoint.
            sock.Dispose();
            throw new EndpointInUseException(_socketPath, se);
        }
        // Declared cap. 16 overflowed under a burst of parallel launchers (an agent fanning out
        // commands): HostServer handles up to 64 at once, and once the queue is full a Unix
        // socket connect fails at once with EAGAIN instead of waiting (ConnectAsync retries).
        sock.Listen(backlog: ListenBacklog);
        _listener = sock;
        _listening = true;

        // 0600 — owner read+write only. POSIX-only; no-op on Windows where ACL
        // is the security boundary instead.
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try { File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (PlatformNotSupportedException) { /* old runtime — best-effort */ }
        }

        return Task.CompletedTask;
    }

    public async Task<Stream> AcceptAsync(CancellationToken ct = default)
    {
        if (!_listening || _listener is null) throw new InvalidOperationException("Call ListenAsync first");
        while (true)
        {
            var client = await _listener.AcceptAsync(ct);
            // Before a byte is read: the socket's name proves nothing, anyone who can write to its folder can connect.
            if (ProcessRights.HostMayServe(ProcessRights.Administrator, ProcessRights.Administrator ? ProcessRights.OfPeer(client) : null))
                return new NetworkStream(client, ownsSocket: true);
            client.Dispose();
        }
    }

    internal const int ListenBacklog = 512;

    // A full accept queue is transient (the host drains it), so EAGAIN is retried for a bounded
    // ~2 s before it is reported. 30 concurrent `ps-bash -c` against a backlog of 16 failed one
    // of them with "host communication failed: Resource temporarily unavailable" (exit 125).
    private static readonly TimeSpan BacklogFullRetryWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BacklogFullRetryDelay = TimeSpan.FromMilliseconds(10);

    // EAGAIN. .NET reports it as WouldBlock (EAGAIN == EWOULDBLOCK on Linux); TryAgain is the
    // DNS code, kept for platforms that map it there.
    private static bool IsQueueFull(SocketException ex)
        => ex.SocketErrorCode is SocketError.WouldBlock or SocketError.TryAgain;

    public async Task<Stream> ConnectAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var ep = new UnixDomainSocketEndPoint(_socketPath);
        var giveUpAt = DateTime.UtcNow + BacklogFullRetryWindow;
        while (true)
        {
            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await sock.ConnectAsync(ep, ct);
                RequireSameRights(sock);
                return new NetworkStream(sock, ownsSocket: true);
            }
            catch (SocketException ex) when (IsQueueFull(ex) && DateTime.UtcNow < giveUpAt)
            {
                sock.Dispose();
            }
            catch
            {
                sock.Dispose();
                throw;
            }
            await Task.Delay(BacklogFullRetryDelay, ct);
        }
    }

    /// <summary>
    /// Refuses a host with other rights than this launcher's. A proven mismatch is not an IOException: those mean "no host there", and the
    /// launcher would then replace a host that is alive and not its own.
    /// </summary>
    private void RequireSameRights(Socket host)
    {
        if (!OperatingSystem.IsWindows()) return;
        bool self = ProcessRights.Administrator;
        if (_controlOnly && self) return;
        bool? peer = ProcessRights.OfPeer(host);
        if (ProcessRights.LauncherMayUse(self, peer)) return;
        // Not proven either way: usually a host that ended just now, which the launcher recovers from by itself.
        if (peer is null) throw new IOException($"the host at unix:{_socketPath} did not stay to say which rights it has");
        throw new HostUnavailableException(
            $"the host at unix:{_socketPath} runs {(self ? "without" : "with")} administrator rights and this ps-bash runs " +
            $"{(self ? "with" : "without")} them. Use another {IpcTransportFactory.EndpointEnvVar}, or leave it unset.");
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        try { _listener?.Dispose(); } catch { /* idempotent */ }
        _listener = null;
        // Our listener is closed, so a host still answering on the path is a replacement that re-bound it (after
        // RetireEndpoint): its socket file is not ours to remove.
        if (_listening)
        {
            try { if (File.Exists(_socketPath) && UnixSocketProbe.NothingListens(_socketPath)) File.Delete(_socketPath); }
            catch (IOException) { /* best effort */ }
        }
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed != 0) throw new ObjectDisposedException(nameof(UnixSocketTransport));
    }
}
