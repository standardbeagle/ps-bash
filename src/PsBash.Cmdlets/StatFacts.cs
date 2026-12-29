using System.Globalization;
using System.Management.Automation;
using System.Runtime.InteropServices;
using PsBash.Core.Platform;

namespace PsBash.Cmdlets;

/// <summary>A timestamp as <c>struct stat</c> carries it: seconds since the epoch plus nanoseconds.</summary>
internal readonly record struct StatTime(long Seconds, long Nanoseconds)
{
    public DateTime Local => DateTimeOffset.FromUnixTimeSeconds(Seconds).AddTicks(Nanoseconds / 100).LocalDateTime;

    public static StatTime FromUtc(DateTime utc)
    {
        long ticks = (utc - DateTime.UnixEpoch).Ticks;
        long seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long rem);
        if (rem < 0) { seconds--; rem += TimeSpan.TicksPerSecond; }
        return new StatTime(seconds, rem * 100);
    }
}

/// <summary>
/// One <c>stat</c> operand's facts, every field GNU <c>stat</c> can print.
/// <para>
/// Unix: one <c>lstat(2)</c> in-process (<see cref="PosixStat"/>; <c>stat</c> without <c>-L</c> describes a link
/// itself) and the owner/group NAMES from the per-id cache (<see cref="AccountNames"/>). The birth time, which
/// <c>struct stat</c> does not carry on Linux, is one <c>statx(2)</c>, asked only when the format prints it (the
/// default block, <c>-t</c>, <c>%w</c>/<c>%W</c>). A <c>stat</c> child is spawned only where no <c>struct stat</c>
/// layout is decoded (<see cref="StatLayout.Unsupported"/>).
/// </para>
/// <para>
/// REGRESSION: the cmdlet spawned <c>/usr/bin/stat</c> TWICE per operand (<c>%i %b %d</c>, then <c>%U %G</c>) and ran
/// a PowerShell <c>Get-Item</c> script per operand to find it, so <c>stat *</c> over a big directory paid a process
/// spawn (2-15 ms) per file twice. Every value it printed is now the kernel's: the link count (was always 1), a
/// directory's real size (was 4096), <c>%Z</c> the change time (was the modify time), <c>%a</c> with the
/// setuid/setgid/sticky bits, <c>%u</c>/<c>%g</c> the ids (were 0).
/// </para>
/// <para>
/// Batch APIs: none applies. <c>stat</c>'s operands are arbitrary paths, not the entries of one directory, so a
/// directory read (getdents d_ino/d_type, <c>FindFirstFileEx</c> large fetch) cannot answer them; and getdents gives
/// only inode and type, not the size, mode, owner or times. One <c>lstat</c> per operand is the floor.
/// </para>
/// </summary>
internal sealed class StatFacts
{
    public string Operand = string.Empty;
    public string Name = string.Empty;
    public string FullPath = string.Empty;
    /// <summary><c>f d l p s c b</c> (<see cref="FindStat.SymbolicMode"/>'s type letters).</summary>
    public char Type = 'f';
    /// <summary>Permission bits with setuid/setgid/sticky (<c>st_mode &amp; 07777</c>).</summary>
    public int Mode;
    public long Size;
    public long Blocks512;
    public long IoBlock = 4096;
    public ulong Device;
    public ulong Inode;
    public ulong Links = 1;
    public uint Uid;
    public uint Gid;
    /// <summary>Null when the id has no passwd/group entry: printed as <c>UNKNOWN</c>, as GNU does.</summary>
    public string? Owner;
    public string? Group;
    public ulong RawDevice;
    public StatTime Atime, Mtime, Ctime;
    public StatTime? Birth;
    /// <summary>
    /// A symlink's target, read on first use: only <c>%N</c> and the default block print it. Reading it is a
    /// <c>readlink</c>, which on Linux updates the link's own access time, so an eager read made <c>stat -c %X link</c>
    /// print an older atime than the link has afterwards (GNU never reads the target for a format without it).
    /// </summary>
    public string? LinkTarget
    {
        get
        {
            if (_linkTargetRead || Type != 'l') return _linkTarget;
            _linkTargetRead = true;
            try { _linkTarget = new FileInfo(FullPath).LinkTarget; } catch { /* unreadable link: no arrow */ }
            return _linkTarget;
        }
        private set { _linkTarget = value; _linkTargetRead = true; }
    }
    private string? _linkTarget;
    private bool _linkTargetRead;
    public string BashText = string.Empty;

