using System.Globalization;
using System.Management.Automation;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// One entry of <c>ls</c>: the typed <c>PsBash.LsEntry</c> object, how it is made from what the system says about a
/// file, and how its properties are read. What a listing does with entries is <see cref="LsListing"/>.
/// </summary>
internal static class LsEntry
{
    /// <summary>
    /// Reimplements the psm1 <c>Get-LsEntryFromFsi</c>: builds a
    /// <c>PsBash.LsEntry</c> PSObject from a real
    /// <see cref="FileSystemInfo"/> using attribute-derived permissions on
    /// Windows (no <c>Get-Acl</c>) and, on POSIX, the Unix file mode plus owner/group/links from
    /// <see cref="TryNativeOwner"/> (a <c>stat</c> shell-out only where that cannot answer).
    /// </summary>
    /// <param name="item">The entry. A link to a directory comes as a <see cref="DirectoryInfo"/>, one to a file or to nothing as a <see cref="FileInfo"/>.</param>
    /// <param name="followLink">Describe the directory a link leads to instead of the link; <paramref name="item"/> comes from <see cref="Itself"/>.</param>
    internal static PSObject BuildEntryFromFsi(FileSystemInfo item, bool followLink = false)
    {
        var attrs = item.Attributes;
        bool isDir = item is DirectoryInfo;
        string? linkTarget = followLink ? null : LinkTargetOf(item);
        // A reparse point without a target (a cloud placeholder on NTFS) is the file or directory it stands for.
        bool isLink = linkTarget is not null;
        char typeChar = isLink ? 'l' : isDir ? 'd' : '-';

        string perm;
        string owner;
        string group;
        int linkCount = 1;
        string? uid = null, gid = null;
        PsBash.Core.Platform.PosixStatInfo stat = default; // all zero where the system gave none

        if (OperatingSystem.IsWindows())
        {
            bool readOnly = (attrs & FileAttributes.ReadOnly) != 0;
            bool isExec = isDir || IsExecExtension(item.Extension);
            string r = "r";
            string w = readOnly ? "-" : "w";
            string x = isExec ? "x" : "-";
            perm = $"{typeChar}{r}{w}{x}{r}-{x}{r}-{x}";
            owner = Environment.GetEnvironmentVariable("USERNAME") ?? string.Empty;
            group = owner;
            // NTFS hard links: read lazily for `-l` only (LongRow), a per-entry handle open is not free.
            linkCount = 1;
        }
        else
        {
            int mode = (int)item.UnixFileMode;
            perm = $"{typeChar}{ConvertToPermissionString(mode)}";
            owner = string.Empty;
            group = string.Empty;
            // lstat(2) in-process, names from a per-id cache: a `stat` child per entry made a 2,162-entry /tmp take
            // 26.7 s (WSL; ~12 ms a spawn). lstat, as `stat -c` without -L: a link is described by itself.
            // The stat child only where no struct stat layout or name lookup exists: with them, a failed lstat
            // means the entry vanished or cannot be inspected, and a child per such entry would fail the same way.
            if (!TryNativeOwner(item, isDir, isLink, typeChar, ref perm, ref linkCount, out uid, out gid,
                    out owner, out group, out stat)
                && (PsBash.Core.Platform.PosixStat.Current == PsBash.Core.Platform.StatLayout.Unsupported
                    || !PsBash.Core.Platform.AccountNames.Supported))
            try
            {
                bool isMac = OperatingSystem.IsMacOS();
                // "LINKS UID GID RAWMODE OWNER GROUP" (the numeric ids serve `ls -n`; the raw mode's file-type bits
                // name a device, fifo or socket, which FileSystemInfo cannot tell from a regular file).
                var statArgs = isMac
                    ? new[] { "-f", "%l %u %g %p %Su %Sg", item.FullName }
                    : new[] { "-c", "%h %u %g %f %U %G", item.FullName };
                var psi = new System.Diagnostics.ProcessStartInfo(PsBash.Core.Platform.SystemTools.Resolve("stat"))
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                foreach (var a in statArgs)
                {
                    psi.ArgumentList.Add(a);
                }
                // Bounded spawn + concurrent drain + kill-tree on timeout so a hung
                // /usr/bin/stat (run once per file) cannot wedge the host runspace.
                string statOut = BashRuntime.RunChildProcess(psi).Stdout.Trim();
                if (statOut.Length > 0)
                {
                    // "LINKS UID GID RAWMODE OWNER GROUP": the group takes the remainder (it may contain spaces).
                    var parts = statOut.Split(new[] { ' ' }, 6);
                    if (parts.Length == 6 && int.TryParse(parts[0], out int links))
                    {
                        linkCount = links;
                        uid = parts[1];
                        gid = parts[2];
                        if (!isDir && !isLink) perm = InvokeBashLsCommand.UnixTypeChar(parts[3], isMac ? 8 : 16, typeChar) + perm[1..];
                        owner = parts[4];
                        group = parts[5];
                    }
                }
            }
            catch
            {
                // stat unavailable — leave owner/group empty, matching the
                // oracle's `2>$null` swallow.
            }
        }

        long sizeBytes;
        if (isLink)
        {
            // A link's own size is the length of its target's name. Its own mode is 0777 but on macOS.
            sizeBytes = stat.Mode != 0 ? stat.Size : linkTarget!.Length;
            perm = stat.Mode != 0 ? "l" + ConvertToPermissionString((int)stat.Mode) : "lrwxrwxrwx";
        }
        else if (isDir)
        {
            // A directory's size is a fact of its filesystem (ext4 4096 and more, tmpfs 40, APFS 64).
            sizeBytes = stat.IsDirectory ? stat.Size : 4096L;
        }
        else
        {
            try { sizeBytes = ((FileInfo)item).Length; }
            catch (System.IO.FileNotFoundException) { sizeBytes = 0L; }
            catch (System.IO.DirectoryNotFoundException) { sizeBytes = 0L; }
        }

        var obj = new PSObject();
        obj.TypeNames.Insert(0, "PsBash.LsEntry");
        obj.Properties.Add(new PSNoteProperty("Name", item.Name));
        obj.Properties.Add(new PSNoteProperty("FullPath", Path.TrimEndingDirectorySeparator(item.FullName)));
        obj.Properties.Add(new PSNoteProperty("IsDirectory", isDir));
        obj.Properties.Add(new PSNoteProperty("IsSymlink", isLink));
        if (isLink) obj.Properties.Add(new PSNoteProperty("LinkTarget", linkTarget));
        obj.Properties.Add(new PSNoteProperty("SizeBytes", sizeBytes));
        if (stat.Mode != 0) obj.Properties.Add(new PSNoteProperty("BlocksK", (stat.Blocks512 + 1) / 2));
        obj.Properties.Add(new PSNoteProperty("Permissions", perm));
        obj.Properties.Add(new PSNoteProperty("LinkCount", linkCount));
        obj.Properties.Add(new PSNoteProperty("Owner", owner));
        obj.Properties.Add(new PSNoteProperty("Group", group));
        // A link's times are its own, not its target's.
        bool ownTimes = isLink && stat.Mode != 0;
        obj.Properties.Add(new PSNoteProperty("LastModified",
            ownTimes ? LocalTime(stat.MtimeSeconds, stat.MtimeNanoseconds) : item.LastWriteTime));
        obj.Properties.Add(new PSNoteProperty("AccessTime",
            ownTimes ? LocalTime(stat.AtimeSeconds, stat.AtimeNanoseconds) : item.LastAccessTime));
        obj.Properties.Add(new PSNoteProperty("BirthTime", item.CreationTime));
        if (uid is not null && gid is not null)
        {
            obj.Properties.Add(new PSNoteProperty("Uid", uid));
            obj.Properties.Add(new PSNoteProperty("Gid", gid));
        }
        obj.Properties.Add(new PSNoteProperty("BashText", string.Empty));
        return obj;
    }

