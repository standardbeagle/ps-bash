using System.Management.Automation.Runspaces;
using System.Runtime.CompilerServices;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// The shell's numbered file descriptors above 2, opened by <c>exec 7&lt;file</c> / <c>exec 8&gt;file</c> and used
/// by <c>read -u 7</c>, <c>cmd &gt;&amp;8</c> and <c>cmd &lt;&amp;7</c>.
/// Descriptors 0-2 are the host's real stdio and are not managed here.
/// <para>
/// One table per shell: a session's runspace has its own (<see cref="Current"/>), so <c>exec 3&gt;f</c> in one session never
/// closes or takes over another's 3. A job, a nested shell and a producer run in a runspace of their own and use the table
/// of the shell that started them (<see cref="ShareWith"/>), as a child inherits its parent's descriptors. The files are
/// closed when the last runspace using the table lets go of it, or by <see cref="CloseAll"/> (the per-invocation reset),
/// so a host never accumulates open files.
/// </para>
/// </summary>
internal sealed class BashFdTable
{
    private static readonly object UsersGate = new();
    private static readonly ConditionalWeakTable<Runspace, BashFdTable> ByRunspace = new();
    private static readonly BashFdTable NoRunspace = new();
    private int _users;

    /// <summary>The table of the shell this thread runs. A stream written from another thread keeps the one it was opened with.</summary>
    public static BashFdTable Current
    {
        get
        {
            if (Runspace.DefaultRunspace is not { } rs) return NoRunspace;
            return ByRunspace.TryGetValue(rs, out var table) ? table : Attach(rs, null);
        }
    }

    /// <summary><paramref name="child"/> (a job's, a nested shell's or a producer's runspace) uses the calling shell's table
    /// until <see cref="Release"/>, or until it closes.</summary>
    public static void ShareWith(Runspace child) => Attach(child, Current);

    private static BashFdTable Attach(Runspace rs, BashFdTable? table)
    {
        lock (UsersGate)
        {
            if (ByRunspace.TryGetValue(rs, out var held))
            {
                if (table is null || ReferenceEquals(held, table)) return held;
                Release(rs);
            }
            table ??= new BashFdTable();
            table._users++;
            ByRunspace.Add(rs, table);
            rs.StateChanged += ReleaseWhenClosed;
            return table;
        }
    }

    /// <summary><paramref name="rs"/> no longer uses its table; the last one to let go closes what is open.</summary>
    public static void Release(Runspace rs)
    {
        BashFdTable? unused = null;
        lock (UsersGate)
        {
            if (!ByRunspace.TryGetValue(rs, out var table)) return;
            ByRunspace.Remove(rs);
            rs.StateChanged -= ReleaseWhenClosed;
            if (--table._users == 0) unused = table;
        }
        unused?.CloseAll();
    }

    private static void ReleaseWhenClosed(object? sender, RunspaceStateEventArgs e)
    {
        if (e.RunspaceStateInfo.State is RunspaceState.Closed or RunspaceState.Broken && sender is Runspace rs) Release(rs);
    }

    private sealed class Handle
    {
        /// <summary>Null for a duplicate of the shell's own stdout (<see cref="Std"/> 1) or stderr (2).</summary>
        public Stream? Stream { get; init; }
        public int Std { get; init; }
        /// <summary>A name for the shell's own stdin (<c>exec 5&lt;&amp;0</c>): read through the shell's stdin, never a stream here.</summary>
        public bool ShellStdin { get; init; }
        public StreamReader? Reader { get; set; }
        public StreamWriter? Writer { get; set; }
        public int Refs { get; set; } = 1;
    }

    private readonly object _gate = new();
    private readonly Dictionary<int, Handle> _fds = new();

