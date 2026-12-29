using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// Arrays, indexed and associative: literals and keys, the variable a write goes to, elements and slices, and the words that
// stand for a whole array.
public static partial class PsEmitter
{
    /// <summary>
    /// The elements an array write stores into NAME (<c>a=(x y)</c>, <c>a+=(x)</c>, <c>a=([k]=v)</c>, <c>read -a</c>,
    /// <c>mapfile</c>): under the integer attribute each one's text as arithmetic (<see cref="PsBuild.IntegerElements"/>),
    /// otherwise the list as it is. With <see cref="PsBuild.SetElement"/>'s integer flag (<c>a[i]=v</c>), the one place an
    /// array write consults the attribute. REGRESSION: <c>declare -ai q=([1]=010); q[2]+=010</c> stored 010 and 010010
    /// (bash: 8 8). Guard: IntegerArrayWriteGuardTests.
    /// </summary>
    private static string ElementValues(string name, string elementsExpr, bool keepStatus = false)
        => IsIntegerArray(name) ? PsBuild.IntegerElements(elementsExpr, keepStatus) : elementsExpr;

    /// <summary>
    /// Around a whole <c>read -a NAME</c> / <c>mapfile NAME</c> / <c>readarray NAME</c> statement into an integer array
    /// (EmitSimpleFed, a lastpipe stage in EmitPipeline): the builtin stores the text, and the statement after it evaluates
    /// each element (<see cref="PsBuild.IntegerElements"/>), the builtin's status kept. <c>mapfile -O N</c> keeps the
    /// elements it does not write, so only what it wrote is converted: the array as it was is kept first, and an element
    /// still equal to its old value is left alone (bash: <c>a=(x y); declare -i a; mapfile -O 2 a &lt;&lt;&lt; 5+5</c> is
    /// <c>x y 10</c>). After the statement's redirects and its stdin feed, so <c>mapfile -t a &lt; f</c> converts what the
    /// redirect block stored. REGRESSION: appended to the command's own text, it ran inside
    /// <c>... | &amp; { Invoke-BashMapfile a; ... }</c> and left the array empty. A pipe stage other than a lastpipe one runs
    /// as a subshell (its writes are lost), so it needs none.
    /// </summary>
    private static string IntegerArrayAround(Command.Simple simple, string statement)
    {
        string? builtin = _intVars is { Count: > 0 } && simple.Words.Length > 0 ? GetLiteralValue(simple.Words[0]) : null;
        if (builtin is not ("read" or "mapfile" or "readarray")
            || BuiltinArrayOperand(simple.Words.RemoveAt(0), isRead: builtin == "read", out bool origin) is not { } name
            || !IsValidVarName(name) || !IsIntegerArray(name))
            return statement;
        string target = ArrayWriteTarget(name);
        return origin
            ? PsBuild.IntegerBefore(target) + statement + "; " + target + " = " + PsBuild.IntegerElements(target, keepStatus: true, sinceBefore: true)
            : statement + "; " + target + " = " + PsBuild.IntegerElements(target, keepStatus: true);
    }

    /// <summary>
    /// The array <c>read</c> stores into (its <c>-a NAME</c>) or <c>mapfile</c> / <c>readarray</c> does (its operand, else
    /// MAPFILE), read from static words; null when a word is not static or read has no <c>-a</c>. <paramref name="origin"/>:
    /// mapfile was given <c>-O</c> (it writes from there on and keeps the other elements).
    /// </summary>
    private static string? BuiltinArrayOperand(ImmutableArray<CompoundWord> words, bool isRead, out bool origin)
    {
        origin = false;
        string takesArgument = isRead ? "adinNptu" : "dnOsuCc";
        for (int i = 0; i < words.Length; i++)
        {
            if (GetLiteralValue(words[i]) is not { } word) return null;
            if (word == "--") return isRead ? null : i + 1 < words.Length ? GetLiteralValue(words[i + 1]) : "MAPFILE";
            if (word.Length < 2 || word[0] != '-') return isRead ? null : word;
            for (int j = 1; j < word.Length; j++)
            {
                if (takesArgument.IndexOf(word[j]) < 0) continue;
                origin |= !isRead && word[j] == 'O';
                string? argument = j + 1 < word.Length ? word[(j + 1)..] : ++i < words.Length ? GetLiteralValue(words[i]) : null;
                if (isRead && word[j] == 'a') return argument;
                break;
            }
        }
        return isRead ? null : "MAPFILE";
    }