    /// <summary><c>%f</c>: the raw <c>st_mode</c>, file-type bits included.</summary>
    public ulong RawMode => (ulong)(uint)Mode | Type switch
    {
        'd' => 0x4000UL,
        'l' => 0xA000UL,
        'p' => 0x1000UL,
        's' => 0xC000UL,
        'c' => 0x2000UL,
        'b' => 0x6000UL,
        _ => 0x8000UL,
    };

    /// <summary>
    /// Reads <paramref name="operand"/>; null (and the GNU diagnostic in <paramref name="error"/>) when it cannot be
    /// inspected. <paramref name="needBirth"/> asks for the birth time too.
    /// </summary>
    public static StatFacts? Read(PSCmdlet cmdlet, string operand, bool needBirth, out string? error)
    {
        error = null;
        string full = FileSystemHelpers.ProviderPath(cmdlet, operand);
        var e = new StatFacts
        {
            Operand = operand,
            FullPath = full,
            Name = Path.GetFileName(full.TrimEnd('/', '\\')) is { Length: > 0 } n ? n : full,
        };
        string Missing(string why) => $"stat: cannot statx {GnuQuote.Always(BashRuntime.ToShellPath(operand))}: {why}";

        if (full.Length == 0)
        {
            error = Missing("No such file or directory");
            return null;
        }

        if (!OperatingSystem.IsWindows() && PosixStat.Current != StatLayout.Unsupported)
        {
            if (!PosixStat.TryLStat(full, out var st))
            {
                error = Missing(Marshal.GetLastPInvokeErrorMessage());
                return null;
            }
            e.FromPosix(st);
            if (needBirth && PosixStat.TryBirthTime(full, out long bs, out long bns)) e.Birth = new StatTime(bs, bns);
            return e;
        }

        FileSystemInfo fsi = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
        if (!fsi.Exists && fsi.LinkTarget is null)
        {
            error = Missing("No such file or directory");
            return null;
        }
        e.FromFileSystemInfo(fsi);
        if (!OperatingSystem.IsWindows()) e.FromStatTool();
        return e;
    }

    private void FromPosix(PosixStatInfo st)
    {
        Type = TypeOf(st.Mode);
        Mode = (int)(st.Mode & 0xFFF);
        Size = st.Size;
        Blocks512 = st.Blocks512;
        IoBlock = st.BlockSize;
        Device = st.Device;
        Inode = st.Inode;
        Links = st.LinkCount;
        Uid = st.Uid;
        Gid = st.Gid;
        Owner = AccountNames.TryUserName(st.Uid, out var u) ? u : null;
        Group = AccountNames.TryGroupName(st.Gid, out var g) ? g : null;
        RawDevice = st.RawDevice;
        Atime = new StatTime(st.AtimeSeconds, st.AtimeNanoseconds);
        Mtime = new StatTime(st.MtimeSeconds, st.MtimeNanoseconds);
        Ctime = new StatTime(st.CtimeSeconds, st.CtimeNanoseconds);
    }

    private static char TypeOf(uint mode) => (mode & 0xF000) switch
    {
        0x4000 => 'd',
        0xA000 => 'l',
        0x1000 => 'p',
        0xC000 => 's',
        0x2000 => 'c',
        0x6000 => 'b',
        _ => 'f',
    };

    /// <summary>
    /// What .NET can tell without a handle: the Windows answer (intentional-differences.md: synthesised permission
    /// bits; the volume's drive index as the device; no inode or owner ids), and the starting point of the
    /// unsupported-layout Unix fallback.
    /// </summary>
    private void FromFileSystemInfo(FileSystemInfo fsi)
    {
        bool isDir = fsi is DirectoryInfo;
        bool isLink = fsi.LinkTarget is not null;
        Type = isLink ? 'l' : isDir ? 'd' : 'f';
        LinkTarget = fsi.LinkTarget;
        Size = isDir ? 4096L : isLink ? (LinkTarget?.Length ?? 0) : ((FileInfo)fsi).Length;
        Blocks512 = (Size + 511) / 512;
        Atime = StatTime.FromUtc(fsi.LastAccessTimeUtc);
        Mtime = StatTime.FromUtc(fsi.LastWriteTimeUtc);
        Ctime = Mtime;
        if (OperatingSystem.IsWindows())
        {
            bool readOnly = (fsi.Attributes & FileAttributes.ReadOnly) != 0;
            bool exec = isDir || IsExecExtension(fsi.Extension);
            Mode = 0x124 | (readOnly ? 0 : 0x80) | (exec ? 0x49 : 0);
            if (isLink) Mode = 0x1FF;
            Owner = Group = Environment.GetEnvironmentVariable("USERNAME") ?? string.Empty;
            if (FullPath.Length > 0 && char.IsAsciiLetter(FullPath[0]) && FullPath.Length > 1 && FullPath[1] == ':')
                Device = (ulong)(char.ToUpperInvariant(FullPath[0]) - 'A');
            Birth = StatTime.FromUtc(fsi.CreationTimeUtc);
        }
        else
        {
            Mode = (int)fsi.UnixFileMode;
            Birth = null;
        }
    }

