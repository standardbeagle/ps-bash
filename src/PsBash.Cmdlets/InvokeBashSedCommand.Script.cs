using System.Text;
using System.Text.RegularExpressions;
using PsBash.Cmdlets.Args;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// A sed script as text into commands: cut into single commands, each parsed, then linked (blocks, branches). Static
/// and without the cmdlet, so the fused lane builds the same program. <see cref="SedEngine"/> runs it.
/// </summary>
public sealed partial class InvokeBashSedCommand
{
    // ── sed command model ────────────────────────────────────────────────────

    internal sealed class SedCommand
    {
        public char Type;
        public SedAddress? Address;
        public bool Negate;            // addr!cmd
        public Regex? Regex;           // s
        public string? Replacement;    // s
        public bool Global;            // s
        public int Nth;                // s — Nth-occurrence flag (0 = unset)
        public bool PrintOnSub;        // s///p
        public int ExitCode;           // q / Q
        public string? Text;           // a / i / c
        public string? Source;         // y
        public string? Dest;           // y

        // ---- commands beyond the original set (blocks, branches, hold space, files, e, l, --debug) ----
        public string? Label;          // ':' name; b/t/T target label (null = end of script)
        public int Jump = -1;          // '{' -> index of its '}'; b/t/T -> index of the target (Count = end of script)
        public int IntArg = -1;        // l / q / Q operand as typed (-1 = none)
        public string? FileName;       // r R w W; s///w
        public string? Command;        // e
        public string? SrcRegex;       // s: the regex as typed (--debug prints it)
        public string? SrcReplacement; // s: the replacement as typed (--debug prints it)
        public bool IgnoreCase, Multiline, Eval; // s flags I/i, M/m, e
        public bool Bytes;             // s: the regex names a lone byte (\xce), so it matches the pattern space's bytes
        public int EndPos;             // where this command ended in its expression (diagnostics)
        public SedScript? Script;      // the -e expression / -f file it came from (diagnostics)
        public string? EmptyRegexError; // it holds the empty regex: GNU's message when no regex was used before it ran
    }

