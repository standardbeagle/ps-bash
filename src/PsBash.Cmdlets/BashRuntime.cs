using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Management.Automation;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// Shared AOT-safe runtime helpers extracted from <c>PsBash.psm1</c>
/// (REFACTOR-2 Phase 2). Every leaf <c>Invoke-Bash*</c> function depends on
/// this small surface; hosting it as C# static methods lets the migrated
/// binary cmdlets call it directly, with NO C#-&gt;PowerShell callback.
///
/// Parity oracle: the original psm1 helper functions. The psm1 versions are
/// kept as thin wrappers that delegate here (see PsBash.psm1) so the script
/// surface is unchanged for callers and the differential test suite proves
/// these implementations against the live runtime.
///
/// AOT safety: no <see cref="ScriptBlock"/> construction, no
/// <c>Invoke-Expression</c>, no reflection on hot paths. The only PowerShell
/// type touched is <see cref="PSObject"/> for the <see cref="GetBashText"/>
/// duck-typed property probe, which is reflection-free.
/// </summary>
public static partial class BashRuntime
{
    /// <summary><c>$SHELL</c> when the environment has none (<see cref="PsBash.Core.ShellVariables.DefaultShell"/>).</summary>
    public static string DefaultShell() => PsBash.Core.ShellVariables.DefaultShell();

    /// <summary>The OS's own <paramref name="name"/> tool (<c>stat</c>, <c>id</c>) for the psm1, which spawns it by
    /// this path: <see cref="PsBash.Core.Platform.SystemTools.Resolve"/>.</summary>
    public static string SystemToolPath(string name) => PsBash.Core.Platform.SystemTools.Resolve(name);

    /// <summary>The global holding <c>$SECONDS</c>' clock (a <see cref="SecondsClock"/>). Shell state: a subshell's
    /// assignment ends with the subshell (<see cref="BashShellState"/>).</summary>
    public const string SecondsClockVariable = PsBash.Core.ShellVariables.SecondsClockGlobal;

    /// <summary>
    /// <c>$SECONDS</c> counts from <see cref="Origin"/> (the shell's start, or the last assignment) up from
    /// <see cref="Base"/> (0, or the value assigned). <see cref="Mark"/> is the variable's stored text when the clock was
    /// last set, so a read can tell an assignment made by a path that did not report it (<c>(( SECONDS = 7 ))</c>,
    /// <c>read SECONDS</c>). Immutable: a subshell's restore puts the parent's clock back.
    /// </summary>
    public sealed record SecondsClock(DateTime Origin, long Base, string? Mark);

    /// <summary>
    /// <c>$SECONDS</c>: whole seconds since the shell started, or since the last assignment plus the value assigned.
    /// REGRESSION: it counted from the module's load (a host's warm runspace is loaded long before its shell starts:
    /// <c>[ $SECONDS -ge 10 ]</c> was true ~2 s into a script) and ignored assignment (<c>SECONDS=100</c> read back 0).
    /// </summary>
    public static long Seconds(SessionState session)
    {
        var now = DateTime.UtcNow;
        var clock = SecondsClockOf(session.PSVariable, now);
        string? stored = BashVariableStore.Get("SECONDS");
        if (!string.Equals(stored, clock.Mark, StringComparison.Ordinal))
            clock = SetSecondsClock(session.PSVariable, stored, now);
        return clock.Base + (long)Math.Floor((now - clock.Origin).TotalSeconds);
    }

    /// <summary>Emitted after a script assigns SECONDS: the count restarts from the value assigned, now.</summary>
    public static void SecondsAssigned(SessionState session)
        => SetSecondsClock(session.PSVariable, BashVariableStore.Get("SECONDS"), DateTime.UtcNow);

