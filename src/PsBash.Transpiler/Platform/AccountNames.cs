using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace PsBash.Core.Platform;

/// <summary>
/// The user and group NAMES of numeric POSIX ids, from libc <c>getpwuid_r</c> / <c>getgrgid_r</c> (so NSS — LDAP, sssd,
/// systemd-userdb — answers exactly as it does for <c>ls</c> and <c>stat</c>), cached per id for the process.
/// <para>
/// Why it exists: <c>ls</c> used to learn each entry's owner and group by spawning <c>stat -c</c> once PER ENTRY. A
/// process spawn is 2-15 ms (WSL is the slow end), so listing a 2,162-entry <c>/tmp</c> took 26.7 s in BeagleTerm; the
/// ids themselves come from <see cref="PosixStat"/> in microseconds, and a directory has a handful of distinct owners.
/// </para>
/// <para>
/// Layout: only the FIRST member of <c>struct passwd</c> (<c>pw_name</c>) and <c>struct group</c> (<c>gr_name</c>) is
/// read by the id lookups, and it is the first member on glibc, musl and Darwin alike; only <see cref="TryHomeFolder"/>
/// needs an offset. The struct
/// buffer is oversized (the largest, Darwin's <c>struct passwd</c>, is 72 bytes).
/// </para>
/// </summary>
public static unsafe class AccountNames
{
    private const int StructBytes = 256;
    private const int InitialStringBytes = 1024;
    private const int MaxStringBytes = 1 << 20;
    /// <summary>ERANGE: 34 on Linux (glibc, musl) and on Darwin.</summary>
    private const int ERANGE = 34;

    private static readonly ConcurrentDictionary<uint, string?> Users = new();
    private static readonly ConcurrentDictionary<uint, string?> Groups = new();

    /// <summary>False when this platform cannot be asked at all (Windows, or a libc without the entry points).</summary>
    public static bool Supported => !OperatingSystem.IsWindows() && _supported;

    private static volatile bool _supported = true;

    /// <summary>The user name of <paramref name="uid"/>; false (and null) when there is no passwd entry for it or the
    /// platform cannot say. A miss is cached too: an orphaned uid in a big directory is asked about once.</summary>
    public static bool TryUserName(uint uid, out string? name)
    {
        name = Users.GetOrAdd(uid, static id => Lookup(id, user: true));
        return name is not null;
    }

    /// <summary>The group name of <paramref name="gid"/>; see <see cref="TryUserName"/>.</summary>
    public static bool TryGroupName(uint gid, out string? name)
    {
        name = Groups.GetOrAdd(gid, static id => Lookup(id, user: false));
        return name is not null;
    }

    /// <summary>The name of the process's EFFECTIVE user (<c>id -un</c>, <c>whoami</c>): <c>geteuid</c> plus the cached
    /// lookup. Null when it has no passwd entry or the platform cannot say.</summary>
    public static string? CurrentUserName()
    {
        if (!Supported) return null;
        uint euid;
        try { euid = geteuid(); }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { return null; }
        return TryUserName(euid, out var name) ? name : null;
    }

    /// <summary>
    /// The home folder of the user <paramref name="name"/> (<c>~name</c>), from libc <c>getpwnam_r</c>. False when there is
    /// no such user, or on a system that cannot be asked (Windows).
    /// </summary>
    public static bool TryHomeFolder(string name, out string home)
    {
        home = "";
        // pw_dir's offset: glibc and musl have name, passwd, uid, gid, gecos, dir; Darwin has change, class before gecos.
        int offset = OperatingSystem.IsLinux() ? 32 : OperatingSystem.IsMacOS() ? 48 : 0;
        if (offset == 0 || IntPtr.Size != 8 || !Supported || name.Length == 0 || name.Contains('\0')) return false;
        byte* entry = stackalloc byte[StructBytes];
        for (int size = InitialStringBytes; size <= MaxStringBytes; size *= 4)
        {
            var buf = new byte[size];
            fixed (byte* b = buf)
            fixed (byte* n = System.Text.Encoding.UTF8.GetBytes(name + "\0"))
            {
                IntPtr result = IntPtr.Zero;
                int rc;
                try { rc = getpwnam_r(n, entry, b, (nuint)size, &result); }
                catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { return false; }
                if (rc == ERANGE) continue;
                if (rc != 0 || result == IntPtr.Zero) return false;
                var dir = *(IntPtr*)((byte*)result + offset);
                home = dir == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(dir) ?? "";
                return home.StartsWith('/');
            }
        }
        return false;
    }

    /// <summary>Test seam: what <see cref="CurrentHomeFolder"/> answers, null for an account the system does not know.</summary>
    internal static Func<string?>? HomeFolderForTests { get; set; }

    /// <summary>
    /// The home folder of the account this process runs as, whatever HOME says: bash's <c>~</c> when there is no HOME.
    /// Null when the system cannot say.
    /// </summary>
    public static string? CurrentHomeFolder() => HomeFolderForTests is { } fake ? fake() : AccountHome.Value;

    // Asked once: every transpiled `~` needs it, and an account's home does not move under a running process.
    private static readonly Lazy<string?> AccountHome = new(AskHomeFolder);

    private static string? AskHomeFolder()
    {
        if (OperatingSystem.IsWindows())
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile ? profile : null;
        return CurrentUserName() is { } name && TryHomeFolder(name, out var home) ? home : null;
    }

    [DllImport("libc", EntryPoint = "getpwnam_r")]
    private static extern int getpwnam_r(byte* name, byte* pwd, byte* buf, nuint buflen, IntPtr* result);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint geteuid();

    private static string? Lookup(uint id, bool user)
    {
        if (!Supported) return null;
        byte* entry = stackalloc byte[StructBytes];
        for (int size = InitialStringBytes; size <= MaxStringBytes; size *= 4)
        {
            var buf = new byte[size];
            fixed (byte* b = buf)
            {
                IntPtr result = IntPtr.Zero;
                int rc;
                try
                {
                    rc = user
                        ? getpwuid_r(id, entry, b, (nuint)size, &result)
                        : getgrgid_r(id, entry, b, (nuint)size, &result);
                }
                catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
                {
                    _supported = false;
                    return null;
                }
                if (rc == ERANGE) continue;
                if (rc != 0 || result == IntPtr.Zero) return null;
                var namePtr = *(IntPtr*)result;
                return namePtr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(namePtr);
            }
        }
        return null;
    }

    [DllImport("libc", EntryPoint = "getpwuid_r")]
    private static extern int getpwuid_r(uint uid, byte* pwd, byte* buf, nuint buflen, IntPtr* result);

    [DllImport("libc", EntryPoint = "getgrgid_r")]
    private static extern int getgrgid_r(uint gid, byte* grp, byte* buf, nuint buflen, IntPtr* result);
}