    /// <summary>"." / ".." entries for <c>-a</c>: the directory itself or its parent, named as GNU names them.</summary>
    internal static PSObject DotEntry(DirectoryInfo dir, string name)
    {
        var e = BuildEntryFromFsi(Itself(dir), followLink: true);
        e.Properties["Name"].Value = name;
        return e;
    }

    /// <summary>The null device as bash lists it (character device, rw for all, owned by root, size 0).</summary>
    internal static PSObject NullDeviceEntry()
    {
        var now = DateTime.Now;
        var obj = new PSObject();
        obj.TypeNames.Insert(0, "PsBash.LsEntry");
        obj.Properties.Add(new PSNoteProperty("Name", "null"));
        obj.Properties.Add(new PSNoteProperty("FullPath", PsBash.Core.DevicePath.Null));
        obj.Properties.Add(new PSNoteProperty("IsDirectory", false));
        obj.Properties.Add(new PSNoteProperty("IsSymlink", false));
        obj.Properties.Add(new PSNoteProperty("SizeBytes", 0L));
        obj.Properties.Add(new PSNoteProperty("Permissions", "crw-rw-rw-"));
        obj.Properties.Add(new PSNoteProperty("LinkCount", 1));
        obj.Properties.Add(new PSNoteProperty("Owner", "root"));
        obj.Properties.Add(new PSNoteProperty("Group", "root"));
        obj.Properties.Add(new PSNoteProperty("LastModified", now));
        obj.Properties.Add(new PSNoteProperty("AccessTime", now));
        obj.Properties.Add(new PSNoteProperty("BirthTime", now));
        obj.Properties.Add(new PSNoteProperty("BashText", string.Empty));
        return obj;
    }

