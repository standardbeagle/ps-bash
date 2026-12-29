using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// What the emitter knows about the shell's variables while it walks a unit: which names are locals, arrays, integers,
// readonly or case-folding, and what a function or a subshell keeps to itself. Name references: PsEmitter.Namerefs.cs.
public static partial class PsEmitter
{
    /// <summary>
    /// A function's LEXICAL locals in scope: its local arrays (an array lives only as a PowerShell variable) and the
    /// scalar names a dynamic local cannot hold (<see cref="IsDynamicLocalName"/>). They emit as <c>$var</c>. Every
    /// other shell variable, a loop variable included, is read from and written to the shell variable store
    /// (<c>$env:var</c>): one storage per variable (environment-model.md section 8).
    /// </summary>
    [ThreadStatic]
    private static HashSet<string>? _lexicalLocals;

    /// <summary>
    /// Names an enclosing <c>for</c> / <c>for ((;;))</c> / <c>while read</c> binds. Their storage is the shell variable
    /// store like any other variable's (a function called from the body reads its own <c>local</c> or the loop's value
    /// there, never a PowerShell variable of the loop's). The set only keeps two emission choices: an unquoted
    /// <c>$v</c> is not word-split unless the list may hold IFS characters (<see cref="_splitLoopVars"/>). A background
    /// job started in the body gets the value the loop had at launch from its own scalar store, copied at the <c>&amp;</c>.
    /// </summary>
    [ThreadStatic]
    private static HashSet<string>? _storeLoopVars;

    // Scalar `local` names of the function being emitted (see EmitFunction); _collectScalarLocals is the
    // sink CollectLocalVars fills while scanning the body.
    [ThreadStatic]
    private static HashSet<string>? _dynLocals;
    // Names the enclosing function declared `local`; every other array it writes is the shell's (a global), not a copy.
    [ThreadStatic]
    private static HashSet<string>? _functionLocalNames;
    [ThreadStatic]
    private static HashSet<string>? _collectScalarLocals;

    private static bool IsDynamicLocalName(string name)
        => PsBuild.TryMapSpecialVar(name, braced: false, inDoubleQuote: false) is null
           && !(_lexicalLocals?.Contains(name) ?? false);

    /// <summary>Names declared <c>declare -i</c> in the script being emitted: later plain assignments evaluate arithmetically.</summary>
    [ThreadStatic]
    private static HashSet<string>? _intVars;

    /// <summary>Names declared <c>declare -A</c> in the script being emitted: a later <c>a=(k v ...)</c> is key/value pairs (bash 5.1+).</summary>
    [ThreadStatic]
    private static HashSet<string>? _assocVars;

    /// <summary>
    /// Names whose array kind the text does not settle, so a write asks at run time: a function's <c>local -A</c>, which a
    /// function it calls may write (<c>g() { m=(k v); }; f() { local -A m; g; }</c>), and an associative
    /// name that a local hides. Grows while a script is emitted; what a subshell adds ends with it (EnterSubshellTables).
    /// </summary>
    [ThreadStatic]
    private static HashSet<string>? _assocUnsure;
    // Names assigned an array/assoc literal earlier in this unit: a bare `$a` / `${a}` then reads element 0, as in bash.
    // Per thread like the rest of the emitter state: concurrent transpiles (the test host) saw each other's names.
    [ThreadStatic]
    private static HashSet<string>? _arrayVars;

    /// <summary>Names declared <c>declare -l</c> (false) / <c>declare -u</c> (true): later assignments are case-converted.</summary>
    [ThreadStatic]
    private static Dictionary<string, bool>? _caseVars;

    /// <summary>The names the function being emitted has declared local so far: a later <c>local n</c> keeps their attributes.</summary>
    [ThreadStatic]
    private static HashSet<string>? _localAttrNames;

    /// <summary>
    /// The names of <see cref="_localAttrNames"/> with a scalar <c>local</c> that made no array variable of its own
    /// (<see cref="PsBuild.OwnArrayVariable"/>): an array write cannot look for one (<see cref="LocalMayNotHold"/>).
    /// </summary>
    [ThreadStatic]
    private static HashSet<string>? _localsWithoutArray;

    /// <summary>
    /// Attributes a <c>declare -g</c> in a function set (letter i, l, u, or A for associative): they outlive the function, whose own local
    /// attribute changes are undone when its body ends (EmitFunction).
    /// </summary>
    [ThreadStatic]
    private static List<(string Name, char Letter)>? _globalAttrsInFunctions;