    private static SecondsClock SecondsClockOf(PSVariableIntrinsics variables, DateTime now)
    {
        object? v = null;
        try { v = variables.GetValue("global:" + SecondsClockVariable); } catch (InvalidOperationException) { }
        if ((v is PSObject p ? p.BaseObject : v) is SecondsClock clock) return clock;
        object? start = null;
        try { start = variables.GetValue("global:" + PsBash.Core.ShellVariables.ShellStartGlobal); } catch (InvalidOperationException) { }
        // Whatever SECONDS held when the shell started (an inherited environment value) is not an assignment.
        clock = new SecondsClock((start is PSObject s ? s.BaseObject : start) as DateTime? ?? now, 0, BashVariableStore.Get("SECONDS"));
        variables.Set("global:" + SecondsClockVariable, clock);
        return clock;
    }

    private static SecondsClock SetSecondsClock(PSVariableIntrinsics variables, string? value, DateTime now)
    {
        // bash evaluates the assigned text arithmetically; a plain integer is what scripts assign, anything else counts as 0.
        var clock = new SecondsClock(now, long.TryParse(value?.Trim(), out var n) ? n : 0, value);
        variables.Set("global:" + SecondsClockVariable, clock);
        return clock;
    }

    /// <summary>The scope variable holding a subshell's nesting depth, <c>$BASH_SUBSHELL</c> (set beside
    /// <see cref="SubshellPidVariable"/> by <see cref="BashShellState.Save"/>).</summary>
    public const string SubshellDepthVariable = "__psbash_subshell";

    /// <summary><c>$BASH_SUBSHELL</c>: how many subshells deep the running code is (0 in the shell itself).</summary>
    public static int SubshellDepth(SessionState session)
    {
        object? v = null;
        try { v = session.PSVariable.GetValue(SubshellDepthVariable); } catch (InvalidOperationException) { }
        return (v is PSObject pso ? pso.BaseObject : v) is int depth ? depth : 0;
    }
    /// <summary>
    /// The scope variable holding a subshell's <c>$BASHPID</c>. bash forks for <c>( )</c>, <c>$( )</c> and a compound
    /// pipe stage, so each has its own BASHPID while <c>$$</c> stays the shell's; ps-bash runs them in the same
    /// process, so <see cref="BashShellState.Save"/> (the top of every subshell scope) gives the subshell's PowerShell
    /// scope a synthetic id here. Child scopes (nested commands, called functions) see it through PowerShell's
    /// dynamic scoping; it ends with the scope.
    /// </summary>
    public const string SubshellPidVariable = "__psbash_bashpid";

    // First synthetic id: above every pid_max (Linux caps it at 2^22, macOS at 99999) and odd, which no Windows
    // pid ever is (they are multiples of 4), so a synthetic BASHPID can never name a real process.
    private const int FirstSubshellPid = (1 << 22) + 1;
    private static int _subshellPids;

    /// <summary>A fresh synthetic subshell id (see <see cref="SubshellPidVariable"/>).</summary>
    public static int NextSubshellPid()
    {
        int n = Interlocked.Increment(ref _subshellPids) & 0x3FFFFFF;   // keeps the result inside int
        return FirstSubshellPid + 2 * n;
    }

    /// <summary>Whether <paramref name="pid"/> is a synthetic subshell id, not a process.</summary>
    public static bool IsSubshellPid(long pid) => pid > FirstSubshellPid - 1 && pid % 2 == 1 && pid <= FirstSubshellPid + 2L * 0x3FFFFFF;

