using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// Reading a variable: $x, ${x...} with every operator, ${!x} and the positional parameters. An array's elements and slices:
// PsEmitter.Arrays.cs. Which fields an unquoted expansion gives: PsEmitter.Fields.cs.
public static partial class PsEmitter
{
    /// <summary>
    /// Emit a parameter-expansion ARGUMENT word (the W in ${VAR:-W} / ${VAR:+W} / …) as a
    /// PowerShell value expression. A pure-literal word — including the EMPTY word — is emitted
    /// single-quoted (<c>'foo'</c>, <c>''</c>); only a word that genuinely needs interpolation
    /// (a variable / command-sub / "$@") falls through to the double-quoted flatten. This is
    /// load-bearing: the value can land inside <c>"$( … )"</c> (when the whole ${} sits in a
    /// bash double-quoted string), and PowerShell mis-parses a nested *double-quoted* string that
    /// is empty (<c>""</c>) or contains a quote — but a single-quoted literal and a non-empty
    /// interpolating string are both safe there. (RC3 — the ${CLAUDE_CODE_EXECPATH:-} break.)
    /// </summary>
    private static string EmitBracedArgWordValue(ImmutableArray<WordPart> parts)
    {
        // A command substitution in W must not land inside the flattened "…" string either (see
        // TryEmitJoinedWord); W's value is the string form, so its $( ) is quoted-context.
        if (TryEmitJoinedValue(parts, out var joined))
            return joined;

        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            string? lit = part switch
            {
                WordPart.Literal l => l.Value,
                WordPart.EscapedLiteral el => el.Value,
                WordPart.SingleQuoted sq => sq.Value,
                WordPart.AnsiCQuoted aq => ExpandAnsiCEscapes(aq.Value),
                _ => null,
            };
            if (lit is null)            // a real expansion (var / $( ) / "$@") — needs interpolation
                return FlattenPartsToDoubleQuotedString(parts);
            sb.Append(lit);
        }
        // Pure literal (possibly empty): single-quote it, doubling embedded single quotes.
        return PsBuild.SingleQuote(sb.ToString());
    }

    /// <summary>`-Line N` for Get-BashIndirectValue: the bash line of the statement being emitted, which `${!ref}` with
    /// ref=LINENO expands to (a direct `$LINENO` is substituted by the lexer); empty when the line is unknown.</summary>
    private static string IndirectLineArg() =>
        PsBuild.TrapLine > 0 ? " -Line " + PsBuild.TrapLine.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";

    /// <summary>
    /// A PowerShell subexpression yielding the runtime value of a positional or
    /// special parameter, for interpolation into an arithmetic string.
    /// <c>$global:BashPositional</c> is set inside function bodies
    /// (<see cref="EmitFunction"/> save/restore); at script top level positional
    /// params come from <c>$args</c>. An unset/empty result is defaulted to
    /// <c>0</c> (see <see cref="ZeroDefault"/>) so a reference to a missing
    /// positional matches bash's zero-fill instead of producing a malformed
    /// arithmetic string.
    /// </summary>
    private static string PositionalRefExpr(string sigil)
    {
        string inner;
        if (PositionalIndex.TryParse(sigil, out int position))
        {
            if (position == 0)
                inner = "$global:BashPositional0";
            else
            {
                int idx = position - 1;
                inner = $"if ({PsBuild.PositionalIsShells}) {{ $global:BashPositional[{idx}] }} else {{ $args[{idx}] }}";
            }
        }
        else
        {
            inner = sigil switch
            {
                "#" => "if (" + PsBuild.PositionalIsShells + ") { $global:BashPositional.Count } else { $args.Count }",
                "@" => "if (" + PsBuild.PositionalIsShells + ") { $global:BashPositional -join ' ' } else { $args -join ' ' }",
                "*" => "if (" + PsBuild.PositionalIsShells + ") { $global:BashPositional -join " + PsBuild.IfsJoinSeparator + " } else { $args -join " + PsBuild.IfsJoinSeparator + " }",
                "?" => "$global:LASTEXITCODE",
                "$" => PsBuild.ShellPidRead,
                "!" => "$global:BashBgLastPid",
                _ => "0",
            };
        }
        return ZeroDefault(inner);
    }

    private static string EmitSimpleVar(string name, bool inDoubleQuote = false, bool strict = false, bool arrayElem0 = true)
    {
        // An EMPTY name is never a valid bash variable. It arises from a
        // substitution this parser does not model — in practice ZSH-only syntax
        // sitting in a `[[ -n ${ZSH_VERSION-} ]]` branch of a dual-shell script,
        // e.g. git-completion.bash's `unset ${(M)${(k)parameters[@]}:#pat}`.
        //
        // bash PARSES such a file fine (it only errors as "bad substitution" if the
        // dead branch ever runs), so rejecting the file would be stricter than the
        // oracle. But emitting the bare `$env:` is not valid PowerShell ("':' was
        // not followed by a valid variable name character") and killed the parse of
        // the entire file. Degrade to the empty string: the expansion contributes
        // nothing, which is what the unreachable branch would have wanted anyway.
        if (name.Length == 0)
            return "''";

        // A nameref whose target is known only at run time (`declare -n r; r=$v`, a `for` over one): the run time reads it.
        if (IsRuntimeNameref(name)) return RuntimeNamerefRead(name, strict);
        name = ResolveNameref(name);
        // `declare -n ref='a[2]'`: the nameref names an array element.
        if (IsNamerefElementTarget(name))
        {
            int lb = name.IndexOf('[');
            string elem = EmitBracedVar(new WordPart.BracedVarSub(name[..lb], name[lb..]), inDoubleQuote);
            // Glued to a literal (`ref=$ref`) a bare `$a['2']` would expand only `$a`.
            return !inDoubleQuote && elem.StartsWith('$') && !elem.StartsWith("$(") ? "$(" + elem + ")" : elem;
        }
        // A function's lexical local (a local array) is its PowerShell variable; in a background job's body a loop
        // variable is the job's copy. Any other variable, a loop variable included, is the shell variable.
        if (IsJobCaptured(name) || (_lexicalLocals is not null && _lexicalLocals.Contains(name)))
            return $"${name}";

        if (arrayElem0 && _arrayVars is not null && _arrayVars.Contains(name))
        {
            // $Matches (BASH_REMATCH) is keyed by int; every other array reads by the string key.
            string elem0 = "$(if ($null -eq $" + name + ") { $env:" + name + " } else { $" + name
                + (name == "BASH_REMATCH" ? "[0]" : "['0']") + " })";
            // Under nounset an array with no element 0 (`local -a x; echo $x`) is unbound, as a scalar never set is.
            // REGRESSION: an array name read through this branch skipped the check and expanded to nothing.
            return strict && _nounsetMode ? StrictRead(name, elem0) : elem0;
        }

        var special = PsBuild.TryMapSpecialVar(name, braced: false, inDoubleQuote);
        if (special is not null) return strict && _nounsetMode ? StrictPositional(name, special) : special;
        var plain = $"$env:{EnvShadowName(name) ?? name}";
        return strict && _nounsetMode && EnvShadowName(name) is null ? StrictRead(name, plain) : plain;
    }

    /// <summary>`$1`..`$N` past the last positional parameter is unbound under nounset (`$@` `$*` `$#` `$0` never are).</summary>
    private static string StrictPositional(string name, string special)
        => name.Length > 0 && name[0] != '0' && name.All(char.IsAsciiDigit)
            ? $"$(if ($global:__BashNounset -and @(if ({PsBuild.PositionalIsShells}) {{ $global:BashPositional }} else {{ $args }}).Count -lt {name}) {{ {PsBuild.ParamErrorThrowStatements(PsBuild.SingleQuote(name + ": "), "'unbound variable'")} }} else {{ {special} }})"
            : special;

    /// <summary>A read of <paramref name="name"/> that ends the script ("unbound variable") when nounset is on and it is unset.</summary>
    private static string StrictRead(string name, string plain)
        => $"$(if ($global:__BashNounset -and $null -eq {plain}) {{ {PsBuild.ParamErrorThrowStatements(PsBuild.SingleQuote(name + ": "), "'unbound variable'")} }} else {{ {plain} }})";

    /// <summary>`[@]:off` / `[@]:off:len`: a slice of the array (`:-` `:=` `:+` `:?` are the default operators, not slices).</summary>
    /// <summary>:off / :off:len on $@ (a slice; :- := :+ :? are the default operators).</summary>
    private static bool IsPositionalSliceSuffix(string suffix)
        => suffix.Length > 1 && suffix[0] == ':' && (char.IsAsciiDigit(suffix[1]) || suffix[1] is ' ' or '$' or '(');

    /// <summary>True when the word holds an indirect expansion (`${!ref}`, `"${!a[@]-d}"`): one that fails abandons its
    /// command, so the command goes through <see cref="EmitCommandWithSplatArgs"/>, which evaluates it first.</summary>
    private static bool HasIndirectExpansion(CompoundWord word) => HasIndirectPart(word.Parts);

    private static bool HasIndirectPart(ImmutableArray<WordPart> parts)
    {
        foreach (var part in parts)
        {
            if (part is WordPart.BracedVarSub { Suffix: { } s } && (s.StartsWith("!indirect", StringComparison.Ordinal) || s.StartsWith("#BAD:", StringComparison.Ordinal))) return true;
            if (part is WordPart.DoubleQuoted dq && HasIndirectPart(dq.Parts)) return true;
        }
        return false;
    }


    /// <summary>
    /// Split the text after <c>${v/</c> (or <c>${v//</c>) into find and replacement at the first UNQUOTED, UNESCAPED
    /// <c>/</c>. The first character is always part of the pattern, so <c>${p////\\/}</c> (<c>//</c>, pattern <c>/</c>,
    /// replacement <c>\\/</c>) and <c>${x///}</c> (delete every slash) read as bash reads them.
    /// </summary>
    private static (string Find, string Replace) SplitPatsubOperands(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\') { i++; continue; }
            if (c == '\'' || c == '"')
            {
                for (i++; i < s.Length && s[i] != c; i++)
                    if (c == '"' && s[i] == '\\') i++;
                continue;
            }
            if (c == '$' && i + 1 < s.Length && s[i + 1] == '{') { int e = FindBraceEnd(s, i + 1); if (e < 0) break; i = e; continue; }
            if (c == '$' && i + 1 < s.Length && s[i + 1] == '(') { i = BashLexer.ScanBalancedParens(s, i + 2, 1) - 1; continue; }
            if (c == '/' && i > 0) return (s[..i], s[(i + 1)..]);
        }
        return (s, "");
    }

    // `${!a[1]}`: the indirection's reference is the value of ONE array element (the parser keeps `a[1]` as the name).
    private static string IndirectRef(string name, bool strict)
    {
        var m = System.Text.RegularExpressions.Regex.Match(name, @"^([A-Za-z_]\w*)\[(.+)\]$");
        if (!m.Success) return EmitSimpleVar(name, strict: strict);
        string elem = EmitBracedVar(new WordPart.BracedVarSub(m.Groups[1].Value, "[" + m.Groups[2].Value + "]"));
        // `${!a[@]-d}`: the name is the elements joined (`*` by IFS); no elements (an unset array reads as one $null) is an unset name, not ''.
        if (m.Groups[2].Value is "@" or "*")
            return "$(& { $__iel = @(@(" + elem + ") -ne $null); if ($__iel.Count) { $__iel -join "
                + (m.Groups[2].Value == "*" ? PsBuild.IfsJoinSeparator : "' '") + " } })";
        return elem;
    }

    /// <summary>The -RefName Get-BashIndirectValue reports (and looks up when plain): `ref` or `a[1]`; '' otherwise.</summary>
    private static string IndirectRefName(string name) =>
        PsBuild.SingleQuote(System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z_]\w*(\[[^\]']+\])?$") ? name : "");
    private static string EmitBracedVar(WordPart.BracedVarSub bvs, bool inDoubleQuote = false)
    {
        NestingGuard.EnsureStack(); // ${x:-${x:-…}} recurses here without passing Emit(Command)
        // `${!ref}` of a nameref is the NAME it refers to (bash inverts the usual meaning).
        if (bvs.Suffix == "!indirect" && _namerefs is { Count: > 0 } && _namerefs.TryGetValue(bvs.Name, out var namerefTargetName))
            return inDoubleQuote ? "$(" + PsBuild.SingleQuote(namerefTargetName) + ")" : PsBuild.SingleQuote(namerefTargetName);
        if (_namerefs is { Count: > 0 } && _namerefs.ContainsKey(bvs.Name))
        {
            bvs = bvs with { Name = ResolveNameref(bvs.Name) };
            // `typeset -n r='a[@]'; ${r[@]}` / `${r[0]}`: a subscript on a nameref to an ELEMENT reads nothing (bash). It
            // emitted `$a[@]`, which is no PowerShell.
            if (bvs.Name.Contains('[') && bvs.Suffix is ['[', ..])
                return inDoubleQuote ? "$('')" : "''";
            if (bvs.Name.Contains('[') && bvs.Suffix is ['#', 'L', '[', ..]) // ${#r[@]}: no elements
                return inDoubleQuote ? "$('0')" : "'0'";
        }
        // A nameref whose target is known only at run time: `${!r}` is the name it stands for. Every other form reads it
        // through the run time, so no form needs a case of its own here: the scalar forms apply their operator to
        // EmitSimpleVar's PsBuild.ReadThroughNameref (AssignDefault and ParamErrorThrow recognize it), the array forms read
        // `$r`, which follows the reference (BashVariableLookup.ViewNameref), and `${r@a}` names the variable it stands for.
        bool runtimeNameref = IsRuntimeNameref(bvs.Name);
        if (runtimeNameref && bvs.Suffix == "!indirect")
            return PsBuild.IndirectThroughNameref(bvs.Name);
        if (bvs.Suffix is null)
            return EmitSimpleVar(bvs.Name, inDoubleQuote: inDoubleQuote && bvs.Name == "*", strict: true); // "${*}" joins with IFS[0], as "$*" does

        // A bad substitution fails the expansion: the command is abandoned with status 1 and a script goes on
        // (`x=${ echo hi;}` is bash 5.3 syntax); under `bash -c` the rest of the command string is discarded.
        if (bvs.Suffix.StartsWith("#BAD:", StringComparison.Ordinal))
            return "$(" + PsBuild.ExpansionError(PsBuild.SingleQuote(bvs.Suffix[5..] + ": "), "'bad substitution'") + ")";

        // Positional-parameter SLICE: ${@:offset[:length]} / ${*:…}. Unhandled, this
        // fell through to the ordinary-variable path and emitted the bare `$env:`
        // (empty name) — "':' was not followed by a valid variable name character",
        // which broke the whole file. `${@: -1}` (the last argument) is the common
        // real-world spelling; it is how zoxide's shell hook reads its target dir.
        if (bvs.Name is "@" or "*" && bvs.Suffix.StartsWith(':')
            && EmitPositionalSlice(bvs.Suffix, inDoubleQuote, bvs.Name) is { } posSlice)
        {
            // `"${*:2}"`: the parameters joined with IFS[0], as `"$*"` is (the slice is an array, a string joins it with a space).
            return inDoubleQuote && bvs.Name == "*" ? "$(@(" + posSlice + ") -join " + PsBuild.IfsJoinSeparator + ")" : posSlice;
        }

        // `${v@a}` / `${a[0]@a}`: the attribute letters of the variable (array kind, then i/r/x).
        if (System.Text.RegularExpressions.Regex.IsMatch(bvs.Name, @"^[A-Za-z_]\w*$")
            && System.Text.RegularExpressions.Regex.IsMatch(bvs.Suffix, @"^@[AKk]$"))
        {
            string q = PsBuild.SingleQuote(bvs.Name);
            return "$([PsBash.Cmdlets.BashQuoteText]::Transform('" + bvs.Suffix[1] + "', " + q + ", (Get-Variable -Name " + q + " -ValueOnly -ErrorAction Ignore)))";
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(bvs.Name, @"^[A-Za-z_]\w*$")
            && System.Text.RegularExpressions.Regex.IsMatch(bvs.Suffix, @"^(\[[^@*\]]*\])?@a$"))
        {
            string attrName = runtimeNameref ? PsBuild.NamerefTargetName(bvs.Name) : PsBuild.SingleQuote(bvs.Name);
            string attrs = $"[PsBash.Cmdlets.BashQuoteText]::Attributes({attrName}, (Get-Variable -Name {PsBuild.SingleQuote(bvs.Name)} -ValueOnly -ErrorAction Ignore))";
            // `set -u; ${undef@a}`: an unset name is unbound here too (bash ends the shell or subshell, status 1).
            if (_nounsetMode && bvs.Suffix == "@a")
                return $"$(if ($global:__BashNounset -and $null -eq {EmitSimpleVar(bvs.Name)}) {{ {PsBuild.ParamErrorThrowStatements(PsBuild.SingleQuote(bvs.Name + ": "), "'unbound variable'")} }} else {{ {attrs} }})";
            return "$(" + attrs + ")";
        }
        // Array subscript access: ${arr[0]}, ${arr[@]}, ${arr[*]}, ${arr[key]}, plus
        // the subscript-PLUS-operator forms ${arr[@]:1:2}, ${arr[0]##*/}, ${arr[i]:-x}.
        if (bvs.Suffix.StartsWith('['))
        {
            int close = BashParser.FindSubscriptClose(bvs.Suffix, 0);
            if (close > 0)
            {
                string subscript = bvs.Suffix[1..close];
                string subOp = bvs.Suffix[(close + 1)..]; // trailing operator, "" if none
                // Special bash array vars use their mapped name, not $Name
                string arrayVar = PsBuild.ShellArrayExpr(bvs.Name) ?? $"${bvs.Name}";
                string? plainScalar = bvs.Name != "BASH_REMATCH" && arrayVar == "$" + bvs.Name && IsValidVarName(bvs.Name) && EmitSimpleVar(bvs.Name, arrayElem0: false) is var sVar && sVar != arrayVar ? sVar : null;

                if (subOp.Length == 0)
                {
                    // ${arr[@]} -> $arr (whole array); an associative array (hashtable) yields its VALUES.
                    // "${a[*]}" joins with the first character of IFS ("${a[@]}" with a space).
                    // A SCALAR (`s=abc`) lives in the environment, not in a PowerShell variable: `${s[@]}` / `${s[0]}` are
                    // the scalar itself (bash treats it as a one-element array). An unset name is no element at all:
                    // `unset z; f "${z[@]}"` passes no argument (`-ne $null` drops the unset scalar, keeps an empty one).
                    string whole = bvs.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && !char.IsAsciiDigit(bvs.Name[0])
                        && PsBuild.ShellArrayExpr(bvs.Name) is null
                        ? $"$(if ($null -ne {arrayVar}) {{ {arrayVar} }} else {{ @({EmitSimpleVar(bvs.Name)}) -ne $null }})"
                        : arrayVar;
                    if (subscript == "0" && !ReferenceEquals(whole, arrayVar))
                    {
                        // $Matches (BASH_REMATCH) is keyed by int; every other array reads by the string key.
                        string zero = bvs.Name == "BASH_REMATCH" ? "0" : "'0'";
                        return $"$(if ($null -eq {arrayVar}) {{ {EmitSimpleVar(bvs.Name)} }} else {{ {arrayVar}[{zero}] }})";
                    }
                    if (subscript == "*" && inDoubleQuote)
                        return $"$(@(if ({arrayVar} -is [System.Collections.IDictionary]) {{ {arrayVar}.Values }} else {{ {whole} }}) -join {PsBuild.IfsJoinSeparator})";
                    if (subscript is "@" or "*")
                        return $"$(if ({arrayVar} -is [System.Collections.IDictionary]) {{ {arrayVar}.Values }} else {{ {whole} }})";
                    // ${m[$k]} / ${a[$i]}: the subscript is a variable's value.
                    if (System.Text.RegularExpressions.Regex.Match(subscript, @"^\$\{?(\w+)\}?$") is { Success: true } sv)
                    {
                        return PsBuild.NullSafeElement(arrayVar, EmitVarSubscript(arrayVar, EmitSimpleVar(sv.Groups[1].Value)), plainScalar, plainScalar is null ? null : bvs.Name);
                    }
                    // An element of an unset array is empty (indexing $null threw "Cannot index into a null array").
                    if (IsPlainIndex(subscript, out int plainIdx))
                    {
                        // $Matches (BASH_REMATCH) is keyed by int; every other array reads by the string key.
                        string key = bvs.Name == "BASH_REMATCH" ? subscript : $"'{subscript}'";
                        return PsBuild.NullSafeElement(arrayVar, key, badSubscriptName: plainIdx < 0 && plainScalar is not null ? bvs.Name : null);
                    }
                    string wordSub = EmitWordSubscript(arrayVar, subscript);
                    return PsBuild.NullSafeElement(arrayVar, wordSub, !wordSub.StartsWith('\'') ? plainScalar : null, !wordSub.StartsWith('\'') && plainScalar is not null ? bvs.Name : null);
                }

                // Whole-array operator: only slicing (${arr[@]:off:len}) maps cleanly to
                // a PowerShell range index; other ops degrade to the whole array.
                if (subscript is "@" or "*")
                {
                    if (EmitArraySlice(arrayVar, subOp, inDoubleQuote, label: bvs.Name + "[" + subscript + "]") is { } slice)
                        return inDoubleQuote && subscript == "*" ? "$(@(" + slice + ") -join " + PsBuild.IfsJoinSeparator + ")" : slice;
                    // `${a[@]@Q}` / `${a[@]@a}` / `${A[@]@P}` / `${a[@]@E}`: the transform applies to EACH element (the values
                    // of an associative array).
                    if (subOp is "@Q" or "@a" or "@P" or "@E")
                    {
                        string srcv = $"$(if ({arrayVar} -is [System.Collections.IDictionary]) {{ {arrayVar}.Values }} else {{ {arrayVar} }})";
                        string each = subOp switch
                        {
                            "@Q" => "[PsBash.Cmdlets.BashQuoteText]::ForReuse([string]$_)",
                            "@P" => PsBuild.PromptExpand("[string]$_"),
                            "@E" => "[PsBash.Cmdlets.BashPromptText]::Unescape([string]$_)",
                            _ => $"$(if ({arrayVar} -is [System.Collections.IDictionary]) {{ 'A' }} else {{ 'a' }})",
                        };
                        string mappedQ = $"@({srcv}) | ForEach-Object {{ {each} }}";
                        return subscript == "*" && inDoubleQuote
                            ? $"$(@({mappedQ}) -join {PsBuild.IfsJoinSeparator})"
                            : $"$({mappedQ})";
                    }
                    // `${a[@]/o/0}` `${a[@]%o}` `${a[@]#?}` `${a[@]^^}`: the operator applies to EACH element.
                    if (subOp[0] is '/' or '#' or '%' or '^' or ',')
                    {
                        const string elem = "$__ae";
                        string source = $"$(if ({arrayVar} -is [System.Collections.IDictionary]) {{ {arrayVar}.Values }} else {{ {arrayVar} }})";
                        if (EmitScalarSuffix(elem, subOp, false, bvs.ArgWord) is { } perElement)
                        {
                            string mapped = $"@({source}) | ForEach-Object {{ {elem} = [string]$_; {perElement} }}";
                            return subscript == "*" && inDoubleQuote
                                ? $"$(@({mapped}) -join {PsBuild.IfsJoinSeparator})"
                                : $"$({mapped})";
                        }
                    }
                    // `${a[@]:-word}` / `${a[@]:+word}`: "the array has elements" is the test (an associative array: its values).
                    if (subOp.Length > 1 && (subOp.StartsWith(":-") || subOp.StartsWith(":+") || subOp[0] is '-' or '+'))
                    {
                        bool alt = subOp.Contains('+');
                        string word = subOp.StartsWith(':') ? subOp[2..] : subOp[1..];
                        // The scalar emitter renders `word` (with its own quoting / expansions) as the default / alternative arm.
                        string arm = EmitScalarSuffix("$null", ":-" + word, false, bvs.ArgWord) ?? "''";
                        // Read through Get-Variable: an unset array must be "empty", not an unbound-variable error under `set -u`.
                        string av = arrayVar.StartsWith("$") && arrayVar.AsSpan(1).IndexOfAnyExcept(VarNameChars) < 0
                            ? $"(Get-Variable -Name {arrayVar[1..]} -ValueOnly -ErrorAction SilentlyContinue)"
                            : arrayVar;
                        // A variable that holds no array (a `local a` that was never written, an unset local) has no element.
                        // REGRESSION: @($null) counted as one, so `local a; echo "${a[*]-w}"` was empty, not w.
                        // A scalar (`s=abc`, a `local o=v` over the caller's array) is one element, the scalar itself.
                        string scalar = arrayVar == "$" + bvs.Name && EmitSimpleVar(bvs.Name, arrayElem0: false) is var own && own != arrayVar
                            ? $" else {{ @({own}) -ne $null }}"
                            : "";
                        string src = $"@(if ({av} -is [System.Collections.IDictionary]) {{ {av}.Values }} elseif ($null -ne {av}) {{ {av} }}{scalar})";
                        // The colon forms also treat a lone empty element as null (`a=(""); ${a[@]:-w}` is w); two empties are not.
                        string has = subOp.StartsWith(':')
                            ? $"({src}.Count -gt 1 -or ({src}.Count -eq 1 -and {src}[0]))"
                            : $"{src}.Count -gt 0";
                        return alt
                            ? $"$(if ({has}) {{ {arm} }} else {{ '' }})"
                            : $"$(if ({has}) {{ {(subscript == "*" && inDoubleQuote ? "(" + src + " -join " + PsBuild.IfsJoinSeparator + ")" : src)} }} else {{ {arm} }})";
                    }
                    return arrayVar;
                }

                // Single element: the indexed value is a scalar string — apply the same
                // scalar suffix operator the plain-variable path uses.
                bool plainSub = IsPlainIndex(subscript, out int scalarIdx);
                string subExpr = plainSub ? subscript
                    // ${m[$k]:-0}: a variable subscript is the variable's value, as in the operator-less form above.
                    : System.Text.RegularExpressions.Regex.Match(subscript, @"^\$\{?(\w+)\}?$") is { Success: true } subVar
                        ? EmitVarSubscript(arrayVar, EmitSimpleVar(subVar.Groups[1].Value))
                        : EmitWordSubscript(arrayVar, subscript);
                string elemRef = $"{arrayVar}[{subExpr}]";
                // A SCALAR (`s=pq`) has no PowerShell variable, and indexing $null throws ("Cannot index into a null
                // array"). bash treats it as a one-element array: ${s[0]-w} is pq, ${s[1]-w} is w. The assigning forms
                // keep the plain element reference AssignDefault parses.
                if (arrayVar == "$" + bvs.Name && subOp.Length > 0 && subOp[0] != '=' && !subOp.StartsWith(":=", StringComparison.Ordinal))
                    elemRef = plainSub && scalarIdx >= 0
                        ? $"$(if ($null -eq {arrayVar}) {{ {(scalarIdx == 0 ? EmitSimpleVar(bvs.Name) : "$null")} }} else {{ {elemRef} }})"
                        : PsBuild.NullSafeElement(arrayVar, subExpr, !plainSub && !subExpr.StartsWith('\'') ? plainScalar : null, !subExpr.StartsWith('\'') && plainScalar is not null ? bvs.Name : null);
                return EmitScalarSuffix(elemRef, subOp, inDoubleQuote, bvs.ArgWord, bvs.Name + "[" + subscript + "]")
                    ?? (inDoubleQuote ? $"$({elemRef})" : elemRef);
            }
        }

        // Array length: ${#arr[@]} or ${#arr[*]} -> $arr.Count
        if (bvs.Suffix.StartsWith("#L[", StringComparison.Ordinal) && bvs.Suffix.EndsWith(']'))
        {
            string subscript = bvs.Suffix[3..^1]; // strip #L[ and ]
            if (subscript is "@" or "*")
            {
                string lenArr = PsBuild.ShellArrayExpr(bvs.Name) ?? $"${bvs.Name}";
                // Always a subexpression: bare `$a.Count` glued to a literal (`len=${#a[@]}`) expands only `$a`.
                // A scalar (`s=abc`, an env var) is a one-element array: `${#s[@]}` is 1.
                if (lenArr.AsSpan(1).IndexOfAnyExcept(VarNameChars) < 0 && bvs.Name.Length > 0)
                    return $"$(if ({lenArr} -is [System.Collections.IDictionary]) {{ {lenArr}.Count }} elseif ({lenArr} -is [System.Collections.ICollection]) {{ {lenArr}.Count }} elseif ($null -ne {lenArr}) {{ @({lenArr}).Count }} elseif ($null -ne {EmitSimpleVar(bvs.Name)}) {{ 1 }} else {{ 0 }})";
                return $"$({lenArr}.Count)";
            }
            // ${#a[N]}: the length of ONE element (a string), not of the array.
            // (`${s#[0-9]}` is a strip pattern that merely starts with `[`: the subscript must be arithmetic text.)
            if (System.Text.RegularExpressions.Regex.IsMatch(subscript, @"^[\w+\-*/% ]+$") || BashParser.FindSubscriptClose(bvs.Suffix, 2) == bvs.Suffix.Length - 1)
            {
                string elemLen = EmitBracedVar(bvs with { Suffix = "[" + subscript + "]" });
                return $"$([PsBash.Cmdlets.BashLocale]::Length([string]({elemLen})))";
            }
        }

        // `${@@Q}` / `${*@Q}`: quote-for-reuse applies to EACH positional parameter.
        // `${@@a}` / `${*@a}`: a positional parameter has no attributes, so each one becomes the empty string.
        if (bvs.Name is "@" or "*" && bvs.Suffix is "@Q" or "@a")
        {
            string posQ = $"@({PsBuild.BuildPositionalExpansion("@")}) | ForEach-Object {{ "
                + (bvs.Suffix == "@a" ? "''" : "[PsBash.Cmdlets.BashQuoteText]::ForReuse([string]$_)") + " }";
            return bvs.Name == "*" && inDoubleQuote
                ? $"$(@({posQ}) -join {PsBuild.IfsJoinSeparator})"
                : $"$({posQ})";
        }
        string varRef = EmitSimpleVar(bvs.Name, strict: bvs.Suffix.StartsWith("/", StringComparison.Ordinal) || bvs.Suffix == "#L" || IsSliceSuffix(bvs.Suffix)
            || bvs.Suffix is ['@', _]); // `${undef@Q}` / `${undef@P}` under set -u are unbound
        // `$?` `$#` `$$` `$!` and the computed scalars ($SECONDS, $RANDOM, ...) are numbers in PowerShell, and 0 is falsy
        // there: `${?:-q}` after a success gave q (bash: 0), `${SECONDS:+y}` in the first second gave "". A colon operator
        // tests the TEXT, as bash does ("0" is non-empty); the plain `-` `+` `=` `?` test set-ness, which the cast would
        // lose (an unset `$!` is null, `[string]` makes it "": `${!-dash}` printed nothing).
        if (IsNumericShellValue(bvs.Name) && bvs.Suffix is { } colonSfx && colonSfx.StartsWith(":", StringComparison.Ordinal))
            varRef = $"([string]{varRef})";

        // Name-prefix expansion: ${!prefix*} / ${!prefix@} -> the NAMES of
        // variables starting with `prefix`. ps-bash models bash variables as
        // env vars, so match over env:. (bash * joins on IFS, @ keeps words
        // separate; both yield the same name set here.)
        // Indirect expansion ${!a}: the value of the variable whose NAME is $a's value.
        if (bvs.Suffix is { } indSfx && indSfx.StartsWith("!indirect", StringComparison.Ordinal) && indSfx.Length > "!indirect".Length)
        {
            // ${!ref OP word}: the operator applies to the value of the variable NAMED by $ref.
            string op = indSfx["!indirect".Length..];
            string IndLookup(bool nameOnly) =>
                "Get-BashIndirectValue -Ref (" + IndirectRef(bvs.Name, false) + ") -RefName " + IndirectRefName(bvs.Name)
                + " -Pos @(" + PsBuild.BuildPositionalExpansion("@") + ")" + IndirectLineArg() + (nameOnly ? " -NameOnly" : "");
            // `${!ref@a}`: the attribute letters of the variable NAMED by $ref.
            if (op == "@a")
                return "$(& { $__in = [string]$(" + IndLookup(true) + "); if ($__in) { $__iv = Get-Variable -Name $__in -ValueOnly -ErrorAction Ignore; "
                    + "if ($null -eq $__iv) { $__iv = [PsBash.Cmdlets.BashVariableStore]::Get($__in) }; "
                    + "[PsBash.Cmdlets.BashQuoteText]::Attributes($__in, $__iv) } })";
            if (op.StartsWith(":=", StringComparison.Ordinal) || op.StartsWith('='))
            {
                string assigned = EmitScalarSuffix("$__iv", op, false, bvs.ArgWord) ?? "$__iv";
                // The name first: an unset or empty ref reports its error once and assigns nothing.
                return "$(& { $__ivn = [string]$(" + IndLookup(true) + "); if ($__ivn -eq '') { return }; "
                    + "$__iv0 = $(" + IndLookup(false) + "); $__iv = $__iv0; $__ir = " + assigned + "; "
                    + "if ($__iv -cne $__iv0) { [PsBash.Cmdlets.BashVariableStore]::Set($__ivn, [string]$__iv) }; $__ir })";
            }
            string indRef = "$(" + IndLookup(false) + ")";
            // Always the `$( … )` subexpression form: it stays one word beside a literal prefix (`x=${!ref-d}`).
            return EmitScalarSuffix(indRef, op, true, bvs.ArgWord) ?? indRef;
        }
        if (bvs.Suffix == "!indirect")
        {
            // The name's value is a variable name, or a positional index (`n=2; ${!n}`, `${!#}` = the last argument).
            // An unset name ref is bash's "invalid indirect expansion", which Get-BashIndirectValue reports, even under
            // set -u; only special parameters (`${!#}`) keep the strict read.
            bool namedRef = System.Text.RegularExpressions.Regex.IsMatch(bvs.Name, @"^[A-Za-z_]\w*$");
            string lookup = "& { $__indv = (" + IndirectRef(bvs.Name, !namedRef) + "); $__ind = [string]$__indv; "
                + "if ($__ind -match '^[0-9]+$') { $__pp = @(" + PsBuild.BuildPositionalExpansion("@") + "); "
                + "if ([int]$__ind -eq 0) { " + EmitSimpleVar("0", strict: true) + " } elseif ([int]$__ind -le $__pp.Count) { $__pp[[int]$__ind - 1] } } "
                + "else { Get-BashIndirectValue -Ref $__indv -RefName " + IndirectRefName(bvs.Name)
                + " -Pos @(" + PsBuild.BuildPositionalExpansion("@") + ")" + IndirectLineArg() + " } }";
            // Under set -u a ref that names an unset variable ends the script like a direct read
            // (`r=nope; set -u; echo ${!r}` is "!r: unbound variable", status 1); a failed lookup already reported.
            if (_nounsetMode && namedRef)
                return "$($__psbash_iv = " + lookup + "; if ($global:__BashNounset -and $null -eq $__psbash_iv -and -not $global:__BashExpansionFailed) { "
                    + PsBuild.ParamErrorThrowStatements(PsBuild.SingleQuote("!" + bvs.Name + ": "), "'unbound variable'") + " } else { $__psbash_iv })";
            return $"$({lookup})";
        }

        if (bvs.Suffix is "!names" or "!names*")
        {
            // Listed and matched under the BASH name: a diverted `path` (stored __psbash_cv_0_PATH, BashNameCase) matches
            // ${!pa*} and prints as path.
            string prefix = BashNameCase.ToBash(bvs.Name);
            string expr = $"@(@(Get-ChildItem env: | ForEach-Object {{ [PsBash.Core.BashNameCase]::ToListed($_.Name) }} | Where-Object {{ $_ -clike '{prefix}*' }}) + @(Get-Variable -Name '{prefix}*', '{BashNameCase.Prefix}*' -ErrorAction SilentlyContinue | Where-Object {{ $_.Options -eq 'None' -and ($_.Value -is [array] -or $_.Value -is [System.Collections.IDictionary]) -and $_.Name -cnotin 'args','input','Error','Matches','PSBoundParameters' }} | ForEach-Object {{ [PsBash.Core.BashNameCase]::ToBash($_.Name) }} | Where-Object {{ $_ -clike '{prefix}*' }}) | Sort-Object -Unique -CaseSensitive)";
            // Quoted, ${!p*} is one word joined with the first IFS character; ${!p@} in a string joins with spaces.
            if (inDoubleQuote) return bvs.Suffix == "!names*" ? $"$(@({expr}) -join {PsBuild.IfsJoinSeparator})" : $"$({expr})";
            return expr;
        }

        // Array keys/indices: ${!arr[@]}. bash gives the KEYS of an associative
        // array but the numeric INDICES (0..n-1) of an indexed array — and `.Keys`
        // does not exist on a PowerShell array, so the old emission crashed
        // ("Object reference not set") on a normal `arr=(a b c)`. Branch on the
        // runtime type; guard the empty array (0..-1 would descend to @(0,-1)).
        //
        // As a BARE argument use the array-subexpression `@(...)`, not `$(...)`:
        // a `$(...)` that yields an empty collection still binds ONE $null
        // positional argument (`echo ${!arr[@]}` on an empty array → the cmdlet
        // sees a lone null → NPE in ConvertFromBashArgs). `@(...)` unrolls an
        // empty array to ZERO arguments (bash parity: empty line) and a populated
        // one to N separate args. Inside double quotes the expansion is joined
        // into the string, so `$(...)` is correct there.
        if (bvs.Suffix.StartsWith("!"))
        {
            string idxBody = $"if (${bvs.Name} -is [System.Collections.IDictionary]) "
                + $"{{ ${bvs.Name}.Keys }} elseif (${bvs.Name}.Count -gt 0) "
                + $"{{ 0..(${bvs.Name}.Count - 1) }} else {{ @() }}";
            if (inDoubleQuote)
                return bvs.Suffix == "![*]" ? $"$(@({idxBody}) -join {PsBuild.IfsJoinSeparator})" : $"$({idxBody})";
            return $"@({idxBody})";
        }

        // Scalar suffix operators (default/assign/alt/error, removal, replace, slice,
        // case, @-transform). Shared with array-element expansions like ${arr[0]##*/}.
        if (bvs.Name is "@" or "*" && EmitPositionalWordOp(bvs.Name, bvs.Suffix, inDoubleQuote, bvs.ArgWord) is { } posOp)
            return posOp;
        // ${@#a} ${*/x/y} ${@%d} ${*^}: the operator applies to EACH parameter, then the words are joined (* quoted) or kept apart.
        if (bvs.Name is "@" or "*" && bvs.Suffix.Length > 0 && (bvs.Suffix[0] is '^' or ',' || bvs.Suffix.Length > 1 && bvs.Suffix[0] is '/' or '%' or '#'))
        {
            string elem = EmitScalarSuffix("$__psbpe", bvs.Suffix, false, bvs.ArgWord) ?? "$__psbpe";
            string list = "$(if ($null -ne $global:BashPositional -and $global:BashPositional.Count) { $global:BashPositional } else { $args })";
            string each = $"@(@({list}) | ForEach-Object {{ $__psbpe = [string]$_; {elem} }})";
            return !inDoubleQuote ? each : bvs.Name == "*" ? $"$((@({list}) | ForEach-Object {{ $__psbpe = [string]$_; {elem} }}) -join {PsBuild.IfsJoinSeparator})" : "$" + each[1..];
        }
        return EmitScalarSuffix(varRef, bvs.Suffix, inDoubleQuote, bvs.ArgWord, bvs.Name) ?? varRef;
    }

    // `${@-w}` `${@:+w}` `${*:-w}` …: the operand is the positional LIST, not a string. `-` / `+` test only whether
    // any parameter is set; `:-` / `:+` also treat the expansion as null: no words, one empty word, or (`"$*"`) a
    // join that is empty. Two empty parameters are two words, so not null.
    private static string? EmitPositionalWordOp(string name, string suffix, bool inDoubleQuote, ImmutableArray<WordPart>? argWord)
    {
        bool colon = suffix.StartsWith(':');
        string op = colon ? suffix[1..] : suffix;
        if (op.Length == 0 || op[0] is not ('-' or '+')) return null;
        // `set -- ""` is a ONE-element list holding "", which a plain `if ($list)` takes for empty.
        string pos = "$(if ($null -ne $global:BashPositional -and $global:BashPositional.Count) { $global:BashPositional } else { $args })";
        bool joined = name == "*" && inDoubleQuote;
        string value = joined ? $"(@({pos}) -join {PsBuild.IfsJoinSeparator})"
            : inDoubleQuote ? pos
            : $"@(@({pos}) | Where-Object {{ $_ -ne '' }})"; // unquoted: empty words vanish
        string isNull = !colon
            ? $"@({pos}).Count -eq 0"
            : joined
                ? $"-not {value}"
                : $"@({pos}).Count -eq 0 -or (@({pos}).Count -eq 1 -and -not [string]@({pos})[0])";
        string arm = EmitScalarSuffix("$null", ":-" + op[1..], inDoubleQuote, argWord) ?? "''";
        return op[0] == '-'
            ? $"$(if ({isNull}) {{ {arm} }} else {{ {value} }})"
            : $"$(if ({isNull}) {{ '' }} else {{ {arm} }})";
    }

    // Emit a scalar parameter-expansion suffix operator applied to an arbitrary base
    // reference (a plain variable, or an array element like `$arr[0]`). Returns null if
    // `suffix` is not a scalar operator handled here — the caller falls back to the bare
    // reference. Keeping this independent of the variable name lets ${arr[0]##*/},
    // ${arr[i]:-x}, etc. reuse the exact same operator semantics as ${VAR##*/}.
    /// <summary>`${x:?msg}` / `${x?msg}`: throw the typed error a subshell scope catches (bash ends only the subshell).</summary>
    /// <summary><c>${x:1}</c> / <c>${x: -1:2}</c> (a substring), as opposed to <c>${x:-d}</c> <c>${x:=d}</c> <c>${x:+d}</c> <c>${x:?m}</c>.</summary>
    private static bool IsSliceSuffix(string suffix)
        => suffix.Length > 1 && suffix[0] == ':' && suffix[1] is not ('-' or '=' or '+' or '?');

    /// <summary>The assigning half of <c>${x=d}</c> / <c>${x:=d}</c>. An array element (<c>${arr[0]=d}</c>) goes through
    /// <c>Set-BashElement</c>, which grows the array; a plain PowerShell index assignment throws past the end.</summary>
    private static string AssignDefault(string varRef, string value)
    {
        if (PsBuild.ReadThroughNamerefName(varRef) is { } nameref)
            return PsBuild.AssignDefaultThroughNameref(nameref, value);
        var m = System.Text.RegularExpressions.Regex.Match(varRef, @"^\$([A-Za-z_]\w*)\[(.+)\]$");
        if (!m.Success) return $"({varRef} = {value})";
        string arr = "$" + m.Groups[1].Value;
        // An integer array stores, and the expansion yields, the value as arithmetic (`${a[5]:=2+2}` is 4).
        if (IsIntegerArray(m.Groups[1].Value)) value = PsBuild.IntegerValue(value, _nounsetMode);
        return $"$($__psbV = {value}; {PsBuild.SetElement(arr, m.Groups[2].Value, "$__psbV", append: false, integer: false)}; $__psbV)";
    }

    private static string ParamErrorThrow(string varRef, string argVal)
    {
        var name = varRef.StartsWith("$env:", StringComparison.Ordinal) ? varRef[5..].Trim('{', '}', '(', ')')
            : PsBuild.ReadThroughNamerefName(varRef) ?? "";
        var prefix = name.Length > 0 ? PsBuild.SingleQuote(name + ": ") : "''";
        return "$(" + PsBuild.ParamErrorThrowStatements(prefix, argVal) + ")";
    }

    private static string? EmitScalarSuffix(string varRef, string suffix, bool inDoubleQuote,
        ImmutableArray<WordPart>? argWord = null, string? label = null)
    {
        string open = inDoubleQuote ? "$(" : "(";

        // Quote safety is NOT the same question as `inDoubleQuote`.
        //
        // `open` asks "am I being emitted directly into a PowerShell double-quoted
        // string right now?" — that decides `$(` vs `(`.
        //
        // The QUOTE CHARACTER asks a wider question: "will this text end up inside
        // SOME enclosing double-quoted string?" A command substitution resets
        // inDoubleQuote to false for its body (a `$( … )` is a fresh expression
        // scope) but does NOT leave the enclosing string — `_dqNestDepth` tracks
        // that. Keying the quote on inDoubleQuote alone emitted
        //   "$(git ($env:x ? "--dir=$env:x" : "") rev-parse)"
        // whose inner `"` closed the outer string ("The string is missing the
        // terminator"), breaking git-completion.bash. Single quotes are inert at
        // any nesting depth — the same rule NeedsSingleQuotedLiteral already uses.
        bool nested = inDoubleQuote || _dqNestDepth > 0;
        char q = nested ? '\'' : '"';

        // The word-bearing operators (default/assign/alt/error message) carry a DECOMPOSED
        // argument word (parser populates BracedVarSub.ArgWord). Emit it through the normal
        // word machinery so $var/$(cmd)/"$@" expand — the ${1+"$@"} fix. FlattenParts always
        // yields a PowerShell double-quoted string, valid in both the bare `(...)` and the
        // double-quote `$(...)` contexts (the subexpression reopens a fresh parse scope).
        // When ArgWord is null (array-element path, or a non-word operator) fall back to the
        // raw-slice literal so existing behavior is unchanged.
        // Bare context: the double-quoted flatten is safe (not nested) and matches the
        // historical literal emission. Inside an outer "$( … )" string a nested double-quoted
        // value mis-parses when empty / quote-bearing, so use the single-quote-safe path there.
        // A $( ) in W: one join expression in both contexts, never command text in "…".
        string ArgVal(string rawSlice) => inDoubleQuote ? ParenSafeLiteral(ArgValRaw(rawSlice)) : ArgValRaw(rawSlice);

        // PowerShell finds the end of "$( … )" by counting parens WITHOUT honouring the quotes inside, so a
        // literal operand holding an unbalanced ( or ) (`"${u-\(}"`) must not carry a raw paren there.
        static string ParenSafeLiteral(string expr) => PsBuild.ParenSafeLiteral(expr);

        string ArgValRaw(string rawSlice) =>
            !argWord.HasValue
                ? (nested ? PsBuild.SingleQuote(rawSlice) : $"\"{rawSlice}\"")
            : TryEmitEreOperand(argWord.Value, out var ereOperand) ? ereOperand
            : TryEmitJoinedValue(argWord.Value, out var joinedArg) ? joinedArg
            : nested ? EmitBracedArgWordValue(argWord.Value)
            : FlattenPartsToDoubleQuotedString(argWord.Value);

        // Length: ${#VAR}
        if (suffix == "#L")
        {
            // `${##}`: $# is a number, so its length is that of its text.
            if (varRef.Contains("BashPositional") && varRef.Contains(".Count")) varRef = $"([string]{varRef})";
            // Characters, or bytes in the C locale (BashLocale); a subexpression in both contexts.
            return $"$([PsBash.Cmdlets.BashLocale]::Length({varRef}))";
        }

        // The `:`-prefixed forms act when the variable is unset OR EMPTY.
        //
        // These used to emit `??`, which only tests for $null — so a variable SET
        // TO EMPTY skipped the operator entirely and `x=; echo ${x:-d}` printed
        // nothing instead of `d`. That is the single most common parameter
        // expansion in shell scripts, and the failure was silent (found by the
        // oracle differential sweep, invisible to every parse check).
        //
        // The PowerShell ternary is exactly bash's test: `""` and `$null` are both
        // falsy, while `"0"` — which bash also treats as set-and-non-empty — is
        // TRUTHY in PowerShell (unlike in C). Verified directly against pwsh.
        //
        // Default value: ${VAR:-default}
        if (suffix.StartsWith(":-"))
            return $"{open}{varRef} ? {varRef} : {ArgVal(suffix[2..])})";
        // Assign default: ${VAR:=default}
        if (suffix.StartsWith(":="))
            return $"{open}{varRef} ? {varRef} : {AssignDefault(varRef, ArgVal(suffix[2..]))})";
        // Use alternative: ${VAR:+alt}
        if (suffix.StartsWith(":+"))
            return $"{open}{varRef} ? {ArgVal(suffix[2..])} : {q}{q})";
        // Error if unset: ${VAR:?message}
        if (suffix.StartsWith(":?"))
            return $"{open}{varRef} ? {varRef} : {ParamErrorThrow(varRef, ArgVal(suffix[2..]))})";

        // Colon-less unset-only variants: ${VAR-w} ${VAR=w} ${VAR+w} ${VAR?msg}.
        // Bash distinguishes these (act only when UNSET) from the `:`-prefixed forms
        // (act when unset OR empty). `$env:X` is $null when unset but "" when set to
        // empty, so `??` is an EXACT match for the unset-only test — which is also
        // precisely why it was WRONG for the `:` forms above.
        if (suffix.StartsWith("-"))
            return $"{open}{varRef} ?? {ArgVal(suffix[1..])})";
        if (suffix.StartsWith("="))
            return $"{open}{varRef} ?? {AssignDefault(varRef, ArgVal(suffix[1..]))})";
        if (suffix.StartsWith("+"))
            // Set-but-EMPTY counts as set here (an array element can hold ""), so test for $null, not truthiness.
            return $"{open}$null -ne {varRef} ? {ArgVal(suffix[1..])} : {q}{q})";
        // With no word bash says "parameter not set" (the colon form's default is "parameter null or not set").
        if (suffix.StartsWith("?"))
            return $"{open}{varRef} ?? {ParamErrorThrow(varRef, suffix.Length == 1 ? "'parameter not set'" : ArgVal(suffix[1..]))})";

        // The pattern operators # ## % %% / // /# /%: the operand is a pattern word, matched by the one compiler at
        // run time (PsEmitter.Patterns.cs).
        if (suffix.Length > 0 && suffix[0] is '#' or '%' or '/' && TryEmitPatternOperator(varRef, suffix, inDoubleQuote) is { } patternOp)
            return patternOp;
        // Slice: ${VAR:offset:length} or ${VAR:offset}. The body is trimmed so a
        // negative offset written with the disambiguating space — ${VAR: -2}
        // (without the space it would be the ${VAR:-default} operator) — parses.
        // A negative offset counts from the end (bash), so it maps to
        // Length - |offset|; indices are clamped so an out-of-range slice yields
        // "" instead of throwing (.NET Substring is strict where bash is lenient).
        if (suffix.StartsWith(":") && suffix.Length > 1)
        {
            var sliceBody = suffix[1..].Trim();
            var sliceParts = SplitSlice(sliceBody);
            // Plain decimal bounds (`${s:2}`, `${s: -3:2}`) are a direct, clamped Substring. Any other bound -- `010` (octal
            // 8), `08` (an error), `i+1`, `$i` -- is an arithmetic expression for the one evaluator, below.
            int fastLength = -1;
            if (IsPlainIndex(sliceParts[0].Trim(), out int offset)
                && (sliceParts.Length == 1 || (IsPlainIndex(sliceParts[1].Trim(), out fastLength) && fastLength >= 0)))
            {
                string sv = "([string]" + varRef + ")";   // an unset variable slices as the empty string
                string len = $"{sv}.Length";
                string start = offset >= 0
                    ? $"[Math]::Min({offset}, {len})"
                    : $"[Math]::Max(0, {len} - {-offset})";
                string expr = sliceParts.Length == 1
                    ? $"{sv}.Substring({start})"
                    : $"{sv}.Substring({start}, [Math]::Min({fastLength}, {len} - ({start})))";
                return inDoubleQuote ? $"$({expr})" : expr;
            }

            // Non-literal offset/length (e.g. ${x:$i}, ${x:$i:$n}, ${x:i+1}). Bash
            // treats both as ARITHMETIC expressions, so route each through
            // Invoke-BashArith (which resolves bare and $-prefixed variables) in a
            // scriptblock that evaluates each component ONCE and normalizes/clamps at
            // runtime. Without this, ${x:$i} failed the digit test above and silently
            // fell through to the bare variable — dropping the slice entirely.
            {
                var sb = new StringBuilder("& { $__psbS = [string](");
                sb.Append(varRef);
                sb.Append("); $__psbO = ").Append(EmitArithOperandValue(sliceParts[0], label)).Append("; ");
                sb.Append("if ($__psbO -lt 0) { $__psbO = [Math]::Max(0, $__psbS.Length + $__psbO) } ");
                sb.Append("else { $__psbO = [Math]::Min($__psbO, $__psbS.Length) }; ");
                if (sliceParts.Length == 2)
                {
                    // An empty length is an empty expression, 0 (`${s:1:}` is empty).
                    sb.Append("$__psbL = ").Append(EmitArithOperandValue(sliceParts[1], label)).Append("; ");
                    // bash: negative length ends |length| chars from the string end. A huge one is clamped first.
                    sb.Append("$__psbE = if ($__psbL -ge 0) { $__psbO + [Math]::Min($__psbL, $__psbS.Length) } else { $__psbS.Length + $__psbL }; ");
                    sb.Append("$__psbC = [Math]::Max(0, [Math]::Min($__psbE, $__psbS.Length) - $__psbO); ");
                    sb.Append("$__psbS.Substring($__psbO, $__psbC) }");
                }
                else
                {
                    sb.Append("$__psbS.Substring($__psbO) }");
                }
                // Wrap in a subexpression in EVERY context: a bare `& { … }` is not a
                // valid command argument (`&` would parse as the background operator).
                return $"$({sb})";
            }
        }

        // Case conversion: ${VAR^^} ${VAR,,} ${VAR^} ${VAR,}. An optional pattern (`${x,A}`, `${x^^[a-c]}`) limits it to
        // the characters that match it whole; an unset variable converts to the empty string.
        if (suffix.Length > 0 && suffix[0] is '^' or ',' && TryEmitPatternOperator(varRef, suffix, inDoubleQuote) is { } caseOp)
            return caseOp;
        // Transform operators ${VAR@op} (bash 4.4+/5.1). @Q (quote-for-reuse) and the case
        // transforms map cleanly; @E/@P/@A/@a have no PowerShell equivalent and degrade to
        // the bare value (documented gap, emitter-strategy.md §6) — never silently dropped.
        if (suffix.StartsWith("@") && suffix.Length >= 2)
        {
            switch (suffix[1])
            {
                case 'Q':
                    return $"$(if ($null -eq {varRef}) {{ '' }} else {{ [PsBash.Cmdlets.BashQuoteText]::ForReuse({varRef}) }})";
                case 'P':
                    return $"{open}{PsBuild.PromptExpand(varRef)})";
                case 'E':
                    return $"{open}[PsBash.Cmdlets.BashPromptText]::Unescape({varRef}))";
                case 'U':
                    return inDoubleQuote ? $"$({varRef}.ToUpper())" : $"{varRef}.ToUpper()";
                case 'L':
                    return inDoubleQuote ? $"$({varRef}.ToLower())" : $"{varRef}.ToLower()";
                case 'u':
                    return $"{open}{varRef}.Substring(0,1).ToUpper() + {varRef}.Substring(1))";
                case 'l':
                    return $"{open}{varRef}.Substring(0,1).ToLower() + {varRef}.Substring(1))";
                default:
                    return varRef;
            }
        }

        return null;
    }

    /// <summary>
    /// Emit <c>${@:offset[:length]}</c> / <c>${*:…}</c> — a slice of the positional
    /// parameters — by reusing the runtime-clamped <see cref="EmitArraySlice"/> over
    /// the positional array. Returns null when the suffix is not a numeric slice, so
    /// the caller degrades instead of emitting something broken.
    /// <para>
    /// Oracle-verified indexing: bash slices the list <c>$0 $1 $2 ...</c>, so <c>${@:1}</c> is the whole
    /// positional list and <c>${@:0}</c> starts with <c>$0</c>. <see cref="EmitArraySlice"/> puts <c>$0</c>
    /// in front when <c>positional</c> is set; a negative offset counts from the end (<c>${@: -1}</c> = last).
    /// </para>
    /// </summary>
    private static string? EmitPositionalSlice(string suffix, bool inDoubleQuote, string name)
        => EmitArraySlice(PsBuild.BuildPositionalExpansion("@"), suffix, inDoubleQuote, positional: true, label: name);

    private static string EmitSimpleVarBraced(string name, bool strict = false)
    {
        // Emit ${name} or ${env:name} with braces to prevent PS drive-reference misparse.
        if (IsRuntimeNameref(name)) return RuntimeNamerefRead(name, strict);
        name = ResolveNameref(name);
        if (IsJobCaptured(name) || (_lexicalLocals is not null && _lexicalLocals.Contains(name)))
            return $"${{{name}}}";

        var special = PsBuild.TryMapSpecialVar(name, braced: true, inDoubleQuote: true);
        if (special is not null) return strict && _nounsetMode ? StrictPositional(name, special) : special;
        var plain = $"${{env:{EnvShadowName(name) ?? name}}}";
        return strict && _nounsetMode && EnvShadowName(name) is null ? StrictRead(name, plain) : plain;
    }
}