    /// <summary>
    /// A local declaration of <paramref name="name"/> in a function: the compile-time attribute sets follow it for the rest
    /// of the body. Its own <paramref name="attrs"/> (letters of "ilu") apply; the first declaration in this function
    /// without them hides the caller's (bash: <c>declare -i n; f() { local n; n=2+2; }</c> stores "2+2"), and a later one
    /// keeps what the local has. EmitFunction puts the sets back when the body ends. The kind follows it too: <c>-A</c>
    /// makes it associative, <c>-a</c> or a first declaration without either does not leave it so; since the declaration may
    /// stand in a branch that is not taken, a write then asks. A nameref has no kind of its own.
    /// </summary>
    private static void ScopeLocalAttributes(string name, string? attrs, bool assoc, bool indexed, bool nameref)
    {
        bool first = (_localAttrNames ??= new HashSet<string>(VarNameKeys)).Add(name);
        if (assoc)
        {
            _assocVars?.Add(name);
            NoteUnsureKind(name);
        }
        else if (!nameref && (first || indexed) && _assocVars?.Remove(name) == true) NoteUnsureKind(name);
        if (_intVars is not null)
        {
            if (attrs?.Contains('i') == true) _intVars.Add(name);
            else if (first) _intVars.Remove(name);
        }
        if (_caseVars is not null)
        {
            if (attrs?.Contains('l') == true) _caseVars[name] = false;
            else if (attrs?.Contains('u') == true) _caseVars[name] = true;
            else if (first) _caseVars.Remove(name);
        }
    }

    /// <summary>Records an attribute a declaration outside the local path set while a function is being emitted (see <see cref="_globalAttrsInFunctions"/>).</summary>
    private static void NoteGlobalAttr(string name, char letter)
    {
        if (_functionDepth > 0) (_globalAttrsInFunctions ??= new()).Add((name, letter));
    }

    private static void NoteUnsureKind(string name) => (_assocUnsure ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);

    /// <summary>Whether <paramref name="name"/> is an associative array here is known only when the script runs.</summary>
    private static bool KindIsUnsure(string name) => _assocUnsure?.Contains(name) == true;

    /// <summary>
    /// The text calls <paramref name="name"/> this function's local, but its kind is unsure, so the <c>local</c> may stand in
    /// a branch that was not taken. Each one that ran made the function an array variable of its own, so the write looks for
    /// the nearest one when it runs (PsBuild.ArraySlot). REGRESSION: <c>declare -A m; f() { if false; then local m; fi;
    /// m=(k v); }; f</c> wrote an array that ended with f. Not for a name PowerShell owns (<c>local -A event</c>): the
    /// lookup never takes one for a function's local.
    /// </summary>
    private static bool LocalMayNotHold(string name) =>
        KindIsUnsure(name) && _localsWithoutArray?.Contains(name) != true && !PowerShellOwnedVariables.Contains(name);

    /// <summary>NAME (through a nameref) has the integer attribute: an element write evaluates its value (<see cref="ElementValues"/>).</summary>
    private static bool IsIntegerArray(string name) => _intVars?.Contains(ResolveNameref(name)) == true;

    /// <summary>
    /// The list whose commands run one after another, unconditionally, in the function being emitted (its body):
    /// <see cref="DropIntegerAttribute"/> holds there for the rest of the body.
    /// </summary>
    [ThreadStatic] private static Command.CommandList? _functionBodyList;

    /// <summary>
    /// After an UNCONDITIONAL <c>unset NAME</c> / <c>declare +i NAME</c> (a command of the script's own top-level list or
    /// of a function body's, which run in turn; EmitCommandList), NAME has lost the integer attribute: later writes store
    /// the text (bash: <c>declare -ai g=(1); unset g; g=(2+2)</c> is 2+2). One that may not run (an if, a case arm, a
    /// loop, after <c>&amp;&amp;</c> / <c>||</c>, eval text) leaves the attribute as it is. REGRESSION: any unset dropped it,
    /// so <c>declare -i n=5; [ -z "$K" ] || unset n; n=n*2</c> stored the text n*2 (bash: 10).
    /// </summary>
    private static void DropIntegerAttribute(Command cmd)
    {
        if (_intVars is not { Count: > 0 } || cmd is not Command.Simple { Words.Length: > 1 } simple) return;
        string? builtin = GetLiteralValue(simple.Words[0]);
        bool unset = builtin == "unset";
        if (!unset && builtin is not ("declare" or "typeset")) return;
        var operands = simple.Words.RemoveAt(0);
        // `unset -f NAME` removes a function; a declaration drops the attribute only with a + word holding i (`+i`, `+ai`).
        if (unset ? operands.Any(w => GetLiteralValue(w) is { Length: > 1 } f && f[0] == '-' && f.Contains('f'))
                  : !operands.Any(w => GetLiteralValue(w) is { Length: > 1 } f && f[0] == '+' && f.Contains('i')))
            return;
        foreach (var w in operands)
            if (GetLiteralValue(w) is { Length: > 0 } operand && operand[0] is not ('-' or '+')
                && (unset ? operand : DeclaredName(operand)) is var name && IsValidVarName(name))
                _intVars.Remove(name);
    }