    /// <summary>
    /// A sed regex <c>\xHH</c> of 0x80 or more is ONE BYTE (GNU: <c>s/\xce//g</c> removes the first byte of each
    /// <c>μ</c>, CE BC). When a regex has one, it is rewritten for byte matching and true is returned: each such escape
    /// becomes its escaped-byte marker and every other non-ASCII character its bytes' markers
    /// (<see cref="RawBytes.ToByteChars"/>), and the command then runs on the pattern space's bytes. An escaped
    /// backslash (<c>\\xce</c>) is not an escape.
    /// </summary>
    internal static bool TryRewriteByteEscapes(ref string pattern)
    {
        if (pattern.IndexOf("\\x", StringComparison.Ordinal) < 0) return false;
        var sb = new StringBuilder(pattern.Length);
        bool any = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                if (pattern[i + 1] == 'x' && i + 3 < pattern.Length
                    && byte.TryParse(pattern.AsSpan(i + 2, 2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out byte b)
                    && b >= 0x80)
                {
                    sb.Append(RawBytes.ToMarker(b));
                    any = true;
                    i += 3;
                    continue;
                }
                sb.Append(c).Append(pattern[i + 1]);
                i++;
                continue;
            }
            sb.Append(c);
        }
        if (!any) return false;
        pattern = RawBytes.ToByteChars(sb.ToString());
        return true;
    }

    /// <summary>
    /// Convert a GNU-sed replacement string into a .NET regex replacement string: <c>\1</c>-<c>\9</c> (and <c>\0</c>)
    /// are groups, <c>&amp;</c> the whole match, <c>\n</c> a newline, a character escape (<see cref="SedEscape"/>:
    /// <c>\t</c>, <c>\x26</c>, ...) the character itself (<c>\x26</c> is a literal <c>&amp;</c>), and a backslash before
    /// any other character is dropped. Every literal <c>$</c> becomes <c>$$</c> so .NET does not read it as a group.
    /// </summary>
    internal static string BuildReplacement(string sed)
    {
        var sb = new StringBuilder(sed.Length);
        void Literal(char ch)
        {
            if (ch == '$') sb.Append("$$"); else sb.Append(ch);
        }
        for (int i = 0; i < sed.Length; i++)
        {
            char c = sed[i];
            if (c == '\\' && i + 1 < sed.Length)
            {
                if (SedEscape.TryDecode(sed, i + 1, out char v, out int next))
                {
                    Literal(SedEscape.DataChar(v));
                    i = next - 1;
                    continue;
                }
                char n = sed[i + 1];
                if (n == 'n') sb.Append('\n');
                else if (n is >= '0' and <= '9') sb.Append("${").Append(n).Append('}');   // `\10` is group 1, then 0
                else Literal(n);                                                            // `\&` `\\` `\q`: the character
                i++;
                continue;
            }
            if (c == '&') { sb.Append("$0"); continue; }
            Literal(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Split one sed script expression into its individual commands. GNU sed
    /// accepts several commands in ONE expression separated by <c>;</c> or a
    /// newline (<c>sed 'N;s/\n/+/'</c>, <c>sed 'N;p'</c>). The old parser treated
    /// the whole expression as a single command and silently ignored everything
    /// after the first, so <c>N;s/\n/+/</c> never joined its lines.
    /// <para>
    /// The split is delimiter-aware: a <c>;</c> inside an <c>s###</c> /
    /// <c>y###</c> substitution (any delimiter), inside the text of an
    /// <c>a\</c>/<c>i\</c>/<c>c\</c> command, or inside an address regex
    /// (<c>/;/d</c>, <c>1,/;$/d</c>) is part of that command, not a separator.
    /// Text commands run to the end of the expression (a literal newline after
    /// the leading backslash is part of the text), so once one is seen the
    /// remainder is emitted whole.
    /// </para>
    /// </summary>
    internal static List<string> SplitSedCommands(string expression) => SplitSedCommands(expression, out _);

    /// <summary>
    /// <see cref="SplitSedCommands(string)"/> that also reports where each part ended in
    /// <paramref name="expression"/> (for GNU's "char N" in a diagnostic). Besides the original commands it
    /// separates the block braces (<c>{</c> and <c>}</c> are commands of their own, and a <c>}</c> also ends
    /// the command before it: <c>/x/{p;d}</c>), cuts <c>:label</c> / <c>b label</c> at <c>;</c>, takes
    /// <c>r R w W e</c> operands to the end of the line, ends a one-line <c>a/i/c</c> text at its first
    /// unescaped newline, drops <c>#</c> comments, and lets an <c>s</c> flag run end at <c>w FILE</c>'s newline.
    /// </summary>
    internal static List<string> SplitSedCommands(string expression, out List<int> ends)
    {
        var parts = new List<string>();
        var partEnds = new List<int>();
        ends = partEnds;
        int n = expression.Length;
        int start = 0;

        void Add(int s, int e)
        {
            var p = expression.Substring(s, e - s);
            if (p.Length == 0) return;
            parts.Add(p);
            partEnds.Add(e);
        }

        // Each iteration begins at a command position (`start`): skip the address prefix (if any), then
        // dispatch on the command character. The address may itself contain `;` / newline inside a `/re/`,
        // which <see cref="SkipSedAddress"/> consumes before any separator check.
        while (start < n)
        {
            while (start < n && expression[start] is ' ' or '\t' or ';' or '\n' or '\r') start++;
            if (start >= n) break;

            int cmdPos = SkipSedAddress(expression, start);
            if (cmdPos < 0)
            {
                // An unterminated address regex runs to the end of its line (GNU stops there and reports it).
                int nl = expression.IndexOf('\n', start);
                int stop = nl < 0 ? n : nl;
                Add(start, stop);
                start = stop;
                continue;
            }

            // Optional negation / spaces between the address and the command.
            while (cmdPos < n && (expression[cmdPos] == '!' || expression[cmdPos] == ' ' || expression[cmdPos] == '\t'))
                cmdPos++;

            if (cmdPos >= n)
            {
                Add(start, n);
                break;
            }

            char c = expression[cmdPos];
            int end;
            int next;

            switch (c)
            {
                case '{':
                case '}':
                    end = next = cmdPos + 1;
                    break;

                case '#':
                {
                    int nl = expression.IndexOf('\n', cmdPos);
                    start = nl < 0 ? n : nl + 1;
                    continue;
                }

                case 's':
                case 'y':
                {
                    // The same field scanner the parser reads the command with (brackets, `\DELIM`, newlines).
                    if (SedDelimited.ScanCommandFields(expression, cmdPos, out var f1, out var f2))
                        end = FindFlagsEnd(expression, f2.End, c == 's');
                    else if (cmdPos + 1 < n)
                        end = f1.Closed ? f2.End : f1.End;   // unterminated: the part runs to where the scan stopped
                    else
                        end = n;
                    next = end;
                    break;
                }

                case 'a':
                case 'i':
                case 'c':
                    // Text command: the text runs to the first newline that is not escaped by a backslash (a
                    // following `;` inside the text is literal, matching GNU). Only the `\`/newline/space/end
                    // form is the text form; a bare `c` is a complete command and `;` after it separates.
                    if (cmdPos + 1 >= n || expression[cmdPos + 1] is '\\' or '\n' or ' ')
                    {
                        int i = cmdPos + 1;
                        while (i < n && expression[i] != '\n')
                            i += expression[i] == '\\' ? 2 : 1;
                        end = Math.Min(i, n);
                        next = end;
                    }
                    else
                    {
                        end = next = FindCmdEnd(expression, cmdPos + 1);
                    }
                    break;

                case 'r':
                case 'R':
                case 'w':
                case 'W':
                case 'e':
                {
                    int nl = expression.IndexOf('\n', cmdPos);
                    end = next = nl < 0 ? n : nl;
                    break;
                }

                case ':':
                {
                    int i = cmdPos + 1;
                    while (i < n && expression[i] is ' ' or '\t') i++;
                    while (i < n && expression[i] is not (';' or '\n' or ' ' or '\t')) i++;
                    end = next = i;
                    break;
                }

                default:
                    end = next = FindCmdEnd(expression, cmdPos + 1);
                    break;
            }

            Add(start, end);
            start = next;
        }

        return parts;
    }

    /// <summary>
    /// End of a plain command that started before <paramref name="pos"/>: the next top-level <c>;</c>,
    /// newline or <c>}</c> (a command is closed by the brace that closes its block), else the end.
    /// </summary>
    private static int FindCmdEnd(string s, int pos)
    {
        for (int i = pos; i < s.Length; i++)
        {
            if (s[i] is ';' or '\n' or '}') return i;
        }
        return s.Length;
    }

    /// <summary>
    /// End of an <c>s</c>/<c>y</c> command whose delimited part ended at <paramref name="pos"/>: the flags run to
    /// the next <c>;</c>, newline or <c>}</c>, except that an <c>s</c> <c>w FILE</c> flag and a <c>#</c> comment after
    /// the flags take the whole line.
    /// </summary>
    private static int FindFlagsEnd(string s, int pos, bool isSubst)
    {
        for (int i = pos; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch is ';' or '\n' or '}') return i;
            if (isSubst && ch is 'w' or '#')
            {
                int nl = s.IndexOf('\n', i);
                return nl < 0 ? s.Length : nl;
            }
        }
        return s.Length;
    }

    /// <summary>
    /// From a command position, returns the index just past an address prefix, <paramref name="pos"/> when there is
    /// none, or -1 when an address regex is unterminated. Recognizes the same grammar as
    /// <see cref="ParseExpressionCore"/>, through the same reader (<see cref="SedScannedAddress.TryRead"/>). A <c>;</c> or newline inside a regex is consumed here,
    /// so the caller never mistakes it for a command separator.
    /// </summary>
    private static int SkipSedAddress(string s, int pos)
    {
        if (!SedScannedAddress.TryRead(s, pos, second: false, out var first)) return pos;
        if (first.Kind == SedAddressKind.Regex && !first.Regex.Closed) return -1;

        // Blanks may sit between the first address and its comma (`2 ,3p`), as in the parser.
        int comma = SkipBlanks(s, first.End);
        if (comma >= s.Length || s[comma] != ',') return first.End;
        int q = SkipBlanks(s, comma + 1);
        if (!SedScannedAddress.TryRead(s, q, second: true, out var last)) return q;
        return last.Kind == SedAddressKind.Regex && !last.Regex.Closed ? -1 : last.End;
    }

    private static int SkipBlanks(string s, int pos)
    {
        while (pos < s.Length && s[pos] is ' ' or '\t') pos++;
        return pos;
    }

    /// <summary>
    /// Try to build the full command list from expressions WITHOUT emitting any
    /// error (used by the fused-pipeline streaming stage — on any parse failure it
    /// returns false so the fused lane declines and the real cmdlet reports the
    /// error). Shares <see cref="ParseExpressionCore"/> with the cmdlet, so parse
    /// semantics are identical.
    /// </summary>
    internal static bool TryBuildCommands(
        IEnumerable<string> expressions, bool extendedRegex, out List<SedCommand> commands)
        => BuildProgram(expressions, extendedRegex, out commands, out _, out _);

    /// <summary><see cref="BuildProgram(IReadOnlyList{SedScript}, bool, out List{SedCommand}, out string?, out int)"/>
    /// for <c>-e</c> expressions only, numbered from 1.</summary>
    internal static bool BuildProgram(
        IEnumerable<string> expressions, bool extendedRegex, out List<SedCommand> commands,
        out string? error, out int exitCode)
    {
        var scripts = new List<SedScript>();
        foreach (var e in expressions) scripts.Add(new SedScript(e, ExprNo: scripts.Count + 1));
        return BuildProgram(scripts, extendedRegex, out commands, out error, out exitCode);
    }

    /// <summary>
    /// Split, parse and LINK a script: <c>{</c> learns its <c>}</c>, <c>b t T</c> their <c>:label</c> (or the end of
    /// the script). A script error comes back as GNU's message and exit status (1 for syntax, 4 for a missing
    /// label), placed in the script it is in (<see cref="SedScript"/>); no-op commands (<c>v</c>) are dropped. A
    /// command holding the empty regex learns the run-time message GNU gives when no regex was used before it.
    /// </summary>
    internal static bool BuildProgram(
        IReadOnlyList<SedScript> scripts, bool extendedRegex, out List<SedCommand> commands,
        out string? error, out int exitCode, bool sandbox = false)
    {
        commands = new List<SedCommand>();
        error = null;
        exitCode = 0;
        foreach (var script in scripts)
        {
            string expr = script.Text;
            var split = SplitSedCommands(expr, out var ends);
            for (int pi = 0; pi < split.Count; pi++)
            {
                // A part is expr[start..end) (SplitSedCommands' Add), so its offset is its end less its length.
                var site = new SedSite(script, ends[pi] - split[pi].Length);
                var c = ParseExpressionCore(split[pi], extendedRegex, site, out string? err, out int code, sandbox);
                if (c == null)
                {
                    error = err ?? "sed: bad expression";
                    exitCode = code == 0 ? 1 : code;
                    return false;
                }
                c.EndPos = ends[pi];
                c.Script = script;
                if (c.Type != 'v') commands.Add(c);
            }
        }
        if (!LinkProgram(commands, out error, out exitCode)) return false;
        if (scripts.Count > 0)
        {
            // GNU reports a run-time "no previous regular expression" at the end of the last script it read.
            string noPrevious = scripts[^1].AtEnd(SedRegex.NoPreviousMessage);
            foreach (var c in commands)
                if (HasEmptyRegex(c)) c.EmptyRegexError = noPrevious;
        }
        return true;
    }

    private static bool HasEmptyRegex(SedCommand c)
    {
        var a = c.Address;
        return c.Regex == SedRegex.Last
            || (a != null && (a.Rx == SedRegex.Last || a.End?.Rx == SedRegex.Last));
    }

    private static bool LinkProgram(List<SedCommand> commands, out string? error, out int exitCode)
    {
        error = null;
        exitCode = 0;
        var open = new Stack<int>();
        var labels = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < commands.Count; i++)
        {
            var c = commands[i];
            if (c.Type == '{') open.Push(i);
            else if (c.Type == '}')
            {
                if (open.Count == 0)
                {
                    error = c.Script!.At(c.EndPos, "unexpected `}'");
                    exitCode = 1;
                    return false;
                }
                commands[open.Pop()].Jump = i;
            }
            else if (c.Type == ':' && !labels.ContainsKey(c.Label!)) labels[c.Label!] = i;
        }
        if (open.Count > 0)
        {
            // GNU: an -e script names the expression at char 0, a file the line of the `{`.
            var brace = commands[open.Peek()];
            var s = brace.Script!;
            error = s.File == null ? $"sed: -e expression #{s.ExprNo}, char 0: unmatched `{{'" : s.At(brace.EndPos, "unmatched `{'");
            exitCode = 1;
            return false;
        }
        foreach (var c in commands)
        {
            if (c.Type is not ('b' or 't' or 'T')) continue;
            if (c.Label == null) { c.Jump = commands.Count; continue; }
            if (!labels.TryGetValue(c.Label, out int target))
            {
                error = $"sed: can't find label for jump to `{c.Label}'";
                exitCode = 4;
                return false;
            }
            c.Jump = target;
        }
        return true;
    }

    /// <summary>
    /// One script as sed read it: an <c>-e</c> expression (<paramref name="ExprNo"/> counts only the <c>-e</c>
    /// options, from 1) or a <c>-f</c> <paramref name="File"/> whose <paramref name="Text"/> starts at line
    /// <paramref name="FirstLine"/> (2 once a leading <c>#n</c> line was taken off). GNU places an error in an
    /// expression as <c>sed: -e expression #N, char M:</c> and in a file as <c>sed: file F line L:</c>, L being 1 plus
    /// the newlines read before the error.
    /// </summary>
    internal sealed record SedScript(string Text, string? File = null, int ExprNo = 1, int FirstLine = 1)
    {
        /// <summary>GNU's message for an error at <paramref name="offset"/> in <see cref="Text"/>.</summary>
        public string At(int offset, string message)
        {
            if (File == null) return $"sed: -e expression #{ExprNo}, char {offset}: {message}";
            int line = FirstLine;
            int end = Math.Min(offset, Text.Length);
            for (int i = 0; i < end; i++) if (Text[i] == '\n') line++;
            return $"sed: file {File} line {line}: {message}";
        }

        /// <summary>GNU's message for an error found after the whole script was read (<c>char 0</c> / its last line).</summary>
        public string AtEnd(string message) => File == null ? $"sed: -e expression #{ExprNo}, char 0: {message}" : At(Text.Length, message);
    }

    /// <summary>
    /// Where one split command sits in its script: GNU's prefix counts characters (or lines) from the start of that
    /// script, so an error in the second command of <c>/a/d;/b\(/d</c> is at char 10, not 5.
    /// <paramref name="Base"/> is the command's offset in the script's text.
    /// </summary>
    internal readonly record struct SedSite(SedScript Script, int Base)
    {
        public static SedSite Whole(string expression) => new(new SedScript(expression), 0);

        public string Expression => Script.Text;

        public string At(int local, string message) => Script.At(Base + local, message);

        /// <summary>
        /// GNU reads the <c>;</c> or newline that ends an <c>s</c> / <c>y</c> command before it compiles the regex, so
        /// an error then is one character past the command's text (but not past a closing <c>}</c>).
        /// </summary>
        public int AfterCommand(int local)
        {
            int abs = Base + local;
            return abs < Expression.Length && Expression[abs] is ';' or '\n' ? local + 1 : local;
        }
    }

    /// <summary>
    /// Pure expression parser (no runspace / error emission). Returns the parsed
    /// command, or <c>null</c> with <paramref name="errMsg"/> / <paramref name="errCode"/>
    /// set on a parse failure. The instance <see cref="ParseExpressionCore"/> wraps this
    /// and emits the bash-style error; the fused stage uses the return value only.
    /// Every delimited field (address regex, <c>s</c>, <c>y</c>) is read by <see cref="SedDelimited"/>, the scanner
    /// <see cref="SplitSedCommands(string)"/> cut the command out with, and every regex is compiled here by
    /// <see cref="SedRegex.TryCompile"/>, so a bad one is a script error before any input is read.
    /// </summary>
    /// <summary>
    /// GNU sed 4.9's <c>--sandbox</c> refusal: the <c>e r R w W</c> commands and the <c>s</c> flags <c>e</c> / <c>w</c>
    /// are script errors when the script is PARSED (status 1, nothing read or written, no <c>w</c> file truncated),
    /// at the command's (or flag's) character.
    /// </summary>
    internal const string SandboxMessage = "e/r/w commands disabled in sandbox mode";

    private static SedCommand? ParseExpressionCore(
        string expression, bool extendedRegex, SedSite site, out string? errMsg, out int errCode, bool sandbox = false)
    {
        string? err = null;
        int code = 0;
        SedCommand? Fail(string message, int exitCode)
        {
            err = message;
            code = exitCode;
            return null;
        }

        var result = Parse();
        errMsg = err;
        errCode = code;
        return result;

        // A regex error at `at`: GNU's message there, status 1, or its panic (status 4, no position).
        SedCommand? FailRegex(int at, string message) =>
            SedRegex.IsPanic(message) ? Fail("sed: " + message, 4) : Fail(site.At(at, message), 1);

        // A scanned address as the engine's, its regex compiled. Null on success; else GNU's message.
        string? Address(SedScannedAddress a, out SedAddress address)
        {
            address = new SedAddress { Kind = a.Kind, Number = a.Number, Step = a.Step };
            if (a.Kind != SedAddressKind.Regex) return null;
            if (!a.Regex.Closed) return "unterminated address regex";
            var opts = RegexOptions.None;
            if (a.Regex.IgnoreCase) opts |= RegexOptions.IgnoreCase;
            if (a.Regex.Multiline) opts |= RegexOptions.Multiline;
            address.Pattern = a.Regex.Pattern;
            if (!SedRegex.TryCompile(a.Regex.Pattern, extendedRegex, opts, out var rx, out string msg)) return msg;
            address.Rx = rx;
            return null;
        }

        // GNU allows blanks between a first address and its comma (`2 ,3p`, `/b/ ,/c/p`): the comma's index, or -1.
        int CommaAfter(int p)
        {
            int q = SkipBlanks(expression, p);
            return q < expression.Length && expression[q] == ',' ? q : -1;
        }

        SedCommand? Parse()
        {
        SedAddress? addr = null;
        int pos = 0;

        if (SedScannedAddress.TryRead(expression, pos, second: false, out var first))
        {
            pos = first.End;
            if (Address(first, out addr) is { } bad1) return FailRegex(pos, bad1);
            if (CommaAfter(pos) is var comma && comma >= 0)
            {
                pos = SkipBlanks(expression, comma + 1);
                if (!SedScannedAddress.TryRead(expression, pos, second: true, out var last))
                    return Fail(site.At(Math.Min(pos + 1, expression.Length), "unexpected `,'"), 1);
                pos = last.End;
                if (Address(last, out var end) is { } bad2) return FailRegex(pos, bad2);
                addr.End = end;
            }
            // Line 0 exists only as the start of `0,/re/`.
            if (addr is { Kind: SedAddressKind.Line, Number: 0 } or { Kind: SedAddressKind.Step, Number: 0, Step: 0 }
                && !(addr.Kind == SedAddressKind.Line && addr.End?.Kind == SedAddressKind.Regex))
                return Fail(site.At(Math.Min(pos + 1, expression.Length), "invalid usage of line address 0"), 1);
        }
        else if (expression.Length > 0 && expression[pos] is '+' or '~')
        {
            SedScannedAddress.TryRead(expression, pos, second: true, out var misplaced);
            return Fail(site.At(misplaced.End, "invalid usage of +N or ~N as first address"), 1);
        }

        // Optional negation between the address and the command: `addr!cmd` (`2!d`, `/re/! s///`).
        bool negate = false;
        while (pos < expression.Length && expression[pos] is '!' or ' ' or '\t')
        {
            if (expression[pos] == '!')
            {
                if (negate) return Fail(site.At(pos + 1, "multiple `!'s"), 1);
                negate = true;
            }
            pos++;
        }

        string remaining = expression.Substring(pos);
        if (remaining.Length == 0)
        {
            return Fail(site.At(pos, "missing command"), 1);
        }

        char cmdChar = remaining[0];
        switch (cmdChar)
        {
            case 's':
            {
                // The fields come from the scanner SplitSedCommands used: `\DELIM` is the delimiter, a delimiter inside
                // a regex bracket expression does not end it, `\&` stays escaped even under `s&..&..&`.
                if (!SedDelimited.ScanCommandFields(remaining, 0, out var reField, out var replField))
                {
                    int stop = remaining.Length < 2 ? remaining.Length : reField.Closed ? replField.End : reField.End;
                    return Fail(site.At(pos + stop, "unterminated `s' command"), 1);
                }

                string searchPattern = reField.Text;
                string replacement = replField.Text;
                string flags = remaining.Substring(replField.End);   // flags, incl. `w FILE`
                string srcRegex = searchPattern, srcReplacement = replacement;

                // Parse the substitution flags: g, p, e, i/I, m/M, a number N (with g: "Nth and onward"), `w FILE`.
                // A digit run is ONE number (`s/x/y/10`); TryParse guards an absurd count (`s/x/y/9999999999`).
                // Blanks are skipped, `#` starts a comment, anything else is GNU's "unknown option to `s'". GNU
                // refuses a second g, p or number and a zero number (i, m, e may repeat).
                bool global = false;
                int nth = 0;
                bool sawNumber = false;
                bool printOnSub = false, evalFlag = false, multiline = false, ignoreCase = false;
                string? wFile = null;
                int flagsEnd = remaining.Length;   // where the command's text ends (a `#` comment is not part of it)
                for (int fi = 0; fi < flags.Length; fi++)
                {
                    char f = flags[fi];
                    int at = pos + replField.End + fi + 1;   // GNU's char: just past this flag
                    if (char.IsAsciiDigit(f))
                    {
                        if (sawNumber) return Fail(site.At(at, "multiple number options to `s' command"), 1);
                        sawNumber = true;
                        int numStart = fi;
                        while (fi + 1 < flags.Length && char.IsAsciiDigit(flags[fi + 1])) fi++;
                        if (!int.TryParse(flags.AsSpan(numStart, fi - numStart + 1), out nth)) nth = int.MaxValue;
                        else if (nth == 0)
                            return Fail(site.At(pos + replField.End + fi + 1, "number option to `s' command may not be zero"), 1);
                    }
                    else if (f == 'g')
                    {
                        if (global) return Fail(site.At(at, "multiple `g' options to `s' command"), 1);
                        global = true;
                    }
                    else if (f == 'p')
                    {
                        if (printOnSub) return Fail(site.At(at, "multiple `p' options to `s' command"), 1);
                        printOnSub = true;
                    }
                    else if (f == 'e')
                    {
                        if (sandbox) return Fail(site.At(at, SandboxMessage), 1);
                        evalFlag = true;
                    }
                    else if (f == 'm' || f == 'M') { multiline = true; }
                    else if (f == 'i' || f == 'I') { ignoreCase = true; }
                    else if (f is ' ' or '\t') { }
                    else if (f == '#') { flagsEnd = replField.End + fi; break; }
                    else if (f == 'w')
                    {
                        if (sandbox) return Fail(site.At(at, SandboxMessage), 1);
                        wFile = flags.Substring(fi + 1).TrimStart();
                        if (wFile.Length == 0)
                            return Fail(site.At(site.AfterCommand(pos + remaining.Length), "missing filename in r/R/w/W commands"), 1);
                        break;
                    }
                    else
                    {
                        return Fail(site.At(at, "unknown option to `s'"), 1);
                    }
                }
                // GNU compiles the regex once the command (and the `;` / newline after it) has been read.
                int compileAt = flagsEnd == remaining.Length ? site.AfterCommand(pos + flagsEnd) : pos + flagsEnd;

                // An empty regex (`s//repl/`) reuses the last regex used when it runs (SedRegex.Last; the engine
                // resolves it, or ends the run with GNU's "no previous regular expression").
                int maxRef = SedRegex.MaxReplacementReference(replacement);
                replacement = BuildReplacement(replacement);
                bool byteMatch = TryRewriteByteEscapes(ref searchPattern);
                if (byteMatch) replacement = RawBytes.ToByteChars(replacement);

                var regexOpts = RegexOptions.None;
                if (ignoreCase)
                {
                    regexOpts |= RegexOptions.IgnoreCase;
                }
                if (multiline) regexOpts |= RegexOptions.Multiline;

                // The address and `s` regexes compile through one helper: GNU dialect (POSIX classes, BRE escapes)
                // to .NET, and a parse failure in GNU's words at GNU's character position.
                if (!SedRegex.TryCompile(searchPattern, extendedRegex, regexOpts, out var regex, out string regexError))
                    return FailRegex(compileAt, regexError);
                if (regex != SedRegex.Last && maxRef > regex.GetGroupNumbers().Length - 1)
                    return Fail(site.At(compileAt, $"invalid reference \\{maxRef} on `s' command's RHS"), 1);

                return new SedCommand
                {
                    Type = 's',
                    Address = addr,
                    Negate = negate,
                    Regex = regex,
                    Replacement = replacement,
                    Global = global,
                    Nth = nth,
                    PrintOnSub = printOnSub,
                    SrcRegex = srcRegex,
                    SrcReplacement = srcReplacement,
                    IgnoreCase = ignoreCase,
                    Multiline = multiline,
                    Eval = evalFlag,
                    FileName = wFile,
                    Bytes = byteMatch,
                };
            }
            case 'd':
            case 'D':
            case 'p':
            case 'P':
            case 'N':
            case '=':
            case 'n':
            case 'g':
            case 'G':
            case 'h':
            case 'H':
            case 'x':
            case 'z':
            case 'F':
                // `s/a/b/;zz`: a command ends at its letter (GNU: extra characters after command).
                int extra = SkipBlanks(remaining, 1);
                if (extra < remaining.Length && remaining[extra] != '#')
                    return Fail(site.At(pos + extra + 1, "extra characters after command"), 1);
                return new SedCommand { Type = cmdChar, Address = addr, Negate = negate };
            case 'q':
            case 'Q':
            case 'l':
            {
                // Q quits like q but WITHOUT auto-printing the pattern space.
                // q/Q accept an optional exit code; `l` an optional wrap width.
                int exitCode = 0, intArg = -1;
                if (remaining.Length > 1)
                {
                    string qArg = remaining.Substring(1).Trim();
                    if (qArg.Length > 0 && Regex.IsMatch(qArg, @"^\d+$")
                        && int.TryParse(qArg, out int parsed))
                    {
                        exitCode = parsed;
                        intArg = parsed;
                    }
                    else if (qArg.Length > 0)
                    {
                        return Fail(site.At(pos + remaining.Length, "extra characters after command"), 1);
                    }
                }
                return new SedCommand
                {
                    Type = cmdChar, Address = addr, Negate = negate, ExitCode = exitCode, IntArg = intArg,
                };
            }
            case 'a':
            case 'i':
            case 'c':
            {
                string text = remaining.Length > 1 ? remaining.Substring(1) : string.Empty;
                text = text.TrimStart('\\').TrimStart();
                // A backslash before a newline continues the text onto the next line (the backslash is not text).
                text = text.Replace("\\\r\n", "\n").Replace("\\\n", "\n");
                return new SedCommand { Type = cmdChar, Address = addr, Negate = negate, Text = text };
            }
            case '{':
                return new SedCommand { Type = '{', Address = addr, Negate = negate };
            case '}':
                if (addr != null) return Fail(site.At(pos + 1, "} doesn't want any addresses"), 1);
                return new SedCommand { Type = '}' };
            case ':':
            {
                string label = remaining.Substring(1).Trim();
                if (addr != null) return Fail(site.At(pos + 1, ": doesn't want any addresses"), 1);
                if (label.Length == 0) return Fail(site.At(pos + 1, "\":\" lacks a label"), 1);
                return new SedCommand { Type = ':', Label = label };
            }
            case 'b':
            case 't':
            case 'T':
            {
                string label = remaining.Substring(1).Trim();
                return new SedCommand
                {
                    Type = cmdChar, Address = addr, Negate = negate, Label = label.Length == 0 ? null : label,
                };
            }
            case 'r':
            case 'R':
            case 'w':
            case 'W':
            {
                if (sandbox) return Fail(site.At(pos + 1, SandboxMessage), 1);
                string file = remaining.Substring(1).TrimStart();
                if (file.Length == 0)
                    return Fail(site.At(site.AfterCommand(pos + remaining.Length), "missing filename in r/R/w/W commands"), 1);
                return new SedCommand { Type = cmdChar, Address = addr, Negate = negate, FileName = file };
            }
            case 'e':
                if (sandbox) return Fail(site.At(pos + 1, SandboxMessage), 1);
                return new SedCommand
                {
                    Type = 'e', Address = addr, Negate = negate, Command = remaining.Substring(1).TrimStart(),
                };
            case 'v':
            {
                // `v [VERSION]`: fails when the script asks for a newer sed than the 4.9 this follows.
                string ver = remaining.Substring(1).Trim();
                if (ver.Length > 0 && Version.TryParse(ver, out var wanted) && wanted > new Version(4, 9))
                    return Fail(site.At(pos + remaining.Length, "expected newer version of sed"), 1);
                return new SedCommand { Type = 'v' };
            }
            case 'y':
            {
                // Both strings come from the shared scanner (no bracket expressions in a `y`; `\DELIM` is the delimiter).
                if (!SedDelimited.ScanCommandFields(remaining, 0, out var srcField, out var dstField))
                {
                    int stop = remaining.Length < 2 ? remaining.Length : srcField.Closed ? dstField.End : srcField.End;
                    return Fail(site.At(pos + stop, "unterminated `y' command"), 1);
                }
                string source = SedEscape.TransliterationText(srcField.Text), dest = SedEscape.TransliterationText(dstField.Text);
                if (source.Length != dest.Length)
                    return Fail(site.At(pos + dstField.End, "strings for `y' command are different lengths"), 1);
                int junk = SkipBlanks(remaining, dstField.End);
                if (junk < remaining.Length && remaining[junk] != '#')
                    return Fail(site.At(pos + junk + 1, "extra characters after command"), 1);
                return new SedCommand
                {
                    Type = 'y',
                    Address = addr,
                    Negate = negate,
                    Source = source,
                    Dest = dest,
                };
            }
            default:
                // Every GNU 4.9 command is implemented, so anything else is a script error (GNU: exit 1).
                return Fail(site.At(pos + 1, $"unknown command: `{cmdChar}'"), 1);
        }
        }
    }
}
