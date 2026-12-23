namespace PsBash.Core;

/// <summary>
/// The ONE runtime path policy: how a path operand that reaches a command at run time — literal or
/// produced by expansion (<c>d=/tmp; cat $d/f</c>) — maps to a native path. Every resolver goes
/// through it (cmdlet operands via <c>FileSystemHelpers.NormalizeOperandPath</c> /
/// <c>ProviderPath</c>, the psm1 helpers and emitted <c>cd</c> / <c>[ -e ]</c> via
/// <c>BashRuntime.MapPath</c>), so a redirect, <c>cat</c>, <c>rm</c> and <c>cd</c> always agree on
/// which file a spelling means.
/// <para>
/// On Windows: <c>/tmp[/…]</c> → the caller's temporary folder (<see cref="ShellTmp"/>, which the emitter's literal
/// <c>/tmp/</c> rewrite, <c>PsBuild.TempDirExpr</c>, reads too — so <c>&gt; /tmp/f</c> and
/// <c>&gt; $d/f</c> are one file), then <see cref="WindowsPath.Normalize"/> (unix drive paths,
/// native drive canonicalization). Off Windows: unchanged — <c>/tmp</c> and <c>/c/…</c> are real
/// paths there.
/// </para>
/// </summary>
public static class RuntimePath
{
    public static string Map(string? path)
    {
        if (string.IsNullOrEmpty(path) || !System.OperatingSystem.IsWindows())
            return path ?? string.Empty;
        if (WindowsPath.IsTmpRooted(path) && WindowsPath.TryMapTmpRoot(path, ShellTmp.Dir(), out var tmp))
            return tmp;
        return WindowsPath.Normalize(path);
    }

    /// <summary>
    /// The inverse of the <c>/tmp</c> mapping, for TEXT comparisons: a value at or under the temp
    /// directory (<c>$PWD</c> after <c>cd /tmp</c>, a literal <c>/tmp/x</c> the emitter rewrote) as
    /// bash spells it, <c>/tmp[/…]</c> with forward slashes. False off Windows or outside the temp dir.
    /// </summary>
    public static bool TryUnmapTmp(string? value, out string bashPath)
    {
        bashPath = value ?? string.Empty;
        if (!System.OperatingSystem.IsWindows() || ShellTmp.TryDir() is not { } temp) return false;
        if (WindowsPath.TryUnmapTmpRoot(value, temp, out bashPath)) return true;
        // TEMP can be spelled 8.3 (C:\Users\RUNNER~1\…, as on a CI runner) while the working directory the
        // OS resolved is the long form (or the reverse): the same directory, two spellings.
        var tempLong = ToLongPath(temp);
        var valueLong = ToLongPath(value);
        return (tempLong != temp || valueLong != value) && WindowsPath.TryUnmapTmpRoot(valueLong, tempLong, out bashPath);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "GetLongPathNameW")]
    private static extern uint GetLongPathName(string shortPath, System.Text.StringBuilder longPath, uint cchBuffer);

    private static string ToLongPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOf('~') < 0) return path ?? string.Empty;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            var n = GetLongPathName(path, sb, (uint)sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : path;
        }
        catch (System.Exception) { return path; }
    }
}