    /// <summary>Open <paramref name="path"/> as <paramref name="fd"/> for <paramref name="op"/> (<c>&lt;</c>, <c>&gt;</c>,
    /// <c>&gt;|</c>, <c>&gt;&gt;</c>, <c>&lt;&gt;</c>). Any descriptor already there is closed first. Null on success, else the error text.</summary>
    public string? Open(int fd, string path, string op)
    {
        if (fd < 3) return $"{fd}: redirecting the shell's own stdin/stdout/stderr with exec is not supported";
        FileMode mode;
        FileAccess access;
        switch (op)
        {
            case "<": mode = FileMode.Open; access = FileAccess.Read; break;
            case ">":
            case ">|": mode = FileMode.Create; access = FileAccess.Write; break;
            case ">>": mode = FileMode.Append; access = FileAccess.Write; break;
            // `exec 5<> f`: reading and writing through one descriptor, the file created when missing.
            case "<>": mode = FileMode.OpenOrCreate; access = FileAccess.ReadWrite; break;
            default: return $"{op}: unsupported redirection";
        }

        // A stream device is one of the shell's own descriptors, so opening it is a dup of that descriptor at this
        // point: `exec 3>/dev/stdout` is `exec 3>&1`, `{v}>/dev/fd/7` is `{v}>&7` (DevicePath: never a file).
        var kind = PsBash.Core.DevicePath.Classify(path, out int deviceFd);
        if (PsBash.Core.DevicePath.IsStream(kind))
        {
            // `exec 5</dev/stdin` is `exec 5<&0`. Reading the shell's stdout or stderr (`exec 5</dev/fd/1`) is not modelled.
            if (kind == PsBash.Core.DeviceKind.Stdin) return Dup(fd, 0);
            if (access == FileAccess.Read && deviceFd is 1 or 2)
                return $"{PsBash.Core.BashPath.ToShell(path)}: the shell's own stdout/stderr cannot be opened for reading as a numbered descriptor";
            return Dup(fd, deviceFd);
        }

        Stream? fs = null;
        StreamWriter? writer = null;
        try
        {
            if (access == FileAccess.ReadWrite)
            {
                if (kind != PsBash.Core.DeviceKind.None) return $"{PsBash.Core.BashPath.ToShell(path)}: cannot open a device for reading and writing";
                FileSystemHelpers.ThrowIfNotWritableName(path);   // `exec 3<> fx/`: "Is a directory"
                fs = new FileStream(path, mode, access, FileShare.ReadWrite | FileShare.Delete);
                // One file position, as one descriptor has: the writer writes where the stream is, flushed per write.
                writer = new StreamWriter(fs, PsBash.Core.RawBytes.Encoding, 4096, leaveOpen: true) { AutoFlush = true };
            }
            // A descriptor open for writing streams through the shared policy (RedirectFileWriter), as `> f` does.
            else if (access != FileAccess.Read)
                writer = RedirectFileWriter.OpenText(path, append: mode == FileMode.Append);
            else if (kind != PsBash.Core.DeviceKind.None)
                fs = DeviceStreams.OpenRead(kind, deviceFd, path);
            else
                fs = new FileStream(path, mode, access, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException) { return $"{path}: No such file or directory"; }
        catch (DirectoryNotFoundException) { return $"{path}: No such file or directory"; }
        catch (UnauthorizedAccessException) { return $"{path}: Permission denied"; }
        catch (IOException ex) { return $"{path}: {ex.Message}"; }

        var handle = new Handle { Stream = fs, Writer = writer };
        if (fs is not null)
            handle.Reader = new StreamReader(fs, PsBash.Core.RawBytes.Encoding, false, 4096, leaveOpen: true);

        lock (_gate)
        {
            CloseLocked(fd);
            _fds[fd] = handle;
        }
        return null;
    }

    /// <summary><c>{name}&lt;&lt;&lt; word</c>: <paramref name="fd"/> reads <paramref name="text"/> (the here-string, its newline included).</summary>
    public string? OpenText(int fd, string text)
    {
        if (fd < 3) return $"{fd}: redirecting the shell's own stdin/stdout/stderr with exec is not supported";
        var stream = new MemoryStream(PsBash.Core.RawBytes.GetBytes(text), writable: false);
        var handle = new Handle { Stream = stream, Reader = new StreamReader(stream, PsBash.Core.RawBytes.Encoding, false, 4096, leaveOpen: true) };
        lock (_gate)
        {
            CloseLocked(fd);
            _fds[fd] = handle;
        }
        return null;
    }

    /// <summary><c>N&gt;&amp;M</c> / <c>N&lt;&amp;M</c>: make <paramref name="fd"/> another name for the open <paramref name="from"/>.</summary>
    public string? Dup(int fd, int from)
    {
        if (fd < 3) return $"{fd}: redirecting the shell's own stdin/stdout/stderr with exec is not supported";
        lock (_gate)
        {
            if (from is 1 or 2)
            {
                // `exec 3>&1`: a name for the shell's own stdout/stderr, so `cmd >&3` still reaches the terminal.
                CloseLocked(fd);
                _fds[fd] = new Handle { Std = from };
                return null;
            }
            if (from == 0)
            {
                // `exec 5<&0`: the shell's stdin is always open (bash's dup(0) cannot fail then), so this is a name for it.
                // It held no table entry, and the dup failed "0: Bad file descriptor" wherever it ran.
                CloseLocked(fd);
                _fds[fd] = new Handle { ShellStdin = true };
                return null;
            }
            if (!_fds.TryGetValue(from, out var handle)) return $"{from}: Bad file descriptor";
            if (fd == from) return null;
            CloseLocked(fd);
            handle.Refs++;
            _fds[fd] = handle;
        }
        return null;
    }

    public bool Close(int fd)
    {
        lock (_gate) return CloseLocked(fd);
    }

    public void CloseAll()
    {
        lock (_gate)
        {
            foreach (var fd in _fds.Keys.ToArray()) CloseLocked(fd);
        }
    }

    public bool IsOpen(int fd)
    {
        lock (_gate) return _fds.ContainsKey(fd);
    }

    /// <summary>True when <paramref name="fd"/> is a name for the shell's own stdin (<see cref="Dup"/> of 0): its reader
    /// reads the shell's stdin (<c>read -u 5</c> as <c>read</c>, <c>cmd &lt;&amp;5</c> as <c>cmd</c>), not this table.</summary>
    public bool ReadsShellStdin(int fd)
    {
        lock (_gate) return _fds.TryGetValue(fd, out var h) && h.ShellStdin;
    }

    /// <summary>The lowest descriptor at or above <paramref name="min"/> that is not open (bash gives <c>{var}</c> redirections
    /// the lowest free one from 10 up).</summary>
    public int LowestFree(int min)
    {
        lock (_gate)
        {
            int fd = min;
            while (_fds.ContainsKey(fd)) fd++;
            return fd;
        }
    }

    /// <summary>The next line of a descriptor opened for reading: null at end of file, throws when it is not open for reading.</summary>
    public string? ReadLine(int fd)
    {
        StreamReader reader;
        lock (_gate)
        {
            if (!_fds.TryGetValue(fd, out var h)) throw new InvalidOperationException($"{fd}: invalid file descriptor: Bad file descriptor");
            reader = h.Reader ?? throw new InvalidOperationException($"{fd}: Bad file descriptor");
        }
        return reader.ReadLine();
    }

    /// <summary>Everything left on a descriptor opened for reading (<c>cat /dev/fd/N</c>); throws when it is not open for reading.</summary>
    public string ReadToEnd(int fd)
    {
        StreamReader reader;
        lock (_gate)
        {
            if (!_fds.TryGetValue(fd, out var h)) throw new IOException("No such file or directory");
            reader = h.Reader ?? throw new IOException("Bad file descriptor");
        }
        return reader.ReadToEnd();
    }

    /// <summary>
    /// <c>read -u N -d DELIM</c> / <c>-N COUNT</c>: characters up to the first <paramref name="delim"/> (consumed, not
    /// returned) or at most <paramref name="limit"/> characters (-1 = unbounded). Null at end of file with nothing read;
    /// <paramref name="terminated"/> is false when the data ran out before the delimiter or count was reached.
    /// </summary>
    public string? ReadRecord(int fd, char? delim, int limit, out bool terminated)
    {
        StreamReader reader;
        lock (_gate)
        {
            if (!_fds.TryGetValue(fd, out var h)) throw new InvalidOperationException($"{fd}: invalid file descriptor: Bad file descriptor");
            reader = h.Reader ?? throw new InvalidOperationException($"{fd}: Bad file descriptor");
        }
        var sb = new StringBuilder();
        terminated = false;
        while (limit < 0 || sb.Length < limit)
        {
            int c = reader.Read();
            if (c < 0) return sb.Length == 0 ? null : sb.ToString();
            if (delim is char d && c == d) { terminated = true; return sb.ToString(); }
            sb.Append((char)c);
        }
        terminated = true;
        return sb.ToString();
    }

    /// <summary>
    /// Write text to a descriptor opened for writing. Returns 0 once written to a file; 1 or 2 when the descriptor
    /// is a duplicate of the shell's stdout/stderr (the caller sends it down that stream). Throws when the descriptor
    /// is not open for writing.
    /// </summary>
    public int Write(int fd, string text)
    {
        StreamWriter writer;
        lock (_gate)
        {
            if (!_fds.TryGetValue(fd, out var h)) throw new InvalidOperationException($"{fd}: Bad file descriptor");
            if (h.Std != 0) return h.Std;
            writer = h.Writer ?? throw new InvalidOperationException($"{fd}: Bad file descriptor");
        }
        writer.Write(text);
        return 0;
    }

    /// <summary>
    /// The end of ONE command's writes to <paramref name="fd"/>: what it wrote reaches the file now. Every writer to a
    /// table descriptor (<c>&gt;&amp;N</c>, <c>/dev/fd/N</c>) calls this when its command ends. In bash each write is a
    /// write(2), so the file is whole once the command is done; here a burst (<c>seq 1 1000 &gt;&amp;3</c>) sat in the
    /// writer's buffer until the idle timer, and a program run next (<c>stat -c %s f</c>, <c>wc -c &lt; f</c> through a
    /// native) saw a short file. Nothing for a descriptor that is not open or duplicates stdout/stderr.
    /// Spec: paths.md section Device names (fd flush per command).
    /// </summary>
    public void Flush(int fd)
    {
        StreamWriter? writer;
        lock (_gate)
        {
            if (!_fds.TryGetValue(fd, out var h) || h.Std != 0) return;
            writer = h.Writer;
        }
        if (writer is null) return;
        try { RedirectFileWriter.FlushText(writer); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private bool CloseLocked(int fd)
    {
        if (!_fds.Remove(fd, out var h)) return false;
        if (--h.Refs > 0) return true;
        try { h.Writer?.Flush(); } catch (IOException) { }
        h.Reader?.Dispose();
        h.Writer?.Dispose();
        h.Stream?.Dispose();
        return true;
    }
}
