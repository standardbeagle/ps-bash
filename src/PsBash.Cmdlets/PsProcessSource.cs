using System.Diagnostics;
using System.Globalization;
using System.Management.Automation;
using System.Runtime.InteropServices;
using PsBash.Core.Platform;

namespace PsBash.Cmdlets;

/// <summary>Parsed flag state for one <c>ps</c> invocation -- output of the
/// arg-parse phase, input to gather/sort/format.</summary>
internal sealed class PsOptions
{
    public bool ShowAll;
    public bool BsdAux;
    public bool FullFormat;
    public string? FilterUser;
    public HashSet<int>? FilterPidList;
    public string? SortKey;
    public bool SortDescending;
    public string? CustomFormat;
    public bool PidSyntaxError;
}

/// <summary>One process as <c>ps</c> shows it.</summary>
internal sealed class PsEntry
{
    public int PID;
    public int PPID;
    public string User = "";
    public double CPU;
    public double Memory;
    public double MemoryMB;
    public long VSZ;
    public long RSS;
    public string TTY = "?";
    public string Stat = "S";
    public DateTime Start = DateTime.Now;
    public string Time = "0:00";
    public string Command = "";
    public string CommandLine = "";
    public string ProcessName = "";
    public long WorkingSet;
}

/// <summary>The processes <c>ps</c> lists: read from <c>/proc</c> on Linux, from .NET and the platform's own query elsewhere.</summary>
internal sealed class PsProcessSource
{
    private static long s_totalMemBytes = 0;
    private static int s_currentSessionId = -1;
    private const int ProcStatMaxBytes = 4096;
    private const int ProcCmdlineMaxBytes = 128 * 1024;
    private const int ProcUptimeMaxBytes = 256;

    private readonly PSCmdlet _cmdlet;

    public PsProcessSource(PSCmdlet cmdlet) => _cmdlet = cmdlet;