    /// <summary>A <c>declare -l/-u</c> variable converts the value it is assigned.</summary>
    private static string CaseAttr(string name, string valueExpr) =>
        _caseVars is not null && _caseVars.TryGetValue(name, out bool upper)
            ? "([string](" + valueExpr + "))." + (upper ? "ToUpperInvariant()" : "ToLowerInvariant()")
            : valueExpr;
    // Names a literal `readonly NAME` made read-only earlier in this script: a later plain assignment is refused.
    [ThreadStatic]
    private static HashSet<string>? _readonlyVars;

    /// <summary>The emitter's per-shell attribute tables as a subshell body found them (<see cref="EnterSubshellTables"/>).</summary>
    private readonly record struct SubshellTables(HashSet<string>? Readonly, Dictionary<string, string>? Namerefs,
        HashSet<string>? PendingNamerefs, HashSet<string>? RuntimeNamerefs, Dictionary<string, string>? LitAssigned,
        HashSet<string>? IntVars, Dictionary<string, bool>? CaseVars, HashSet<string>? AssocVars, int FunctionDepth,
        List<(string Name, char Letter)>? GlobalAttrs, HashSet<string>? AssocUnsure, HashSet<string>? LocalAttrNames);

    /// <summary>
    /// A subshell body starts (<c>( )</c>, <c>$( )</c>, <c>&lt;( )</c>, <c>cmd &amp;</c>, a pipe stage): it gets a copy of
    /// every compile-time per-shell table (readonly names, namerefs and pending ones, literal values a <c>typeset -n</c>
    /// reads, <c>-i</c>, <c>-l</c>/<c>-u</c>, <c>-A</c>), and <see cref="LeaveSubshellTables"/> puts back what this returns
    /// when it ends: what a subshell declares ends with it (bash forks; at run time BashShellState.ShellTables does the
    /// same). A new such table goes here. REGRESSION: <c>( readonly ro=1 ); ro=2</c> refused the assignment, and
    /// <c>( declare -n r=y ); r=3</c> wrote y.
    /// </summary>
    private static SubshellTables EnterSubshellTables()
    {
        var outer = new SubshellTables(_readonlyVars, _namerefs, _pendingNamerefs, _runtimeNamerefs, _litAssigned, _intVars, _caseVars, _assocVars, _subshellFunctionDepth,
            _globalAttrsInFunctions, _assocUnsure, _localAttrNames);
        _subshellFunctionDepth = _functionDepth;
        if (_readonlyVars is { } ro) _readonlyVars = new HashSet<string>(ro, VarNameKeys);
        if (_namerefs is { } refs) _namerefs = new Dictionary<string, string>(refs, VarNameKeys);
        if (_pendingNamerefs is { } pending) _pendingNamerefs = new HashSet<string>(pending, VarNameKeys);
        if (_runtimeNamerefs is { } runtimeRefs) _runtimeNamerefs = new HashSet<string>(runtimeRefs, VarNameKeys);
        if (_litAssigned is { } lit) _litAssigned = new Dictionary<string, string>(lit, VarNameKeys);
        if (_intVars is { } ints) _intVars = new HashSet<string>(ints, VarNameKeys);
        if (_caseVars is { } cases) _caseVars = new Dictionary<string, bool>(cases, VarNameKeys);
        if (_assocVars is { } assoc) _assocVars = new HashSet<string>(assoc, VarNameKeys);
        // REGRESSION: `f() { n=$(declare -A s; ...); }` put s back as associative at the end of f, for the rest of the script.
        if (_globalAttrsInFunctions is { } globals) _globalAttrsInFunctions = new(globals);
        // After the subshell its array can still be there at run time, so a later write must not ask for its kind.
        if (_assocUnsure is { } unsure) _assocUnsure = new HashSet<string>(unsure, StringComparer.Ordinal);
        // `n=$(local m; ...)`: the function itself has no local m yet.
        if (_localAttrNames is { } locals) _localAttrNames = new HashSet<string>(locals, VarNameKeys);
        return outer;
    }