    /// <summary>
    /// bash prints a FILE / <c>-d</c> operand exactly as typed (<c>ls -d .</c> -> <c>.</c>,
    /// <c>ls ./a.txt</c> -> <c>./a.txt</c>). The typed entry keeps its real <c>Name</c>; only the
    /// rendered text uses the operand, carried in <c>DisplayName</c>. Directory LISTINGS never
    /// set it (their entries print their own names).
    /// </summary>
    internal static PSObject WithOperandDisplayName(PSObject entry, string? operand)
    {
        if (operand is not null)
            entry.Properties.Add(new PSNoteProperty("DisplayName", operand));
        return entry;
    }

    internal static string GetDisplayName(PSObject entry)
    {
        string d = GetString(entry, "DisplayName");
        return d.Length > 0 ? d : GetString(entry, "Name");
    }

    /// <summary>
    /// Owner, group, link count, numeric ids and the device/fifo/socket type letter of one entry from
    /// <see cref="PsBash.Core.Platform.PosixStat.TryLStat"/> and <see cref="PsBash.Core.Platform.AccountNames"/> — the
    /// same facts the <c>stat -c "%h %u %g %f %U %G"</c> child gave, without a process per entry. False (nothing
    /// written that the caller keeps) when lstat or the name lookup is unavailable on this platform: the caller then
    /// asks the <c>stat</c> tool as before. An id with no passwd/group entry is shown as the number, as GNU ls does.
    /// </summary>
    private static bool TryNativeOwner(FileSystemInfo item, bool isDir, bool isLink, char typeChar, ref string perm,
        ref int linkCount, out string? uid, out string? gid, out string owner, out string group,
        out PsBash.Core.Platform.PosixStatInfo st)
    {
        uid = gid = null;
        owner = group = string.Empty;
        if (!PsBash.Core.Platform.PosixStat.TryLStat(item.FullName, out st)) return false;
        bool userKnown = PsBash.Core.Platform.AccountNames.TryUserName(st.Uid, out var userName);
        bool groupKnown = PsBash.Core.Platform.AccountNames.TryGroupName(st.Gid, out var groupName);
        if (!PsBash.Core.Platform.AccountNames.Supported) return false;
        uid = st.Uid.ToString(CultureInfo.InvariantCulture);
        gid = st.Gid.ToString(CultureInfo.InvariantCulture);
        linkCount = (int)Math.Min(st.LinkCount, int.MaxValue);
        if (!isDir && !isLink) perm = InvokeBashLsCommand.UnixTypeChar((int)st.Mode, typeChar) + perm[1..];
        owner = userKnown ? userName! : uid;
        group = groupKnown ? groupName! : gid;
        return true;
    }

