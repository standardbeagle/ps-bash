using PsBash.Cmdlets.Args;
using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashXargs</c>
/// (REFACTOR-2). Reads items from pipeline input, builds and runs a command
/// per item-batch.
///
/// Oracle parity: the real-bash oracle splits the DEFAULT input stream on
/// whitespace (blanks AND newlines), so `printf "a b c\n" | xargs -n1` runs
/// three times. <c>-0</c> (NUL-separated) and <c>-d DELIM</c> are the explicit
/// single-delimiter overrides. (The original psm1 oracle split on newlines
/// only — a divergence from GNU xargs that silently merged space-separated
/// tokens; corrected here.) <c>-I REPLACE</c> (replace-token mode —
/// run command once per input line with REPLACE substituted in each arg),
/// <c>-n N</c> (batch N items per invocation), <c>--</c> end-of-flags, and
/// the leading-word "if a runtime function named <c>Invoke-Bash{Cmd}</c>
/// exists, route through it" resolution. Default (no <c>-I</c> / <c>-n</c>):
/// all collected items joined as args to a single invocation. This cmdlet
/// reproduces every oracle branch byte-for-byte.
///
/// Beyond the oracle, the cmdlet also accepts <c>-r</c> /
/// <c>--no-run-if-empty</c> (skip the invocation entirely when no items
/// were read), <c>-t</c> (echo the command + args to stderr before each
/// run), and <c>-L N</c> (run command per N input lines — synonymous with
/// <c>-n N</c> in this implementation: it counts input items, not
/// lines — a divergence from GNU now that default input splits on blanks). <c>-p</c> (interactive prompt), <c>-P N</c>
/// (parallel) are accepted but ignored — the oracle had no concept of
/// either, and a PowerShell runspace cannot prompt nor fork.
///
/// Pipeline-only — the oracle never accepted file operands; non-flag
/// positional tokens are always the command and its leading args.
///
/// Security (Directive 12): the command name and every arg are passed
/// positionally through
/// <see cref="CommandInvocationIntrinsics.InvokeScript(string, object[])"/>
/// with a fixed parameterless script body — never concatenated into the
/// body. A token containing <c>;</c>, <c>$()</c>, scriptblock chars, or
/// backticks therefore cannot be re-parsed as PowerShell syntax; it is
/// looked up as a literal command name (or value) and passed through
/// unevaluated. No <see cref="ScriptBlock"/> construction; AOT-safe.
///
/// Flag collisions: <c>-I REPLACE</c> prefix-collides with
/// <c>-InformationAction</c> / <c>-InformationVariable</c>, declared as
/// value-bearing <c>string? I</c>. <c>-P N</c> prefix-collides with
/// <c>-PipelineVariable</c> / <c>-ProgressAction</c>, declared as nullable
/// <c>int? P</c>. <c>-n N</c>, <c>-L N</c>, <c>-r</c>, <c>-t</c>, <c>-0</c>,
/// <c>-p</c>, <c>--</c> have no PowerShell common-parameter prefix
/// collision and stay in <c>Arguments</c>, parsed by a manual scan
/// matching the oracle's <c>-ceq</c> dispatch (case-sensitive on the
/// numeric / NUL-separator forms).
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashXargs")]
[OutputType(typeof(PSObject))]
public sealed class InvokeBashXargsCommand : BashCmdlet
{
    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    /// <summary>
    /// <c>-I REPLACE</c> — value-bearing. Declared as a literal single-letter
    /// parameter so the binder routes the bare token by exact name match
    /// (beats the <c>-InformationAction</c> / <c>-InformationVariable</c>
    /// common-parameter prefix match).
    /// </summary>
    [Parameter]
    public string? I { get; set; }

    /// <summary>
    /// <c>-P N</c> — value-bearing. Declared literally as <c>P</c> for the
    /// same reason as <c>I</c> above (prefix-collides with
    /// <c>-PipelineVariable</c> / <c>-ProgressAction</c>). Accepted for
    /// argv compatibility but no parallelization is performed — the oracle
    /// did not implement it.
    /// </summary>
    [Parameter]
    public int? P { get; set; }

