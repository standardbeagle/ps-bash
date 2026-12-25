using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// Which processes hold a file open, found by walking the system handle table — the fallback for when the
/// Restart Manager cannot answer. RmGetList refuses (ERROR_ACCESS_DENIED) for EVERY file, held or not, in a
/// non-interactive logon: a user over OpenSSH (session 0, BATCH logon), a service, a scheduled task. It also
/// refuses whenever one holder is a process the caller may not open (an antivirus scanner). Either way it
/// says nothing about who holds the file, so it must never be reported as a holder.
/// <para>
/// This scan sees every handle of every process this user may duplicate handles from (PROCESS_DUP_HANDLE):
/// the user's own processes, in any session. A holder outside that set (another user, SYSTEM, a protected
/// process) stays unidentified, and callers say so rather than guess. Used only on failure paths.
/// </para>
/// </summary>
internal static class WindowsHandleScan
{
    internal readonly record struct Holder(int Pid, string Name);

    /// <summary>Per-handle query budget: a query on a synchronous handle with a pending read (a pipe) can
    /// block until that read completes, so each one runs on a worker that is abandoned when it overruns.</summary>
    private const int QueryTimeoutMs = 250;
    private const int MaxAbandonedWorkers = 4;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The processes holding any of <paramref name="paths"/> open — for a directory, also any entry under
    /// it. Null when the scan could not run (not Windows, not 64-bit, the handle table unreadable); an
    /// empty list means no process this user can inspect holds them, or the time (<see cref="TotalBudget"/>) was not enough.
    /// </summary>
    public static IReadOnlyList<Holder>? Find(IEnumerable<string> paths)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) return null;
        var probes = new List<IntPtr>();
        try
        {
            var targets = new List<(string Final, bool IsDir)>();
            foreach (var p in paths)
            {
                var h = CreateFileW(p, 0, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
                if (h == InvalidHandle) continue;
                probes.Add(h);
                var final = FinalPath(h);
                if (final is not null) targets.Add((final, Directory.Exists(p)));
            }
            if (targets.Count == 0) return Array.Empty<Holder>();
            return Scan(targets, probes);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            foreach (var h in probes) CloseHandle(h);
        }
    }

    private static IReadOnlyList<Holder>? Scan(List<(string Final, bool IsDir)> targets, List<IntPtr> probes)
    {
        var table = ReadHandleTable();
        if (table is null) return null;
        try
        {
            int self = Environment.ProcessId;
            long count = Marshal.ReadInt64(table.Value.Buffer);
            IntPtr first = table.Value.Buffer + 16;
            const int EntrySize = 40;   // SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX on 64-bit

            // The kernel's type index for File objects is learned from our own probe handle.
            int fileType = -1;
            for (long i = 0; i < count && fileType < 0; i++)
            {
                var e = first + (int)(i * EntrySize);
                if ((long)Marshal.ReadIntPtr(e, 8) == self && probes.Contains(Marshal.ReadIntPtr(e, 16)))
                    fileType = (ushort)Marshal.ReadInt16(e, 30);
            }
            if (fileType < 0) return null;

            var found = new Dictionary<int, Holder>();
            var processes = new Dictionary<int, IntPtr>();
            var worker = new QueryWorker();
            int abandoned = 0;
            var deadline = DateTime.UtcNow + TotalBudget;
            try
            {
                // This process's handles first, then all others. REGRESSION: in table order, a machine with many handles
                // used up the budget before this process's turn, and a file ps-bash itself held had no known holder.
                for (long n = 0; n < 2 * count; n++)
                {
                    var e = first + (int)(n % count * EntrySize);
                    if ((ushort)Marshal.ReadInt16(e, 30) != fileType) continue;
                    int pid = (int)(long)Marshal.ReadIntPtr(e, 8);
                    if ((pid == self) != (n < count)) continue;
                    var value = Marshal.ReadIntPtr(e, 16);
                    if (found.ContainsKey(pid) || (pid == self && probes.Contains(value))) continue;
                    if (DateTime.UtcNow > deadline) break;

                    if (!processes.TryGetValue(pid, out var process))
                        processes[pid] = process = OpenProcess(ProcessDupHandle, false, pid);
                    if (process == IntPtr.Zero) continue;
                    if (!DuplicateHandle(process, value, GetCurrentProcess(), out var dup, 0, false, DuplicateSameAccess))
                        continue;

                    var path = worker.Query(dup, QueryTimeoutMs, out bool timedOut);
                    if (timedOut)
                    {
                        // The worker is stuck in the query and owns dup now; leave both behind.
                        if (++abandoned >= MaxAbandonedWorkers) break;
                        worker = new QueryWorker();
                        continue;
                    }
                    CloseHandle(dup);
                    if (path is not null && Matches(path, targets)) found[pid] = new Holder(pid, NameOf(pid));
                }
            }
            finally
            {
                worker.Stop();
                foreach (var h in processes.Values) if (h != IntPtr.Zero) CloseHandle(h);
            }
            return found.Values.OrderBy(h => h.Pid).ToList();
        }
        finally { Marshal.FreeHGlobal(table.Value.Buffer); }
    }

    private static bool Matches(string path, List<(string Final, bool IsDir)> targets)
    {
        foreach (var (final, isDir) in targets)
        {
            if (string.Equals(path, final, StringComparison.OrdinalIgnoreCase)) return true;
            if (isDir && path.Length > final.Length && path.StartsWith(final, StringComparison.OrdinalIgnoreCase)
                && (path[final.Length] == '\\' || final.EndsWith('\\')))
                return true;
        }
        return false;
    }

    private static string NameOf(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.ProcessName + ".exe";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return "?"; }
    }

    /// <summary>A disk file's normalized DOS path; null for anything else (pipes, sockets, devices).</summary>
    private static string? FinalPath(IntPtr handle)
    {
        if (GetFileType(handle) != FileTypeDisk) return null;
        var sb = new StringBuilder(1024);
        uint n = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
        if (n == 0) return null;
        if (n >= sb.Capacity)
        {
            sb = new StringBuilder((int)n + 1);
            n = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
            if (n == 0 || n >= sb.Capacity) return null;
        }
        return sb.ToString();
    }

    private static (IntPtr Buffer, int Size)? ReadHandleTable()
    {
        int size = 1 << 20;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            int status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, size, out int needed);
            if (status == 0) return (buffer, size);
            Marshal.FreeHGlobal(buffer);
            if (status != StatusInfoLengthMismatch) return null;
            size = Math.Max(size * 2, needed + (1 << 16));
        }
        return null;
    }

    /// <summary>
    /// One background thread answering path queries, so a query that blocks can be abandoned. Whoever loses
    /// the race for an item's state closes its handle: the caller after a prompt answer, the worker after
    /// an abandoned one — a duplicated pipe handle left open would keep the pipe's other end from seeing EOF.
    /// </summary>
    private sealed class QueryWorker
    {
        private sealed class Item
        {
            public required IntPtr Handle;
            public readonly ManualResetEventSlim Done = new();
            public string? Path;
            public int State;   // 0 pending, 1 answered, 2 abandoned
        }

        private readonly BlockingCollection<Item> _work = new();

        public QueryWorker()
        {
            var t = new Thread(Run) { IsBackground = true, Name = "ps-bash handle scan" };
            t.Start();
        }

        /// <summary>The handle's path, or null. On a timeout the handle belongs to the worker.</summary>
        public string? Query(IntPtr handle, int timeoutMs, out bool timedOut)
        {
            var item = new Item { Handle = handle };
            _work.Add(item);
            item.Done.Wait(timeoutMs);
            timedOut = Interlocked.CompareExchange(ref item.State, 2, 0) == 0;
            if (timedOut) { _work.CompleteAdding(); return null; }   // the thread exits once its query returns
            return item.Path;
        }

        public void Stop()
        {
            if (!_work.IsAddingCompleted) _work.CompleteAdding();
        }

        private void Run()
        {
            foreach (var item in _work.GetConsumingEnumerable())
            {
                try { item.Path = FinalPath(item.Handle); } catch { }
                if (Interlocked.CompareExchange(ref item.State, 1, 0) == 0) item.Done.Set();
                else CloseHandle(item.Handle);
            }
        }
    }

    private const int SystemExtendedHandleInformation = 64;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const uint ProcessDupHandle = 0x0040, DuplicateSameAccess = 0x2, FileShareAll = 0x7,
        OpenExisting = 3, FileFlagBackupSemantics = 0x02000000, FileTypeDisk = 1;
    private static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition,
        uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out IntPtr target,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder path, uint length, uint flags);
}
