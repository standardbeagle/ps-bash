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
public static class BashRuntime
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
    /// Returns ONLY the current command's segment of the pipeline text in
    /// <see cref="InvocationInfo.Line"/>. Several migrated cmdlets recover a flag the
    /// case-insensitive PowerShell binder swallowed (grep/sed <c>-E</c>, cut <c>-d:</c>,
    /// uniq <c>-D</c>, echo <c>-e</c>/<c>-E</c>) by regex-scanning the raw invocation
    /// line. Scanning the WHOLE line lets a flag belonging to another command in the same
    /// pipeline leak in — e.g. <c>grep 'a+' f | sed -E 's/x/y/'</c> would flip grep into
    /// extended-regex mode. Scoping the scan to this command's own segment fixes that.
    ///
    /// Splits <see cref="InvocationInfo.Line"/> on top-level <c>|</c> (pipes inside single-
    /// or double-quoted runs, escaped with a backtick, or part of a <c>||</c> chain operator
    /// are not separators) and returns the element at <see cref="InvocationInfo.PipelinePosition"/>
    /// (1-based). Falls back to the whole line for a single-command pipeline or when the
    /// position metadata is unavailable.
    /// </summary>
    public static string CurrentPipelineSegment(InvocationInfo? invocation)
    {
        var line = invocation?.Line ?? string.Empty;
        if (invocation is null || line.Length == 0)
            return line;

        int position = invocation.PipelinePosition;   // 1-based
        int length = invocation.PipelineLength;
        if (length <= 1 || position < 1)
            return line;

        return SelectPipelineSegment(
            line, position, length, invocation.InvocationName, invocation.OffsetInLine);
    }

    /// <summary>
    /// Pick this command's pipeline segment out of a raw invocation line.
    /// <para>
    /// <see cref="InvocationInfo.Line"/> is the whole LINE, which for transpiled bash
    /// routinely holds several <c>;</c>-separated STATEMENTS — while
    /// <see cref="InvocationInfo.PipelinePosition"/> counts within the current statement's
    /// pipeline only. Splitting the entire line on <c>|</c> therefore indexed into the
    /// wrong statement: for <c>printf … | grep 'a'; printf … | grep -E 'b'</c> the second
    /// grep read the FIRST statement's text, missed its own <c>-E</c>, and silently ran in
    /// basic-regex mode.
    /// </para>
    /// <para>
    /// So: split into statements first and keep those whose pipeline has exactly
    /// <paramref name="pipelineLength"/> stages AND whose stage at
    /// <paramref name="position"/> actually names this command. Exactly one candidate is
    /// the answer; zero or several are ambiguous, and it falls back to the previous
    /// whole-line behavior rather than guessing. Pure, so it is unit-testable without an
    /// <see cref="InvocationInfo"/> (which has no public constructor).
    /// </para>
    /// </summary>
    public static string SelectPipelineSegment(
        string line, int position, int pipelineLength, string? invocationName,
        int offsetInLine = 0)
    {
        // OffsetInLine is the command's own character offset, so it names the statement
        // outright — necessary because two statements on the same line may call the SAME
        // command with the same pipeline shape, which no name/length heuristic can tell
        // apart.
        var statements = SplitTopLevelStatements(line);
        if (offsetInLine > 0)
        {
            int cursor = 0;
            foreach (var statement in statements)
            {
                // +1 for the ';' the split consumed.
                int end = cursor + statement.Length;
                if (offsetInLine >= cursor && offsetInLine <= end)
                {
                    var segments = SplitPipelineSegments(statement);
                    if (segments.Count == pipelineLength && position <= segments.Count)
                        return segments[position - 1];
                    break;
                }
                cursor = end + 1;
            }
        }

        // No usable offset: fall back to the unique statement whose pipeline shape and
        // command name match. Zero or several candidates stay ambiguous.
        string? match = null;
        bool ambiguous = false;
        foreach (var statement in statements)
        {
            var segments = SplitPipelineSegments(statement);
            if (segments.Count != pipelineLength || position > segments.Count)
                continue;

            var candidate = segments[position - 1];
            if (!string.IsNullOrEmpty(invocationName)
                && candidate.IndexOf(invocationName, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            if (match is not null) { ambiguous = true; break; }
            match = candidate;
        }

        if (match is not null && !ambiguous)
            return match;

        var wholeLine = SplitPipelineSegments(line);
        return position <= wholeLine.Count ? wholeLine[position - 1] : line;
    }

    /// <summary>
    /// Split a line on TOP-LEVEL <c>;</c> — the statement separators. Semicolons inside
    /// quotes, inside a <c>(…)</c> / <c>{…}</c> / <c>[…]</c> group, or after a backtick
    /// escape are part of a nested construct, not separators. Mirrors
    /// <see cref="SplitPipelineSegments"/>'s scanning rules.
    /// </summary>
    public static List<string> SplitTopLevelStatements(string line)
    {
        var statements = new List<string>();
        int start = 0;
        char quote = '\0';
        int depth = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            switch (c)
            {
                case '\'':
                case '"':
                    quote = c;
                    break;
                case '`':
                    i++;   // backtick escape — skip the escaped char
                    break;
                case '(':
                case '{':
                case '[':
                    depth++;
                    break;
                case ')':
                case '}':
                case ']':
                    if (depth > 0) depth--;
                    break;
                case ';':
                    if (depth > 0) break;
                    statements.Add(line.Substring(start, i - start));
                    start = i + 1;
                    break;
            }
        }
        statements.Add(line[start..]);
        return statements;
    }

    /// <summary>
    /// Split an emitted PowerShell command line on TOP-LEVEL <c>|</c>. A <c>|</c> nested
    /// inside a <c>(...)</c> / <c>{...}</c> / <c>[...]</c> group — the emitted PowerShell
    /// for a bash subshell <c>&amp; { a | b }</c>, a command sub <c>$(a | b)</c>, or
    /// <c>@(...)</c> — is part of a CHILD pipeline that PowerShell's
    /// <c>PipelinePosition</c>/<c>PipelineLength</c> does NOT count, so it is not a
    /// separator. Pipes inside single/double quotes, a backtick escape, or a <c>||</c>
    /// chain operator are likewise not separators. Pure and side-effect-free so
    /// <see cref="CurrentPipelineSegment"/>'s segmentation is unit-testable without an
    /// <see cref="InvocationInfo"/> (which has no public constructor).
    /// </summary>
    public static List<string> SplitPipelineSegments(string line)
    {
        var segments = new List<string>();
        int start = 0;
        char quote = '\0';
        int depth = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            switch (c)
            {
                case '\'':
                case '"':
                    quote = c;
                    break;
                case '`':
                    i++;   // backtick escape — skip the escaped char
                    break;
                case '(':
                case '{':
                case '[':
                    depth++;
                    break;
                case ')':
                case '}':
                case ']':
                    if (depth > 0) depth--;
                    break;
                case '|':
                    if (depth > 0) break;   // nested pipe — not a top-level separator
                    if (i + 1 < line.Length && line[i + 1] == '|')
                    {
                        i++;   // `||` chain operator, not a pipeline separator
                        break;
                    }
                    segments.Add(line.Substring(start, i - start));
                    start = i + 1;
                    break;
            }
        }
        segments.Add(line.Substring(start));
        return segments;
    }

    /// <summary>
    /// Prepend the tokens of any PRESENT decoy switches to <paramref name="arguments"/>.
    /// A binary cmdlet declares a single-letter <c>[Parameter]</c> decoy for each bash
    /// short flag that would otherwise collide with a PowerShell common parameter (crash
    /// on <c>-e/-i/-o/-p</c>, silent-bind of <c>-Debug/-Verbose/-Confirm</c> on
    /// <c>-c/-d/-v</c>, or <c>-Arguments</c> swallow on <c>-a</c>); the bound flag then
    /// never reaches <see cref="System.Management.Automation.PSCmdlet"/>'s remaining-args
    /// list, so it must be re-injected here for the cmdlet's own scan / classifier to see
    /// it. Single source for the ~13 cmdlets that were each open-coding this
    /// <c>new List; if (X.IsPresent) Add("-x"); AddRange(Arguments)</c> block in three
    /// different spellings. Returns the original array unchanged when no decoy is present
    /// (the common case), so it allocates only when a decoy actually fired.
    /// </summary>
    public static string[] PrependDecoys(string[]? arguments, params (bool Present, string Flag)[] decoys)
    {
        var raw = arguments ?? Array.Empty<string>();
        int extra = 0;
        foreach (var (present, _) in decoys)
            if (present) extra++;
        if (extra == 0) return raw;

        var list = new List<string>(raw.Length + extra);
        foreach (var (present, flag) in decoys)
            if (present) list.Add(flag);
        list.AddRange(raw);
        return list.ToArray();
    }

    /// <summary>
    /// For a builtin written in the psm1 (<c>jobs</c>, <c>wait</c>): bash's whole invalid-option diagnostic for
    /// <paramref name="args"/> when an option is not one of <paramref name="letters"/> (<paramref name="valueLetters"/>
    /// take an argument), else null. The caller writes it to stderr and sets status 2
    /// (<see cref="FileSystemHelpers.WriteBuiltinInvalidOption"/> is the cmdlet form).
    /// </summary>
    public static string? BuiltinOptionError(string builtin, string[]? args, string letters, string valueLetters, string prefix)
        => FileSystemHelpers.BuiltinOptionError(builtin, args, letters, valueLetters, prefix);

    /// <summary>
    /// The text of a builtin's invalid-option report without the shell prefix (<c>NAME: OPT: invalid option</c> and
    /// <c>NAME: usage: SYNOPSIS</c>): what the emitter writes for a builtin it implements (<c>PsBuild.BuiltinInvalidOption</c>).
    /// </summary>
    public static string BuiltinInvalidOption(string builtin, string option)
        => FileSystemHelpers.BuiltinInvalidOptionMessage("", builtin, option);
    /// <summary>
    /// The bash argv a DIRECT call typed (<c>Invoke-BashPing -w 3 host</c>, <c>Invoke-BashGit log -p</c>), with every
    /// single-letter decoy parameter put back as the flag it was typed as, where it was typed.
    /// <para>
    /// A bare <c>-w</c> / <c>-p</c> / <c>-c</c> collides with a PowerShell common parameter, so a cmdlet declares a
    /// one-letter decoy that the binder fills instead. The binder is case-insensitive (one decoy takes <c>-w</c> and
    /// <c>-W</c>) and keeps no position (<c>git -C dir log</c>: <c>-C</c> belongs before <c>dir</c>). Both are read back
    /// from the command's own syntax tree: <see cref="InvocationInfo.Line"/> parsed, the command at
    /// <see cref="InvocationInfo.OffsetInLine"/>, its elements in order. A decoy element becomes <c>-</c> + its name as
    /// typed (and the value a string decoy took); any other element takes the next of <paramref name="arguments"/>.
    /// When the tree cannot be matched to the bound arguments (a call split over lines, a splatted array) the decoys
    /// lead, as typed, in their declared order (<see cref="PrependDecoys"/>'s rule).
    /// </para>
    /// The transpiler never reaches a decoy: it quotes every dash word of these commands
    /// (<c>PsEmitter.OrderedArgCommands</c>), so this is the direct-call path (Pester, an interactive PowerShell user).
    /// Guard <c>CommonParameterCollisionGuardTests.CaseCollidingDecoy_RecoversTheTypedFlag</c>.
    /// </summary>
    public static string[] TypedArguments(PSCmdlet cmdlet, string[]? arguments)
    {
        var args = arguments ?? Array.Empty<string>();
        var decoys = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in cmdlet.MyInvocation.BoundParameters)
            if (kv.Key.Length == 1) decoys[kv.Key] = kv.Value;
        if (decoys.Count == 0) return args;

        var elements = CommandElements(cmdlet.MyInvocation);
        if (elements is not null && Rebuild(elements, args, decoys) is { } typed) return typed;

        var lead = new List<string>(args.Length + decoys.Count * 2);
        foreach (var (name, value) in decoys)
        {
            lead.Add("-" + (TypedCase(cmdlet.MyInvocation, name) ?? name));
            if (DecoyValue(value) is { } v) lead.Add(v);
        }
        lead.AddRange(args);
        return lead.ToArray();
    }

    /// <summary>
    /// The case a one-letter decoy <paramref name="name"/> was typed in (<c>w</c> or <c>W</c>), from the command's syntax
    /// tree; null when it cannot be read (then the caller's default stands).
    /// </summary>
    public static string? TypedCase(InvocationInfo? invocation, string name)
    {
        if (CommandElements(invocation) is { } elements)
        {
            foreach (var e in elements)
                if (e is System.Management.Automation.Language.CommandParameterAst p
                    && string.Equals(p.ParameterName, name, StringComparison.OrdinalIgnoreCase))
                    return p.ParameterName;
        }
        // No tree for this command: the first `-x` / `-X` word of its own pipeline segment.
        foreach (var word in CurrentPipelineSegment(invocation).Split(' ', '\t'))
            if (word.Length == name.Length + 1 && word[0] == '-'
                && string.Equals(word.Substring(1), name, StringComparison.OrdinalIgnoreCase))
                return word.Substring(1);
        return null;
    }

    private static string? DecoyValue(object? bound) => bound switch
    {
        null or SwitchParameter or bool => null,
        // A string[] decoy (rg's E) bound from one word: that word. A PowerShell list (`-e a,b`) is one bash word `a,b`.
        string[] words => string.Join(",", words),
        _ => (string)LanguagePrimitives.ConvertTo(bound, typeof(string), System.Globalization.CultureInfo.InvariantCulture),
    };

    private static string[]? Rebuild(IReadOnlyList<System.Management.Automation.Language.CommandElementAst> elements,
        string[] args, Dictionary<string, object?> decoys)
    {
        var typed = new List<string>(args.Length + decoys.Count * 2);
        int next = 0;
        for (int i = 1; i < elements.Count; i++)
        {
            if (elements[i] is System.Management.Automation.Language.CommandParameterAst p)
            {
                if (!decoys.TryGetValue(p.ParameterName, out var bound))
                {
                    // No parameter of that name: the binder handed the word to the remaining arguments (`-n`).
                    if (next >= args.Length || args[next] != p.Extent.Text) return null;
                    typed.Add(args[next++]);
                    continue;
                }
                typed.Add("-" + p.ParameterName);
                if (DecoyValue(bound) is { } v)
                {
                    typed.Add(v);
                    if (p.Argument is null) i++; // `-w 3`: the next element was its value
                }
                continue;
            }
            if (next >= args.Length) return null;
            typed.Add(args[next++]);
        }
        return next == args.Length ? typed.ToArray() : null;
    }

    /// <summary>The elements of the command <paramref name="invocation"/> ran (name first), from its parsed line.</summary>
    private static IReadOnlyList<System.Management.Automation.Language.CommandElementAst>? CommandElements(InvocationInfo? invocation)
    {
        string line = invocation?.Line ?? "";
        if (line.Length == 0 || invocation!.OffsetInLine < 1) return null;
        // A line of a longer block (`{` opened above, `}` below) has parse errors, but the command on it still parses;
        // Rebuild checks every element against the bound arguments, so a wrong tree is refused there.
        var ast = System.Management.Automation.Language.Parser.ParseInput(line, out _, out _);
        int start = invocation.OffsetInLine - 1;
        var command = ast.Find(a => a is System.Management.Automation.Language.CommandAst c
            && c.Extent.StartOffset == start, searchNestedScriptBlocks: true) as System.Management.Automation.Language.CommandAst;
        return command?.CommandElements;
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

    // ---- Raw (escaped-byte) text I/O for the psm1 helpers --------------------------------------
    // The psm1 cannot reliably resolve [PsBash.Core.RawBytes] (Transpiler.dll may not be loaded when a
    // psm1 function runs, see NormalizeWindowsPath), so it reaches the codec through these.

    /// <summary>The escaped-byte UTF-8 <see cref="System.Text.Encoding"/> (<see cref="PsBash.Core.RawBytes"/>).</summary>
    public static System.Text.Encoding RawEncoding => PsBash.Core.RawBytes.Encoding;

    /// <summary>Write (or append) <paramref name="text"/> as its exact bytes: markers back to single bytes.</summary>
    public static void WriteRawText(string path, string text, bool append = false)
    {
        FileSystemHelpers.ThrowIfNotWritableName(path);
        var bytes = PsBash.Core.RawBytes.GetBytes(text);
        if (append)
        {
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            fs.Write(bytes, 0, bytes.Length);
        }
        else
        {
            File.WriteAllBytes(path, bytes);
        }
        WorkspaceCache.NotifyWrite(path);
    }

    /// <summary>Read a whole file as text: BOM-tolerant, invalid UTF-8 bytes as escaped-byte markers.</summary>
    public static string ReadRawText(string path) => BashFileSystem.ReadAllTextRaw(path);

    /// <summary>
    /// Builds a BashObject, reproducing the psm1 <c>New-BashObject</c> contract:
    /// <list type="bullet">
    /// <item>Fast path — default <c>PsBash.TextOutput</c> type with no
    /// <paramref name="noTrailingNewline"/> returns a bare <see cref="string"/>
    /// (avoids the PSObject allocation for the common line-by-line case).</item>
    /// <item>Slow path — a typed object or a no-trailing-newline marker returns
    /// a <see cref="PSObject"/> carrying <c>PSTypeName</c>, <c>BashText</c>, and
    /// optional <c>NoTrailingNewline</c> / <c>Command</c> note properties.</item>
    /// </list>
    /// Normalizes a single trailing <c>\n</c> off BashText for the implicit-
    /// newline path only. A <paramref name="noTrailingNewline"/> object means
    /// "the serializer must emit these bytes EXACTLY — it adds no record
    /// boundary"; stripping there would silently delete output the producer
    /// emitted on purpose (<c>printf '%s\n' b</c> builds <c>"b\n"</c> and passes
    /// the flag so no extra newline is appended — the <c>"\n"</c> it already
    /// contains must survive; the old unconditional strip turned it into
    /// <c>"b"</c>, dropping the newline whenever another frame followed).
    /// </summary>
    public static object NewBashObject(
        string bashText,
        string typeName = "PsBash.TextOutput",
        bool noTrailingNewline = false,
        string? command = null)
    {
        if (!noTrailingNewline)
            bashText = NormalizeBashText(bashText);

        if (typeName == "PsBash.TextOutput" && !noTrailingNewline)
        {
            return bashText;
        }

        var obj = new PSObject();
        obj.TypeNames.Insert(0, typeName);
        obj.Properties.Add(new PSNoteProperty("BashText", bashText));
        if (noTrailingNewline)
        {
            obj.Properties.Add(new PSNoteProperty("NoTrailingNewline", true));
        }
        if (command != null)
        {
            obj.Properties.Add(new PSNoteProperty("Command", command));
        }
        return obj;
    }

    /// <summary>
    /// <c>ToString()</c> of every <c>PsBash.*</c> output type: its <c>BashText</c>. The psm1 registers this
    /// as a type-level <c>CodeMethod</c> (Update-TypeData), once in every runspace it is imported into.
    /// It was a <c>ScriptMethod</c>, <c>{ $this.BashText }</c>, and that leaked whole runspaces: the script
    /// block literal is bound to the importing runspace's session state, the type table holds the script
    /// block, and PowerShell's process-wide call-site rule caches (<c>PSGetMemberBinder</c> /
    /// <c>PSInvokeMemberBinder</c>) capture the type table of the runspace a rule was built in. A host
    /// discards a runspace per command, so each discarded one stayed reachable with its every function,
    /// alias and variable — a warm host grew past 1.5 GB of live heap over a differential run (94 runspaces
    /// alive) and its memory guard then stopped every command. A static method holds no session state.
    /// Reads the property directly: <see cref="GetBashText"/> falls back to <c>ToString()</c>.
    /// </summary>
    public static string BashTextToString(PSObject instance)
        => instance?.Properties["BashText"]?.Value?.ToString() ?? string.Empty;

    /// <summary>
    /// Splits <paramref name="text"/> on <c>\n</c> and returns one BashObject
    /// per line, matching the psm1 <c>Emit-BashLine</c> contract: bash stdout is
    /// a byte stream and <c>\n</c> is a record boundary. The final line is
    /// marked <c>NoTrailingNewline</c> when the source text had no trailing
    /// newline. Empty input yields an empty sequence.
    /// </summary>
    public static IEnumerable<object> EmitBashLines(string? text, string? command = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        bool hasTrailingNewline = text![^1] == '\n';
        string stripped = hasTrailingNewline
            ? text.Substring(0, text.Length - 1)
            : text;
        string[] lines = stripped.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            bool isLast = i == lines.Length - 1;
            bool noNl = isLast && !hasTrailingNewline;
            yield return NewBashObject(lines[i], "PsBash.TextOutput", noNl, command);
        }
    }

    /// <summary>
    /// Extracts the string payload of any pipeline object, matching the psm1
    /// <c>Get-BashText</c>: <c>null</c> -&gt; empty, <see cref="string"/> -&gt;
    /// itself, an object exposing a <c>BashText</c> property -&gt; that value,
    /// otherwise the object's <c>ToString()</c>.
    /// </summary>
    /// <summary>
    /// The exact bytes-as-text a stdout record contributes to a file (<c>tee</c>,
    /// <c>&gt; file</c>): <see cref="WrittenBytes"/>.
    /// </summary>
    public static string RecordFilePayload(PSObject record) => WrittenBytes(record);

    /// <summary>
    /// True when <paramref name="item"/> carries its EXACT bytes (<c>NoTrailingNewline</c>: <c>printf</c>, <c>echo -n</c>,
    /// a piece): no record boundary is appended to its text. The one reader of that flag in PsBash.Cmdlets
    /// (guard <c>RecordBytesGuardTests</c>).
    /// </summary>
    public static bool IsExactBytes(object? item)
        => item is PSObject pso && pso.Properties[PsBash.Core.StdoutRecord.ExactBytesProperty]?.Value is true;

    /// <summary>
    /// THE bytes of a stdout record (<see cref="PsBash.Core.StdoutRecord.Bytes"/>): its text plus the line boundary
    /// <paramref name="eol"/> — always, even when the text already ends in <c>\n</c> — unless it carries its exact bytes
    /// (<see cref="IsExactBytes"/>). The renderer, <c>$(…)</c>, files, a child's stdin and every line reader use this
    /// rule, so <c>cmd</c>, <c>cmd | cat</c>, <c>cmd &gt; f</c> and <c>$(cmd)</c> cannot disagree (spec
    /// <c>runtime-functions.md</c> §Partial lines).
    /// </summary>
    public static string RecordBytes(object? item, string eol = "\n")
        => PsBash.Core.StdoutRecord.Bytes(GetBashText(item), IsExactBytes(item), eol);

    /// <summary><see cref="RecordBytes"/> as they are WRITTEN, to a file, a program or the host's output: with what the
    /// file's line had beside its text (<see cref="PsBash.Core.StdoutRecord.BesideProperty"/>).</summary>
    internal static string WrittenBytes(object? item, string eol = "\n")
        => Beside(item) is not 0 and int beside
            ? PsBash.Core.StdoutRecord.Written(GetBashText(item), IsExactBytes(item), beside, eol)
            : RecordBytes(item, eol);

    /// <summary>What the record's line had beside its text; 0 for a plain string and for every other record.</summary>
    internal static int Beside(object? item)
        => item is PSObject { BaseObject: not string } pso && pso.Properties[PsBash.Core.StdoutRecord.BesideProperty]?.Value is int beside ? beside : 0;

    internal static bool HasMark(object? item) => (Beside(item) & PsBash.Core.StdoutRecord.Mark) != 0;

    /// <summary>Takes the byte-order mark of a file's <paramref name="first"/> line and the CR of a terminated CRLF line out of
    /// <paramref name="text"/>; what was taken, for <see cref="WithBeside"/>.</summary>
    internal static int TakeBeside(ref string text, bool first, bool terminated)
    {
        int beside = 0;
        if (first && text.Length > 0 && text[0] == '\uFEFF') { text = text[1..]; beside |= PsBash.Core.StdoutRecord.Mark; }
        if (terminated && text.Length > 0 && text[^1] == '\r') { text = text[..^1]; beside |= PsBash.Core.StdoutRecord.Cr; }
        return beside;
    }

    /// <summary><paramref name="record"/>, a fresh one, with what its line had beside the text.</summary>
    internal static object WithBeside(object record, int beside)
    {
        if (beside == 0) return record;
        var pso = record as PSObject;
        if (pso is null || pso.BaseObject is string)
        {
            pso = new PSObject();
            pso.TypeNames.Insert(0, "PsBash.TextOutput");
            pso.Properties.Add(new PSNoteProperty("BashText", GetBashText(record)));
        }
        pso.Properties.Add(new PSNoteProperty(PsBash.Core.StdoutRecord.BesideProperty, beside));
        return pso;
    }

    // ---- Pipeline record kinds (docs/specs/runtime-functions.md "Pipeline record kinds") ----
    // FILTERS (output line == an input line) pass the upstream object through; TRANSFORMERS
    // emit fresh text. These helpers are the ONE definition of "does this record end in a
    // newline" so no cmdlet re-derives the sed-R21 rule.

    /// <summary>
    /// True when <paramref name="item"/> is a record whose bytes end WITHOUT a newline: it is
    /// marked <c>NoTrailingNewline</c> (printf / <c>echo -n</c>) AND its BashText does not
    /// itself end in <c>\n</c> (<c>printf '%s\n'</c> embeds the terminator and passes the
    /// flag only so none is appended). A record may be multi-line (<c>printf 'b\na'</c> is one
    /// object); then only its LAST line is unterminated.
    /// </summary>
    public static bool IsUnterminated(object? item)
        => IsExactBytes(item) && !GetBashText(item).EndsWith('\n');

    /// <summary>
    /// A fresh text record: a bare string (rendered with a record boundary), or — when
    /// <paramref name="unterminated"/> — a <c>NoTrailingNewline</c> object whose bytes are
    /// emitted EXACTLY. The one way a TRANSFORMER (or a filter splitting a multi-line record)
    /// emits a line; never carries the upstream object's type or flag.
    /// </summary>
    public static object TextRecord(string text, bool unterminated)
        => unterminated
            ? NewBashObject(text, "PsBash.TextOutput", noTrailingNewline: true)
            : NewBashObject(text);

    /// <summary>
    /// A record standing for exactly <paramref name="bytes"/> (a stream slice that may end in a newline, in
    /// several, or in none). Bytes ending in ONE newline become a plain line record without it (the record boundary,
    /// <see cref="RecordBytes"/>, puts it back); anything else — no final newline, or a final EMPTY line
    /// (<c>"x\n\n"</c>) — is kept as exact bytes. (The plain record <c>"x\n"</c> has the same bytes, but a producer never
    /// makes one: readers not yet on <see cref="RecordBytes"/> — wc, awk — still take its final <c>\n</c> as its own.)
    /// Never hand-build a record from a byte slice: a bare string that still ends in its own <c>\n</c> stands for one
    /// newline MORE than the slice had.
    /// </summary>
    public static object BytesRecord(string bytes)
        => bytes.Length > 0 && bytes[^1] == '\n' && (bytes.Length == 1 || bytes[^2] != '\n')
            ? NewBashObject(bytes[..^1])
            : NewBashObject(bytes, "PsBash.TextOutput", noTrailingNewline: true);

    /// <summary>
    /// The lines of a (possibly multi-line) record, each with whether it is unterminated: only
    /// the LAST line of an <see cref="IsUnterminated"/> record is. The one splitter every
    /// transformer uses so a stdin record (<c>printf 'b\na'</c>) and a file line
    /// (<c>TextLine.HasTrailingNewline == false</c>) carry the missing final newline the same way.
    /// </summary>
    public static IEnumerable<(string Text, bool Unterminated)> RecordLines(object? item)
    {
        var pieces = SplitRecord(item, out bool unterminated);
        for (int p = 0; p < pieces.Length; p++)
            yield return (pieces[p], unterminated && p == pieces.Length - 1);
    }

    /// <summary>
    /// THE record → lines splitter (spec <c>runtime-functions.md</c> §Partial lines): the lines of the record's
    /// bytes (<see cref="RecordBytes"/>), computed without building them. A plain record is its text plus the
    /// boundary newline, so its lines are its text split on <c>\n</c> (<c>"a\n"</c> = <c>a</c>, <c>""</c>; <c>""</c> =
    /// one empty line); an exact-bytes record is <see cref="SplitBytes"/> of its text. <paramref name="unterminated"/>
    /// = true when the LAST line has no newline (<see cref="IsUnterminated"/>). Never <c>TrimEnd('\n')</c> record text:
    /// that eats the trailing empty lines (<c>printf 'a\n\n' | grep -c ''</c> counted 1, bash 2). Guards:
    /// <c>RecordSplitGuardTests</c>, <c>RecordBytesGuardTests</c>. The CR of a CRLF line ending is dropped
    /// (<see cref="PsBash.Core.CrLf"/>): a line reader sees Windows text as its LF copy. A byte copier (<c>cat</c>) uses
    /// <see cref="SplitRecordExact"/>.
    /// </summary>
    public static string[] SplitRecord(object? item, out bool unterminated)
        => PsBash.Core.CrLf.TrimLineEnds(SplitRecordExact(item, out unterminated), unterminated);

    /// <summary>
    /// The lines a <c>while read</c> loop fed a record list (<c>done &lt; f</c>, a here-string) binds, one per pass: the
    /// record's text (its <c>BashText</c>, else the value as a string), ONE trailing newline dropped (<c>a\n\n</c> keeps its
    /// empty last line), split on LF, and the CR of every CRLF ending dropped (<see cref="PsBash.Core.CrLf"/>). The CR that
    /// ends an unterminated tail (<c>printf 'x\r'</c>) is data. <paramref name="unterminated"/> = no newline ends the last
    /// one: it goes on in the next record, or <c>read</c> fails on it (<see cref="ReadLoopJoiner"/>, the one caller).
    /// </summary>
    internal static string[] ReadLoopLines(PSObject? record, out bool unterminated)
    {
        string text = record?.Properties["BashText"] is { } bt
            ? bt.Value?.ToString() ?? ""
            : record is null ? "" : LanguagePrimitives.ConvertTo<string>(record.BaseObject);
        text = ReadFields.WithoutNul(text);
        bool endsNl = text.EndsWith('\n');
        var lines = (endsNl ? text[..^1] : text).Split('\n');
        unterminated = !endsNl && IsExactBytes(record);
        return PsBash.Core.CrLf.TrimLineEnds(lines, unterminated);
    }

    /// <summary>
    /// <see cref="SplitRecord"/> keeping every CR: the lines of the record's exact bytes. For a command that copies bytes
    /// (<c>cat</c>, <c>cat -v</c> showing <c>^M</c>), never for one that reads lines.
    /// </summary>
    public static string[] SplitRecordExact(object? item, out bool unterminated)
    {
        string text = GetBashText(item);
        if (IsExactBytes(item)) return SplitBytes(text, out unterminated);
        unterminated = false;
        return text.Split('\n');
    }

    /// <summary>
    /// The lines of a byte-stream text: a final <c>\n</c> ends the last line (it does not start an empty one),
    /// every earlier <c>\n</c> ends a line, so <c>"a\n\n"</c> is <c>a</c> and <c>""</c>. No bytes is no line
    /// (<c>printf ''</c>). <paramref name="unterminated"/> = the bytes do not end in <c>\n</c>.
    /// </summary>
    public static string[] SplitBytes(string bytes, out bool unterminated)
    {
        unterminated = bytes.Length == 0 || bytes[^1] != '\n';
        if (bytes.Length == 0) return Array.Empty<string>();
        return (unterminated ? bytes : bytes[..^1]).Split('\n');
    }

    /// <summary>
    /// The record a passed-through FILTER may emit when the command always terminates its
    /// last line (grep, sort, uniq, shuf …): the original object, unless it carries the
    /// missing-newline flag, in which case a fresh terminated text record — the stale flag
    /// would glue it to whatever follows (<c>printf 'b\na' | sort</c> must end <c>b\n</c>).
    /// </summary>
    public static object PassTerminated(object item)
        => IsUnterminated(item) ? NewBashObject(GetBashText(item)) : item;

    /// <summary>
    /// Fresh text records for an exact byte slice (<c>head -c</c> / <c>tail -c</c>): one record
    /// per line, every line terminated except the last when the slice does not end in
    /// <c>\n</c> — so the rendered bytes are exactly the slice.
    /// </summary>
    public static IEnumerable<object> ByteSliceRecords(string slice)
    {
        if (slice.Length == 0) yield break;
        bool endsNl = slice[^1] == '\n';
        var lines = (endsNl ? slice[..^1] : slice).Split('\n');
        for (int i = 0; i < lines.Length; i++)
            yield return TextRecord(lines[i], unterminated: !endsNl && i == lines.Length - 1);
    }

    /// <summary>
    /// The exact byte-stream text of a record sequence: the concatenated <see cref="RecordBytes"/> of its
    /// records. What a byte-oriented consumer (<c>head -c</c>, <c>tail -c</c>) must slice.
    /// </summary>
    public static string RecordStreamText(IEnumerable<object> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            sb.Append(GetBashText(item));
            if (!IsExactBytes(item)) sb.Append('\n'); // RecordBytes, without the per-record copy
        }
        return sb.ToString();
    }

    public static string GetBashText(object? inputObject)
    {
        if (inputObject is null)
        {
            return string.Empty;
        }
        if (inputObject is string s)
        {
            return s;
        }

        var pso = inputObject as PSObject ?? PSObject.AsPSObject(inputObject);
        var prop = pso.Properties["BashText"];
        if (prop != null)
        {
            return prop.Value?.ToString() ?? string.Empty;
        }

        return StringifyForeign(pso);
    }

    /// <summary>
    /// Stringifies a pipeline object that carries no <c>BashText</c> — i.e. one
    /// a FOREIGN producer fanned out (<c>Get-ChildItem</c>, <c>Invoke-SqlCmd</c>,
    /// any unmapped PowerShell command).
    ///
    /// <see cref="PSObject.ToString()"/> runs PowerShell's extended-type-system
    /// string-conversion machinery, which cost ~385 B per call on a wrapped
    /// <see cref="FileInfo"/> while the wrapped object's OWN
    /// <c>ToString()</c> cost ~1 B for the identical bytes. On a fan-out that is
    /// once per LINE, so it dominated the consumer's per-item allocation (S4 of
    /// the fan-out epic; the BashText probe above is only ~41 B).
    ///
    /// The base object's <c>ToString()</c> is byte-identical to the ETS result
    /// EXCEPT for three shapes, which therefore keep the ETS path:
    /// <list type="bullet">
    /// <item>an EMPTY base (<see cref="PSCustomObject"/>) — ETS renders the
    /// property bag as <c>@{a=1; b=2}</c>, the base renders nothing;</item>
    /// <item>an ENUMERABLE base — ETS unravels it to its space-joined elements
    /// (this is why <c>"$array"</c> prints <c>1 2 3</c>), the base renders
    /// <c>System.Object[]</c>;</item>
    /// <item>an instance- or type-table-defined <c>ToString</c> override
    /// (<c>Add-Member ToString</c>, <c>Set-BashDisplayProperty</c>, a
    /// types.ps1xml <c>ScriptMethod</c>/<c>CodeMethod</c>) — the whole point of
    /// which is to replace the base's rendering.</item>
    /// </list>
    /// The override probe is what stops this from being a semantic change; it
    /// costs ~105 B, so the fast path is a real ~3/4 cut rather than a total
    /// one. Correctness over the last quarter: dropping a typed object's chosen
    /// rendering to save an allocation is the trade this slice must not make.
    /// </summary>
    private static string StringifyForeign(PSObject pso)
    {
        object? baseObject = pso.ImmediateBaseObject;

        if (baseObject is null || baseObject is PSCustomObject)
        {
            return pso.ToString();
        }
        if (baseObject is not string && baseObject is System.Collections.IEnumerable)
        {
            return pso.ToString();
        }
        if (pso.Methods["ToString"] is PSScriptMethod or PSCodeMethod)
        {
            return pso.ToString();
        }

        return baseObject.ToString() ?? string.Empty;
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

    /// <summary>
    /// Result of a <see cref="RunChildProcess(string, IReadOnlyList{string}?, System.TimeSpan?)"/>
    /// call: the child's captured stdout/stderr, its exit code, whether the wait
    /// budget elapsed, and whether either captured stream was truncated at the
    /// configured memory ceiling.
    /// </summary>
    public readonly record struct ChildProcessResult(
        int ExitCode,
        string Stdout,
        string Stderr,
        bool TimedOut,
        bool StdoutTruncated = false,
        bool StderrTruncated = false);

    /// <summary>
    /// Safe child-process spawn for cmdlets that shell out to native tools. The
    /// host runspace is single-threaded: a child that hangs (or fills a pipe
    /// buffer while only one stream is drained) blocks the runspace forever,
    /// wedging the host and poisoning every later invocation. This helper enforces
    /// the spawn contract that prevents that:
    /// <list type="bullet">
    /// <item>both stdout and stderr are drained <b>concurrently</b> (no
    /// pipe-buffer deadlock);</item>
    /// <item>the wait is <b>bounded</b> by <paramref name="timeout"/> (default
    /// <c>PSBASH_TIMEOUT</c>s, else 120s);</item>
    /// <item>on timeout the <b>entire process tree</b> is killed so no descendant
    /// lingers, and the call returns with <see cref="ChildProcessResult.TimedOut"/>
    /// = <see langword="true"/> and exit code 124.</item>
    /// </list>
    /// AOT-safe: only <see cref="System.Diagnostics.Process"/> and stream reads,
    /// no <see cref="ScriptBlock"/> / reflection.
    /// </summary>
    public static ChildProcessResult RunChildProcess(
        string fileName, IReadOnlyList<string>? arguments = null, System.TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (arguments is not null)
            foreach (var a in arguments)
                psi.ArgumentList.Add(a);
        return RunChildProcess(psi, timeout);
    }

    /// <summary>
    /// <see cref="RunChildProcess(string, IReadOnlyList{string}?, System.TimeSpan?)"/>
    /// overload taking a caller-prepared <see cref="ProcessStartInfo"/> (for env
    /// vars, working directory, etc.). The redirection + no-shell invariants the
    /// spawn contract requires are forced on regardless of how the caller built it.
    /// </summary>
    public static ChildProcessResult RunChildProcess(ProcessStartInfo startInfo, System.TimeSpan? timeout = null, string? stdinText = null)
        => RunChildProcess(startInfo, timeout, stdinText, CancellationToken.None);

    /// <summary>
    /// No time budget: the wait for USER work (awk <c>system()</c>, sed <c>e</c>, rg, psgit, psav) - a build, a clone or a
    /// transcode may run for hours, and bash never kills a command for taking long. Such a call passes the cmdlet's
    /// <c>StopProcessing</c> token, which is what ends it (Ctrl+C kills the tree). A metadata probe keeps the default budget.
    /// </summary>
    public static readonly System.TimeSpan NoTimeLimit = System.Threading.Timeout.InfiniteTimeSpan;

    /// <summary>
    /// <see cref="RunChildProcess(ProcessStartInfo, System.TimeSpan?, string?)"/> that also ends - the tree killed, exit
    /// status 130 - when <paramref name="stop"/> is cancelled (the cmdlet's <c>StopProcessing</c>). Pass
    /// <see cref="NoTimeLimit"/> for user work.
    /// </summary>
    /// <param name="mode">
    /// <see cref="ChildStdioMode.Merged"/> when the caller's stderr is merged into its stdout (<see cref="StderrMerge.JoinsStdout"/>):
    /// the child gets one pipe for both, and the result's <see cref="ChildProcessResult.Stdout"/> holds both in write order.
    /// </param>
    public static ChildProcessResult RunChildProcess(ProcessStartInfo startInfo, System.TimeSpan? timeout, string? stdinText, CancellationToken stop,
        ChildStdioMode mode = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        var budget = timeout ?? GetChildProcessTimeout();

        // A buffered capture never inherits a live stdin a child could block reading.
        using var proc = SpawnRedirected(startInfo, mode with { InheritStdin = false });

        // Hand the child an EOF-closed stdin so it never hangs waiting for input; `stdinText` (a piped-in
        // program or data for a nested `bash -c`) is written first. Written on a worker so a child that
        // never reads cannot block us on a full pipe.
        if (!string.IsNullOrEmpty(stdinText))
        {
            var writer = proc.StandardInput!;
            _ = Task.Run(() =>
            {
                try { writer.Write(stdinText); writer.Flush(); } catch { /* child closed its stdin early */ }
                try { writer.Close(); } catch { }
            });
        }
        else
            try { proc.StandardInput?.Close(); } catch { /* child may not have opened it */ }

        return WaitBuffered(proc, budget, stop);
    }

    /// <summary>
    /// A STREAMING child: its stdout/stderr arrive while it runs (the caller's pipeline thread pumps them, see
    /// <see cref="StreamingChildProcess"/>), its stdin stays open for the caller to feed when
    /// <paramref name="keepStdinOpen"/>, and there is NO time budget — the caller kills the tree on
    /// <c>StopProcessing</c>. For a nested shell (<c>bash script.sh</c>, <c>sh -c make</c>) that must show progress and
    /// may run for hours, which <see cref="RunChildProcess(ProcessStartInfo, System.TimeSpan?, string?, ChildStdioMode)"/> (collect,
    /// then return at exit or kill at the budget) cannot do.
    /// </summary>
    /// <param name="startInfo">The program, its arguments, environment and directory.</param>
    /// <param name="keepStdinOpen">Leave the stdin pipe open for <see cref="StreamingChildProcess.WriteStdin"/>.</param>
    /// <param name="mode">
    /// <see cref="ChildStdioMode.MergeStderr"/>: one pipe for the child's stdout and stderr (the caller's stderr is merged
    /// into its stdout, <see cref="StderrMerge.JoinsStdout"/>). <see cref="ChildStdioMode.InheritStdin"/>: the child reads
    /// the process stdin, as a native program run by PowerShell does.
    /// </param>
    /// <param name="form">How the output becomes records (<see cref="ChildOutputForm"/>).</param>
    public static StreamingChildProcess StartChildProcessStreaming(ProcessStartInfo startInfo, bool keepStdinOpen, ChildStdioMode mode = default,
        ChildOutputForm form = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        return new StreamingChildProcess(SpawnRedirected(startInfo, mode), keepStdinOpen, form);
    }

    /// <summary>
    /// The spawn both child helpers share: exported variables applied, stdout/stderr redirected (output
    /// decoded byte-faithfully) — through ONE pipe when <paramref name="mode"/> merges them — stdin a pipe unless
    /// inherited, and no shell. <see cref="ChildStdio.Start"/> does the spawn; it reads no process folder, so a script
    /// that deleted its own still starts programs, and nothing moves the process to another one for it.
    /// </summary>
    private static SpawnedChild SpawnRedirected(ProcessStartInfo startInfo, ChildStdioMode mode)
    {
        // Bash variables the script exported must reach the child — `export
        // PATH=…` / `export NODE_ENV=…` are the whole point of export. While the
        // store IS the process environment this is a no-op (the child inherits);
        // it is called unconditionally so that moving the store off the process
        // environment is a one-method change rather than an audit of every spawn
        // site. See BashVariableStore.ApplyTo.
        BashVariableStore.ApplyTo(startInfo);

        // Decode the child's output byte-faithfully: valid UTF-8 normally, every invalid byte as an
        // escaped-byte marker (RawBytes), so a native tool's binary output survives the string pipeline.
        // Stdin is a pipe (closed at once by the buffered helper) unless the mode inherits it: a non-interactive
        // capture must never inherit a live stdin that a child could block reading (e.g. ps-bash's no-args REPL,
        // or `sort`/`cat` with no file operand).
        return ChildStdio.Start(startInfo, mode);
    }

    /// <summary>After a tree kill every writer is dead, so the pipes reach EOF at once; this only covers the readers' last chunk.</summary>
    private static readonly System.TimeSpan DrainAfterKill = System.TimeSpan.FromSeconds(2);

    /// <summary>After a normal exit, how long the pipes may stay open (a backgrounded grandchild holding them) before the capture is returned without them.</summary>
    private static readonly System.TimeSpan DrainAfterExit = System.TimeSpan.FromSeconds(5);

    private static ChildProcessResult WaitBuffered(SpawnedChild child, System.TimeSpan budget, CancellationToken stop)
    {
        // Drain BOTH streams concurrently (one, when stderr is merged into stdout). Each drain keeps reading after
        // the capture cap and discards excess text, so a noisy child cannot exhaust memory or block on a full pipe.
        var captureLimit = GetChildCaptureLimitChars();
        var stdoutCapture = new BoundedTextCapture(captureLimit);
        var stderrCapture = new BoundedTextCapture(captureLimit);
        var stdoutDrain = StreamDrain.Start(child.StandardOutput, stdoutCapture);
        var stderrDrain = child.StandardError is { } err ? StreamDrain.Start(err, stderrCapture) : null;

        int waitMs = budget <= System.TimeSpan.Zero
            ? System.Threading.Timeout.Infinite
            : (int)System.Math.Min(budget.TotalMilliseconds, int.MaxValue);

        // The wait is on the process alone (never on a pipe), on this thread, woken by the exit or by `stop`.
        if (!child.WaitForExit(waitMs, stop))
        {
            // Budget elapsed or stop requested: end the WHOLE tree (Job Object / process group - a grandchild whose
            // parent already exited is in it too), then take what the readers still deliver. The drains are bounded
            // and then abandoned: nothing here waits for a pipe to close.
            child.KillTree();
            child.WaitForExit(2_000);
            StreamDrain.JoinAll(DrainAfterKill, stdoutDrain, stderrDrain);
            return new ChildProcessResult(
                stop.IsCancellationRequested ? 130 : 124,
                stdoutCapture.Text,
                stderrCapture.Text,
                TimedOut: true,
                StdoutTruncated: stdoutCapture.Truncated,
                StderrTruncated: stderrCapture.Truncated);
        }

        // The child exited on its own. Its pipes close with it unless something it left running still holds them;
        // that gets a bounded grace, shared by both streams.
        StreamDrain.JoinAll(DrainAfterExit, stdoutDrain, stderrDrain);
        return new ChildProcessResult(
            child.ExitCode,
            stdoutCapture.Text,
            stderrCapture.Text,
            TimedOut: false,
            StdoutTruncated: stdoutCapture.Truncated,
            StderrTruncated: stderrCapture.Truncated);
    }

    private static System.TimeSpan GetChildProcessTimeout()
    {
        var env = Environment.GetEnvironmentVariable("PSBASH_TIMEOUT");
        if (env is not null && int.TryParse(env, out var seconds) && seconds > 0)
            return System.TimeSpan.FromSeconds(seconds);
        return System.TimeSpan.FromSeconds(120);
    }

    private static int GetChildCaptureLimitChars()
    {
        var env = Environment.GetEnvironmentVariable("PSBASH_CHILD_CAPTURE_MAX_CHARS");
        if (env is not null && int.TryParse(env, out var chars) && chars > 0)
            return Math.Max(chars, 1024);
        return 16 * 1024 * 1024;
    }

    private sealed class BoundedTextCapture
    {
        private readonly int _maxChars;
        private readonly object _gate = new();
        private readonly StringBuilder _text = new();

        public BoundedTextCapture(int maxChars)
        {
            _maxChars = maxChars;
        }

        private bool _truncated;

        public bool Truncated
        {
            get
            {
                lock (_gate) return _truncated;
            }
        }

        public string Text
        {
            get
            {
                lock (_gate) return _text.ToString();
            }
        }

        public void Append(char[] buffer, int length)
        {
            if (length <= 0) return;

            lock (_gate)
            {
                var remaining = _maxChars - _text.Length;
                if (remaining <= 0)
                {
                    _truncated = true;
                    return;
                }

                var toAppend = Math.Min(length, remaining);
                _text.Append(buffer, 0, toAppend);
                if (toAppend < length)
                {
                    _truncated = true;
                }
            }
        }
    }

    /// <summary>
    /// A background reader of one child stream. It is only ever JOINED WITH A BOUND and then left behind: a reader
    /// blocked on a pipe that some surviving process still holds ends when that process does, on its own thread.
    /// </summary>
    private sealed class StreamDrain
    {
        private readonly Thread _thread;

        private StreamDrain(Thread thread)
        {
            _thread = thread;
        }

        public static StreamDrain Start(TextReader reader, BoundedTextCapture capture)
        {
            var thread = new Thread(() =>
            {
                var buffer = new char[4096];
                try
                {
                    int read;
                    while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        capture.Append(buffer, read);
                    }
                }
                catch
                {
                    // Process teardown races can close redirected streams while
                    // drains are exiting. Partial output is still useful.
                }
            })
            {
                IsBackground = true,
                Name = "ps-bash child stream drain",
            };
            thread.Start();
            return new StreamDrain(thread);
        }

        /// <summary>Wait for the readers to reach EOF, <paramref name="total"/> at most for all of them together.</summary>
        public static void JoinAll(System.TimeSpan total, params StreamDrain?[] drains)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            foreach (var drain in drains)
            {
                if (drain is null) continue;
                var left = total - deadline.Elapsed;
                if (left <= System.TimeSpan.Zero || !drain._thread.Join(left)) return;
            }
        }
    }
}