    /// <summary>
    /// <see cref="_functionDepth"/> when the innermost subshell body started (0 outside one): a function body deeper than
    /// that was defined inside the subshell, so its array writes go to the subshell's array, not to one of its own.
    /// </summary>
    [ThreadStatic] private static int _subshellFunctionDepth;

    /// <summary>The subshell body ended: the tables are the ones <see cref="EnterSubshellTables"/> found.</summary>
    private static void LeaveSubshellTables(SubshellTables outer)
    {
        _readonlyVars = outer.Readonly; _namerefs = outer.Namerefs; _pendingNamerefs = outer.PendingNamerefs; _runtimeNamerefs = outer.RuntimeNamerefs;
        _litAssigned = outer.LitAssigned; _intVars = outer.IntVars; _caseVars = outer.CaseVars; _assocVars = outer.AssocVars; _subshellFunctionDepth = outer.FunctionDepth;
        _globalAttrsInFunctions = outer.GlobalAttrs; _assocUnsure = outer.AssocUnsure; _localAttrNames = outer.LocalAttrNames;
    }
    /// <summary>Set when an assignment to a readonly variable was emitted: bash drops the rest of that input line.</summary>
    [ThreadStatic] private static bool _readonlyViolation;
    /// <summary>
    /// Set once the script makes a name read-only that <see cref="_readonlyVars"/> cannot follow: from a run-time word
    /// (`readonly $names`) or inside a function (whose static set ends with it). Later plain assignments then also ask
    /// the run-time set (<see cref="PsBuild.RuntimeReadonlyGuard"/>).
    /// </summary>
    [ThreadStatic] private static bool _runtimeReadonly;

    /// <summary>
    /// The comparer of EVERY table keyed by variable name (<see cref="_readonlyVars"/>, <see cref="_namerefs"/>, a
    /// function's locals, attributes, ...): equal by store name (<see cref="BashNameCase.StoreNameComparer"/>). A name from
    /// an AST record is already a store name (<c>__psbash_cv_0_TMP</c>), one from word text (<c>unset tmp</c>,
    /// <c>local -p path</c>, a nameref target) is not; both find the same entry. Guard: <c>BashNameCaseTests</c>.
    /// </summary>
    private static readonly IEqualityComparer<string> VarNameKeys = BashNameCase.StoreNameComparer;

    /// <summary>Names assigned a literal string so far (`ref=x`): `typeset -n ref` later turns that string into the target.</summary>
    [ThreadStatic]
    private static Dictionary<string, string>? _litAssigned;

    /// <summary>`readonly r=1; r=2`: the assignment is refused with status 1, which errexit acts on.</summary>
    private static bool WritesReadonly(Command.ShAssignment assign)
    {
        if (assign.IsReadonly || assign.IsDeclare || _readonlyVars is null) return false;
        foreach (var p in assign.Pairs)
        {
            string n = ResolveNameref(p.Name);
            if (_readonlyVars.Contains(n.Contains('[') ? n[..n.IndexOf('[')] : n)) return true;
        }
        return false;
    }

    /// <summary>
    /// The unit runs declaration text built at run time (<see cref="RunsRunTimeDeclarations"/>): a scalar write whose
    /// attributes the emitter does not know goes through the run-time attribute table (<see cref="PsBuild.AssignAttributed"/>).
    /// </summary>
    [ThreadStatic] private static bool _runTimeAttrs;
    private static List<string> CollectLocalVars(Command cmd)
    {
        var result = new List<string>();
        CollectLocalVars(cmd, result);
        return result;
    }