    /// <summary>
    /// Builtins that evaluate an element operand's subscript at run time (<c>unset 'a[i]'</c>, <c>read "m[$k]"</c>,
    /// <c>printf -v 'a[i]'</c>, <c>test -v 'a[i]'</c>) and report one that is not an expression as the shell's diagnostic
    /// (<c>s.sh: line 3: 1/0: division by 0</c>, BashArrayElement.FailSubscript).
    /// </summary>
    private static readonly IReadOnlySet<string> s_elementOperandBuiltins = new HashSet<string>(StringComparer.Ordinal)
    {
        "unset", "read", "printf", "test", "[",
    };

    /// <summary>A word whose static start is <c>NAME[</c>: <c>'a[1/0]'</c>, <c>"m[$k]"</c>, <c>a[i]</c>.</summary>
    private static bool IsElementOperand(CompoundWord word)
    {
        var start = new StringBuilder();
        foreach (var part in word.Parts)
        {
            if (part is WordPart.Literal l) start.Append(l.Value);
            else if (part is WordPart.EscapedLiteral e) start.Append(e.Value);
            else if (part is WordPart.SingleQuoted q) start.Append(q.Value);
            else if (part is WordPart.DoubleQuoted d)
            {
                foreach (var inner in d.Parts)
                {
                    if (inner is WordPart.Literal il) start.Append(il.Value);
                    else break;
                }
                break;
            }
            else break;
        }
        return s_elementOperandStart.IsMatch(start.ToString());
    }

