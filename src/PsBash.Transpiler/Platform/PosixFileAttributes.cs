using System.Runtime.InteropServices;
using System.Linq;

namespace PsBash.Core.Platform;

/// <summary>
/// The per-file attributes <c>cp --preserve=ownership,xattr</c> carries over on Linux and macOS: owner/group
/// (<c>lchown(2)</c>) and extended attributes (Linux <c>llistxattr/lgetxattr/lsetxattr</c>; Darwin
/// <c>listxattr/getxattr/setxattr</c> with <c>XATTR_NOFOLLOW</c>, which take extra <c>position</c>/<c>options</c>
/// arguments). Every call is best-effort and answers false instead of throwing: on Windows, on an unknown libc,
/// or when the OS refuses (EPERM for a non-root chown, ENOTSUP on a filesystem without xattrs).
/// </summary>
public static unsafe class PosixFileAttributes
{
    private const int XattrNoFollow = 0x0001;   // Darwin <sys/xattr.h>
    private const int EPERM = 1;
    private const int EINVAL = 22;

    /// <summary>
    /// Gives <paramref name="dest"/> the owner and group of <paramref name="src"/> (neither followed when a link), as
    /// GNU cp does: the uid+gid first; when that is refused (a non-root caller cannot give a file away) the group alone,
    /// which succeeds when the caller belongs to it. EPERM/EINVAL are silent, as in GNU for a non-root user; false
    /// only when nothing could be read or the OS reported another error.
    /// </summary>
    public static bool TryCopyOwnership(string src, string dest)
    {
        if (OperatingSystem.IsWindows()) return false;
        if (!PosixStat.TryLStat(src, out var s)) return false;
        try
        {
            if (lchown(dest, s.Uid, s.Gid) == 0) return true;
            int err = Marshal.GetLastPInvokeError();
            if (err != EPERM && err != EINVAL) return false;
            lchown(dest, uint.MaxValue, s.Gid);     // (uid_t)-1 = leave the owner
            return true;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>The extended-attribute names of <paramref name="path"/> (link itself), or null when unreadable. Names are
    /// decoded with <see cref="RawBytes"/>, so a name that is not UTF-8 round-trips through <see cref="TryGet"/>/<see cref="TrySet"/>.</summary>
    public static IReadOnlyList<string>? TryList(string path)
    {
        var raw = TryListRaw(path);
        return raw?.Select(n => RawBytes.GetString(n.AsSpan(0, n.Length - 1))).ToList();
    }

    /// <summary>The value of attribute <paramref name="name"/> of <paramref name="path"/> (link itself), or null.</summary>
    public static byte[]? TryGet(string path, string name) => TryGetRaw(path, NameBytes(name));

    /// <summary>Sets attribute <paramref name="name"/> of <paramref name="path"/> (link itself). False when refused.</summary>
    public static bool TrySet(string path, string name, byte[] value) => TrySetRaw(path, NameBytes(name), value);

    /// <summary>
    /// Copies every extended attribute of <paramref name="src"/> to <paramref name="dest"/>. A name the caller may not
    /// read or write (a <c>security.*</c> / <c>trusted.*</c> namespace for a non-root user, a filesystem without
    /// xattrs) is skipped, as GNU <c>cp -a</c> does. False when any attribute could not be copied.
    /// </summary>
    public static bool TryCopyAll(string src, string dest)
    {
        var names = TryListRaw(src);
        if (names is null) return false;
        bool ok = true;
        foreach (var name in names)
        {
            var value = TryGetRaw(src, name);
            if (value is null || !TrySetRaw(dest, name, value)) ok = false;
        }
        return ok;
    }

    // A NUL-terminated attribute name.
    private static byte[] NameBytes(string name)
    {
        var b = RawBytes.GetBytes(name);
        Array.Resize(ref b, b.Length + 1);
        return b;
    }

    // Each name NUL-terminated (the kernel's list format, split).
    private static List<byte[]>? TryListRaw(string path)
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            long size = OperatingSystem.IsMacOS() ? listxattr_darwin(path, null, 0, XattrNoFollow) : llistxattr(path, null, 0);
            if (size < 0) return null;
            var names = new List<byte[]>();
            if (size == 0) return names;
            var buf = new byte[size];
            fixed (byte* p = buf)
                size = OperatingSystem.IsMacOS() ? listxattr_darwin(path, p, (nuint)buf.Length, XattrNoFollow) : llistxattr(path, p, (nuint)buf.Length);
            if (size < 0) return null;
            int start = 0;
            for (int i = 0; i < size; i++)
            {
                if (buf[i] != 0) continue;
                if (i > start) names.Add(buf.AsSpan(start, i - start + 1).ToArray());
                start = i + 1;
            }
            return names;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    private static byte[]? TryGetRaw(string path, byte[] name)
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            fixed (byte* n = name)
            {
                long size = OperatingSystem.IsMacOS() ? getxattr_darwin(path, n, null, 0, 0, XattrNoFollow) : lgetxattr(path, n, null, 0);
                if (size < 0) return null;
                var buf = new byte[size];
                if (size == 0) return buf;
                fixed (byte* p = buf)
                    size = OperatingSystem.IsMacOS() ? getxattr_darwin(path, n, p, (nuint)buf.Length, 0, XattrNoFollow) : lgetxattr(path, n, p, (nuint)buf.Length);
                if (size < 0) return null;
                return size == buf.Length ? buf : buf.AsSpan(0, (int)size).ToArray();
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    private static bool TrySetRaw(string path, byte[] name, byte[] value)
    {
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            fixed (byte* n = name)
            fixed (byte* p = value)
                return (OperatingSystem.IsMacOS()
                    ? setxattr_darwin(path, n, p, (nuint)value.Length, 0, XattrNoFollow)
                    : lsetxattr(path, n, p, (nuint)value.Length, 0)) == 0;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "lchown")]
    private static extern int lchown([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint uid, uint gid);

    [DllImport("libc", SetLastError = true, EntryPoint = "llistxattr")]
    private static extern nint llistxattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* list, nuint size);

    [DllImport("libc", SetLastError = true, EntryPoint = "lgetxattr")]
    private static extern nint lgetxattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        byte* name, byte* value, nuint size);

    [DllImport("libc", SetLastError = true, EntryPoint = "lsetxattr")]
    private static extern int lsetxattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        byte* name, byte* value, nuint size, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "listxattr")]
    private static extern nint listxattr_darwin([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* list, nuint size, int options);

    [DllImport("libc", SetLastError = true, EntryPoint = "getxattr")]
    private static extern nint getxattr_darwin([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        byte* name, byte* value, nuint size, uint position, int options);

    [DllImport("libc", SetLastError = true, EntryPoint = "setxattr")]
    private static extern int setxattr_darwin([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        byte* name, byte* value, nuint size, uint position, int options);
}
