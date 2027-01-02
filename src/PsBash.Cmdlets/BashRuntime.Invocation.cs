using System.Management.Automation;

namespace PsBash.Cmdlets;

// How the running command was typed: its pipeline segment, and the options PowerShell took for parameters of its own.
public static partial class BashRuntime
{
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
}