    /// <summary><c>$BASHPID</c>: the innermost subshell's synthetic id, else the shell's <c>$$</c> (<see cref="ShellPid"/>).</summary>
    public static int BashPid(SessionState session)
    {
        object? v = null;
        try { v = session.PSVariable.GetValue(SubshellPidVariable); } catch (InvalidOperationException) { }
        return (v is PSObject pso ? pso.BaseObject : v) is int id ? id : ShellPid();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Management.Automation.Runspaces.Runspace, StrongBox<int>> NestedShellPids = new();
    private static int s_nestedShells;

    /// <summary>
    /// <c>$$</c>: the shell's process id. A nested shell run inside the host (<see cref="NestedShell"/>) is a process of
    /// its own in bash, with a <c>$$</c> of its own, so its runspace has a synthetic id (<see cref="NextSubshellPid"/>):
    /// two nested scripts naming a temp file <c>/tmp/x.$$</c> must not get one file. The host's pid everywhere else
    /// (PowerShell's <c>$PID</c> is a constant, so it cannot carry this).
    /// </summary>
    public static int ShellPid()
    {
        if (Volatile.Read(ref s_nestedShells) != 0
            && System.Management.Automation.Runspaces.Runspace.DefaultRunspace is { } rs && NestedShellPids.TryGetValue(rs, out var own))
            return own.Value;
        return Environment.ProcessId;
    }

    /// <summary>Code in <paramref name="rs"/> has <c>$$</c> = <paramref name="pid"/> until the result is disposed.</summary>
    internal static IDisposable OwnShellPid(System.Management.Automation.Runspaces.Runspace rs, int pid)
    {
        NestedShellPids.AddOrUpdate(rs, new StrongBox<int>(pid));
        Interlocked.Increment(ref s_nestedShells);
        return new ShellPidRelease(rs);
    }

    private sealed class ShellPidRelease(System.Management.Automation.Runspaces.Runspace rs) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            NestedShellPids.Remove(rs);
            Interlocked.Decrement(ref s_nestedShells);
        }
    }

    /// <summary>
    /// Parse a numeric count/width flag value without the <see cref="int.Parse(string)"/>
    /// overflow-crash trap. Joined flag forms (e.g. <c>head -n99999999999</c>, <c>grep -A9…9</c>)
    /// reach a bare <c>int.Parse</c> on a digit string the regex/substring admitted but that
    /// overflows <see cref="int"/> — an unhandled <see cref="OverflowException"/> that crashes the
    /// host runspace. A well-formed but too-large value clamps to <see cref="int.MaxValue"/>
    /// (negative to <see cref="int.MinValue"/>) — the semantically correct "no practical limit";
    /// a non-numeric value returns <paramref name="fallback"/>. Never throws. Mirrors the clamp
    /// idiom already used in <c>InvokeBashFindCommand.ParseSizeExpr</c>/<c>ParseMtimeExpr</c>.
    /// </summary>
    public static int ParseCountClamped(ReadOnlySpan<char> s, int fallback = int.MaxValue)
    {
        if (int.TryParse(s, out int v)) return v;
        var t = s.Trim();
        if (t.Length > 0)
        {
            char c0 = t[0];
            if (c0 == '-') return int.MinValue;
            if (c0 == '+' || (c0 >= '0' && c0 <= '9')) return int.MaxValue;
        }
        return fallback;
    }

    /// <summary>
    /// True when HOST CONFIGURATION variable <paramref name="name"/> is set to a truthy
    /// token (<c>1</c>, <c>true</c>, <c>yes</c>, or <c>on</c>, case-insensitive,
    /// surrounding whitespace ignored). One implementation so every cmdlet-side boolean
    /// flag (<c>PSBASH_SEARCH_NO_IGNORE</c>, <c>PSBASH_RG_NATIVE</c>, …) agrees on what
    /// counts as "on" — mirrors <c>PsBash.Core.Runtime.EnvFlags.IsTruthy</c>, duplicated
    /// here only because the AOT-leaf Cmdlets assembly cannot reference Core.
    ///
    /// <para>Named "HostConfig", not "Env", deliberately: this reads ps-bash's own
    /// process configuration, NEVER a bash script variable. Script variables go through
    /// <see cref="BashVariableStore"/> so they can become per-invocation later; a config
    /// knob must keep reading the real process environment or the launcher could not
    /// configure the host at all. <c>BashVariableStoreGuardTests</c> enforces the split,
    /// and the name is what lets it tell the two apart through a parameter.</para>
    /// </summary>
    public static bool IsHostConfigTruthy(string name) => IsTruthyConfigValue(Environment.GetEnvironmentVariable(name));

    /// <summary>The host-setting truth test on a value already read: <c>1</c>, <c>true</c>, <c>yes</c> or <c>on</c> in
    /// any case, surrounding blanks ignored.</summary>
    public static bool IsTruthyConfigValue(string? raw)
    {
        var value = raw?.Trim();
        return value is not null
            && (value.Equals("1", StringComparison.OrdinalIgnoreCase)
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || value.Equals("on", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Strips a single trailing <c>\n</c> from BashText, matching the psm1
    /// <c>New-BashObject</c> / <c>Set-BashDisplayProperty</c> normalization
    /// (the worker serializer owns line endings).
    /// </summary>
    public static string NormalizeBashText(string text)
    {
        if (text.Length > 0 && text[^1] == '\n')
        {
            return text.Substring(0, text.Length - 1);
        }
        return text;
    }

    /// <summary>
    /// Forwards to the shared <see cref="PsBash.Core.WindowsPath"/> mapper, gated
    /// on running under Windows. Exposed here — in the reliably-loaded Cmdlets
    /// assembly the psm1 already calls — so a psm1 function can normalize a
    /// unix-style drive path (<c>/c/..</c>, <c>/mnt/c/..</c>, <c>c:/..</c>)
    /// WITHOUT a script-level <c>[PsBash.Core.WindowsPath]</c> reference. That
    /// type lives in PsBash.Transpiler, a transitively-referenced assembly that
    /// is not necessarily loaded when a psm1 function runs (e.g. an isolated
    /// Pester runspace that never transpiled anything) — script-level type
    /// resolution only searches already-loaded assemblies, so it would throw
    /// "Unable to find type". A JIT reference from inside this already-loaded
    /// method instead triggers the assembly resolver to load Transpiler.dll from
    /// beside Cmdlets.dll on first call. No-op off Windows, where <c>/c/..</c>
    /// and <c>/mnt/c/..</c> can be real paths.
    /// </summary>
    public static string NormalizeWindowsPath(string path) => MapPath(path);

    /// <summary>
    /// <c>BashTranspiler.Transpile(bash, TranspileContext.Eval)</c> for script text that the cmdlets build (an
    /// <c>alias</c> function's body, <c>compgen -C</c>), for the load-order reason in
    /// <see cref="NormalizeWindowsPath"/>. Even the assembly-qualified literal
    /// <c>[PsBash.Core.Transpiler.BashTranspiler, PsBash.Transpiler]</c> resolves only inside the host. In plain
    /// PowerShell with <c>Import-Module PsBash</c>, the module directory is not probed, so every alias failed with
    /// "Unable to find type".
    /// </summary>
    public static string? TranspileEval(string bash) =>
        PsBash.Core.Transpiler.BashTranspiler.Transpile(bash, PsBash.Core.Transpiler.TranspileContext.Eval);

    /// <summary><see cref="PsBash.Core.StderrRecord.NoTrailingNewlineMarker"/> for the psm1, for the same load-order reason
    /// (a const, so reading it loads nothing).</summary>
    public const string StderrNoTrailingNewlineMarker = PsBash.Core.StderrRecord.NoTrailingNewlineMarker;

    /// <summary>
    /// The runtime path policy (<see cref="PsBash.Core.RuntimePath.Map"/>: <c>/tmp</c> → the caller's
    /// temporary folder, unix drive paths; no-op off Windows) for psm1 helpers AND emitted code
    /// (<c>cd</c>, <c>[ -e ]</c>). Emitted text calls this Cmdlets static rather than the Transpiler
    /// type directly for the load-order reason above.
    /// </summary>
    public static string MapPath(string path) => PsBash.Core.RuntimePath.Map(path);

    /// <summary><see cref="MapPath"/> for the file of a <c>&lt; $f</c> redirect: <c>-</c> and <c>-n</c> are names there, never
    /// stdin or an option of the <c>cat</c> that reads it.</summary>
    public static string InputFile(string path) => path.StartsWith('-') ? "./" + path : MapPath(path);

    /// <summary><see cref="PsBash.Core.ShellTmp.TryDir"/> for emitted code and the psm1: the folder <c>/tmp</c> names.</summary>
    public static string? TmpDir() => PsBash.Core.ShellTmp.TryDir();

    /// <summary><see cref="PsBash.Core.ShellTmp.TryScratch"/> for the psm1: where this shell keeps its scratch files. Null when
    /// there is no such folder, never an exception: a script's assignment that throws leaves its variable empty, and an empty
    /// folder is the current one.</summary>
    public static string? ScratchDir() => PsBash.Core.ShellTmp.TryScratch();

    /// <summary><see cref="PsBash.Core.ShellTmp.Adopt"/> for the prelude of a job in a process of its own.</summary>
    public static void AdoptTmp(string? tmp, string? scratch) => PsBash.Core.ShellTmp.Adopt(tmp, scratch);

    /// <summary>What <c>/tmp/x</c> says when there is no folder for it (a const, so reading it loads nothing).</summary>
    public const string NoTmpMessage = PsBash.Core.TempFolder.NoneMessage;

    /// <summary>
    /// <c>GetUnresolvedProviderPathFromPSPath</c> for the module (psm1), through the one choke point
    /// (<see cref="ProviderPaths.Unresolved"/>): off Windows a file name's <c>\</c> reaches the filesystem unchanged.
    /// </summary>
    public static string UnresolvedProviderPath(SessionState session, string path) =>
        ProviderPaths.Unresolved(session, path);

    /// <summary><c>Resolve-Path</c> for the module, for a pattern <see cref="MisreadsName"/> holds: the files it
    /// matches, none when there are none (<see cref="ProviderPaths.Resolved"/>).</summary>
    public static string[] ResolvedProviderPaths(SessionState session, string pattern)
    {
        try { return ProviderPaths.Resolved(session, pattern).ToArray(); }
        catch (ItemNotFoundException) { return Array.Empty<string>(); }
    }

    /// <summary>
    /// True for a name PowerShell would read as another one: off Windows one holding <c>\</c>, which <c>Get-Item</c> /
    /// <c>Test-Path</c> would fold to <c>/</c>; in transpiled bash a leading <c>~</c> or a drive name; and a relative name
    /// after a <c>cd</c> the location could not follow. So the module's <c>Get-BashItem</c> and <c>Test-BashPath</c>
    /// answer it through <see cref="LiteralItem"/> / <c>Invoke-BashTest</c> instead (<see cref="ProviderPaths.Misreads"/>).
    /// </summary>
    public static bool MisreadsName(SessionState session, object? path) => ProviderPaths.Misreads(session, path);

    /// <summary><c>Get-Item -LiteralPath -Force</c> for a name <see cref="MisreadsName"/> holds; throws
    /// <see cref="System.IO.FileNotFoundException"/> when nothing is there.</summary>
    public static System.IO.FileSystemInfo LiteralItem(SessionState session, string path) =>
        ProviderPaths.LiteralItem(session, path);

    /// <summary>
    /// The bash-visible spelling of a filesystem path (<c>C:\x</c> → <c>C:/x</c> on Windows):
    /// <see cref="PsBash.Core.BashPath.ToShell(string?)"/>, the one outbound mapping. Emitted text
    /// (<c>$PWD</c> / <c>$OLDPWD</c> after <c>cd</c>, a subshell's restore) calls this Cmdlets static
    /// for the load-order reason in <see cref="NormalizeWindowsPath"/>.
    /// </summary>
    public static string ToShellPath(string? path) => PsBash.Core.BashPath.ToShell(path);

    /// <summary>
    /// Emitted after every bash write to PATH: on Windows, the <c>:</c> separators a script wrote become <c>;</c>
    /// (<see cref="PsBash.Core.ExecutableLookup.ToWindowsPathList"/>), so command lookup sees each entry. No-op elsewhere.
    /// </summary>
    public static void NormalizePathVariable()
    {
        if (!OperatingSystem.IsWindows()) return;
        string? value = BashVariableStore.Get("PATH");
        if (value is null) return;
        string fixedValue = PsBash.Core.ExecutableLookup.ToWindowsPathList(value);
        if (!string.Equals(fixedValue, value, StringComparison.Ordinal)) BashVariableStore.Set("PATH", fixedValue);
    }

    /// <summary>
    /// The directory a relative <c>cd</c> target resolves against, and the <c>$OLDPWD</c> it leaves: the session's own
    /// (<see cref="SessionDirectory.Of"/>), as bash's logical <c>$PWD</c> — the path <c>cd</c> went by, links kept.
    /// REGRESSION (macOS): a physical path here (getcwd(3)) made <c>cd sub</c> after <c>cd /var/folders/x</c> land in
    /// <c>/private/var/folders/x/sub</c>, and <c>pwd</c> printed that.
    /// </summary>
    public static string CdBase(SessionState? state) => SessionDirectory.Of(state);

    /// <summary>The logical directory while it names <paramref name="physical"/> (the session's location), else that.</summary>
    public static string CdBase(string? logical, string physical)
    {
        if (string.IsNullOrEmpty(logical) || !Path.IsPathRooted(logical)) return physical;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(logical.TrimEnd(Separators), physical.TrimEnd(Separators), cmp)) return logical;
        try
        {
            return Directory.Exists(logical)
                   && string.Equals(PsBash.Core.PhysicalPath.Of(logical), PsBash.Core.PhysicalPath.Of(physical), cmp) ? logical : physical;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return physical; }
    }

    /// <summary>For the emitted <c>cd</c>, whose <c>Set-Location</c> comes next: <see cref="SessionDirectory.Enter"/>.</summary>
    public static string? EnterDirectory(string path, SessionState session) => SessionDirectory.Enter(path, session, followed: true);

    /// <summary>For the emitted <c>cd</c>, whose <c>Set-Location</c> failed: <see cref="SessionDirectory.LocationRefused"/>.</summary>
    public static void LocationRefused(SessionState session, string folder) => SessionDirectory.LocationRefused(session, folder);

    /// <summary>For script text: the folder this session's work starts in (<see cref="SessionDirectory.StartOf"/>).</summary>
    public static string StartFolder(SessionState session) => SessionDirectory.StartOf(session);

    /// <summary>For script text that shows or compares it: <see cref="SessionDirectory.Shown"/>.</summary>
    public static string ShownFolder(SessionState session) => SessionDirectory.Shown(session);

    /// <summary>For the script text of a started shell: <see cref="SessionDirectory.StandIn"/>.</summary>
    public static void StandIn(SessionState session, string folder) => SessionDirectory.StandIn(session, folder);

    /// <summary>For the script text of a started shell whose folder is gone: <see cref="SessionDirectory.StayIn"/>.</summary>
    public static void StayIn(SessionState session, string folder) => SessionDirectory.StayIn(session, folder);

    // Off Windows a `\` is part of a name.
    private static readonly char[] Separators = OperatingSystem.IsWindows() ? ['/', '\\'] : ['/'];

    /// <summary>
    /// bash's logical <c>cd</c> checks each directory it walks through before applying a <c>..</c>:
    /// <c>cd nonexistent/..</c> fails, whereas <c>GetFullPath</c> collapses it to the current directory. True when the
    /// path has no <c>..</c> segment or every directory component before a <c>..</c> exists.
    /// </summary>
    public static bool CdPathWalkExists(string path, string cwd)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOf("..", StringComparison.Ordinal) < 0) return true;
        var segments = path.Split(Separators);
        if (Array.IndexOf(segments, "..") < 0) return true;
        string current;
        int i = 0;
        if (Path.IsPathRooted(path))
        {
            current = Path.GetPathRoot(path)!;
            var rest = path[current.Length..];
            segments = rest.Split(Separators);
        }
        else
        {
            current = cwd;
        }
        for (; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..") { current = Path.GetDirectoryName(current.TrimEnd(Separators)) ?? current; continue; }
            current = Path.Combine(current, seg);
            if (!Directory.Exists(current)) return false;
        }
        return true;
    }

    /// <summary>
    /// <c>cd</c>'s CDPATH search: the directory a relative <paramref name="target"/> names through the first CDPATH entry
    /// that holds it, or null to resolve it against the current directory as usual. bash skips CDPATH for a target that is
    /// absolute or starts with <c>.</c> / <c>..</c>; an empty entry means the current directory and is not reported, so it
    /// also returns null. A non-null result is what bash echoes after the cd (POSIX: a directory found through a
    /// non-empty CDPATH entry is printed, even <c>.</c>). On Windows the entries are split as PATH is
    /// (<see cref="PsBash.Core.ExecutableLookup.ToWindowsPathList"/>), so <c>C:\x:/tmp/y</c> is two entries.
    /// </summary>
    public static string? CdPathLookup(string? target, string cwd)
    {
        if (string.IsNullOrEmpty(target) || Path.IsPathRooted(target) || target.Split(Separators, 2)[0] is "" or "." or "..") return null;
        string? cdpath = BashVariableStore.Get("CDPATH");
        if (string.IsNullOrEmpty(cdpath)) return null;
        var entries = OperatingSystem.IsWindows()
            ? PsBash.Core.ExecutableLookup.ToWindowsPathList(cdpath).Split(';')
            : cdpath.Split(':');
        foreach (var entry in entries)
        {
            try
            {
                if (entry.Length == 0)
                {
                    if (Directory.Exists(Path.GetFullPath(target, cwd))) return null;
                    continue;
                }
                string candidate = Path.Join(MapPath(entry), target);
                if (Directory.Exists(Path.GetFullPath(candidate, cwd))) return candidate;
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { }
        }
        return null;
    }

    /// <summary>
    /// Builds a case-sensitive (ordinal) flag-definition dictionary from a flat
    /// <c>flag, description, flag, description, ...</c> entry list, matching the
    /// psm1 <c>New-FlagDefs</c>. Throws on an odd-length entry list, surfacing a
    /// malformed caller flag table at the source.
    /// </summary>
    public static Dictionary<string, string> NewFlagDefs(string[] entries)
    {
        if (entries.Length % 2 != 0)
        {
            throw new ArgumentException(
                "New-FlagDefs entry list must have an even element count " +
                "(flag, description pairs).",
                nameof(entries));
        }

        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i += 2)
        {
            dict[entries[i]] = entries[i + 1];
        }
        return dict;
    }

    /// <summary>
    /// Result of <see cref="ConvertFromBashArgs"/>: parsed boolean
    /// <see cref="Flags"/> (ordinal-keyed) and the collected non-flag
    /// <see cref="Operands"/>.
    /// </summary>
    public sealed class BashArgs
    {
        public Dictionary<string, bool> Flags { get; }
        public List<string> Operands { get; }

        public BashArgs(Dictionary<string, bool> flags, List<string> operands)
        {
            Flags = flags;
            Operands = operands;
        }
    }

    /// <summary>
    /// Boolean flag parser, matching the psm1 <c>ConvertFrom-BashArgs</c>:
    /// handles <c>--</c> (end of flags), recognized long flags
    /// (<c>--word</c>), and bundled short flags (<c>-ab</c>). An unrecognized
    /// bundle char makes the whole token an operand and stops scanning that
    /// token, exactly as the psm1 version does. Every key in
    /// <paramref name="flagDefs"/> is initialized to <c>false</c>.
    /// </summary>
    public static BashArgs ConvertFromBashArgs(
        IEnumerable<string> arguments,
        IDictionary<string, string> flagDefs)
    {
        var flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        var operands = new List<string>();

        foreach (var key in flagDefs.Keys)
        {
            flags[key] = false;
        }

        var args = arguments as IList<string> ?? new List<string>(arguments);
        int i = 0;
        while (i < args.Count)
        {
            var arg = args[i];

            if (arg == "--")
            {
                i++;
                while (i < args.Count)
                {
                    operands.Add(args[i]);
                    i++;
                }
                break;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2)
            {
                // Accept the `--flag=value` form for a registered long flag by
                // matching on the base name (text before '='). The dominant
                // real-world case is the near-universal `alias ls='ls
                // --color=auto'` / `--color=always` — without this, `--color=auto`
                // fails the exact-key lookup, falls into operands, and the cmdlet
                // treats it as a file → "No such file or directory". These are
                // boolean FlagDefs, so the value is not consumed: any
                // `--flag=WHEN` sets the flag (an explicit `--color=never` is the
                // known minor wart — it enables rather than disables).
                string baseName = arg;
                int eq = arg.IndexOf('=');
                if (eq > 2) baseName = arg.Substring(0, eq);

                if (flags.ContainsKey(baseName))
                {
                    flags[baseName] = true;
                }
                else
                {
                    operands.Add(arg);
                }
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal) && arg.Length > 1)
            {
                foreach (char ch in arg.Substring(1))
                {
                    var flag = "-" + ch;
                    if (flags.ContainsKey(flag))
                    {
                        flags[flag] = true;
                    }
                    else
                    {
                        operands.Add(arg);
                        break;
                    }
                }
            }
            else
            {
                operands.Add(arg);
            }
            i++;
        }

        return new BashArgs(flags, operands);
    }

    /// <summary>
    /// Converts C-style escape sequences (echo -e dialect). Thin wrapper over the single
    /// expander <see cref="BashEscapes"/>; callers needing another builtin's grammar
    /// (printf format / %b, tr) call it with their <see cref="EscapeDialect"/>.
    /// </summary>
    public static string ExpandEscapeSequences(string text)
        => BashEscapes.Expand(text, EscapeDialect.Echo);

    /// <summary>
    /// Formats a bash-style error message (<c>command: message</c>). This is only
    /// the runspace-free text piece: a binary cmdlet emits the error through
    /// <c>FileSystemHelpers.WriteBashError</c> (one ErrorRecord, which also sets
    /// <c>$global:LASTEXITCODE</c>); psm1 code uses <c>Write-BashError</c>.
    /// </summary>
    public static string FormatBashError(string command, string message)
    {
        return $"{command}: {message}";
    }

    /// <summary>
    /// Rewrite POSIX bracket classes (<c>[[:digit:]]</c>) into their .NET equivalents.
    /// <para>
    /// POSIX classes are valid in every regex dialect the coreutils use (BRE, ERE, awk)
    /// but .NET has no such syntax — it reads <c>[[:digit:]]</c> as the character set
    /// <c>[:digt</c> followed by a literal <c>]</c>. The result matched nothing and
    /// produced NO error, so <c>grep '[[:digit:]]'</c>, <c>sed 's/[[:space:]]\+/_/g'</c>
    /// and <c>awk '/[[:digit:]]/'</c> all silently returned empty where bash matched.
    /// </para>
    /// <para>
    /// Only the inner <c>[:name:]</c> is replaced, so the surrounding bracket expression
    /// keeps working (<c>[^[:space:]]</c>, <c>[[:digit:]_-]</c>). An unknown class name
    /// is left untouched rather than guessed at. Call this on the pattern BEFORE any
    /// dialect-specific escaping so a rewritten class is not itself escaped.
    /// </para>
    /// </summary>
    public static string TranslatePosixClasses(string pattern)
    {
        if (string.IsNullOrEmpty(pattern)
            || !pattern.Contains("[:", System.StringComparison.Ordinal))
            return pattern;

        var sb = new System.Text.StringBuilder(pattern.Length);
        for (int i = 0; i < pattern.Length;)
        {
            if (pattern[i] == '[' && i + 1 < pattern.Length && pattern[i + 1] == ':')
            {
                int close = pattern.IndexOf(":]", i + 2, System.StringComparison.Ordinal);
                if (close > 0)
                {
                    // One table, shared with the transpiler's pattern converter.
                    string? repl = PsBash.Core.Parser.BashPattern.PosixClass(pattern[(i + 2)..close]);
                    if (repl is not null)
                    {
                        sb.Append(repl);
                        i = close + 2;
                        continue;
                    }
                }
            }

            sb.Append(pattern[i]);
            i++;
        }

        return sb.ToString();
    }
}