    /// <summary>
    /// Reimplements the psm1 <c>ConvertTo-PermissionString</c>: maps the low 9
    /// bits of a Unix mode to an <c>rwxrwxrwx</c> string.
    /// </summary>
    private static string ConvertToPermissionString(int mode)
    {
        var sb = new StringBuilder(9);
        int[] bits = { 256, 128, 64, 32, 16, 8, 4, 2, 1 };
        char[] chars = { 'r', 'w', 'x', 'r', 'w', 'x', 'r', 'w', 'x' };
        for (int i = 0; i < 9; i++)
        {
            sb.Append((mode & bits[i]) != 0 ? chars[i] : '-');
        }
        return sb.ToString();
    }

    private static DateTime LocalTime(long seconds, long nanoseconds)
        => DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanoseconds / 100).LocalDateTime;

    internal static DateTime SafeChangeTime(string dir)
    {
        var info = new DirectoryInfo(dir);
        try { return FindStat.Read(info, info, following: true).Ctime; }
        catch { return info.LastWriteTime; }
    }

    /// <summary>
    /// The numeric uid / gid for <c>-n</c>: Unix reads them with the owner names (<c>stat</c>); Windows has no uids, so they are
    /// the last sub-authority of the owner / primary-group SID (the same mapping <c>find -uid</c> uses).
    /// </summary>
    internal static (string Uid, string Gid) NumericIds(PSObject entry)
    {
        if (entry.Properties["Uid"]?.Value is { } u && entry.Properties["Gid"]?.Value is { } g)
            return (Convert.ToString(u, CultureInfo.InvariantCulture) ?? "0", Convert.ToString(g, CultureInfo.InvariantCulture) ?? "0");
        var full = GetString(entry, "FullPath");
        try
        {
            FileSystemInfo fsi = GetBool(entry, "IsDirectory") ? new DirectoryInfo(full) : new FileInfo(full);
            var st = FindStat.Read(fsi, fsi, following: false);
            return (st.Uid.ToString(CultureInfo.InvariantCulture), st.Gid.ToString(CultureInfo.InvariantCulture));
        }
        catch { return ("0", "0"); }
    }

    internal static string InodeText(PSObject entry)
    {
        return FileIdentity.TryGetInode(StatPath(entry), out var inode)
            ? inode.ToString(CultureInfo.InvariantCulture)
            : "?";
    }

    /// <summary>The path to ask the system about an entry: <c>FullPath</c> alone does not tell <c>link</c> from <c>link/</c>.</summary>
    /// <param name="entry">The entry; a link stands for itself, a directory reached through one for the directory.</param>
    internal static string StatPath(PSObject entry)
    {
        var path = GetString(entry, "FullPath");
        return !OperatingSystem.IsWindows() && GetBool(entry, "IsDirectory") && !GetBool(entry, "IsSymlink")
            ? Path.Join(path, "/")
            : path;
    }

    /// <summary>
    /// Allocated size in 1 KiB units, the way <c>ls -s</c> / the <c>total</c> line count it:
    /// whole 4 KiB allocation units (a 5000-byte file is 8, an empty file 0, a directory 4).
    /// The true figure is filesystem-specific (st_blocks) and used where stat gave it; 4 KiB is what NTFS gives in practice.
    /// </summary>
    internal static long BlocksK(PSObject entry)
    {
        if (entry.Properties["BlocksK"]?.Value is long known) return known;
        if (GetBool(entry, "IsSymlink")) return 0;
        if (GetBool(entry, "IsDirectory")) return 4;
        long size = GetLong(entry, "SizeBytes");
        return (size + 4095) / 4096 * 4;
    }

    /// <summary>
    /// Reimplements the psm1 <c>Test-IsExecutable</c>: a directory or symlink is
    /// never executable; on Windows the extension decides; on POSIX any of the
    /// three <c>x</c> permission bits decides.
    /// </summary>
    internal static bool IsExecutable(PSObject entry)
    {
        if (GetBool(entry, "IsDirectory"))
        {
            return false;
        }
        if (GetBool(entry, "IsSymlink"))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            string name = GetString(entry, "Name");
            int dot = name.LastIndexOf('.');
            string ext = dot >= 0 ? name.Substring(dot).ToLowerInvariant() : string.Empty;
            return IsExecExtension(ext);
        }

        string perm = GetString(entry, "Permissions");
        if (perm.Length >= 4 && perm[3] == 'x')
        {
            return true;
        }
        if (perm.Length >= 7 && perm[6] == 'x')
        {
            return true;
        }
        if (perm.Length >= 10 && perm[9] == 'x')
        {
            return true;
        }
        return false;
    }

    private static readonly string[] ExecExtensions =
        { ".exe", ".bat", ".cmd", ".ps1", ".sh", ".com" };

    private static bool IsExecExtension(string ext)
    {
        if (string.IsNullOrEmpty(ext))
        {
            return false;
        }
        string lower = ext.ToLowerInvariant();
        foreach (var e in ExecExtensions)
        {
            if (lower == e)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The <c>-F</c> mark of what a link leads to: <c>/</c>, <c>*</c> or nothing (also when it leads nowhere).</summary>
    /// <param name="link">The link's entry.</param>
    internal static string TargetIndicator(PSObject link)
    {
        try
        {
            var target = File.ResolveLinkTarget(GetString(link, "FullPath"), returnFinalTarget: true);
            if (Directory.Exists(target?.FullName)) return "/";
            return target is FileInfo { Exists: true } file && IsExecutable(BuildEntryFromFsi(file)) ? "*" : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>The same directory by a name that ends in a separator: the system then follows a link that stands there.</summary>
    /// <param name="directory">A directory, or a link to one.</param>
    internal static DirectoryInfo Itself(DirectoryInfo directory)
        => Path.EndsInDirectorySeparator(directory.FullName)
            ? directory
            : new DirectoryInfo(directory.FullName + Path.DirectorySeparatorChar);

    /// <summary>What <c>..</c> is in a directory: the parent of the directory itself, not of a link that led there.</summary>
    /// <param name="directory">A directory, or a link to one.</param>
    internal static DirectoryInfo ParentOf(DirectoryInfo directory)
    {
        directory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(directory.FullName));
        var real = LinkTargetOf(directory) is null
            ? directory
            : directory.ResolveLinkTarget(returnFinalTarget: true) as DirectoryInfo ?? directory;
        return real.Parent ?? real;
    }

    /// <summary>False for a link to a directory that is gone, which Windows still calls a directory.</summary>
    /// <param name="path">A path <see cref="Directory.Exists"/> says yes to.</param>
    internal static bool LeadsToDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        var directory = new DirectoryInfo(path);
        if (LinkTargetOf(directory) is null) return true;
        try { return directory.ResolveLinkTarget(returnFinalTarget: true) is { Exists: true }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>What a link points at, as it is stored; null for anything that is not a link.</summary>
    /// <param name="item">The entry to look at; it need not exist.</param>
    internal static string? LinkTargetOf(FileSystemInfo item)
    {
        // The attributes come with the listing, so only a real link costs the extra read. -1: no such entry.
        try { return (item.Attributes & FileAttributes.ReparsePoint) != 0 ? item.LinkTarget : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // --- Typed-property accessors ---

    internal static string GetString(PSObject o, string name)
        => o.Properties[name]?.Value?.ToString() ?? string.Empty;

    internal static bool GetBool(PSObject o, string name)
    {
        var v = o.Properties[name]?.Value;
        return v is bool b && b;
    }

    internal static long GetLong(PSObject o, string name)
    {
        var v = o.Properties[name]?.Value;
        if (v == null)
        {
            return 0L;
        }
        try
        {
            return Convert.ToInt64(v, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0L;
        }
    }

    internal static int GetInt(PSObject o, string name)
    {
        var v = o.Properties[name]?.Value;
        if (v == null)
        {
            return 0;
        }
        try
        {
            return Convert.ToInt32(v, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    internal static DateTime GetDate(PSObject o, string name)
    {
        var v = o.Properties[name]?.Value;
        if (v is DateTime dt)
        {
            return dt;
        }
        if (v != null && DateTime.TryParse(
                v.ToString(), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }
        return DateTime.MinValue;
    }
}