    private static void CollectLocalVars(Command cmd, List<string> result)
    {
        switch (cmd)
        {
            case Command.ShAssignment assign when assign.IsLocal:
                foreach (var pair in assign.Pairs)
                {
                    int bracketIdx = pair.Name.IndexOf('[');
                    if (bracketIdx < 0 && pair.ArrayValue is null && _collectScalarLocals is not null
                        && IsDynamicLocalName(pair.Name))
                    {
                        _collectScalarLocals.Add(pair.Name);
                        continue;
                    }
                    result.Add(bracketIdx >= 0 ? pair.Name[..bracketIdx] : pair.Name);
                }
                break;
            case Command.CommandList list:
                foreach (var child in list.Commands) CollectLocalVars(child, result);
                break;
            case Command.AndOrList andOr:
                foreach (var child in andOr.Commands) CollectLocalVars(child, result);
                break;
            case Command.Pipeline pipeline:
                foreach (var child in pipeline.Commands) CollectLocalVars(child, result);
                break;
            case Command.If ifCmd:
                foreach (var arm in ifCmd.Arms) CollectLocalVars(arm.Body, result);
                if (ifCmd.ElseBody is not null) CollectLocalVars(ifCmd.ElseBody, result);
                break;
            case Command.While whileCmd:
                CollectLocalVars(whileCmd.Body, result);
                break;
            case Command.ForIn forIn:
                CollectLocalVars(forIn.Body, result);
                break;
            case Command.ForArith forArith:
                CollectLocalVars(forArith.Body, result);
                break;
            case Command.Case caseCmd:
                foreach (var arm in caseCmd.Arms) CollectLocalVars(arm.Body, result);
                break;
            case Command.BraceGroup bg:
                CollectLocalVars(bg.Body, result);
                break;
            case Command.Subshell sub:
                CollectLocalVars(sub.Body, result);
                break;
            // `eval 'local x=1; .'`: a literal eval body is inlined into the function, so its `local`s are the function's.
            case Command.Simple { Words.Length: > 1 } ev when EvalLiteralBody(ev) is { } evalBody:
                try { if (BashParser.Parse(evalBody, inFunctionBody: true) is { } parsedEval) CollectLocalVars(parsedEval, result); }
                catch (ParseException) { }
                break;            case Command.ShFunction fn:
                CollectLocalVars(fn.Body, result);
                break;
        }
    }

    private static bool IsValidVarName(string s) =>
        s.Length > 0 && (char.IsAsciiLetter(s[0]) || s[0] == '_')
        && s.AsSpan(1).IndexOfAnyExcept(VarNameChars) < 0;

    private static readonly System.Buffers.SearchValues<char> VarNameChars =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_");

    /// <summary>
    /// True when <paramref name="name"/> is a genuine <c>$env:</c>-backed
    /// ordinary shell variable — i.e. <see cref="EmitSimpleVar"/> renders it as
    /// <c>$env:NAME</c>. This deliberately EXCLUDES:
    /// <list type="bullet">
    ///   <item>tracked loop variables (a <c>for</c>/<c>while</c> binding holds a
    ///   single already-bound value and the emitter emits it bare as
    ///   <c>$i</c> — splatting it would both break that contract and is
    ///   semantically a single value);</item>
    ///   <item>bash special parameters (<c>?</c>, <c>@</c>, <c>*</c>, <c>#</c>,
    ///   <c>$</c>, <c>!</c>, <c>-</c>, <c>_</c>, positional digits, and the
    ///   recognized magic names) which have dedicated expansions;</item>
    ///   <item>PowerShell-builtin-backed names (<c>HOME</c>, <c>null</c>,
    ///   <c>true</c>, <c>false</c>, <c>PWD</c>, <c>LASTEXITCODE</c>) which the
    ///   emitter keeps as bare <c>$NAME</c> references.</item>
    /// </list>
    /// Only a true <c>$env:</c>-backed variable can be word-split by RC-7: that
    /// is the case the differential oracle
    /// (<c>Differential_UnquotedVar_WordSplitsOnSpaces</c>,
    /// <c>Differential_EmptyVar_UnquotedIsOmitted</c>) proves against real bash.
    /// </summary>
    private static bool IsOrdinaryVarName(string name)
    {
        if (name.Length == 0)
            return false;

        // A nameref the run time resolves (PsBuild.ReadThroughNameref) holds its target's value: any string, which splits.
        if (IsRuntimeNameref(name))
            return true;

        // A loop variable bound from quoted items holds an arbitrary string: it splits like any variable
        // (EmitSimpleVar renders it bare, `$cfg`, which the split array takes just as well as `$env:cfg`).
        if (_splitLoopVars is not null && _splitLoopVars.Contains(name))
            return true;
        // Any other loop variable holds one already-split word (a list item, a number, a `read` field).
        if (_storeLoopVars is not null && _storeLoopVars.Contains(name))
            return false;

        // The single source of truth: a name is RC-7-splat-eligible iff
        // EmitSimpleVar would render it as `$env:NAME`. Loop vars, special
        // params, positional digits, and PS-builtin-backed names all take a
        // different branch in EmitSimpleVar and must not be word-split.
        return EmitSimpleVar(name, arrayElem0: false).StartsWith("$env:", StringComparison.Ordinal);
    }
}