    /// <summary>
    /// Gather phase: enumerates processes (Linux <c>/proc</c> walk, or
    /// <c>System.Diagnostics.Process</c> + platform metadata elsewhere) and
    /// applies the current-user / pid / user filters.
    /// </summary>
    public List<PsEntry> Read(PsOptions options)
    {
        var entries = new List<PsEntry>();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            // The effective user's name and the per-boot facts once, not per process: the name came from an
            // `id -un` child, every process's user from a `getent passwd` child each (~8 ms a process on WSL), and
            // /proc/uptime and /proc/meminfo were re-read for every process. /proc has no batch read (procps also
            // opens stat/status/cmdline per pid); what is per process now is only those reads.
            string? currentUser = AccountNames.CurrentUserName();
            var boot = LinuxBootFacts.Read();
            string[] procDirs;
            try { procDirs = Directory.GetDirectories("/proc"); }
            catch { procDirs = Array.Empty<string>(); }

            foreach (var dir in procDirs)
            {
                var dirName = Path.GetFileName(dir);
                if (!int.TryParse(dirName, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var ddpid))
                    continue;
                if (options.FilterPidList != null && !options.FilterPidList.Contains(ddpid)) continue;

                var entry = GetLinuxProcEntry(dir, ddpid, boot);
                if (entry == null) continue;

                if (!options.ShowAll && !options.BsdAux && options.FilterPidList == null && options.FilterUser == null)
                {
                    if (options.FullFormat || options.CustomFormat != null)
                    {
                        if (entry.User != currentUser) continue;
                    }
                    else
                    {
                        if (entry.User != currentUser || entry.TTY == "?") continue;
                    }
                }
                if (options.FilterUser != null && entry.User != options.FilterUser) continue;
                entries.Add(entry);
            }
        }
        else
        {
            Process[] procs;
            try
            {
                procs = options.FilterPidList != null
                    ? options.FilterPidList.Select(TryGetProcessById).Where(p => p != null).Select(p => p!).ToArray()
                    : Process.GetProcesses();
            }
            catch
            {
                procs = Array.Empty<Process>();
            }

            // Windows batch metadata via Win32_Process CIM. TWO costs, both gated:
            //   * the CIM query itself (CommandLine + ParentProcessId for every
            //     process) is ~seconds, and
            //   * GetOwner() per process (for a user column) is a per-process WMI
            //     RPC roundtrip — 5s+ for ~200 procs.
            // Default `ps`, `-e`, and `--sort pid` show only PID/TTY/TIME/NAME —
            // the command NAME comes from System.Diagnostics.Process, PID/sort
            // don't need CIM — so skip the whole query unless the output actually
            // needs the full command line, the parent PID, or a user column. This
            // takes a default Windows `ps` from ~4s to well under a second.
            Dictionary<int, (string CommandLine, string User, int PPID)>? winLookup = null;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && procs.Length > 0)
            {
                var cols = options.CustomFormat?.Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                bool ColIs(params string[] names) => cols != null && cols.Any(names.Contains);

                bool needUser = options.BsdAux || options.FullFormat || options.FilterUser != null
                    || string.Equals(options.SortKey, "user", StringComparison.OrdinalIgnoreCase)
                    || ColIs("user", "ruser", "euser");
                bool needCmdLine = options.BsdAux || options.FullFormat || ColIs("args", "cmd", "command");
                bool needPpid = options.FullFormat
                    || string.Equals(options.SortKey, "ppid", StringComparison.OrdinalIgnoreCase)
                    || ColIs("ppid");

                if (needUser || needCmdLine || needPpid)
                {
                    winLookup = BuildWindowsCimLookup(needUser);
                }
            }
            // macOS batch metadata
            Dictionary<int, (string User, int PPID, string TTY)>? macLookup = null;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && procs.Length > 0)
            {
                macLookup = BuildMacPsLookup();
            }

            EnsureTotalMemBytes();
            string? currentUser = null;

            foreach (var p in procs)
            {
                // Process (and every array element from GetProcesses()/GetProcessById(),
                // including ones filtered out below) wraps a SafeProcessHandle on Windows.
                // Dispose unconditionally per iteration; GetDotNetProcEntry materializes
                // every property it needs (name, id, times, memory, ...) into the plain
                // PsEntry before returning, so disposing p here is always safe.
                try
                {
                    PsEntry? entry;
                    try
                    {
                        entry = GetDotNetProcEntry(p, winLookup, macLookup);
                    }
                    catch
                    {
                        continue;
                    }
                    if (entry == null) continue;

                    if (!options.ShowAll && !options.BsdAux && options.FilterPidList == null && options.FilterUser == null)
                    {
                        if (currentUser == null)
                        {
                            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                            {
                                currentUser = Environment.UserName;
                            }
                            else
                            {
                                currentUser = AccountNames.CurrentUserName();
                            }
                        }
                        if (!string.IsNullOrEmpty(currentUser) && entry.User != currentUser) continue;
                    }
                    if (options.FilterUser != null && entry.User != options.FilterUser) continue;
                    entries.Add(entry);
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        return entries;
    }

    private static Process? TryGetProcessById(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch { return null; }
    }

    /// <summary>
    /// The current process's Windows session id, cached. Calling
    /// <c>Process.GetCurrentProcess().SessionId</c> allocates a fresh Process and
    /// re-queries the session every time — doing that once PER enumerated process
    /// (the entry loop runs for every PID) cost ~3s for ~400 processes. Caching it
    /// makes that comparison ~30ms total.
    /// </summary>
    private static int CurrentSessionId()
    {
        if (s_currentSessionId < 0)
        {
            try { s_currentSessionId = Process.GetCurrentProcess().SessionId; }
            catch { s_currentSessionId = 0; }
        }
        return s_currentSessionId;
    }

    /// <summary>
    /// The <c>/proc/[pid]/stat</c> fields this cmdlet actually reads, named
    /// instead of indexed off the whitespace-split tail (the man-page's
    /// <c>restFields[9]</c>/<c>[17]</c>/<c>[19]</c> magic offsets). See
    /// <c>man proc(5)</c> "/proc/pid/stat" for the full field list and index
    /// numbering this maps from (utime=14, stime=15, starttime=22, vsize=23,
    /// rss=24 in the man page's 1-based *whole-record* numbering; here they
    /// are 0-based offsets into the fields AFTER "pid (comm) state ppid").
    /// </summary>
    private readonly struct ProcStat
    {
        public required string Comm { get; init; }
        public required string State { get; init; }
        public required int Ppid { get; init; }
        public required int TtyNr { get; init; }
        public required long Utime { get; init; }
        public required long Stime { get; init; }
        public required long Starttime { get; init; }
        public required long Vsize { get; init; }
        public required long RssPages { get; init; }
    }

    /// <summary>
    /// Parses one <c>/proc/[pid]/stat</c> record. The <c>comm</c> field is
    /// parenthesized and can itself contain spaces/parens (e.g. a process
    /// renamed via <c>prctl(PR_SET_NAME)</c> to something with a `)` in it),
    /// so the split is anchored on the LAST `)` in the line, not the first —
    /// everything between the first `(` and that last `)` is the comm value,
    /// and everything after it is state/ppid/... in stable field order.
    /// </summary>
    private static ProcStat? ParseProcStat(string statRaw)
    {
        var m = System.Text.RegularExpressions.Regex.Match(statRaw,
            @"^\d+\s+\((.+)\)\s+(\S+)\s+(\d+)\s+(.*)$");
        if (!m.Success) return null;

        var comm = m.Groups[1].Value;
        var state = m.Groups[2].Value;
        var ppid = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        var restFields = m.Groups[4].Value.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries);

        int ttyNr = restFields.Length > 2 && int.TryParse(restFields[2], out var t) ? t : 0;
        long utime = restFields.Length > 9 && long.TryParse(restFields[9], out var u) ? u : 0;
        long stime = restFields.Length > 10 && long.TryParse(restFields[10], out var s) ? s : 0;
        long starttime = restFields.Length > 17 && long.TryParse(restFields[17], out var st) ? st : 0;
        long vsize = restFields.Length > 18 && long.TryParse(restFields[18], out var v) ? v : 0;
        long rssPages = restFields.Length > 19 && long.TryParse(restFields[19], out var r) ? r : 0;

        return new ProcStat
        {
            Comm = comm,
            State = state,
            Ppid = ppid,
            TtyNr = ttyNr,
            Utime = utime,
            Stime = stime,
            Starttime = starttime,
            Vsize = vsize,
            RssPages = rssPages,
        };
    }

    /// <summary>What every <c>/proc/[pid]</c> entry is measured against: the boot time and total memory.</summary>
    private readonly record struct LinuxBootFacts(DateTimeOffset BootTime, long TotalMemKB)
    {
        public static LinuxBootFacts Read()
        {
            DateTimeOffset bootTime = DateTimeOffset.UtcNow;
            try
            {
                var uptimeStr = ReadProcText("/proc/uptime", ProcUptimeMaxBytes).Trim().Split(' ')[0];
                if (double.TryParse(uptimeStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var uptimeSec))
                    bootTime = DateTimeOffset.UtcNow.AddSeconds(-uptimeSec);
            }
            catch { }
            long totalMemKB = 1;
            try
            {
                foreach (var ml in File.ReadLines("/proc/meminfo"))
                {
                    if (ml.StartsWith("MemTotal:", StringComparison.Ordinal))
                    {
                        var num = new string(ml.Where(char.IsDigit).ToArray());
                        if (long.TryParse(num, out var tm)) totalMemKB = tm;
                        break;
                    }
                }
            }
            catch { }
            return new LinuxBootFacts(bootTime, totalMemKB);
        }
    }

    private static PsEntry? GetLinuxProcEntry(string procDir, int pid, LinuxBootFacts boot)
    {
        string statPath = Path.Combine(procDir, "stat");
        string statRaw;
        try { statRaw = ReadProcText(statPath, ProcStatMaxBytes); }
        catch { return null; }

        // PID (comm) state PPID ... — comm can contain spaces and parens
        var stat = ParseProcStat(statRaw);
        if (stat == null) return null;

        var comm = stat.Value.Comm;
        var state = stat.Value.State;
        var ppid = stat.Value.Ppid;
        int ttyNr = stat.Value.TtyNr;
        long utime = stat.Value.Utime;
        long stime = stat.Value.Stime;
        long starttime = stat.Value.Starttime;
        long vsize = stat.Value.Vsize;
        long rssPages = stat.Value.RssPages;

        int uid = 0;
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(procDir, "status")))
            {
                if (line.StartsWith("Uid:", StringComparison.Ordinal))
                {
                    var parts = line.Substring(4).Trim().Split((char[]?)null,
                        StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0)
                        int.TryParse(parts[0], out uid);
                    break;
                }
            }
        }
        catch { }

        // getpwuid_r through the per-id cache (NSS answers as it did for getent): a few distinct owners among
        // hundreds of processes. An id with no passwd entry stays numeric, as procps prints it.
        string userName = AccountNames.TryUserName((uint)uid, out var known) ? known! : uid.ToString(CultureInfo.InvariantCulture);

        string cmdline = "";
        try
        {
            var bytes = ReadProcBytes(Path.Combine(procDir, "cmdline"), ProcCmdlineMaxBytes);
            if (bytes.Length > 0)
            {
                cmdline = System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0').Replace('\0', ' ');
            }
        }
        catch { }
        if (string.IsNullOrWhiteSpace(cmdline)) cmdline = "[" + comm + "]";

        string tty = "?";
        if (ttyNr != 0)
        {
            int major = (ttyNr >> 8) & 0xFF;
            int minor = ttyNr & 0xFF;
            tty = major switch
            {
                136 => $"pts/{minor}",
                4 => $"tty{minor}",
                _ => $"{major}/{minor}",
            };
        }

        const int clkTck = 100;
        double totalCpuSec = (utime + stime) / (double)clkTck;
        long cpuMin = (long)Math.Floor(totalCpuSec / 60);
        int cpuSec = (int)(totalCpuSec % 60);
        string cpuTime = $"{cpuMin}:{cpuSec:D2}";

        DateTime startDate = boot.BootTime.AddSeconds(starttime / (double)clkTck).LocalDateTime;

        // /proc/<pid>/stat rss is in pages of the kernel's page size: 4K on x86_64, but 16K or 64K on some arm64
        // kernels (Apple silicon Linux, RHEL arm64).
        long pageSize = Environment.SystemPageSize;
        long rssKB = rssPages * pageSize / 1024;
        long vszKB = vsize / 1024;

        long totalMemKB = boot.TotalMemKB;
        double memPct = totalMemKB > 0
            ? Math.Round(rssKB / (double)totalMemKB * 100.0, 1) : 0.0;

        return new PsEntry
        {
            PID = pid,
            PPID = ppid,
            User = userName,
            CPU = 0.0,
            Memory = memPct,
            MemoryMB = Math.Round(rssKB / 1024.0, 1),
            VSZ = vszKB,
            RSS = rssKB,
            TTY = tty,
            Stat = state,
            Start = startDate,
            Time = cpuTime,
            Command = cmdline,
            CommandLine = cmdline,
            ProcessName = comm,
            WorkingSet = rssKB * 1024,
        };
    }

    private void EnsureTotalMemBytes()
    {
        if (s_totalMemBytes > 0) return;
        s_totalMemBytes = 1;
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                foreach (var r in _cmdlet.InvokeCommand.InvokeScript(
                    "(Get-CimInstance Win32_OperatingSystem -ErrorAction SilentlyContinue).TotalVisibleMemorySize"))
                {
                    if (r?.BaseObject != null &&
                        long.TryParse(r.BaseObject.ToString(), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var kb))
                    {
                        s_totalMemBytes = kb * 1024;
                    }
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var sysctl = TryRun(SystemTools.Resolve("sysctl"),"-n", "hw.memsize");
                if (!string.IsNullOrEmpty(sysctl) &&
                    long.TryParse(sysctl, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var tb))
                {
                    s_totalMemBytes = tb;
                }
            }
        }
        catch { }
    }

    private static string ReadProcText(string path, int maxBytes)
        => System.Text.Encoding.UTF8.GetString(ReadProcBytes(path, maxBytes));

    private static byte[] ReadProcBytes(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
        var buffer = new byte[Math.Min(maxBytes, 4096)];
        while (ms.Length < maxBytes)
        {
            int take = Math.Min(buffer.Length, maxBytes - (int)ms.Length);
            int read = stream.Read(buffer, 0, take);
            if (read == 0) break;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private Dictionary<int, (string CommandLine, string User, int PPID)>? BuildWindowsCimLookup(bool needUser)
    {
        var dict = new Dictionary<int, (string, string, int)>();
        try
        {
            // Process owner is intentionally NOT resolved on Windows. Two reasons,
            // both learned the hard way:
            //   1. Correctness — the old `$_.GetOwner()` called a method that a
            //      CimInstance does not have (that was the WMI/Get-WmiObject era),
            //      throwing a MethodException PER PROCESS and spamming $Error 256×.
            //   2. Performance — the correct CIM call (Invoke-CimMethod GetOwner) is
            //      a per-process WMI RPC roundtrip; for a few hundred processes it
            //      adds seconds-to-tens-of-seconds of latency (and can hang under WMI
            //      pressure), which is unacceptable for a `ps`/`ps aux` invocation.
            // Net: the user column was ALWAYS empty in practice anyway, just at the
            // cost of 256 caught-but-recorded errors. Leave it empty, fast and clean.
            // (`needUser` is retained for callers/format selection but no longer
            // triggers an owner RPC. A future fast owner source could repopulate it.)
            _ = needUser;
            const string ownerExpr = "$u=''; ";
            var results = _cmdlet.InvokeCommand.InvokeScript(
                "Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | " +
                "ForEach-Object { " + ownerExpr +
                "[PSCustomObject]@{ ProcessId=[int]$_.ProcessId; CommandLine=$_.CommandLine; " +
                "User=$u; PPID=$(if ($_.ParentProcessId) { [int]$_.ParentProcessId } else { 0 }) } }");
            foreach (var r in results)
            {
                if (r == null) continue;
                var pidVal = r.Properties["ProcessId"]?.Value;
                if (pidVal == null) continue;
                int pid = Convert.ToInt32(pidVal, CultureInfo.InvariantCulture);
                string cl = r.Properties["CommandLine"]?.Value?.ToString() ?? "";
                string usr = r.Properties["User"]?.Value?.ToString() ?? "";
                int ppid = Convert.ToInt32(r.Properties["PPID"]?.Value ?? 0,
                    CultureInfo.InvariantCulture);
                dict[pid] = (cl, usr, ppid);
            }
        }
        catch { }
        return dict;
    }

    private static Dictionary<int, (string User, int PPID, string TTY)>? BuildMacPsLookup()
    {
        var dict = new Dictionary<int, (string, int, string)>();
        try
        {
            var output = TryRun(SystemTools.Resolve("ps"),"-axo", "pid=,user=,ppid=,tty=");
            if (string.IsNullOrEmpty(output)) return dict;
            foreach (var line in output.Split('\n'))
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                var parts = trimmed.Split((char[]?)null,
                    4, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4) continue;
                if (!int.TryParse(parts[0], out var pid)) continue;
                int.TryParse(parts[2], out var ppid);
                string tty = parts[3] == "??" ? "?" : parts[3];
                dict[pid] = (parts[1], ppid, tty);
            }
        }
        catch { }
        return dict;
    }

    private static PsEntry? GetDotNetProcEntry(
        Process p,
        Dictionary<int, (string CommandLine, string User, int PPID)>? winLookup,
        Dictionary<int, (string User, int PPID, string TTY)>? macLookup)
    {
        string procName;
        int pid;
        try { procName = p.ProcessName; pid = p.Id; }
        catch { return null; }

        long ws = 0;
        try { ws = p.WorkingSet64; } catch { }
        long rssKB = ws / 1024;
        long vszKB = 0;
        try { vszKB = p.VirtualMemorySize64 / 1024; } catch { }

        double memPct = 0.0;
        if (s_totalMemBytes > 0)
        {
            memPct = Math.Round(ws / (double)s_totalMemBytes * 100.0, 1);
        }

        DateTime startDate = DateTime.Now;
        try { startDate = p.StartTime; } catch { }

        string cpuTime = "0:00";
        try
        {
            var totalSec = p.TotalProcessorTime.TotalSeconds;
            long cpuMin = (long)Math.Floor(totalSec / 60);
            int cpuSec = (int)(totalSec % 60);
            cpuTime = $"{cpuMin}:{cpuSec:D2}";
        }
        catch { }

        int ppid = 0;
        string userName = "";
        string tty = "?";
        string cmdline = "";

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (winLookup != null && winLookup.TryGetValue(pid, out var info))
            {
                cmdline = info.CommandLine ?? "";
                userName = info.User ?? "";
                ppid = info.PPID;
            }
            if (string.IsNullOrEmpty(userName))
            {
                try
                {
                    // Idle (0) and System (4) are kernel pseudo-processes in session 0, never a user's. Where the
                    // shell itself runs in session 0 (ssh, a service) default `ps` listed Idle first, as PID 0.
                    if (p.SessionId == CurrentSessionId() && !InvokeBashPsCommand.IsKernelPseudoProcess(pid))
                        userName = Environment.UserName;
                }
                catch { }
            }
            try
            {
                if (p.SessionId > 0) tty = $"con{p.SessionId}";
            }
            catch { }
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            if (macLookup != null && macLookup.TryGetValue(pid, out var info))
            {
                userName = info.User;
                ppid = info.PPID;
                tty = info.TTY;
            }
        }

        if (string.IsNullOrEmpty(cmdline)) cmdline = procName;
        if (string.IsNullOrEmpty(userName)) userName = "?";

        string statStr = "S";
        try
        {
            // `!IsWindows` first so Windows short-circuits BEFORE p.Responding —
            // Responding pumps a window message per process (~170ms for ~400) and
            // its result is discarded on Windows anyway (the 'D' state is *nix-only).
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !p.Responding)
                statStr = "D";
            else if (p.Threads.Count > 1) statStr = "Sl";
        }
        catch { }

        return new PsEntry
        {
            PID = pid,
            PPID = ppid,
            User = userName,
            CPU = 0.0,
            Memory = memPct,
            MemoryMB = Math.Round(rssKB / 1024.0, 1),
            VSZ = vszKB,
            RSS = rssKB,
            TTY = tty,
            Stat = statStr,
            Start = startDate,
            Time = cpuTime,
            Command = cmdline,
            CommandLine = cmdline,
            ProcessName = procName,
            WorkingSet = ws,
        };
    }

    private static string? TryRun(string fileName, params string[] args)
    {
        try
        {
            if (!File.Exists(fileName)) return null;
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                CreateNoWindow = true,
            };
            // ArgumentList (per the project's spawn convention) — no shell-string quoting to get
            // wrong. Each token is passed verbatim to the child.
            foreach (var a in args) psi.ArgumentList.Add(a);
            var result = BashRuntime.RunChildProcess(psi, TimeSpan.FromSeconds(2));
            return result.TimedOut ? null : result.Stdout.TrimEnd('\r', '\n');
        }
        catch
        {
            return null;
        }
    }
}