    private static bool IsExecExtension(string ext) =>
        ext.ToLowerInvariant() is ".exe" or ".bat" or ".cmd" or ".ps1" or ".sh" or ".com";

    /// <summary>
    /// A Unix whose <c>struct stat</c> layout ps-bash does not decode (32-bit, big-endian, a BSD): the OS's own
    /// <c>stat</c> answers, one bounded child per operand. GNU <c>-c</c>, else BSD <c>-f</c>.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private void FromStatTool()
    {
        try
        {
            bool bsd = OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD();
            var psi = new System.Diagnostics.ProcessStartInfo(SystemTools.Resolve("stat"))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(bsd ? "-f" : "-c");
            // raw mode | uid | gid | user | group | inode | links | blocks(512) | dev | size | rdev | iosize
            psi.ArgumentList.Add(bsd ? "%p|%u|%g|%Su|%Sg|%i|%l|%b|%d|%z|%r|%k" : "%f|%u|%g|%U|%G|%i|%h|%b|%d|%s|%r|%o");
            if (!bsd) psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(FullPath);
            var f = BashRuntime.RunChildProcess(psi).Stdout.Trim().Split('|');
            if (f.Length < 12) return;
            uint raw = bsd ? Convert.ToUInt32(f[0], 8) : uint.Parse(f[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Type = TypeOf(raw);
            Mode = (int)(raw & 0xFFF);
            Uid = uint.Parse(f[1], CultureInfo.InvariantCulture);
            Gid = uint.Parse(f[2], CultureInfo.InvariantCulture);
            Owner = f[3] == "UNKNOWN" || (bsd && f[3] == f[1]) ? null : f[3];
            Group = f[4] == "UNKNOWN" || (bsd && f[4] == f[2]) ? null : f[4];
            Inode = ulong.Parse(f[5], CultureInfo.InvariantCulture);
            Links = ulong.Parse(f[6], CultureInfo.InvariantCulture);
            Blocks512 = long.Parse(f[7], CultureInfo.InvariantCulture);
            Device = ulong.Parse(f[8], CultureInfo.InvariantCulture);
            Size = long.Parse(f[9], CultureInfo.InvariantCulture);
            RawDevice = ulong.Parse(f[10], CultureInfo.InvariantCulture);
            IoBlock = long.Parse(f[11], CultureInfo.InvariantCulture);
        }
        catch
        {
            // No usable stat tool: keep the .NET-derived values.
        }
    }

    /// <summary><c>%m</c>: the mount point, the highest ancestor still on this entry's device (GNU
    /// <c>find_mount_point</c>; a non-directory starts from its parent).</summary>
    public string MountPoint()
    {
        string start = Type == 'd' ? FullPath : Path.GetDirectoryName(FullPath.TrimEnd('/', '\\')) ?? FullPath;
        try { start = Path.GetFullPath(start); } catch { /* keep as is */ }
        if (OperatingSystem.IsWindows() || PosixStat.Current == StatLayout.Unsupported)
            return BashRuntime.ToShellPath(Path.GetPathRoot(start) is { Length: > 0 } root ? root : start);
        if (!PosixStat.TryStat(start, out var here)) return start;
        string cur = start;
        while (Path.GetDirectoryName(cur) is { } parent && parent != cur)
        {
            if (!PosixStat.TryStat(parent, out var up) || up.Device != here.Device) break;
            cur = parent;
        }
        return cur;
    }
}
