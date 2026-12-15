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
    private Socket? _listener;
    private bool _listening;
    private int _disposed;

    public string Endpoint => _socketPath;
    public string Scheme => "unix";

    public UnixSocketTransport(string socketPath)
    {
        if (string.IsNullOrEmpty(socketPath)) throw new ArgumentException("socketPath required", nameof(socketPath));
        _socketPath = socketPath;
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
        sock.Listen(backlog: 16);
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
        var client = await _listener.AcceptAsync(ct);
        return new NetworkStream(client, ownsSocket: true);
    }

    public async Task<Stream> ConnectAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var ep = new UnixDomainSocketEndPoint(_socketPath);
        await sock.ConnectAsync(ep, ct);
        return new NetworkStream(sock, ownsSocket: true);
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