    private static readonly System.Text.RegularExpressions.Regex s_elementOperandStart =
        new(@"^[A-Za-z_][A-Za-z0-9_]*\[", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// True when a word is a whole-array expansion that iterates once per element
    /// in a for-in list: bare <c>${arr[@]}</c>/<c>${arr[*]}</c> and quoted
    /// <c>"${arr[@]}"</c> (each element preserved). Quoted <c>"${arr[*]}"</c> is
    /// excluded — it joins the array into one word (IFS), so it iterates once via
    /// the normal stringified path. Outputs the bare array name.
    /// </summary>
    private static bool IsArrayAllWord(CompoundWord w, out string arrayName)
    {
        arrayName = "";
        if (w.Parts.Length != 1)
            return false;
        if (w.Parts[0] is WordPart.BracedVarSub b && b.Suffix is "[@]" or "[*]")
        {
            arrayName = ResolveNameref(b.Name);
            return true;
        }
        if (w.Parts[0] is WordPart.DoubleQuoted dq && dq.Parts.Length == 1
            && dq.Parts[0] is WordPart.BracedVarSub qb && qb.Suffix == "[@]")
        {
            arrayName = ResolveNameref(qb.Name);
            return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="target"/>, or for an <see cref="PsBuild.ArraySlot"/> the slot bound once (<see cref="PsBuild.BindArraySlot"/>,
    /// a statement appended to <paramref name="sb"/>): the write mentions its target up to four times, each a run-time lookup.
    /// </summary>
    private static string BindArrayTarget(StringBuilder sb, string target)
    {
        if (!PsBuild.IsArraySlot(target) || target == PsBuild.BoundArraySlot) return target;
        sb.Append(PsBuild.BindArraySlot(target)).Append("; ");
        return PsBuild.BoundArraySlot;
    }

    /// <param name="name">The array as written.</param>
    /// <param name="declares">The write is the <c>local</c> itself (<c>local -a a=(1)</c>): it makes the function's own array.</param>
    private static string ArrayWriteTarget(string name, bool declares = false) =>
        ResolveNameref(name) is var resolved && resolved != name ? ArrayWriteTarget(resolved, declares) :
        // eval'd / sourced text runs in the calling function's scope: an array it assigns is the running function's local when
        // one holds the name (declared statically, or at run time: the text's own `local -a a` via EmitRunTimeArrayLocals,
        // `local -a "$1"; eval "$1+=(x)"`), or a caller's, else the shell's own. Which one is known only when the text runs,
        // so a later `a+=(3)` / `m[k]=v` / `S[5]=6` in the same text is the run-time slot (VarFrameStack.ArraySlot: the
        // nearest local array, else the global), and a subshell's journal puts the global back when it ends. REGRESSION: it
        // was `$global:a`, so `f(){ eval "$1"; }; f 'local -a a=(1 2); a+=(3)'` appended to a global and
        // `f() { local -a "$1"; eval "$1+=(x)"; }; a=(1); ( f a )` left a=(1 x).
        _context == TranspileContext.Eval && _functionDepth == 0 && _subshellDepth == 0
            ? (_evalLocalArrays || EvalLocalNames?.Contains(name) == true ? "$" + name
                : _globalArrayWrites ? "$global:" + name : PsBuild.ArraySlot(name)) :
        // Not this function's local: a calling function's local array of the name, else the global (bash's dynamic scope);
        // in a function defined inside a subshell, the subshell's own array (a subshell body's `$name` is its copy already).
        _functionDepth > _subshellFunctionDepth && _functionLocalNames is { } locals && (!locals.Contains(name) || !declares && LocalMayNotHold(name))
            ? PsBuild.ArraySlot(name)
        // A lastpipe stage runs in the shell, but inside the stage's `& { }`: `... | while read l; do a+=("$l"); done`
        // must append to the shell's array, not to one local to that block.
        : _lastpipeStageDepth > 0 && _functionDepth == 0 && _subshellDepth == 0
            ? "$global:" + name
        // A subshell body's array write goes to the array its code reads, through the subshell's journal, which puts it
        // back when the subshell ends: `$name = Set-BashElement $name ...` changes an associative or sparse array IN PLACE,
        // so a copy in the subshell's scope still changed the shell's array. REGRESSION: `declare -A d=([a]=1); ( d[a]=9 );
        // echo ${d[a]}` printed 9, and `sp=([3]=x); echo q | { read w; sp+=("$w"); }` left sp with two elements.
        : _subshellDepth > 0 && _functionDepth == _subshellFunctionDepth
            ? PsBuild.ArraySlot(name)
            : "$" + name;

    /// <summary>While the top-level form of a run-time array declaration in eval text is emitted (<see cref="EmitRunTimeArrayLocals"/>):
    /// no function runs it then, so its array writes are `$global:`. (`declare -g` is <see cref="GlobalDeclarationTarget"/>.)</summary>
    [ThreadStatic] private static bool _globalArrayWrites;

    [ThreadStatic] private static Assignment? _keyOnlyGuardedPair;

    /// <summary>
    /// The array name of <c>NAME[SUB]</c> when SUB is static text (no <c>$</c> or backtick) that does not parse as an
    /// arithmetic expression (<c>'2'</c>, <c>0+</c>); otherwise null. A bad integer constant (<c>08</c>) parses: bash
    /// rejects it when it evaluates the subscript (<c>08: value too great for base</c>, the line dropped), which the
    /// element write does at run time. REGRESSION: <c>a[08]=x; echo same</c> reported a syntax error and printed same.
    /// </summary>
    private static string? IsNonArithmeticSubscript(string name)
    {
        int open = name.IndexOf('[');
        if (open <= 0 || name[^1] != ']' || !IsValidVarName(name[..open])) return null;
        string sub = name[(open + 1)..^1];
        if (sub.Length == 0 || sub is "@" or "*" || sub.AsSpan().IndexOfAny('$', '`') >= 0) return null;
        try { BashArithmeticParser.Parse(sub); return null; }
        catch (BashArithmeticParseException ex) when (ex.InConstant) { return null; }
        catch (BashArithmeticParseException ex) when (!ex.Message.Contains(NestingGuard.TooDeepMessage, StringComparison.Ordinal)
                                                      && !ex.Message.Contains(NestingGuard.TooLongMessage, StringComparison.Ordinal))
        {
            return name[..open];
        }
    }

    /// <summary>
    /// Emit a value in assignment context: bare literals get wrapped in double quotes,
    /// already-quoted values are emitted as-is.
    /// </summary>
    /// <summary>`a=([2]=p [5]=q)` with every element a numeric `[N]=value`: a bash indexed array with explicit subscripts.
    /// Mixed or non-numeric forms are not handled here (non-numeric keys are the associative form).</summary>
    private static bool TryEmitIndexedLiteral(ArrayWord array, out string literal)
    {
        // The subscript/value entries, comma-joined (PsBuild.SparseLiteral, PsBuild.IntegerEntriesStore).
        literal = "";
        if (array.Elements.IsDefaultOrEmpty) return false;
        var entries = new List<string>(array.Elements.Length * 2);
        foreach (var elem in array.Elements)
        {
            // `a=([$i]=x)`: an indexed subscript with an expansion is arithmetic on its expanded text (bash).
            if (TrySplitExpandedKey(elem, out var keyExpr, out var keyHead, out var keyParts))
            {
                if (keyHead.Length > 0) keyParts = keyParts.Insert(0, new WordPart.Literal(keyHead));
                entries.Add("[string](Invoke-BashArith ([string]" + keyExpr + "))");
                entries.Add("(" + EmitAssignmentValue(new CompoundWord(keyParts)) + ")");
                continue;
            }
            if (!ArraySubscript.TrySplit(elem, out var subscript, out var head, out var parts)
                || ArraySubscript.PlainText(subscript) is not { } key) return false;
            if (key.Length == 0 || key.Length > 9 || !key.All(char.IsDigit)) return false;
            if (head.Length > 0) parts = parts.Insert(0, new WordPart.Literal(head));
            // An indexed subscript is arithmetic: `a=([010]=x)` is element 8 and `[08]=x` an error (bash), so only a plain
            // decimal key is written as its literal. REGRESSION: BashSparseArray.FromEntries read '010' as 10.
            entries.Add(BashArithmeticParser.TryPlainDecimal(key, out _)
                ? PsBuild.SingleQuote(key)
                : PsBuild.ArithValue(EmitArithmeticInvocation(BashArithmeticParser.ParseOrDefer(key))));
            entries.Add("(" + EmitAssignmentValue(new CompoundWord(parts)) + ")");
        }
        literal = string.Join(", ", entries);
        return true;
    }

    /// <summary>
    /// <c>m=([k1]=v1 [k2]=v2)</c> with non-numeric keys: an associative array, a PowerShell hashtable (the shape
    /// <c>declare -A m; m[k]=v</c> already builds). Numeric keys stay on the indexed-array path.
    /// </summary>
    private static bool TryEmitAssocLiteral(ArrayWord array, out string literal, bool numericKeysAllowed = false)
        => TryEmitAssocLiteral(array, out literal, out _, numericKeysAllowed);

    /// <summary>
    /// <c>a=([k]=v{1,2})</c>: each <c>[KEY]=</c> element holding an unquoted brace expansion, its subscript text quoted so
    /// the element is a plain word (brace expansion still applies). Null unless there is such an element and no other
    /// <c>[KEY]=</c> element (a mixed list keeps the subscripted path).
    /// </summary>
    private static ArrayWord? BraceExpandedKeyedElements(ArrayWord array)
    {
        bool any = false;
        var elems = ImmutableArray.CreateBuilder<CompoundWord>(array.Elements.Length);
        foreach (var elem in array.Elements)
        {
            // Keyed when the subscript (as ArraySubscript reads it) closes in the first part: `[k]=-{a,b}-`.
            bool keyed = ArraySubscript.TrySplit(elem, out _, out _, out _, out int closePart) && closePart == 0;
            if (!keyed) { elems.Add(elem); continue; }
            string first = ArraySubscript.TextOf(elem.Parts[0])!;
            if (!elem.Parts.Any(p => p is WordPart.BracedTuple or WordPart.BracedRange)) return null;
            any = true;
            elems.Add(new CompoundWord(elem.Parts.SetItem(0, new WordPart.SingleQuoted(first!))));
        }
        return any ? new ArrayWord(elems.MoveToImmutable()) : null;
    }

    /// <summary>True when some element is <c>[KEY]=…</c> with a KEY that is not all digits (<c>[n]=x</c>, <c>[k1]=v</c>).</summary>
    private static bool HasNonNumericSubscript(ArrayWord array)
    {
        foreach (var elem in array.Elements)
        {
            if (ArraySubscript.TrySplit(elem, out var key, out _, out _) && ArraySubscript.PlainText(key) is { } text
                && text.AsSpan().ContainsAnyExceptInRange('0', '9'))
                return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="indexedLiteral"/>: the same pairs as an INDEXED array, each subscript evaluated as arithmetic
    /// (bash: <c>a=([k1]=v1 [k2]=v2)</c> on a variable that is not associative stores both at <c>a[0]</c>, k1 and k2
    /// being unset).
    /// </summary>
    private static bool TryEmitAssocLiteral(ArrayWord array, out string literal, out string indexedLiteral, bool numericKeysAllowed = false)
    {
        literal = "";
        indexedLiteral = "";
        if (array.Elements.IsDefaultOrEmpty) return false;
        var entries = new List<string>(array.Elements.Length);
        var indexedEntries = new List<string>(array.Elements.Length);
        foreach (var elem in array.Elements)
        {
            string keyExpr, head;
            ImmutableArray<WordPart> parts;
            if (TrySplitStaticKey(elem, numericKeysAllowed, out var staticKey, out head, out parts))
                keyExpr = PsBuild.SingleQuote(staticKey);
            // `[$j-1]=e` / `[${j}2]=f` / `[$k]=v` on an array known to be associative: the key is the expanded subscript.
            else if (!numericKeysAllowed || !TrySplitExpandedKey(elem, out keyExpr, out head, out parts))
                return false;
            if (head.Length > 0) parts = parts.Insert(0, new WordPart.Literal(head));
            // bash 5.2 leaves a tilde on the right of an associative `[key]=value` literal (an indexed one expands it).
            if (parts.Any(p => p is WordPart.TildeSub or WordPart.SingleQuoted { Tilde: not null }))
                parts = parts.Select(p => p is WordPart.SingleQuoted { Tilde: { } written } ? new WordPart.Literal(written) : p is WordPart.TildeSub ts ? (WordPart)new WordPart.Literal("~" + ts.User + (ts.SlashConsumed ? "/" : "")) : p).ToImmutableArray();
            string valueExpr = "(" + EmitAssignmentValue(new CompoundWord(parts)) + ")";
            entries.Add(keyExpr + ", " + valueExpr);
            indexedEntries.Add("[string](Invoke-BashArith ([string]" + keyExpr + ")), " + valueExpr);
        }
        literal = "[PsBash.Cmdlets.BashAssoc]::FromPairs(" + string.Join(", ", entries) + ")";   // bash's key order and case-sensitive keys, not a @{} literal
        indexedLiteral = "[PsBash.Cmdlets.BashSparseArray]::FromEntries(" + string.Join(", ", indexedEntries) + ")";
        return true;
    }

    /// <summary>
    /// The <c>[KEY]=</c> head of an array-literal element whose subscript is plain or quoted text: the key after quote
    /// removal, the text after the <c>=</c> and the value's remaining parts.
    /// </summary>
    private static bool TrySplitStaticKey(CompoundWord elem, bool numericKeysAllowed, out string key, out string head, out ImmutableArray<WordPart> parts)
    {
        key = head = "";
        parts = default;
        // The subscript's parts as ArraySubscript reads them (`[k1]`, `['a]=b']`, `[` 'k' `]`): its raw text, a
        // single-quoted part quoted again as one bash word (PsBuild.BashSingleQuote), for the quote removal below. An
        // expansion makes it no static key. The key reaches PowerShell only through PsBuild.SingleQuote.
        if (!ArraySubscript.TrySplit(elem, out var keyParts, out head, out parts)) return false;
        var keyText = new StringBuilder();
        foreach (var part in keyParts)
        {
            string? piece = part switch
            {
                WordPart.Literal l => l.Value,
                WordPart.GlobPart g => g.Pattern,
                WordPart.SingleQuoted sq => PsBuild.BashSingleQuote(sq.Value),
                _ => null,
            };
            if (piece is null) return false;
            keyText.Append(piece);
        }
        key = keyText.ToString();
        // `['a+1']=c` / `["q r"]=2` / `["k\"j"]=v`: the subscript is raw text, so it gets bash's quote removal
        // (BashQuoting); stripping only the outer quotes kept `k\"j` as the key.
        if (key.Length == 0 || (!numericKeysAllowed && key.All(char.IsDigit))) return false;
        key = PsBash.Core.BashQuoting.RemoveQuotes(key);
        if (key.Length == 0) return false;
        return true;
    }

    /// <summary>
    /// The <c>[KEY]=</c> head of an element whose subscript holds an expansion (<c>[$j-1]=e</c>, <c>[${j}2]=f</c>,
    /// <c>["$k"]=v</c>): the subscript's expanded text as a PowerShell string (no splitting, no globbing), the text after
    /// the <c>=</c> and the value's remaining parts. bash expands an associative subscript like a double-quoted word.
    /// </summary>
    private static bool TrySplitExpandedKey(CompoundWord elem, out string keyExpr, out string head, out ImmutableArray<WordPart> parts)
    {
        keyExpr = head = "";
        parts = default;
        if (!ArraySubscript.TrySplit(elem, out var subscript, out head, out parts)) return false;
        bool expands = false;
        var keyParts = ImmutableArray.CreateBuilder<WordPart>(subscript.Length);
        foreach (var p in subscript)
        {
            if (p is not (WordPart.Literal or WordPart.GlobPart or WordPart.SingleQuoted or WordPart.EscapedLiteral)) expands = true;
            // A glob part's text is plain here: the subscript expands like a double-quoted word.
            keyParts.Add(p is WordPart.GlobPart g ? new WordPart.Literal(g.Pattern) : p);
        }
        if (!expands || keyParts.Count == 0) return false;
        keyExpr = "([string](" + FlattenPartsToDoubleQuotedString(keyParts.ToImmutable()) + "))";
        return true;
    }

    /// <summary>
    /// <paramref name="text"/> starts with an indexed subscript that is evaluated as arithmetic and so can fail
    /// (<c>[1/0]</c>, <c>[i+1]</c>): not <c>[@]</c>, <c>[*]</c> or digits only.
    /// </summary>
    private static bool IsArithmeticSubscript(string text)
        => text is ['[', ..] && BashParser.FindSubscriptClose(text, 0) is > 1 and var close
           && text.AsSpan(1, close - 1) is var sub && sub is not ("@" or "*") && !IsDigitsOnlySubscript(sub);

    /// <summary>A subscript of digits only (<c>a[3]</c>): evaluating it cannot fail, so it needs no diagnostic path. Not a bare-number decision (PsNumberLiteral owns those).</summary>
    private static bool IsDigitsOnlySubscript(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return false;
        foreach (char c in text) if (c is < '0' or > '9') return false;
        return true;
    }
    /// <summary>
    /// Bare <c>${a[@]}</c> / <c>${a[*]}</c>: every element, each split again on IFS. Left as a bare array it is
    /// ONE argument, and an array beside any other argument cannot bind (<c>echo ${a[@]} x</c> failed with
    /// "Cannot convert System.Object[] to String").
    /// </summary>
    private static bool IsArrayValuedWord(CompoundWord word)
        => IsUnquotedArrayAllWord(word) || IsQuotedArrayAllWord(word) || IsPlainBraceWord(word);

    /// <summary>
    /// Exactly <c>"${a[@]}"</c> or <c>"$@"</c>: each element is its OWN argument, never split again. Joined into one
    /// string it made <c>printf '[%s]' "${a[@]}"</c> print <c>[a b c]</c> instead of <c>[a][b][c]</c>.
    /// </summary>
    private static bool IsQuotedArrayAllWord(CompoundWord word)
        => word.Parts is [WordPart.DoubleQuoted { Parts: [var only] }]
           && (only is WordPart.SimpleVarSub { Name: "@" }
               or WordPart.BracedVarSub { Name: "@", Suffix: null }
               or WordPart.BracedVarSub { Suffix: "[@]" or "![@]" or "!names" }
               || only is WordPart.BracedVarSub { Suffix: { } opSfx } && (IsArrayElementOperator(opSfx) || IsArraySliceSuffix(opSfx))
               || only is WordPart.BracedVarSub { Name: "@", Suffix: { } posSlice } && IsPositionalSliceSuffix(posSlice));

    private static bool IsArraySliceSuffix(string suffix)
        => suffix.Length > 4 && suffix.StartsWith("[@]:", StringComparison.Ordinal) && (char.IsAsciiDigit(suffix[4]) || suffix[4] is ' ' or '$' or '(');
    /// <summary>`[@]` followed by a per-element operator (`/ # % ^ ,`): `${a[@]/o/0}`, `${a[@]%.*}`, `${a[@]^^}`.</summary>
    private static bool IsArrayElementOperator(string suffix)
        => suffix.Length > 3 && suffix.StartsWith("[@]", StringComparison.Ordinal) && suffix[3] is '/' or '#' or '%' or '^' or ',';

    private static bool IsUnquotedArrayAllWord(CompoundWord word)
        => word.Parts is [WordPart.BracedVarSub { Suffix: { } s }]
           && (s.StartsWith("[@]", StringComparison.Ordinal) || s.StartsWith("[*]", StringComparison.Ordinal)
               || s.StartsWith('!'));

    /// <summary>
    /// The array an unquoted split word expands to, for PowerShell <c>@</c>-splatting or flattening into a
    /// list: a variable or a command substitution goes through <c>ConvertTo-BashWords</c> (IFS split, then
    /// pathname expansion of each word), fed the value / the substitution's whole text; a glob word goes
    /// through <c>ConvertTo-BashGlob</c> (see <see cref="EmitGlobPatternExpr"/>).
    /// </summary>
    private static string EmitQuotedArrayElements(WordPart part) => part switch
    {
        WordPart.BracedVarSub { Name: "@", Suffix: null } or WordPart.SimpleVarSub { Name: "@" }
            => "@($(if (" + PsBuild.PositionalIsShells + ") { $global:BashPositional } else { $args }))",
        _ => "@(" + EmitBracedVar((WordPart.BracedVarSub)part) + ")",
    };

    // `${a[$i]}`: an associative array uses the value as the key; an indexed array evaluates it as an arithmetic
    // expression (`code='1+2'; ${a[$code]}` is a[3], k=010 is a[8], i=08 an error). Only a plain decimal skips the
    // evaluator (BashArithmeticParser.PlainDecimal; `-match '^-?[0-9]+$'` read 010 as 10). The evaluator is written as a
    // WORD (`$(Invoke-BashArith`): a subscript error discards the rest of the line in bash, as `$((1/0))` does
    // (InvokeBashArithmeticCommand.IsWordExpansion, PsBuild.CanDiscardLine).
    private static string EmitVarSubscript(string arrayVar, string valueRef)
        => $"$(if ({arrayVar} -is [System.Collections.IDictionary]) {{ {valueRef} }} else {{ {PsBuild.ArithPlainOrValue("[string]" + valueRef, $"Invoke-BashArith ([string]{valueRef}) -Subscript")} }})";

    /// <summary>
    /// A slice bound that bash evaluates as ARITHMETIC, as a PowerShell number: an empty one is 0, a plain decimal its
    /// literal (BashArithmeticParser.TryPlainDecimal, the one fast path), anything else the one evaluator's value
    /// (`010` is 8; `08` is an error that abandons the command; `i+1`; `$j` with j='1+1'). <paramref name="label"/> names
    /// the expansion in an error: `s: 08: value too great for base (error token is "08")`. It is passed as the
    /// evaluator's -Expansion, never its -Label: a label names a COMMAND (`((`, `let`), whose failure lets the line go on.
    /// <para>A bound that is ONE variable (`${a[@]:$i:1}`, `${@:$i}`, `${@:$#}`) is read first and, when its value is a
    /// plain decimal, used without an evaluator call (PsBuild.ArithPlainOrValue, as EmitVarSubscript does): a loop over
    /// `${a[@]:$i:1}` ran one Invoke-BashArith per expansion.</para>
    /// </summary>
    private static string EmitArithOperandValue(string text, string? label)
    {
        string expr = text.TrimStart();
        if (expr.Trim().Length == 0) return "0";
        if (BashArithmeticParser.TryPlainDecimal(expr.TrimEnd(), out long n))
            return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string invocation = EmitArithmeticInvocation(BashArithmeticParser.ParseOrDefer(expr), expansion: label);
        var one = s_oneVariableBound.Match(expr.TrimEnd());
        if (one.Success)
            return PsBuild.ArithPlainOrValue("[string](" + EmitSimpleVar(one.Groups[1].Success ? one.Groups[1].Value : one.Groups[2].Value) + ")", invocation);
        return PsBuild.ArithValue(invocation);
    }

    /// <summary>`$name`, `${name}`, `$1`, `${10}`, `$#`: an arithmetic operand that is one variable's value.</summary>
    private static readonly System.Text.RegularExpressions.Regex s_oneVariableBound =
        new(@"^\$(?:\{([A-Za-z_]\w*|[0-9]+|#)\}|([A-Za-z_]\w*|[0-9]|#))$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A literal subscript or slice bound that needs no evaluator: BashArithmeticParser.TryPlainDecimal, within int.</summary>
    private static bool IsPlainIndex(string text, out int value)
    {
        bool plain = BashArithmeticParser.TryPlainDecimal(text, out long n) && n is >= int.MinValue and <= int.MaxValue;
        value = plain ? (int)n : 0;
        return plain;
    }

    // `${a[i]}` / `${a[i+1]}`: on an indexed array the subscript is an arithmetic expression (bare names are
    // variables); on an associative array it is the literal key. The array kind is known only at run time.
    private static string EmitWordSubscript(string arrayVar, string subscript)
    {
        // `${m["k"]}` / `${m['k']}`: a quoted literal subscript is its quote-removed text.
        if (subscript.Length >= 2 && subscript[0] is '"' or '\'' && subscript[^1] == subscript[0]
            && subscript.AsSpan(1, subscript.Length - 2).IndexOfAny("$`\\\"'") < 0)
            subscript = subscript[1..^1];
        // `${a[$(cmd) + 1]}` / `${a[$i+1]}` / `${m["$k b"]}` / `${m[${k}x]}`: expansions and quotes in the subscript are
        // expanded (quotes removed) first; an indexed array then evaluates the result as arithmetic.
        if (subscript.IndexOfAny(['$', '`', '"', '\'', '\\']) >= 0)
        {
            string dyn = FlattenPartsToDoubleQuotedString(BashParser.DecomposeWord(subscript));
            return $"$(if ({arrayVar} -is [System.Collections.IDictionary]) {{ {dyn} }} else {{ [long]$(Invoke-BashArith {dyn} -Subscript) }})";
        }
        string key = PsBuild.SingleQuote(subscript);
        // `${a[b=2]}` / `${a[i<2?0:1]}` / `${a[i++]}`: every arithmetic operator (assignments too, whose side effect
        // persists) is evaluated on an indexed array; an associative array still takes the text as its key.
        if (!System.Text.RegularExpressions.Regex.IsMatch(subscript, @"^[\w+\-*/% ()\[\]=<>!&|^~?:,]+$"))
            return key;
        return $"$(if ({arrayVar} -is [System.Collections.IDictionary]) {{ {key} }} else {{ [long]$(Invoke-BashArith {key} -Subscript) }})";
    }

    /// <summary>
    /// The offset and (when present) length of a <c>${v:offset:length}</c> body. The colon that separates them is the
    /// first one outside parentheses that does not close a <c>?</c> of the offset expression, so
    /// <c>${s: 0 &lt; 1 ? 2 : 0 : 1}</c> is offset <c>0 &lt; 1 ? 2 : 0</c>, length <c>1</c> (bash).
    /// </summary>
    private static string[] SplitSlice(string body)
    {
        int depth = 0, pending = 0;
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c == '(') depth++;
            else if (c == ')') { if (depth > 0) depth--; }
            else if (depth == 0 && c == '?') pending++;
            else if (depth == 0 && c == ':')
            {
                if (pending > 0) { pending--; continue; }
                return new[] { body[..i], body[(i + 1)..] };
            }
        }
        return new[] { body };
    }

    // Emit a bash array slice ${arr[@]:offset[:length]} (and ${@:offset[:length]}) as a run-time clamped scriptblock.
    // Returns null when `op` is not a slice (`${a[@]:-w}` / `:+` / `:=` / `:?` are the caller's). Each bound is an
    // ARITHMETIC expression of the one evaluator (EmitArithOperandValue): `${a[@]:i}`, `${a[@]:1+1:2}`, `${a[@]:$j}` with
    // j='1+1', `${a[@]:010}` (from element 8), `${@:08}` (an error). Only a plain decimal is written as a literal.
    private static string? EmitArraySlice(string arrayVar, string op, bool inDoubleQuote, bool positional = false,
        string? label = null)
    {
        if (!op.StartsWith(':') || (op.Length > 1 && !IsSliceSuffix(op)))
            return null;
        var parts = SplitSlice(op[1..].Trim());
        // An empty bound is an empty arithmetic expression, 0 (`${a[@]: : }` is the empty slice).
        string offset = EmitArithOperandValue(parts[0], label);
        string? length = parts.Length == 2 ? EmitArithOperandValue(parts[1], label) : null;

        // ${arr[@]:offset[:length]} with bash clamping, computed at RUNTIME because
        // the element count is not known until execution. The old code emitted a raw
        // PowerShell range `$arr[offset..end]`; when offset ran past the end (e.g.
        // `${arr[@]:2}` on a 2-element array) that became a DESCENDING range
        // (`$arr[2..1]`), which PowerShell walks backwards — returning the trailing
        // elements instead of the empty slice bash produces. The scriptblock
        // normalizes a negative offset (from the end), clamps to [0, Count], and
        // yields @() whenever the resulting count is <= 0 so no reversed range forms.
        // A sparse or associative table is a dictionary: slice its VALUES, not the one-element wrapper `@($table)` makes.
        // A SPARSE array's offset is a subscript (the elements at index >= offset), not a position among the values.
        // An array (not the positional list, which starts at $0): one C# call that reads only the selected elements.
        if (!positional)
            return "$([PsBash.Cmdlets.BashIndexedArray]::Slice(" + arrayVar + ", " + offset + ", " + (length ?? "$null") + "))";
        var sb = new StringBuilder("& { $__psbS = ");
        sb.Append(arrayVar);
        sb.Append("; if ($__psbS -is [PsBash.Cmdlets.BashSparseArray]) { $__psbS.Slice(").Append(offset).Append(", ")
          .Append(length is null ? "-1" : "[Math]::Max(0, " + length + ")").Append(") } else { ");
        sb.Append("$__psbA = @(if ($__psbS -is [System.Collections.IDictionary]) { $__psbS.Values } else { $__psbS }); $__psbO = ").Append(offset).Append("; ");
        // ${@:0} starts at $0 and ${@:1} at $1: slice the list with $0 in front.
        if (positional) sb.Append("$__psbA = @(").Append(PsBuild.TryMapSpecialVar("0", braced: false, inDoubleQuote: false)).Append(") + $__psbA; ");
        // A negative offset reaching before the first element selects nothing (`${a[@]: -5}` of 4 elements is empty).
        sb.Append("if ($__psbO -lt 0) { $__psbO = $__psbA.Count + $__psbO; if ($__psbO -lt 0) { $__psbO = $__psbA.Count } }; ");
        sb.Append("$__psbO = [Math]::Max(0, [Math]::Min($__psbO, $__psbA.Count)); ");
        if (length is not null)
            sb.Append("$__psbN = ").Append(length).Append("; ");
        else
            sb.Append("$__psbN = $__psbA.Count - $__psbO; ");
        sb.Append("if ($__psbN -lt 0) { $__psbN = 0 }; ");
        sb.Append("$__psbN = [Math]::Min($__psbN, $__psbA.Count - $__psbO); ");
        sb.Append("if ($__psbN -le 0) { @() } else { $__psbA[$__psbO..($__psbO + $__psbN - 1)] } } }");
        // Always wrap the scriptblock invocation in a subexpression: a bare `& { … }`
        // is NOT a valid command argument (`cmd & {…}` parses `&` as the PS background
        // operator). `$(& { … })` is a valid argument in every context and splats the
        // array like the old bare `$a[1..2]` did.
        return $"$({sb})";
    }
}
