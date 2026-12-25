using System.Globalization;
using System.IO;
using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet for the bash <c>test</c> / <c>[</c> builtin. <b>There are no options</b>: every
/// word is part of the expression, dash-leading or not, so the expression is evaluated by
/// <see cref="BashTestExpr"/> (a port of bash's argument-count driven <c>test.c</c>), never by the
/// getopt-style scanner the other migrated commands share. <c>test</c> is on
/// <c>PsEmitter.OrderedArgCommands</c>, so the transpiler single-quotes every dash word and the
/// expression reaches <see cref="Arguments"/> verbatim and in order.
///
/// <para>Exit status: 0 = true, 1 = false, 2 = syntax error (<c>test: x: integer expression
/// expected</c>, <c>too many arguments</c>, <c>argument expected</c>, ...). Nothing is written to
/// stdout. There is no <c>--help</c> / <c>--version</c>: <c>test --help</c> is the one-word
/// expression "--help" (true).</para>
///
/// <para><b>Direct PowerShell calls:</b> the single-letter operators <c>-e -d -w -a -o</c>
/// prefix-collide with common parameters / <c>-Arguments</c>, so they are declared as decoy
/// <see cref="SwitchParameter"/>s and re-injected at the head of the expression. Decoys lose their
/// position (a transpiled <c>test</c> never binds them), so quote them
/// (<c>Invoke-BashTest '-e' $p '-a' ...</c>) when order matters.</para>
///
/// <para><b>Bracket form:</b> invoked as <c>[</c> (alias) the final word must be <c>]</c> and is
/// removed; its absence is <c>[: missing `]'</c>, exit 2. As <c>test</c> a trailing <c>]</c> is an
/// ordinary word.</para>
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashTest")]
[OutputType(typeof(bool))]
public sealed class InvokeBashTestCommand : BashCmdlet
{
    // Decoy switches: catch the bare bash operators before the binder maps
    // them to a common parameter. The IsPresent flag is what we re-inject.

    /// <summary>Catches bare <c>-e</c> (file-exists). Prefix-collides with
    /// <c>-ErrorAction</c> / <c>-ErrorVariable</c>.</summary>
    [Parameter]
    public SwitchParameter E { get; set; }

    /// <summary>Catches bare <c>-d</c> (is-directory). Prefix-collides with
    /// <c>-Debug</c>.</summary>
    [Parameter]
    public SwitchParameter D { get; set; }

    /// <summary>Catches bare <c>-w</c> (is-writable). Prefix-collides with
    /// <c>-WarningAction</c> / <c>-WarningVariable</c>.</summary>
    [Parameter]
    public SwitchParameter W { get; set; }

    /// <summary>Catches bare <c>-a</c> (logical AND between predicates).
    /// Prefix-matches the cmdlet's own <c>-Arguments</c> parameter.</summary>
    [Parameter]
    public SwitchParameter A { get; set; }

    /// <summary>Catches bare <c>-o</c> (logical OR between predicates).
    /// Prefix-collides with <c>-OutVariable</c> / <c>-OutBuffer</c>.</summary>
    [Parameter]
    public SwitchParameter O { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    protected override void ProcessRecord()
    {
        var raw = Arguments ?? Array.Empty<string>();
        FileSystemHelpers.SetLastExitCode(this, 0);

        // Re-inject decoy switches the binder consumed (direct PowerShell calls only).
        var operands = RebuildWithDecoys(raw);

        string name = IsBracketInvocation() ? "[" : "test";
        if (name == "[")
        {
            if (operands.Count == 0 || operands[^1] != "]")
            {
                FileSystemHelpers.WriteBashError(this, ShellDiagnostic.Prefix(SessionState) + "[: missing `]'");
                FileSystemHelpers.SetLastExitCode(this, 2);
                return;
            }
            operands.RemoveAt(operands.Count - 1);
        }

        bool result;
        try
        {
            result = BashTestExpr.Eval(operands.ToArray(), Unary, FileBinary);
        }
        catch (TestSyntaxException ex)
        {
            FileSystemHelpers.WriteBashError(this, ShellDiagnostic.Prefix(SessionState) + $"{name}: {ex.Message}");
            FileSystemHelpers.SetLastExitCode(this, 2);
            return;
        }

        // bash `test` / `[` is SILENT — the result is the EXIT CODE only, never stdout.
        FileSystemHelpers.SetLastExitCode(this, result ? 0 : 1);
    }

    /// <summary>
    /// A decoy switch swallowed its token, so the bound parameters no longer say WHERE it stood;
    /// <c>test</c>'s grammar is positional (<c>-z '' -a -n x</c>), so re-read the command's own
    /// AST from the invocation line and put each decoy back in place. Falls back to the head of
    /// the expression when the line cannot be mapped one-to-one onto <paramref name="raw"/>.
    /// </summary>
    private List<string> RebuildWithDecoys(string[] raw)
    {
        var decoys = new List<string>(5);
        if (E.IsPresent) decoys.Add("-e");
        if (D.IsPresent) decoys.Add("-d");
        if (W.IsPresent) decoys.Add("-w");
        if (A.IsPresent) decoys.Add("-a");
        if (O.IsPresent) decoys.Add("-o");

        var result = new List<string>(raw.Length + decoys.Count);
        if (decoys.Count == 0) { result.AddRange(raw); return result; }

        try
        {
            var line = MyInvocation?.Line ?? string.Empty;
            var ast = System.Management.Automation.Language.Parser.ParseInput(line, out _, out _);
            int off = MyInvocation?.OffsetInLine ?? 0;
            var cmd = ast.Find(n => n is System.Management.Automation.Language.CommandAst c
                                    && c.Extent.StartColumnNumber - 1 == off, true) as System.Management.Automation.Language.CommandAst
                      ?? ast.Find(n => n is System.Management.Automation.Language.CommandAst, true) as System.Management.Automation.Language.CommandAst;
            if (cmd is not null)
            {
                int next = 0, placed = 0;
                var rebuilt = new List<string>(raw.Length + decoys.Count);
                for (int i = 1; i < cmd.CommandElements.Count; i++)
                {
                    var el = cmd.CommandElements[i];
                    if (el is System.Management.Automation.Language.CommandParameterAst p && p.Argument is null
                        && p.ParameterName.Length == 1 && "edwao".IndexOf(char.ToLowerInvariant(p.ParameterName[0])) >= 0
                        && decoys.Contains("-" + char.ToLowerInvariant(p.ParameterName[0])))
                    {
                        rebuilt.Add("-" + char.ToLowerInvariant(p.ParameterName[0]));
                        placed++;
                    }
                    else if (next < raw.Length) rebuilt.Add(raw[next++]);
                    else { rebuilt = null!; break; }
                }
                if (rebuilt is not null && next == raw.Length && placed == decoys.Count) return rebuilt;
            }
        }
        catch { /* fall through to the head-injection fallback */ }

        result.AddRange(decoys);
        result.AddRange(raw);
        return result;
    }

    /// <summary>
    /// True when invoked as <c>[</c>. InvocationName is the alias as typed, but the call operator
    /// (<c>&amp; '[' ...</c>) can surface the resolved cmdlet name instead, so the text at the
    /// command's own offset in the invocation line is the second signal.
    /// </summary>
    private bool IsBracketInvocation()
    {
        if (MyInvocation?.InvocationName == "[") return true;
        var line = MyInvocation?.Line ?? string.Empty;
        int off = Math.Clamp(MyInvocation?.OffsetInLine ?? 0, 0, line.Length);
        var rest = line.AsSpan(off).TrimStart();
        if (rest.StartsWith("&")) rest = rest.Slice(1).TrimStart();
        if (rest.Length > 0 && (rest[0] == '\'' || rest[0] == '"')) rest = rest.Slice(1);
        return rest.Length > 0 && rest[0] == '[' && (rest.Length == 1 || rest[1] is ' ' or '\'' or '"' or '\t');
    }

    // ---- predicates (everything BashTestExpr does not decide itself) ------------------------

    private string Resolve(string raw)
    {
        try { return FileSystemHelpers.ProviderPath(this, raw); }
        catch (Exception ex) when (ex is not PsBash.Core.NoTempFolderException) { return raw; } // never a /tmp of the drive
    }

    private static bool IsLink(string path)
    {
        try
        {
            FileSystemInfo fi = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return fi.Exists && (fi.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }

    private static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    /// <summary>
    /// A nameref answers for the variable it names, to the end of its chain (`declare -n r; r=$v; [[ -v r ]]` tests
    /// $v's variable; `[[ -v r[1] ]]` its element). One with no target names nothing, so it is unset.
    /// </summary>
    private static string ThroughNameref(string operand)
    {
        int open = operand.IndexOf('[');
        string name = open > 0 ? operand[..open] : operand;
        if (BashShellState.NamerefTarget(name) is not { Length: > 0 }) return operand;
        string target = BashShellState.ResolveNameref(name);
        if (open < 0) return target;
        return target.Contains('[') ? operand : target + operand[open..];
    }

    /// <summary>`[[ -v name ]]`, `-v arr[i]`, `-v map[key]`: is the variable (or that element) set?</summary>
    private bool VariableIsSet(string operand)
    {
        operand = ThroughNameref(operand);
        int open = operand.IndexOf('[');
        if (open > 0 && operand.EndsWith(']'))
        {
            string name = operand[..open], sub = operand[(open + 1)..^1];
            object? holder = BashVariableLookup.ArrayHolder(SessionState, name);
            var vars = BashArrayElement.ReadOnly(SessionState);
            // An indexed subscript is an expression, for every kind of holder; one that is not is bash's expansion error.
            bool TryIndex(int count, out long index)
            {
                try { index = BashArrayElement.Index(sub, count, vars); return true; }
                catch (BashArith.BashArithException ex) { BashArrayElement.FailSubscript(this, sub, ex); index = 0; return false; }
            }
            // A sparse indexed array (`unset 'a[1]'` made it one) is a dictionary too, keyed by position: not by a word.
            if (holder is BashSparseArray sparse)
            {
                if (sub is "@" or "*") return sparse.Count > 0;
                return TryIndex(0, out long at) && sparse.Contains(at);   // Contains resolves a negative one from the end
            }
            if (holder is System.Collections.IDictionary dict)
            {
                if (sub is "@" or "*") return dict.Count > 0;
                // `-v 'assoc["k"]'` / `-v 'assoc[$key]'`: the subscript is still a word (BashArrayElement's one key rule).
                string? word = BashArrayElement.ExpandSubscript(InvokeCommand, sub, out bool expanded);
                return word is not null && dict.Contains(BashArrayElement.AssocKey(word, expanded, vars.ReadRaw));
            }
            var list = holder as System.Collections.IList;
            bool scalarSet = list is null && BashVariableStore.Get(name) is not null;
            if (sub is "@" or "*") return list is not null ? list.Count > 0 : scalarSet;
            // An indexed subscript is an expression, also for a scalar (element 0) or an unset name: a variable holding one
            // is evaluated (`i='0+2'; [[ -v a[i] ]]` is index 2), and one that is not an expression is bash's expansion error.
            int count = list?.Count ?? (scalarSet ? 1 : 0);
            return TryIndex(count, out long idx) && idx >= 0 && idx < count;
        }
        if (BashVariableStore.Get(operand) is not null) return true;
        // Shell variables computed on read (PsBuild.TryMapSpecialVar), never stored: always set in bash.
        if (operand is "SHELLOPTS" or "BASHOPTS") return true;
        // An array or associative array is set when it has elements (`a=(x); [[ -v a ]]`).
        object? whole = BashVariableLookup.ArrayHolder(SessionState, operand);
        return whole is System.Collections.IDictionary d2 ? d2.Count > 0 : whole is System.Collections.IList l2 && l2.Count > 0;
    }

    /// <summary>`test -o NAME`: true when the `set -o` option the shell models is on (an unknown or unmodelled name is false).</summary>
    private bool ShellOptionIsOn(string name)
    {
        string? flag = name switch
        {
            "nounset" => "__BashNounset", "pipefail" => "__BashPipefail", "noclobber" => "__BashNoclobber",
            "errexit" => "__BashErrexit", "xtrace" => "__BashXtrace", "noglob" => "__BashNoglob", "errtrace" => "__BashErrtrace", "verbose" => "__BashVerbose", _ => null,
        };
        if (flag is null) return InvokeBashShoptCommand.SetOptionOn(name); // braceexpand, emacs, vi, ...
        object? v = SessionState.PSVariable.GetValue(flag);
        if (v is PSObject wrapped) v = wrapped.BaseObject;
        return v is bool b && b;
    }

    private bool Unary(string op, string operand)
    {
        char c = op[1];
        if (c == 'v') return VariableIsSet(operand);
        if (c == 'o') return ShellOptionIsOn(operand);
        if (c == 'R') return false; // namerefs are not modelled
        if (c == 't')
        {
            return int.TryParse(operand, out int fd) && fd switch
            {
                0 => !Console.IsInputRedirected,
                1 => !Console.IsOutputRedirected,
                2 => !Console.IsErrorRedirected,
                _ => false,
            };
        }

        // A device name is never looked up in the filesystem (DevicePath): the null/zero/full/random/tty devices are
        // character devices that exist; a stream name exists while that descriptor is open (0-2 always are).
        var device = PsBash.Core.DevicePath.Classify(operand, out int deviceFd);
        if (device != PsBash.Core.DeviceKind.None)
        {
            bool open = device != PsBash.Core.DeviceKind.Fd || BashFdTable.Current.IsOpen(deviceFd);
            return c switch
            {
                'a' or 'e' or 'r' or 'w' => open,
                'c' => !PsBash.Core.DevicePath.IsStream(device),
                _ => false,
            };
        }

        string p = Resolve(operand);
        switch (c)
        {
            case 'a':
            case 'e': return Exists(p);
            case 'f': return File.Exists(p);
            case 'd': return Directory.Exists(p);
            case 'r':
                if (Directory.Exists(p)) return true;
                try { using var s = BashFileSystem.OpenRead(p); return true; }
                catch { return false; }
            case 'w':
                // Never OpenWrite: that CREATES a missing file. Writable = exists and not read-only.
                if (Directory.Exists(p)) return true;
                try { return File.Exists(p) && (File.GetAttributes(p) & FileAttributes.ReadOnly) == 0; }
                catch { return false; }
            case 'x':
                // Windows has no exec bit: an existing file is taken as executable (historic parity).
                if (Directory.Exists(p)) return true;
                return PsBash.Core.ExecutableLookup.IsExecutableFile(p);
            case 's':
                if (Directory.Exists(p)) return true;
                try { return File.Exists(p) && new FileInfo(p).Length > 0; }
                catch { return false; }
            case 'h':
            case 'L': return IsLink(p);
            case 'O':
            case 'G': return Exists(p);
            case 'g':
            case 'u':
            case 'k':
                if (OperatingSystem.IsWindows() || !Exists(p)) return false;
                try
                {
                    var m = File.GetUnixFileMode(p);
                    return c == 'g' ? (m & UnixFileMode.SetGroup) != 0
                         : c == 'u' ? (m & UnixFileMode.SetUser) != 0
                         : (m & UnixFileMode.StickyBit) != 0;
                }
                catch { return false; }
            default: return false; // -b -c -p -S -N: no block/char/fifo/socket files here
        }
    }

    private bool FileBinary(string op, string l, string r)
    {
        string a = Resolve(l), b = Resolve(r);
        switch (op)
        {
            case "-ef":
                try { return Exists(a) && Exists(b) && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            default:
                bool ea = Exists(a), eb = Exists(b);
                if (op == "-nt") return ea && (!eb || Mtime(a) > Mtime(b));
                return eb && (!ea || Mtime(a) < Mtime(b)); // -ot
        }
    }

    private static DateTime Mtime(string p)
        => Directory.Exists(p) ? Directory.GetLastWriteTimeUtc(p) : File.GetLastWriteTimeUtc(p);
}