    /// <summary>
    /// <c>-d DELIM</c> — value-bearing input-item delimiter. Declared literally
    /// as <c>D</c> because the bare token <c>-d</c> prefix-collides with the
    /// <c>-Debug</c> common parameter. The joined <c>-dDELIM</c> and
    /// <c>--delimiter=</c> forms arrive via <see cref="Arguments"/>.
    /// </summary>
    [Parameter]
    public string? D { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    private readonly List<PSObject?> _pipelineItems = new();

    /// <summary>
    /// GNU exit-status aggregation across all invocations. 0 = all succeeded.
    /// 1..125 from a child maps to 123 and xargs keeps going. A child exiting
    /// 255 (-> 124), a command that cannot be found (-> 127) or run (-> 126)
    /// makes xargs stop at once, and that status replaces an earlier 123
    /// (GNU, verified with wsl bash).
    /// </summary>
    private int _aggregateExit;

    /// <summary>The command name as the user typed it, for messages and -t.</summary>
    private string _displayCmd = "";

    // Records become LINES first: a piece without its newline (`printf a`) waits for the rest (LineAssembler).
    private readonly LineAssembler _lines = new();

    protected override void ProcessRecord()
    {
        if (_lines.Feed(InputObject) is { } record) { InputObject = record; ProcessInputRecord(); }
    }

    private void ProcessInputRecord()
    {
        _pipelineItems.Add(InputObject);
    }

    /// <summary>Expand GNU xargs -d backslash escapes (\n \t \r \0 \\); other
    /// chars pass through, so a literal delimiter like "," is returned as-is.</summary>
    private static string ExpandDelimEscapes(string d)
    {
        if (d.IndexOf('\\') < 0) return d;
        var sb = new System.Text.StringBuilder(d.Length);
        for (int i = 0; i < d.Length; i++)
        {
            if (d[i] == '\\' && i + 1 < d.Length)
            {
                char n = d[++i];
                sb.Append(n switch
                {
                    'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', '\\' => '\\', _ => n,
                });
            }
            else
            {
                sb.Append(d[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// xargs's long options with a value, joined to the short letter the scan handles (<c>--max-procs=4</c> → <c>-P4</c>).
    /// <c>--replace</c> and <c>--max-lines</c> take a value only after <c>=</c> (bare: <c>-I {}</c>, <c>-L 1</c>).
    /// </summary>
    private static readonly PsBash.Cmdlets.Args.LongOptionAlias[] LongValueOptions =
    {
        new("--max-procs", 'P'),
        new("--max-args", 'n'),
        new("--delimiter", 'd'),
        new("--replace", 'I', Required: false, BareValue: "{}"),
        new("--max-lines", 'L', Required: false, BareValue: "1"),
    };

    /// <summary>
    /// The joined short form of <c>args[i]</c> for a long value option or a separate <c>-P N</c> (so the -P number is
    /// checked in one place), else null; advances <paramref name="i"/> onto a separate value. Pure (unit-test seam).
    /// </summary>
    internal static string? NormalizeLongOption(string[] args, ref int i)
    {
        if (args[i] == "-P")
        {
            if (i + 1 >= args.Length) return null;
            i++;
            return "-P" + args[i];
        }
        return PsBash.Cmdlets.Args.LongOptionAliases.Join(args, ref i, LongValueOptions);
    }

    /// <summary>
    /// GNU xargs' short options (<c>"0a:E:e::I:i::L:l::n:prs:tP:xd:"</c>): only to word an option it does not have; the
    /// scan above reads the ones it models.
    /// </summary>
    private static readonly OptSpecSet XargsLetters = new(
        "0prtx".Select(c => new OptSpec(c.ToString(), c, null, OptKind.Flag))
            .Concat("aEeIiLlnsPd".Select(c => new OptSpec(c.ToString(), c, null, OptKind.Value))));

    protected override void EndProcessing()
    {
        if (_lines.Flush() is { } last) { InputObject = last; ProcessInputRecord(); }
        // Direct-call decoys go back where and as they were typed (BashRuntime.TypedArguments): the string decoy I took
        // a direct `-i echo` as `-I echo` (bare -i never takes a separate argument).
        var args = BashRuntime.TypedArguments(this, Arguments);

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "xargs", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "xargs"))
            {
                WriteObject(line);
            }
            return;
        }

        string? replaceStr = null;  // -I VALUE / -IREPLACE / -i[REPLACE] (a direct call's decoy is back in args)
        int maxArgs = 0;
        int maxLines = 0;
        bool nullDelim = false;
        bool noRunIfEmpty = false;
        bool traceCmd = false;
        bool interactive = false;
        string? customDelim = null;  // -d DELIM (also set by -dDELIM / --delimiter=)
        // P is accepted via parameter binding but otherwise unused.
        _ = P;

        var operands = new List<string>();
        bool pastDoubleDash = false;

        int i = 0;
        while (i < args.Length)
        {
            var arg = args[i];

            if (pastDoubleDash)
            {
                operands.Add(arg);
                i++;
                continue;
            }

            if (arg == "--")
            {
                pastDoubleDash = true;
                i++;
                continue;
            }

            // A long option spelled `--name=VALUE` / `--name VALUE` becomes the joined short form the scan below
            // already knows (`--max-procs=4` → `-P4`), so every value option takes both spellings (GNU getopt_long).
            if (NormalizeLongOption(args, ref i) is { } shortForm) arg = shortForm;

            // -P must be a non-negative number even though the parallelism itself is not modelled.
            if (arg.Length > 2 && arg.StartsWith("-P", System.StringComparison.Ordinal)
                && !(int.TryParse(arg.AsSpan(2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)))
            {
                string v = arg.Substring(2);
                bool negative = v.Length > 1 && v[0] == '-' && int.TryParse(v.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);
                FileSystemHelpers.WriteBashError(this, (negative
                    ? $"xargs: value {v} for -P option should be >= 0"
                    : $"xargs: invalid number \"{v}\" for -P option") + "\nTry 'xargs --help' for more information.");
                return;
            }

            if (string.Equals(arg, "-0", System.StringComparison.Ordinal) ||
                string.Equals(arg, "--null", System.StringComparison.Ordinal))
            {
                nullDelim = true;
                i++;
                continue;
            }

            if (string.Equals(arg, "-r", System.StringComparison.Ordinal) ||
                string.Equals(arg, "--no-run-if-empty", System.StringComparison.Ordinal))
            {
                noRunIfEmpty = true;
                i++;
                continue;
            }

            if (string.Equals(arg, "-t", System.StringComparison.Ordinal) ||
                string.Equals(arg, "--verbose", System.StringComparison.Ordinal))
            {
                traceCmd = true;
                i++;
                continue;
            }

            if (string.Equals(arg, "-p", System.StringComparison.Ordinal) ||
                string.Equals(arg, "--interactive", System.StringComparison.Ordinal))
            {
                // Each command line must be confirmed from the terminal. There is no terminal to ask
                // here, so (as GNU does when /dev/tty cannot be opened) nothing is run: executing
                // unconfirmed would defeat the protection the flag exists for.
                interactive = true;
                i++;
                continue;
            }

            // -d DELIM / -dDELIM (--delimiter[=]DELIM arrives joined, via NormalizeLongOption).
            if (string.Equals(arg, "-d", System.StringComparison.Ordinal))
            {
                i++;
                if (i < args.Length) customDelim = args[i];
                i++;
                continue;
            }
            if (arg.Length > 2 && arg.StartsWith("-d", System.StringComparison.Ordinal))
            {
                customDelim = arg.Substring(2);
                i++;
                continue;
            }

            if (string.Equals(arg, "-I", System.StringComparison.Ordinal))
            {
                i++;
                if (i < args.Length) replaceStr = args[i];
                i++;
                continue;
            }

            // -IREPLACE joined form (oracle: arg.Length > 2 && arg.StartsWith("-I")).
            if (arg.Length > 2 && arg.StartsWith("-I", System.StringComparison.Ordinal))
            {
                replaceStr = arg.Substring(2);
                i++;
                continue;
            }

            // -i[REPLACE] — GNU's obsolete replacement form. Bare `-i` means
            // `-I {}`; `-iTOK` sets TOK as the replace string. It is
            // case-sensitive against `-I` and is routed here as a whole token
            // (the emitter force-quotes it, since a declared string `I`
            // parameter would otherwise swallow the following command token).
            // It NEVER consumes a separate argument.
            if (string.Equals(arg, "-i", System.StringComparison.Ordinal))
            {
                replaceStr = "{}";
                i++;
                continue;
            }
            if (arg.Length > 2 && arg[0] == '-' && arg[1] == 'i')
            {
                replaceStr = arg.Substring(2);
                i++;
                continue;
            }

            if (string.Equals(arg, "-n", System.StringComparison.Ordinal))
            {
                i++;
                if (i < args.Length && int.TryParse(args[i], out var n)) maxArgs = n;
                i++;
                continue;
            }

            if (arg.Length > 2 && arg.StartsWith("-n", System.StringComparison.Ordinal))
            {
                var tail = arg.Substring(2);
                if (int.TryParse(tail, out var n)) maxArgs = n;
                i++;
                continue;
            }

            if (string.Equals(arg, "-L", System.StringComparison.Ordinal))
            {
                i++;
                if (i < args.Length && int.TryParse(args[i], out var n)) maxLines = n;
                i++;
                continue;
            }

            if (arg.Length > 2 && arg.StartsWith("-L", System.StringComparison.Ordinal))
            {
                var tail = arg.Substring(2);
                if (int.TryParse(tail, out var n)) maxLines = n;
                i++;
                continue;
            }

            // -PN for the accepted-but-ignored parallel flag (`-P N`, `--max-procs[=]N` were joined to this
            // form and validated above). A bare `-P` with no value left is dropped.
            if (arg.StartsWith("-P", System.StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            // An option xargs does not have is GNU's usage error (status 1), not the command to run: `xargs --bogus`
            // ran a program named "--bogus" (127). The shared parser words it (letters xargs knows are skipped).
            if (arg.Length > 1 && arg[0] == '-'
                && ArgParser.Parse(new[] { arg }, XargsLetters) is { Error.Kind: ArgErrorKind.Unrecognized } bad
                && FileSystemHelpers.TryWriteParseError(this, "xargs", bad))
                return;

            // The first operand is the command: xargs options end there, and
            // every later token belongs to the command (GNU). Scanning on took
            // `grep -il` as xargs `-i` with replace string `l`.
            operands.Add(arg);
            pastDoubleDash = true;
            i++;
        }

        // GNU: with no command operand, xargs runs `echo`. The old
        // "no command specified" error diverged from every real xargs.
        if (operands.Count == 0)
        {
            operands.Add("echo");
        }

        // Resolve command: if the leading token matches an Invoke-Bash*
        // function, route through it (oracle parity). Messages and the -t trace
        // keep the name the user typed (`awk`, not `Invoke-BashAwk`), as GNU does.
        var cmd = operands[0];
        _displayCmd = cmd;
        var bashCmdCandidate = "Invoke-Bash" +
            char.ToUpperInvariant(cmd[0]) + cmd.Substring(1);
        bool bashCmdExists = false;
        try
        {
            var probe = InvokeCommand.InvokeScript(
                "param($n) [bool](Get-Command $n -ErrorAction SilentlyContinue)",
                bashCmdCandidate);
            foreach (var p in probe)
            {
                var baseObj = p is PSObject pso ? pso.BaseObject : p;
                if (baseObj is bool b && b) { bashCmdExists = true; break; }
            }
        }
        catch
        {
            bashCmdExists = false;
        }
        if (bashCmdExists) cmd = bashCmdCandidate;

        var cmdArgs = new List<string>();
        for (int k = 1; k < operands.Count; k++) cmdArgs.Add(operands[k]);

        // Split pipeline input into items. GNU xargs splits the DEFAULT input
        // stream on BLANKS (spaces, tabs) AND newlines, honoring single quotes,
        // double quotes, and backslash escapes so `a "b c" d` yields a, `b c`,
        // d and `a\ b` yields `a b`. `-d DELIM` (custom, with \n \t \r \0 \\
        // escapes) and `-0` (NUL) are the explicit single-delimiter overrides.
        //
        // `-I`/`-i` replacement mode reads WHOLE LINES instead: the line,
        // including internal blanks, is the replacement value. The old
        // implementation reused the whitespace tokenizer here, so
        // `printf 'a b\n' | xargs -I{} echo '[{}]'` wrongly produced two runs.
        var inputLines = new List<string>();
        bool whitespaceSplit = customDelim == null && !nullDelim;
        var delim = customDelim != null ? ExpandDelimEscapes(customDelim) : "\0";
        if (!whitespaceSplit && delim.Length == 0) whitespaceSplit = true; // empty -d is meaningless

        bool replaceMode = !string.IsNullOrEmpty(replaceStr);
        bool lineBatchMode = !replaceMode && whitespaceSplit && maxLines > 0 && maxArgs == 0;
        List<List<string>>? lineBatches = lineBatchMode ? new List<List<string>>() : null;
        char openQuote = '\0'; // a quote its line never closes: GNU stops reading there and fails

        if (replaceMode && whitespaceSplit)
        {
            // Whole-line mode (no -0/-d): every logical line is one item and blanks do not
            // split it. GNU strips LEADING blanks only (trailing ones are data), honors quotes
            // and backslash escapes (including backslash-newline joining the next line with a
            // literal newline), and keeps quoted empty items ('' / "").
            var joined = string.Join("\n", _pipelineItems.Select(BashRuntime.GetBashText));
            openQuote = ParseReplaceLines(joined, inputLines);
        }
        else foreach (var item in _pipelineItems)
        {
            if (openQuote != '\0') break;
            var text = BashRuntime.GetBashText(item);

            if (lineBatchMode)
            {
                foreach (var rawLine in text.Split('\n'))
                {
                    var lineTokens = new List<string>();
                    openQuote = TokenizeWhitespace(rawLine, lineTokens);
                    if (openQuote != '\0') break; // GNU drops the unfinished line
                    if (lineTokens.Count > 0) lineBatches!.Add(lineTokens);
                }
                continue;
            }

            if (whitespaceSplit)
            {
                openQuote = TokenizeWhitespace(text, inputLines);
                continue;
            }

            // Single-delimiter mode (-d / -0): strip one trailing delimiter, then
            // split, dropping empty fields.
            if (text.Length > 0 && text.EndsWith(delim, System.StringComparison.Ordinal))
            {
                text = text.Substring(0, text.Length - delim.Length);
            }
            if (text.Length == 0) continue;
            if (text.Contains(delim))
            {
                foreach (var part in text.Split(new[] { delim }, System.StringSplitOptions.None))
                {
                    if (part.Length > 0) inputLines.Add(part);
                }
            }
            else
            {
                inputLines.Add(text);
            }
        }

        int totalItems = lineBatchMode ? lineBatches!.Count : inputLines.Count;

        if (openQuote == '\0' && noRunIfEmpty && totalItems == 0)
        {
            return;
        }

        if (interactive && totalItems > 0)
        {
            FileSystemHelpers.WriteBashError(this, $"xargs: failed to open {PsBash.Core.DevicePath.Tty} for reading: No such device or address");
            FileSystemHelpers.SetLastExitCode(this, 1);
            return;
        }

        if (replaceMode && replaceStr is { } replaceToken)
        {
            // Replacement mode: one invocation per input line.
            foreach (var line in inputLines)
            {
                var replaced = new List<string>(cmdArgs.Count);
                foreach (var a in cmdArgs)
                {
                    replaced.Add(a.Replace(replaceToken, line));
                }
                if (!InvokeOne(cmd, replaced, traceCmd)) break;
            }
        }
        else if (lineBatchMode && lineBatches!.Count > 0)
        {
            for (int bi = 0; bi < lineBatches!.Count; bi += maxLines)
            {
                var end = System.Math.Min(bi + maxLines, lineBatches.Count);
                if (openQuote != '\0' && end - bi < maxLines) break; // -L: GNU drops the unfinished group
                var batchArgs = new List<string>(cmdArgs);
                for (int j = bi; j < end; j++) batchArgs.AddRange(lineBatches[j]);
                if (!InvokeOne(cmd, batchArgs, traceCmd)) break;
            }
        }
        else
        {
            int batchSize = maxArgs > 0 ? maxArgs : (maxLines > 0 ? maxLines : 0);
            if (batchSize > 0 && inputLines.Count > 0)
            {
                for (int bi = 0; bi < inputLines.Count; bi += batchSize)
                {
                    var end = System.Math.Min(bi + batchSize, inputLines.Count);
                    if (openQuote != '\0' && maxArgs == 0 && end - bi < batchSize) break;
                    var batchArgs = new List<string>(cmdArgs);
                    for (int j = bi; j < end; j++) batchArgs.Add(inputLines[j]);
                    if (!InvokeOne(cmd, batchArgs, traceCmd)) break;
                }
            }
            else if (openQuote == '\0' || inputLines.Count > 0) // the items read before the bad quote still run (GNU)
            {
                // Default: single invocation with all items appended.
                var allArgs = new List<string>(cmdArgs);
                allArgs.AddRange(inputLines);
                InvokeOne(cmd, allArgs, traceCmd);
            }
        }

        if (openQuote != '\0' && _aggregateExit is not (126 or 127))
        {
            FileSystemHelpers.WriteBashError(this, $"xargs: unmatched {(openQuote == '"' ? "double" : "single")} quote; "
                + "by default quotes are special to xargs unless you use the -0 option");
            if (_aggregateExit == 0) _aggregateExit = 1; // a failed/aborted command's 123/124 stands
        }

        // GNU exit-status aggregation: 1..125 -> 123, 255 -> 124, killed by
        // signal -> 125 (not observable here), command not found -> 127,
        // command found but cannot be run -> 126. Any invocation failure sticks.
        ApplyExitStatus();
    }

    /// <summary>
    /// Splits <paramref name="text"/> on whitespace, honoring GNU xargs quote
    /// rules: a run of blanks separates items; single quotes, double quotes,
    /// and backslash escapes protect blanks from splitting. Quote characters
    /// are removed; inside quotes a backslash is itself. A quote must close on its own line: returns the one that does
    /// not (its item is not added), else <c>'\0'</c>. REGRESSION: the rest of the
    /// input was dropped and the command ran on a mangled name (<c>it's</c> → <c>its</c>), status 0.
    /// </summary>
    private static char TokenizeWhitespace(string text, List<string> output)
    {
        var current = new System.Text.StringBuilder();
        bool inItem = false;
        int i = 0;
        while (i < text.Length)
        {
            char ch = text[i];

            if (ch == '\'' || ch == '"')
            {
                char quote = ch;
                inItem = true;
                i++;
                bool closed = false;
                while (i < text.Length)
                {
                    char c = text[i];
                    if (c == quote) { closed = true; i++; break; }
                    if (c == '\n') break;
                    current.Append(c);
                    i++;
                }
                if (!closed) return quote;
                continue;
            }

            if (ch == '\\' && i + 1 < text.Length)
            {
                current.Append(text[i + 1]);
                inItem = true;
                i += 2;
                continue;
            }

            if (ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r'
                || ch == '\f' || ch == '\v')
            {
                if (inItem)
                {
                    output.Add(current.ToString());
                    current.Clear();
                    inItem = false;
                }
                i++;
                continue;
            }

            current.Append(ch);
            inItem = true;
            i++;
        }

        if (inItem) output.Add(current.ToString());
        return '\0';
    }

    /// <summary>
    /// Parses <c>-I</c> replacement input honoring GNU's quote and escape rules WITHOUT
    /// splitting on blanks: leading blanks per line are skipped, blank lines are ignored,
    /// quoted empty lines (<c>''</c> / <c>""</c>) produce an empty item, single/double
    /// quotes keep their content verbatim, and a backslash escapes the next character
    /// (including backslash-newline, which joins the next line with a literal newline).
    /// Returns the unclosed quote character on error, else <c>'\0'</c>.
    /// </summary>
    private static char ParseReplaceLines(string text, List<string> output)
    {
        text = text.Replace("\r\n", "\n");
        var sb = new System.Text.StringBuilder();
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t')) i++;
            if (i >= text.Length) break;
            if (text[i] == '\n') { i++; continue; }

            sb.Clear();
            while (i < text.Length)
            {
                char ch = text[i];
                if (ch == '\n') { i++; break; }
                if (ch == '\'' || ch == '"')
                {
                    char quote = ch;
                    i++;
                    while (i < text.Length && text[i] != quote && text[i] != '\n')
                    {
                        sb.Append(text[i]);
                        i++;
                    }
                    if (i >= text.Length || text[i] != quote) return quote;
                    i++;
                    continue;
                }
                if (ch == '\\' && i + 1 < text.Length)
                {
                    sb.Append(text[i + 1]);
                    i += 2;
                    continue;
                }
                sb.Append(ch);
                i++;
            }
            output.Add(sb.ToString());
        }
        return '\0';
    }

    /// <summary>
    /// Invokes <paramref name="cmd"/> with <paramref name="callArgs"/> bound
    /// positionally through <c>$args</c>. The script body is a fixed string
    /// (Directive 12). When <paramref name="trace"/> is true, writes the
    /// command + args to stderr first (xargs <c>-t</c>).
    /// </summary>
    /// <returns>
    /// <c>false</c> when xargs must stop running further invocations (GNU aborts
    /// on a child exiting 255, and on a command it cannot find or run).
    /// </returns>
    private bool InvokeOne(string cmd, List<string> callArgs, bool trace)
    {
        if (trace)
        {
            // The error stream, not Console.Error: `xargs -t … 2>/dev/null` / `2>&1` must see the trace.
            FileSystemHelpers.WriteStderrBytes(this,
                (callArgs.Count == 0
                    ? _displayCmd
                    : _displayCmd + " " + string.Join(" ", callArgs)) + "\n");
        }

        // Build $args: [cmd, arg1, arg2, ...]. The body splats $args[1..] to
        // the command at $args[0]. No user-controlled string is ever embedded
        // in the body. A command that cannot be resolved yields 127 (GNU's
        // "command not found" status); `Get-Command -ErrorAction Stop` makes
        // the miss terminating so it is caught here rather than silently
        // leaving LASTEXITCODE stale.
        const string invokeBody =
            "$c = $args[0]; $rest = @(); " +
            "if ($args.Count -gt 1) { $rest = $args[1..($args.Count - 1)] }; " +
            "try { $null = Get-Command -Name $c -ErrorAction Stop } " +
            "catch [System.Management.Automation.CommandNotFoundException] { -127; return }; " +
            "& $c @rest";
        const string status = "; $global:LASTEXITCODE";

        var allInvokeArgs = new object[callArgs.Count + 1];
        allInvokeArgs[0] = cmd;
        for (int j = 0; j < callArgs.Count; j++) allInvokeArgs[j + 1] = callArgs[j];

        try
        {
            int childExit = 0;
            // `xargs prog 2>&1`: a program gets ONE pipe for stdout and stderr (docs/specs/stdio-messaging.md §4);
            // its stdin is empty, as GNU xargs gives it /dev/null.
            if (InvokeBashNativeCommand.MergedProgramPath(this, cmd, callArgs) is { } program)
            {
                childExit = InvokeBashNativeCommand.RunMerged(this, program, callArgs, inheritStdin: false);
            }
            else
            {
                var output = InvokeCommand.InvokeScript(invokeBody + InnerCommand.ErrorCapture(this) + status, allInvokeArgs);

                // The body emits the child's stdout objects, then the child's
                // exit code as the FINAL object. Write everything but that last
                // object; read the last one as the exit status.
                int lastIndex = output.Count - 1;
                if (lastIndex >= 0)
                {
                    var baseObj = output[lastIndex] is PSObject pso
                        ? pso.BaseObject
                        : output[lastIndex];
                    if (baseObj is int code) childExit = code;
                }
                InnerCommand.Forward(this, output.Take(lastIndex));
            }
            if (childExit == -127)
            {
                FileSystemHelpers.WriteBashError(
                    this, $"xargs: {_displayCmd}: No such file or directory");
                _aggregateExit = 127;
                return false;
            }
            if (childExit == 255)
            {
                FileSystemHelpers.WriteBashError(
                    this, $"xargs: {_displayCmd}: exited with status 255; aborting");
                _aggregateExit = 124;
                return false;
            }
            // 1..125, including a child's own 126/127 exit, is GNU's 123. It
            // does not stop xargs, and a later abort status replaces it.
            if (childExit != 0 && _aggregateExit == 0) _aggregateExit = 123;
            return true;
        }
        catch (System.Management.Automation.CommandNotFoundException)
        {
            FileSystemHelpers.WriteBashError(this, $"xargs: {_displayCmd}: No such file or directory");
            _aggregateExit = 127;
            return false;
        }
        // A reader that has what it needs (`xargs … | head -1`) stops xargs by throwing out of WriteObject. Taken for a
        // command that cannot run, the stop never reached the pipeline and the rest of the script was dropped.
        catch (System.Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            // A command that exists but cannot be executed is 126.
            FileSystemHelpers.WriteBashError(this, $"xargs: {_displayCmd}: {ex.Message}");
            _aggregateExit = 126;
            return false;
        }
    }

    private void ApplyExitStatus()
    {
        FileSystemHelpers.SetLastExitCode(this, _aggregateExit);
    }
}
