using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// Assignment: x=v, x+=v, a[i]=v and a=(...) as statements, and the bindings before a command (x=v cmd). The declaration
// builtins around an assignment: PsEmitter.Declare.cs.
public static partial class PsEmitter
{
    // Names of a `VAR=val cmd` prefix being emitted: the command's own words expand BEFORE the prefix
    // takes effect (`x=old; x=new echo "$x"` prints old), so a reference to such a name reads the
    // pre-assignment copy `$env:__psbash_ea_NAME`, which WrapEnvPairs fills.
    [ThreadStatic]
    private static HashSet<string>? _envPrefixShadow;
    private const string EnvShadowPrefix = "__psbash_ea_";

    private static string? EnvShadowName(string name)
        => _envPrefixShadow is not null && _envPrefixShadow.Contains(name) ? EnvShadowPrefix + name : null;

    private static T WithEnvShadow<T>(ImmutableArray<EnvPair> pairs, Func<T> emit)
    {
        var prior = _envPrefixShadow;
        var set = prior is null ? new HashSet<string>(VarNameKeys) : new HashSet<string>(prior, VarNameKeys);
        foreach (var p in pairs) set.Add(p.Name);
        _envPrefixShadow = set;
        try { return emit(); }
        finally { _envPrefixShadow = prior; }
    }


    /// <summary>
    /// A bare assignment statement ends with status 0 (`false; x=1; echo $?` prints 0), unless a command substitution
    /// supplies the status or the target is readonly (the refusal sets 1).
    /// </summary>
    /// <summary>
    /// The scalar value of <paramref name="name"/> an array write builds on (<c>s=x; s+=(y)</c>, <c>s[1]=y</c> keep x as
    /// element 0): the shell variable, or for a nameref whose target is known only at run time the target's
    /// (PsBuild.ReadThroughNameref), never r's own.
    /// </summary>
    private static string ScalarValueOf(string name, bool braced) =>
        IsRuntimeNameref(name) ? PsBuild.ReadThroughNameref(name) : braced ? "${env:" + name + "}" : "$env:" + name;

    private static string EmitShAssignmentStatement(Command.ShAssignment cmd)
    {
        // `export -f NAME`: names of functions, not variables (REGRESSION: `export -f missing` exported a variable, status 0).
        string text = cmd.IsFunctionExport && cmd.Pairs.All(p => p.Value is null && p.ArrayValue is null && IsValidVarName(p.Name))
            ? PsBuild.FunctionExportCheck(cmd.Pairs.Select(p => p.Name))
            : EmitShAssignmentStatementCore(cmd);
        // `local x` outside a function: bash refuses it (`local: can only be used in a function`, status 1) and declares
        // nothing. Decided at run time: a sourced file or eval text runs in whatever function ran it.
        if (cmd.IsLocal && cmd.Builtin == "local" && _functionDepth == 0) text = PsBuild.LocalInFunction(text);
        // `declare -A m=(...) 2>/dev/null`: the builtin's own redirects. A value's `$( )` runs before them (its stderr is
        // not redirected), so such a declaration keeps the old behavior of not applying them.
        // A bare `x=v > f` is no builtin: the assignment is made, then the redirect is opened (bash: a missing directory
        // reports the error and the status is 1, but x is still set).
        bool bare = !cmd.IsLocal && !cmd.IsExport && !cmd.IsDeclare && !cmd.IsReadonly;
        if (bare && !cmd.Redirects.IsDefaultOrEmpty && !ContainsCommandSub(cmd) && cmd.Redirects.All(r => r.Op is ">" or ">>"))
            text = text + "; " + PsBuild.SetStatus(0) + "; " + EmitNoOpRedirectTouches(new Command.Simple([], [], cmd.Redirects));
        else if (!cmd.Redirects.IsDefaultOrEmpty && !ContainsCommandSub(cmd)) text = ApplyCompoundRedirects(text, cmd.Redirects);
        // `export Q="$(cat < missing || true)" < f`: with a value's `$( )` the builtin's redirects are not applied (above),
        // so no open of its own failed, and a failure the `$( )` handled is not the declaration's (RedirectFailureChecked
        // reads the flag after it). REGRESSION: under set -e that ended the shell.
        else if (!cmd.Redirects.IsDefaultOrEmpty) text += "; " + PsBuild.LowerRedirectFailure;
        if (!_runtimeReadonly || cmd.IsLocal || cmd.IsExport || cmd.IsDeclare) return text;
        var unknown = cmd.Pairs.Select(p => ResolveNameref(p.Name)).Select(n => n.Contains('[') ? n[..n.IndexOf('[')] : n)
            .Where(n => _readonlyVars?.Contains(n) != true).Distinct(StringComparer.Ordinal).ToList();
        return unknown.Count == 0 ? text : PsBuild.RuntimeReadonlyGuard(unknown, text);
    }

    private static string EmitShAssignmentStatementCore(Command.ShAssignment cmd)
    {
        string text = EmitShAssignment(cmd);
        // bash: a bare assignment resets $_ to empty.
        if (_scriptReadsLastArg && !cmd.IsLocal && !cmd.IsExport)
        {
            if (!cmd.IsDeclare) text += "; $global:BashLastArg = ''";
            else if (cmd.Pairs.Length > 0 && cmd.Pairs[^1].ArrayValue is not null) text += "; $global:BashLastArg = " + PsBuild.SingleQuote(cmd.Pairs[^1].Name);
        }
        if (text.Contains("circular name reference", StringComparison.Ordinal)) return text; // the refusal set status 1
        if (text.Contains(": bad array subscript'", StringComparison.Ordinal)) return text;   // so did this one
        if (text.Contains(": not a valid identifier'", StringComparison.Ordinal)) return text; // and a write through `ref -> a[0]`
        if (text.Contains(PsBuild.BadArithSubscriptMessage + "'", StringComparison.Ordinal)) return text; // the guard sets it either way
        if (NeedsArrayKindGuard(cmd)) return text; // each declaration sets its own status (1 when the kind change is refused)
        if (text.Contains(PsBuild.DeclareLocalArrayMark, StringComparison.Ordinal)) return text; // `local -A m`: so does this
        // `x=$((1/0))`: the failed expansion keeps status 1, and its mark must not abandon a LATER command. A word
        // expansion that succeeds leaves the status alone (`false; echo "$((1+1)) $?"` prints `2 1`), so the
        // assignment's own 0 is set first (`false; y=$((2))` is 0) - after the value when the value reads the status
        // from before it (`false; y=$(($?+1))` is 2; ValuesReadStatus), unless the value failed. REGRESSION: the 0 was
        // always set first, so a value that read `$?` read 0 - and every `rc=$?` in a unit that runs source/eval text
        // (PsBuild.AssignAttributed holds Invoke-BashArith) stored 0.
        if (text.Contains("Invoke-BashArith", StringComparison.Ordinal) || text.Contains(PsBuild.ExpansionErrorFunction, StringComparison.Ordinal))
            return ContainsCommandSub(cmd) ? text + "; " + PsBuild.ClearExpansionFailed
                : ValuesReadStatus(cmd)
                    ? PsBuild.ClearExpansionFailed + "; " + text + "; " + PsBuild.StatusZeroUnlessExpansionFailed + "; " + PsBuild.ClearExpansionFailed
                    : PsBuild.SetStatus(0) + "; " + text + "; " + PsBuild.ClearExpansionFailed;
        // An assignment is a command whose status is 0 (a bare one with a command substitution: the substitution's;
        // a declaration builtin: its own). The status shows through far more than `$?`: a function's status, `return` /
        // `exit` with no operand, `( )`, `$( )`, `if y=1`, `&&`, errexit. So it is ALWAYS set, never on a guess from
        // the source text (REGRESSION: set only when the text held `$?`, `f() { [ -n "" ] || y=def; }; if f` was false).
        if (cmd.Pairs.Any(p => _readonlyVars?.Contains(p.Name.Contains('[') ? p.Name[..p.Name.IndexOf('[')] : p.Name) == true || ResolveNameref(p.Name) != p.Name)) return text;
        if (ContainsCommandSub(cmd))
            return cmd.IsLocal || cmd.IsExport || cmd.IsDeclare || cmd.IsReadonly ? text + "; " + PsBuild.DeclarationSucceeded(cmd.IsLocal) : text;
        // `a=(); a[-1]=1`: Set-BashElement reports a bad subscript with status 1, which a status set after it would
        // hide; start from 0 instead (unless the statement reads `$?` itself).
        if (cmd.Pairs.Any(p => p.Name.Contains('[')))
            return text.Contains("LASTEXITCODE", StringComparison.Ordinal) ? text : PsBuild.SetStatus(0) + "; " + text;
        // An array literal whose glob fails under failglob ends the statement with status 1; keep it.
        if (cmd.Pairs.Any(p => p.ArrayValue is not null)) return text + "; if ($?) { $global:LASTEXITCODE = 0 }";
        // A declaration builtin may report a status of its own (`declare -p nosuch` is 1): its 0 is set first - unless
        // a value reads the status from before it (`false; local rc=$?` stores 1), which the 0 would hide.
        if (cmd.IsLocal || cmd.IsExport || cmd.IsDeclare || cmd.IsReadonly)
            return ValuesReadStatus(cmd) ? text + "; " + PsBuild.SetStatus(0) : PsBuild.SetStatus(0) + "; " + text;
        return text + "; $global:LASTEXITCODE = 0";
    }

    private static string EmitShAssignment(Command.ShAssignment cmd)
    {
        // `set -o posix; v=t export w=1`: export is a special builtin, so the prefix the parser folded away persists.
        if (_scriptPosix && cmd.IsExport && !cmd.TempPrefix.IsDefaultOrEmpty)
        {
            var plain = cmd with { TempPrefix = default };
            var prefix = cmd.TempPrefix.Select(a => new EnvPair(a.Name, a.Value)).ToImmutableArray();
            return PsBuild.PosixElse(EmitPersistentPrefix(prefix, () => EmitShAssignment(plain)), EmitShAssignment(plain));
        }
        if (!_runTimeLocalSplit && RunTimeArrayLocals(cmd) is { } arrayLocals)
            return EmitRunTimeArrayLocals(cmd, arrayLocals);
        if (!NeedsArrayKindGuard(cmd)) return EmitShAssignmentCore(cmd);
        _inArrayKindGuard = true;
        try
        {
            // The status is 1 when any name was refused (`declare -A a b=(1 2)` still declares b).
            var sb = new StringBuilder(PsBuild.SetStatus(0));
            foreach (var pair in cmd.Pairs)
            {
                sb.Append("; ");
                string one = EmitShAssignmentCore(cmd with { Pairs = [pair] });
                // `declare -a a=( $(exit 3) )`: the builtin's status (0) once the declaration is made, not the substitution's.
                if (cmd.Pairs.Length == 1 && ContainsCommandSub(cmd)) one += "; " + PsBuild.DeclarationSucceeded(local: false);
                sb.Append(IsValidVarName(pair.Name) && ResolveNameref(pair.Name) == pair.Name
                    ? PsBuild.ArrayKindGuard(cmd.IsLocal ? "local" : "declare", pair.Name, cmd.IsAssoc, one)
                    : one);
            }
            return sb.ToString();
        }
        finally { _inArrayKindGuard = false; }
    }

    /// <summary>
    /// A plain scalar write (<c>x=v</c>, <c>x+=v</c>) to a name the emitter knows no attribute or reference for, which in a
    /// unit with run-time declaration text goes through <see cref="PsBuild.AssignAttributed"/>. Declarations, array writes,
    /// special and shell-managed names (PATH, HOME, IFS) keep their own forms.
    /// </summary>
    private static bool UsesRunTimeAttributeWriter(Command.ShAssignment cmd, Assignment pair, string varPrefix, bool toArray0) =>
        !toArray0 && pair.Value is not null && pair.Op is AssignOp.Equal or AssignOp.PlusEqual && varPrefix == "$env:"
        && !(cmd.IsLocal || cmd.IsExport || cmd.IsDeclare || cmd.IsReadonly || cmd.IsNameref || cmd.IsAssoc || cmd.IsIndexed)
        && IsValidVarName(pair.Name) && ResolveNameref(pair.Name) is var target && IsValidVarName(target)
        && _intVars?.Contains(target) != true && _caseVars?.ContainsKey(target) != true && _arrayVars?.Contains(target) != true
        && target is not ("PATH" or "HOME" or "IFS") && PsBuild.TryMapSpecialVar(target, braced: false, false) is null
        && EnvShadowName(pair.Name) is null && EnvShadowName(target) is null;

    private static string EmitShAssignmentCore(Command.ShAssignment cmd)
    {
        var sb = new StringBuilder();
        bool badSubscript = false;
        bool localRefused = false;
        for (int i = 0; i < cmd.Pairs.Length; i++)
        {
            if (i > 0)
                sb.Append("; ");

            var pair = cmd.Pairs[i];
            // In eval text at its top too: `eval "local -i n=1+1"` stores 2 (the text's own sets; the run-time mark is emitted below).
            // An array declaration too (`local -ai l=(1+2)`): its elements then take the attribute (ElementValues).
            if (cmd.IsLocal && (_functionDepth > 0 || EvalTextAtTop) && IsValidVarName(pair.Name))
                ScopeLocalAttributes(pair.Name, cmd.Attrs, cmd.IsAssoc, cmd.IsIndexed, cmd.IsNameref);
            // `declare -ai a=(1+1 x*2)`: the integer attribute is the array's from here on (ElementValues). REGRESSION: it
            // was dropped, so the elements were stored as written.
            else if (cmd.IsDeclare && cmd.Attrs?.Contains('i') == true && IsValidVarName(pair.Name) && _intVars is not null)
            {
                _intVars.Add(pair.Name);
                NoteGlobalAttr(pair.Name, 'i');
                if (_declarePrintMode) sb.Append("[PsBash.Cmdlets.BashShellState]::MarkAttribute(").Append(PsBuild.SingleQuote(pair.Name)).Append(", 'i'); ");
            }
            // `declare -n g=y; f() { local g=9; }`: f's g is a plain variable from here on, not the nameref (EmitFunction puts
            // the outer one back; at run time VarFrameStack.Local takes the nameref aside). REGRESSION: `g=9` wrote y.
            if (cmd.IsLocal && !cmd.IsNameref && _functionDepth > 0 && IsValidVarName(pair.Name) && _namerefs?.ContainsKey(pair.Name) == true)
                _namerefs.Remove(pair.Name);

            // `export a[7]=8` / `readonly a[7]=8`: these take no subscript (`local`/`declare` do).
            if ((cmd.IsExport || cmd.IsReadonly) && !cmd.IsLocal && !cmd.IsDeclare && pair.Name.Contains('['))
            {
                sb.Append("Write-Error ").Append(PsBuild.SingleQuote((cmd.IsExport ? "export" : "readonly") + ": `" + pair.Name + "': not a valid identifier"))
                  .Append(" -ErrorAction Continue");
                badSubscript = true;
                continue;
            }

            // `a['2']=3`, `a=x b[0+]=y c=z`: a subscript that is no arithmetic expression only works as an associative
            // key. On an indexed (or new) array it is an arithmetic syntax error, status 1: that write and the rest of
            // the assignments after it are not made. Decided when it runs (an array declared -A elsewhere takes the key).
            if (!ReferenceEquals(_keyOnlyGuardedPair, pair) && !cmd.IsLocal && !cmd.IsAssoc && !cmd.IsDeclare && !cmd.IsExport && !cmd.IsReadonly
                && pair.ArrayValue is null && IsNonArithmeticSubscript(pair.Name) is { } guardBase
                && ResolveNameref(guardBase) == guardBase && _assocVars?.Contains(guardBase) != true)
            {
                var priorGuarded = _keyOnlyGuardedPair;
                _keyOnlyGuardedPair = pair;
                string rest;
                try { rest = EmitShAssignmentCore(cmd with { Pairs = cmd.Pairs[i..] }); }
                finally { _keyOnlyGuardedPair = priorGuarded; }
                sb.Append(PsBuild.KeyOnlySubscriptGuard(guardBase, pair.Name, rest));
                break;
            }

            // `typeset -n ref` came first: this literal assignment names its target (and is not a value write).
            if (!cmd.IsLocal && !cmd.IsExport && pair.ArrayValue is null && pair.Op == AssignOp.Equal && _pendingNamerefs is { Count: > 0 } && _pendingNamerefs.Contains(pair.Name)
                && pair.Value is not null && ExtractSingleQuotedOrLiteralValue(pair.Value) is { } refTarget && IsValidVarName(refTarget) && _namerefs is not null)
            {
                _pendingNamerefs.Remove(pair.Name);
                _namerefs[pair.Name] = refTarget;
                sb.Append(NamerefMark(pair.Name, refTarget)).Append("; ").Append(PsBuild.SetStatus(0));
                continue;
            }
            // Any other write to a nameref with no target (`r=$(echo t)`, `r=$1`), or to one whose target is known only at
            // run time: the run time names the target on the first write and writes it after (BashShellState.WriteTarget,
            // the rule read, printf -v and getopts share). REGRESSION: only a literal `r=name` named it; `r=$v` stored v in r.
            if (!cmd.IsLocal && !cmd.IsExport && pair.ArrayValue is null && pair.Value is not null && !pair.Name.Contains('[')
                && pair.Op is AssignOp.Equal or AssignOp.PlusEqual && IsRuntimeNameref(pair.Name))
            {
                _pendingNamerefs?.Remove(pair.Name);
                (_runtimeNamerefs ??= new HashSet<string>(VarNameKeys)).Add(pair.Name);
                _litAssigned?.Remove(pair.Name);
                sb.Append(PsBuild.AssignThroughNameref(pair.Name, EmitAssignmentValue(pair.Value), pair.Op == AssignOp.PlusEqual));
                continue;
            }
            if (!cmd.IsLocal && !cmd.IsExport && _litAssigned is not null && !pair.Name.Contains('['))
            {
                if (pair.ArrayValue is null && pair.Op == AssignOp.Equal && pair.Value is not null && ExtractSingleQuotedOrLiteralValue(pair.Value) is { } litVal)
                    _litAssigned[pair.Name] = litVal;
                else _litAssigned.Remove(pair.Name);
            }

            // PROMPT_COMMAND='CMD' or PROMPT_COMMAND="CMD" ->
            //   Register-BashPromptHook -Name 'prompt-command' -ScriptBlock { Invoke-Expression 'CMD_transpiled' }
            // Only intercept plain (non-local, non-append) assignments with a value.
            if (!cmd.IsLocal && pair.Name == "PROMPT_COMMAND"
                && pair.Op == AssignOp.Equal && pair.Value is not null && pair.ArrayValue is null)
            {
                var rawCmd = ExtractSingleQuotedOrLiteralValue(pair.Value);
                if (rawCmd is not null)
                {
                    // No command (a comment): nothing runs. The bash text itself is never PowerShell code.
                    var transpiledCmd = Transpile(rawCmd) ?? "";
                    var scriptBody = PsBuild.EscapeForSingleQuote(transpiledCmd);
                    // The variable too: $PROMPT_COMMAND reads it, and ps-bash's own prompt loops (REPL, piped -i) run it.
                    sb.Append("$env:PROMPT_COMMAND = ").Append(PsBuild.SingleQuote(rawCmd)).Append("; ");
                    sb.Append(transpiledCmd.Length == 0
                        ? "Register-BashPromptHook -Name 'prompt-command' -ScriptBlock { }"
                        : $"Register-BashPromptHook -Name 'prompt-command' -ScriptBlock {{ Invoke-Expression '{scriptBody}' }}");
                }
                else
                {
                    // Value is complex (variable refs, command subs) — emit as env var assignment;
                    // the hook registry call requires a static command string.
                    sb.Append("$env:PROMPT_COMMAND = ");
                    sb.Append(EmitAssignmentValue(pair.Value));
                }
                continue;
            }

            // `local -n r=t` / `declare -n r='a[2]'` in a function: a nameref local to it (EmitFunction restores the set). In a
            // function bash only warns about `local -n s=s` (status 0); a target that is no name is refused (status 1).
            // REGRESSION: a literal target was never recorded, so `r=6` wrote r, not t.
            if (cmd.IsLocal && cmd.IsNameref && (_functionDepth > 0 || EvalTextAtTop) && _namerefs is not null
                && pair.ArrayValue is null && pair.Op == AssignOp.Equal && IsValidVarName(pair.Name)
                && pair.Value is not null && ExtractSingleQuotedOrLiteralValue(pair.Value) is { } localTarget)
            {
                string builtin = cmd.Builtin ?? "local";
                if (localTarget == pair.Name)
                    sb.Append(PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"{builtin}: warning: {pair.Name}: circular name reference")))
                      .Append("; ").Append(PsBuild.SetStatus(0));
                else if (!IsValidVarName(localTarget) && !IsNamerefElementTarget(localTarget))
                {
                    sb.Append(PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"{builtin}: `{localTarget}': invalid variable name for name reference")))
                      .Append("; ").Append(PsBuild.SetStatus(1));
                    localRefused = true;
                }
                else
                {
                    _namerefs[pair.Name] = localTarget; _runtimeNamerefs?.Remove(pair.Name);
                    // The name is the frame's own, as for a plain local: the return restores the caller's value, also after
                    // `local +n r` turned r into a plain variable holding the target name.
                    // REGRESSION: `f() { local -n r=x; local +n r; }; f` left a global r=x.
                    if (_dynLocals?.Contains(pair.Name) == true)
                        sb.Append(PsBuild.RunTimeLocal(pair.Name, keepsValue: true, inWrittenFunction: true)).Append("; ");
                    sb.Append("[PsBash.Cmdlets.VarFrameStack]::LocalAttributes(").Append(PsBuild.SingleQuote(pair.Name)).Append("); ")
                      .Append(NamerefMark(pair.Name, localTarget)).Append("; ").Append(PsBuild.SetStatus(0));
                }
                continue;
            }
            // `local -n r` with no target, in a function: a nameref local to it, whose target the next literal assignment
            // names (`r=x` then reads and writes x); until then it hides an outer reference of that name and r is unset.
            // EmitFunction puts the static sets back when the body ends. REGRESSION: it was a plain local, so `r=x` set r.
            if (cmd.IsLocal && cmd.IsNameref && (_functionDepth > 0 || EvalTextAtTop) && _namerefs is not null
                && pair.ArrayValue is null && pair.Value is null && IsValidVarName(pair.Name))
            {
                _namerefs.Remove(pair.Name); _runtimeNamerefs?.Remove(pair.Name);
                (_pendingNamerefs ??= new HashSet<string>(VarNameKeys)).Add(pair.Name);
                if (_dynLocals?.Contains(pair.Name) == true)
                    sb.Append($"if ($null -eq $__lsd_{pair.Name}) {{ $__lsd_{pair.Name} = @{{ v = $env:{pair.Name} }} }}; $env:{pair.Name} = ")
                      .Append(PsBuild.DeclareLocal(pair.Name)).Append("; ");
                sb.Append("[PsBash.Cmdlets.VarFrameStack]::LocalAttributes(").Append(PsBuild.SingleQuote(pair.Name)).Append("); ")
                  .Append(NamerefMark(pair.Name, "")).Append("; ").Append(PsBuild.SetStatus(0));
                continue;
            }
            // `local -n r=$1` in a variant where r is already resolved to its target: nothing to declare.
            if (cmd.IsLocal && cmd.IsNameref && _namerefs is not null && _namerefs.ContainsKey(pair.Name))
            {
                sb.Append(PsBuild.SetStatus(0));
                continue;
            }
            // `local -n r=$1` / `local -n r="$name"`: a reference local to the function whose target is known only at run
            // time (PsBuild.DeclareNameref); every expansion and write of r then goes through the run time. REGRESSION: it
            // was a plain local holding the value, so `r=x`, `${r[@]}` and `r+=(z)` used r, not the variable it names.
            if (cmd.IsLocal && cmd.IsNameref && (_functionDepth > 0 || EvalTextAtTop) && _namerefs is not null
                && pair.ArrayValue is null && pair.Op == AssignOp.Equal && pair.Value is not null && IsValidVarName(pair.Name))
            {
                _namerefs.Remove(pair.Name); _pendingNamerefs?.Remove(pair.Name); _litAssigned?.Remove(pair.Name);
                (_runtimeNamerefs ??= new HashSet<string>(VarNameKeys)).Add(pair.Name);
                if (_dynLocals?.Contains(pair.Name) == true)
                    sb.Append($"if ($null -eq $__lsd_{pair.Name}) {{ $__lsd_{pair.Name} = @{{ v = $env:{pair.Name} }} }}; $env:{pair.Name} = ")
                      .Append(PsBuild.DeclareLocal(pair.Name)).Append("; ");
                sb.Append("[PsBash.Cmdlets.VarFrameStack]::LocalAttributes(").Append(PsBuild.SingleQuote(pair.Name)).Append("); ")
                  .Append(PsBuild.DeclareNameref(cmd.Builtin ?? "local", pair.Name, EmitAssignmentValue(pair.Value), inFunction: true));
                continue;
            }
            // `readonly y; f() { local x=1 y=2; }`: bash refuses the local (`local: y: readonly variable`, status 1).
            if (cmd.IsLocal && !cmd.IsNameref && pair.ArrayValue is null && !pair.Name.Contains('[') && _readonlyVars?.Contains(pair.Name) == true)
            {
                sb.Append(PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"local: {pair.Name}: readonly variable")))
                  .Append("; ").Append(PsBuild.SetStatus(1));
                localRefused = true;
                continue;
            }
            // `local -r x=1`: later writes to x in this function are refused (the set is restored when the function ends).
            if (cmd.IsLocal && cmd.IsReadonly) _readonlyVars?.Add(pair.Name);
            // Mutually recursive namerefs (`ref1 -> ref2 -> ref1`) are only detected when written through.
            if (!cmd.IsLocal && !cmd.IsExport && _namerefs is { Count: > 0 } && _namerefs.ContainsKey(pair.Name) && _namerefs.ContainsKey(ResolveNameref(pair.Name)))
            {
                _readonlyViolation = true;   // a failed assignment: bash drops the rest of the line
                sb.Append(PsBuild.AssignmentError($"warning: {pair.Name}: circular name reference"));
                continue;
            }
            // `a[]=42`: an empty subscript is bash's 'bad array subscript' (status 1, and like a readonly write the
            // rest of the input line is dropped); it wrote element 0.
            if (pair.Name.EndsWith("[]", StringComparison.Ordinal) && pair.Name.IndexOf('[') == pair.Name.Length - 2)
            {
                _readonlyViolation = true;
                sb.Append(PsBuild.AssignmentError($"{pair.Name}: bad array subscript"));
                continue;
            }
            // `typeset -n ref='a[0]'` (or 'a[@]'): `ref[1]=x` / `ref=(x y)` would make the ELEMENT an array; bash refuses
            // (`a[0]': not a valid identifier, status 1) and, like any failed assignment, abandons the rest of the line.
            if (!cmd.IsLocal && (pair.ArrayValue is not null || pair.Name.Contains('['))
                && (pair.Name.Contains('[') ? pair.Name[..pair.Name.IndexOf('[')] : pair.Name) is var nrWriteBase
                && ResolveNameref(nrWriteBase) is var nrWriteTarget && nrWriteTarget != nrWriteBase && nrWriteTarget.Contains('['))
            {
                _readonlyViolation = true;
                sb.Append(PsBuild.AssignmentError($"`{nrWriteTarget}': not a valid identifier"));
                continue;
            }
            string roName = ResolveNameref(pair.Name); // a write through a nameref is a write to its target
            string roBase = roName.Contains('[') ? roName[..roName.IndexOf('[')] : roName;
            if (!cmd.IsLocal && !cmd.IsExport && _readonlyVars?.Contains(roBase) == true)
            {
                _readonlyViolation = true;
                sb.Append(PsBuild.AssignmentError($"{roBase}: readonly variable"));
                continue;
            }

            // `local -A m` / `local -a q` with no value, in a function: a local array of that kind (PsBuild.DeclareLocalArray).
            // REGRESSION: it was a scalar local, so `m[x]=1` evaluated x as arithmetic and wrote m[0].
            if (cmd.IsLocal && (cmd.IsAssoc || cmd.IsIndexed) && (_functionDepth > 0 || _evalLocalArrays) && pair.ArrayValue is null && pair.Value is null
                && IsValidVarName(pair.Name) && ResolveNameref(pair.Name) == pair.Name)
            {
                if (cmd.IsAssoc) _assocVars?.Add(pair.Name);
                _arrayVars?.Add(pair.Name);
                sb.Append(PsBuild.DeclareLocalArray(cmd.Builtin ?? "local", pair.Name, cmd.IsAssoc));
                continue;
            }
            if (cmd.IsLocal && pair.ArrayValue is null && !pair.Name.Contains('[')
                && (_dynLocals?.Contains(pair.Name) == true
                    // eval text built at run time declares `local`s of the CALLING function, which cannot know them: they live in the shell variable.
                    || (_context == TranspileContext.Eval && _functionDepth == 0 && _dynLocals is null && IsDynamicLocalName(pair.Name))))
            {
                // Park the caller's value once per call (restored by EmitFunction's finally), then assign.
                // `local x` alone leaves x unset, as in bash.
                // `local s+=x`: the first declaration in this call starts from empty (not the caller's s); later ones append.
                bool writtenLocal = _dynLocals?.Contains(pair.Name) == true;
                if (pair.Op == AssignOp.PlusEqual && pair.Value is not null)
                    sb.Append("$__psbashLocBase = if (" + PsBuild.NotParked(pair.Name, writtenLocal) + ") { '' } else { $env:" + pair.Name + " }; ");
                // bash's frame rules (VarFrameStack): `local v` over a temp binding (`v=t f`) keeps its value, a second
                // `local v` in the same call keeps the local's, anything else leaves v unset; `unset` consults the frames.
                sb.Append(PsBuild.RunTimeLocal(pair.Name, keepsValue: pair.Value is not null, inWrittenFunction: writtenLocal));
                if (pair.Value is not null)
                {
                    int localStart = sb.Length;
                    sb.Append($"; $env:{pair.Name} = ");
                    string localAssigned = EmitAssignmentValue(pair.Value);
                    // `local s+=x` appends to the value already there (the caller's, or this function's earlier one).
                    sb.Append(pair.Op == AssignOp.Equal && _intVars?.Contains(pair.Name) == true
                        ? PsBuild.IntegerScalar("([string](" + localAssigned + "))", _nounsetMode)
                        : pair.Op == AssignOp.PlusEqual
                            ? "$__psbashLocBase + (" + localAssigned + ")"
                            : CaseAttr(pair.Name, localAssigned));
                    // `local w; w=(a b); local w=z`: this function's own array stays one and takes the value as element 0;
                    // `local -a w=z` makes it one. A caller's array is only hidden, so the check looks at scope 0.
                    // REGRESSION: z went to the scalar, which the array then hid (`declare -p w` showed a b).
                    bool localArrayCheck = (_functionDepth > 0 || _evalLocalArrays) && IsValidVarName(pair.Name)
                        && ResolveNameref(pair.Name) == pair.Name && !PowerShellOwnedVariables.Contains(pair.Name)
                        && (cmd.IsIndexed || _arrayVars?.Contains(pair.Name) == true && _functionLocalNames?.Contains(pair.Name) == true);
                    if (localArrayCheck)
                    {
                        if (cmd.IsIndexed) _arrayVars?.Add(pair.Name);
                        string elemVal = pair.Op == AssignOp.Equal ? CaseAttr(pair.Name, localAssigned) : localAssigned;
                        string fallback = cmd.IsIndexed
                            ? "$__psbLv = (" + elemVal + "); $" + pair.Name + " = @(); " + PsBuild.SetElement("$" + pair.Name, "'0'", "($__psbLv)", pair.Op == AssignOp.PlusEqual, IsIntegerArray(pair.Name))
                            : sb.ToString(localStart + 2, sb.Length - localStart - 2);
                        sb.Length = localStart;
                        sb.Append("; ").Append(PsBuild.WriteElementZeroOrScalar("$" + pair.Name, elemVal, pair.Op == AssignOp.PlusEqual, fallback, IsIntegerArray(pair.Name), scopeZero: true));
                    }
                }
                // `local -i n`: declare -p shows the letters (VarFrameStack puts the caller's back at the return).
                if (cmd.Attrs is { } localAttrs)
                    foreach (char letter in localAttrs)
                        sb.Append("; [PsBash.Cmdlets.BashShellState]::MarkAttribute(").Append(PsBuild.SingleQuote(pair.Name)).Append(", '").Append(letter).Append("')");
                // An array of the name may be the caller's: this local hides it, and an array write finds the function's own.
                // After the value, which may still read the caller's (`local w=${w[k]}`).
                if ((KindIsUnsure(pair.Name) || _arrayVars?.Contains(pair.Name) == true) && !PowerShellOwnedVariables.Contains(pair.Name))
                    sb.Append("; ").Append(PsBuild.OwnArrayVariable(pair.Name));
                else (_localsWithoutArray ??= new HashSet<string>(VarNameKeys)).Add(pair.Name);
                continue;
            }

            // A scalar is the shell variable unless the function holds the name as a lexical local (a local array):
            // a top-level `local` (no function to scope it) is not a PowerShell variable either.
            string varPrefix = cmd.IsLocal && (_lexicalLocals?.Contains(pair.Name) ?? false) ? "$" : "$env:";

            // Array assignment: arr=(a b c) -> $arr = @('a','b','c')
            // Array append:     arr+=('x')  -> $arr += @('x')
            if (pair.ArrayValue is not null)
            {
                // `typeset -n ref; ref=(x y)`: a nameref with no target stops being one (bash warns) and the array is ref's
                // own; one with a target takes the array (PsBuild.ArrayAssignToNameref). Known only at run time, so a pending
                // name is resolved there from now on.
                if (!(cmd.IsLocal || cmd.IsExport || cmd.IsReadonly || cmd.IsNameref || cmd.IsDeclare || cmd.IsAssoc || cmd.IsIndexed)
                    && IsRuntimeNameref(pair.Name))
                {
                    sb.Append(PsBuild.ArrayAssignToNameref(pair.Name)).Append("; ");
                    if (_pendingNamerefs?.Remove(pair.Name) == true) (_runtimeNamerefs ??= new HashSet<string>(VarNameKeys)).Add(pair.Name);
                }
                if (cmd.IsAssoc)
                {
                    _assocVars?.Add(pair.Name);
                    // `declare -n r=m; declare -A r=(...)`: the array is m, and a later write asks for m's kind.
                    if (!cmd.IsLocal) { _assocVars?.Add(ResolveNameref(pair.Name)); NoteGlobalAttr(pair.Name, 'A'); NoteGlobalAttr(ResolveNameref(pair.Name), 'A'); }
                }
                // The kind is the written array's: through a nameref, its target's. REGRESSION: `declare -A r; f() { local -n r=x;
                // r=(k v); }` stored a pair in the indexed x.
                string kindName = ResolveNameref(pair.Name);
                bool askKind = !cmd.IsLocal && !cmd.IsDeclare && !cmd.IsAssoc && KindIsUnsure(kindName);
                MarkArrayVar(pair.Name);
                bool knownAssoc = cmd.IsAssoc || !askKind && _assocVars?.Contains(kindName) == true;
                // `a=([k]=-{a,b}-)` on an array that is not associative: bash brace-expands the element first, and the
                // words it makes (`[k]=-a-` `[k]=-b-`) are plain values, not subscripted ones.
                if (!knownAssoc && !askKind && BraceExpandedKeyedElements(pair.ArrayValue) is { } plainElements)
                    pair = pair with { ArrayValue = plainElements };
                // A mixed `b=([n]=x [0]=z)` has a numeric key too: it takes this path (all-numeric ones the sparse literal below).
                bool keyedNumericOk = knownAssoc || askKind || pair.Op == AssignOp.PlusEqual || HasNonNumericSubscript(pair.ArrayValue);
                string arrTarget = BindArrayTarget(sb, GlobalDeclarationTarget(cmd, pair.Name) ?? ArrayWriteTarget(pair.Name, declares: cmd.IsLocal));
                if (pair.Op is AssignOp.Equal or AssignOp.PlusEqual && TryEmitAssocLiteral(pair.ArrayValue, out var assoc, out var assocIndexedEntries, keyedNumericOk))
                {
                    if (pair.Op == AssignOp.PlusEqual)
                    {
                        // `a+=([k]=v)` merges into an associative table (a changed value keeps its place, a new key joins); on any
                        // other array each pair is an element write, its subscript arithmetic. REGRESSION: `m=(1 2); m+=([5]=x)`
                        // lost 1 and 2, or appended the text `[5]=x`.
                        string scalar = ScalarValueOf(kindName, braced: true);
                        string merge = arrTarget + " = [PsBash.Cmdlets.BashAssoc]::Merge(" + PsBuild.ArrayAppendBase(arrTarget, scalar) + ", " + ElementValues(pair.Name, assoc) + ")";
                        string indexedAppend = PsBuild.SeedArrayFromScalar(arrTarget, scalar) + "; "
                            + PsBuild.EntriesStore(arrTarget, assocIndexedEntries, _nounsetMode, clear: false, integer: IsIntegerArray(pair.Name));
                        sb.Append(knownAssoc ? merge : PsBuild.IfAssoc(arrTarget, merge, indexedAppend));
                    }
                    else
                    {
                        // `a=([k1]=v1)` with no `declare -A a` in sight: indexed (arithmetic subscripts) unless a is
                        // associative at run time.
                        sb.Append(arrTarget).Append(" = ")
                          .Append(ElementValues(pair.Name, knownAssoc ? assoc : PsBuild.AssocOrIndexed(arrTarget, assoc, PsBuild.SparseLiteral(assocIndexedEntries))));
                    }
                    continue;
                }
                // `a=([2]=p [5]=q)`: explicit numeric subscripts; the gaps stay UNSET (a sparse array), as in bash.
                if (pair.Op == AssignOp.Equal && !cmd.IsAssoc && !askKind && _assocVars?.Contains(kindName) != true && TryEmitIndexedLiteral(pair.ArrayValue, out var indexedEntries))
                {
                    // An integer array stores the elements one at a time, in written order (PsBuild.EntriesStore).
                    sb.Append(IsIntegerArray(pair.Name) ? PsBuild.EntriesStore(arrTarget, indexedEntries, _nounsetMode)
                        : arrTarget + " = " + PsBuild.SparseLiteral(indexedEntries));
                    continue;
                }
                // `declare -A m=()` is an EMPTY ASSOCIATIVE array, not an empty indexed one.
                if (cmd.IsAssoc && pair.Op == AssignOp.Equal && pair.ArrayValue.Elements.IsEmpty)
                {
                    sb.Append(arrTarget).Append(" = [PsBash.Cmdlets.BashAssoc]::new()");
                    continue;
                }
                // `declare -A a; a=(k v k2 v2)` (bash 5.1+): bare words are key/value pairs, a lone last key gets "".
                // An explicit `-a` (`local -a m=(1 2)`) is indexed whatever else m is declared as.
                bool wordsArePairs = pair.Op == AssignOp.Equal && !askKind && !cmd.IsIndexed && _assocVars?.Contains(kindName) == true;
                // eval'd text cannot see the caller's `declare -A a`, nor a function the `local -A a` of the one that calls it
                // (KindIsUnsure): the run time picks pairs or list by a's kind.
                bool kindAtRunTime = pair.Op == AssignOp.Equal && !wordsArePairs && !cmd.IsAssoc && !cmd.IsDeclare
                    && (_context == TranspileContext.Eval || askKind);
                // The elements as one list (`@(a, b)`), which an integer array's write evaluates (IntegerListStore).
                var elements = new StringBuilder("@(");
                // A glob element (`arr=(*.txt)`) expands to ZERO or more elements, which the comma
                // form cannot splice (`'a',@('b','c')` is two elements). Such a list is emitted as
                // `@( item; item; ... )`, whose statements each enumerate into one flat array. An unquoted `$x` /
                // `$(cmd)` / `${x#p}` element is word-split the same way (`a=($(sort f))` is one element PER LINE/word).
                bool anyGlobElement = pair.ArrayValue.Elements.Any(IsUnquotedSplitWord);
                for (int j = 0; j < pair.ArrayValue.Elements.Length; j++)
                {
                    if (j > 0)
                        elements.Append(anyGlobElement ? "; " : ",");
                    var elem = pair.ArrayValue.Elements[j];
                    if (anyGlobElement && IsUnquotedSplitWord(elem))
                    {
                        elements.Append(EmitUnquotedSplitWordArray(elem));
                        continue;
                    }
                    // Emit each element as a properly-quoted PS value expression. Naively
                    // wrapping EmitWord() in single quotes stored the literal string "$env:x"
                    // for a "$x" element and produced unbalanced quotes for $'a\'b' elements.
                    elements.Append(EmitAssignmentValue(elem));
                }
                string list = elements.Append(')').ToString();
                string? appendBase = pair.Op == AssignOp.PlusEqual ? PsBuild.ArrayAppendBase(arrTarget, ScalarValueOf(ResolveNameref(pair.Name), braced: true)) : null;
                // An integer array evaluates and stores the elements one at a time, in written order, once every word is
                // expanded: `a=(1 a[0]+1)` is 1 2 (bash). REGRESSION: the whole list was evaluated after it was built.
                if (!wordsArePairs && !kindAtRunTime && IsIntegerArray(pair.Name))
                {
                    sb.Append(PsBuild.IntegerListStore(arrTarget, list, appendBase, _nounsetMode));
                    continue;
                }
                if (appendBase is not null)
                {
                    // `a+=(x)` calls BashIndexedArray.Append directly (no script function per append): a sparse array appends
                    // after its highest subscript, which PowerShell's own `+=` cannot do on a dictionary, and a dense one
                    // becomes a BashVector, so an append loop is amortized O(1) per append, not an O(n) copy each.
                    sb.Append(arrTarget).Append(" = [PsBash.Cmdlets.BashIndexedArray]::Append(")
                        .Append(appendBase).Append(", ").Append(ElementValues(pair.Name, list)).Append(')');
                }
                else
                {
                    sb.Append(arrTarget).Append(" = ").Append(ElementValues(pair.Name, wordsArePairs ? "[PsBash.Cmdlets.BashAssoc]::FromWords(" + list + ")"
                        : kindAtRunTime ? "[PsBash.Cmdlets.BashAssoc]::ListOrPairs(" + arrTarget + ", " + list + ")"
                        : list));
                }
                continue;
            }

            // The element as written (`b[$i]`, `ref[-9]`): a bad subscript is reported under this name.
            string writtenName = pair.Name;
            // A nameref to an array element (`declare -n ref='a[2]'; ref=X`) writes that element.
            if (!pair.Name.Contains('[') && ResolveNameref(pair.Name) is var elemTarget && IsNamerefElementTarget(elemTarget))
                pair = pair with { Name = elemTarget };
            // Subscript assignment: map[key]=val -> $map['key'] = 'val'
            if (pair.Name.Contains('['))
            {
                int bracketIdx = pair.Name.IndexOf('[');
                string baseName = pair.Name[..bracketIdx];
                string subscript = pair.Name[(bracketIdx + 1)..^1]; // strip [ and ]
                // `a[$i]=v` / `a[i+1]+=v` / `m[key]=v`: the subscript is a WORD (expanded here) and, for an indexed
                // array, then evaluated as arithmetic at run time; Set-BashElement pads/keys and returns the container.
                // A leading `~` is not a tilde prefix in a subscript (`m[~]=v` keys `~`, not $HOME).
                string arrayName = ResolveNameref(baseName);
                string target = BindArrayTarget(sb, ArrayWriteTarget(arrayName));
                if (IsValidVarName(baseName))
                {
                    MarkArrayVar(baseName); // a bare `$a` now reads `${a[0]}`, and so does a nameref's target
                    // `c=s; c[1]=t`: a scalar becomes element 0 of the array; through a nameref, the target's scalar
                    // (`declare -n r=x; x=X; r[1]=z` is `X z`; REGRESSION: r's own, none, was read, and X was lost).
                    if (IsValidVarName(arrayName) && (target.StartsWith('$') || PsBuild.IsArraySlot(target)) && _assocVars?.Contains(arrayName) != true
                        && EnvShadowName(arrayName) is null && PsBuild.TryMapSpecialVar(arrayName, braced: false, false) is null)
                        sb.Append(PsBuild.SeedArrayFromScalar(target, ScalarValueOf(arrayName, braced: false))).Append("; ");
                }
                string key = FlattenPartsToDoubleQuotedString(BashParser.DecomposeWord(subscript.StartsWith('~') ? "\\" + subscript : subscript));
                // `a[a[0]=1]=X`: a subscript that assigns runs first, here, so the array read below already has its
                // write (Set-BashElement evaluated it on a copy of the array and returned that, losing a[0]=1).
                if (ArithAssignRx.IsMatch(subscript))
                {
                    sb.Append("$__psbK = ").Append(key).Append("; if (-not (").Append(target).Append(" -is [System.Collections.IDictionary] -and ")
                      .Append(target).Append(" -isnot [PsBash.Cmdlets.BashSparseArray])) { $__psbK = [string](Invoke-BashArith $__psbK) }; ");
                    key = "$__psbK";
                }
                sb.Append(PsBuild.SetElement(target, key, EmitAssignmentValue(pair.Value), pair.Op == AssignOp.PlusEqual, IsIntegerArray(baseName), writtenName));
                continue;
            }

            // `a=(x y); a=z` / `a+=z`: a scalar write to an array writes element 0 (`${a[@]}` = z y).
            int scalarStart = sb.Length;
            bool toArray0 = !cmd.IsLocal && !cmd.IsExport && pair.Value is not null && _arrayVars?.Contains(pair.Name) == true
                            && IsValidVarName(pair.Name) && ResolveNameref(pair.Name) == pair.Name;
            // A unit that runs declarations built at run time (`declare "$1"`, `eval "$c"`, `$d x`): a write whose attributes
            // the emitter does not know consults the run-time table such text fills (PsBuild.AssignAttributed).
            // REGRESSION: `f() { local -i "$1"; n=2*3; }; f n` stored "2*3" (bash: 6).
            if (_runTimeAttrs && UsesRunTimeAttributeWriter(cmd, pair, varPrefix, toArray0))
            {
                // An assignment ends with status 0 unless its value ran a command substitution.
                bool resetStatus = !ContainsCommandSub(cmd);
                sb.Append(PsBuild.AssignAttributed(ResolveNameref(pair.Name), EmitAssignmentValue(pair.Value), pair.Op == AssignOp.PlusEqual, resetStatus));
                continue;
            }
            sb.Append(varPrefix);
            sb.Append(ResolveNameref(pair.Name));
            if (pair.Value is null)
            {
                // Bare export/local VAR with no value: ensure variable exists
                sb.Append(" = ");
                // `export SHELLOPTS`: the variable is computed (the options now on), so the environment gets that value. A child
                // shell turns each listed option on at startup; `bash -c` refreshes it at each spawn (InvokeBashBashCommand).
                if (cmd.IsExport && !cmd.IsLocal && pair.Name == "SHELLOPTS")
                    sb.Append(PsBuild.TryMapSpecialVar("SHELLOPTS", braced: false, inDoubleQuote: false));
                else
                {
                    sb.Append(varPrefix);
                    sb.Append(pair.Name);
                }
            }
            else
            {
                // The attributes are the written variable's: through a nameref, its target's (`declare -i v; declare -n r=v;
                // r=3*3` stores 9). REGRESSION: the reference's own name was looked up, so the value was stored as written.
                string attrName = ResolveNameref(pair.Name);
                bool intPlus = pair.Op == AssignOp.PlusEqual && _intVars?.Contains(attrName) == true;
                // `declare -l s=ab; s+=CD`: the whole value is converted (abcd), not left as the old value plus the new text.
                bool casePlus = pair.Op == AssignOp.PlusEqual && !intPlus && !toArray0 && _caseVars?.ContainsKey(attrName) == true;
                sb.Append(pair.Op == AssignOp.PlusEqual && !intPlus && !casePlus ? " += " : " = ");
                string assigned = EmitAssignmentValue(pair.Value);
                // A `declare -i` variable evaluates its value as arithmetic: `n=5; n+=2` adds (7), not appends (52).
                sb.Append(intPlus
                    ? PsBuild.IntegerScalar("(" + PsBuild.SingleQuote(attrName + "+(") + " + [string](" + assigned + ") + ')')", _nounsetMode)
                    : pair.Op == AssignOp.Equal && _intVars?.Contains(attrName) == true
                        ? PsBuild.IntegerScalar("([string](" + assigned + "))", _nounsetMode)
                        : pair.Op == AssignOp.Equal ? CaseAttr(attrName, assigned)
                        : casePlus ? CaseAttr(attrName, varPrefix + attrName + " + (" + assigned + ")") : assigned);
                if (toArray0)
                {
                    string scalarWrite = sb.ToString(scalarStart, sb.Length - scalarStart);
                    sb.Length = scalarStart;
                    string arr = ArrayWriteTarget(pair.Name);
                    // `declare -ai a=(1 2); a=3+3` stores 6 in element 0 (bash).
                    sb.Append(PsBuild.WriteElementZeroOrScalar(arr, pair.Op == AssignOp.Equal ? CaseAttr(pair.Name, assigned) : assigned, pair.Op == AssignOp.PlusEqual, scalarWrite, IsIntegerArray(pair.Name)));
                }
            }
        }
        // `local`/`export x=$(false)`: the status is the BUILTIN's (0), not the substitution's —
        // the substitution left its own code in LASTEXITCODE. (A plain `x=$(false)` keeps it.)
        if ((cmd.IsLocal || cmd.IsExport) && ContainsCommandSub(cmd))
            sb.Append("; " + PsBuild.SetStatus(localRefused ? 1 : 0));
        else if (localRefused && cmd.Pairs.Length > 1)
            sb.Append("; " + PsBuild.SetStatus(1));
        // `~` and `$HOME` read PowerShell's own read-only $HOME (the launcher's home), which `HOME=/x` never touched;
        // re-point it so a script that assigns HOME sees it (`HOME=/home/bob; echo ~` prints /home/bob).
        if (!cmd.IsLocal && cmd.Pairs.Any(p => p.Name == "HOME" && p.ArrayValue is null && p.Op == AssignOp.Equal))
            // By the cmdlet's TYPE, not `Microsoft.PowerShell.Utility\Set-Variable`: a module-qualified name makes the
            // engine import the module when the session did not load it as one, and under load that import failed
            // ("The module 'Microsoft.PowerShell.Utility' could not be loaded", macOS CI) or stalled (Windows CI), leaving
            // $HOME unchanged. A bare `Set-Variable` would be found, but a script's own `Set-Variable` function would win.
            sb.Append("; & $ExecutionContext.InvokeCommand.GetCmdletByTypeName('Microsoft.PowerShell.Commands.SetVariableCommand') -Name HOME -Value $env:HOME -Option ReadOnly,AllScope -Scope Global -Force");
        // A script writes PATH with `:` separators (`PATH=_tmp:$PATH`); Windows lookup needs `;`. Only a WRITE:
        // a bare `export PATH` leaves the value as it was (bash), even when the inherited PATH is not in `;` form.
        if (cmd.Pairs.Any(p => p.Name == "PATH" && p.ArrayValue is null && p.Value is not null))
            sb.Append("; ").Append(PsBuild.NormalizePathVariable);
        // `SECONDS=n` restarts the count from n now. Reported at the write: a read only sees a CHANGED value, and
        // `SECONDS=0; ...; SECONDS=0` must restart the count too.
        if (cmd.Pairs.Any(p => p.Name == "SECONDS" && p.ArrayValue is null && p.Value is not null))
            sb.Append("; ").Append(PsBuild.SecondsAssigned);
        // `export X=1` / `export X` / `local -x X`: the names get the export attribute (a child process sees exported
        // variables only); `export -n X` / `typeset +x X` take it away. After the assignment, and after a local's frame.
        int exportAttr = cmd.ExportAttr != 0 ? cmd.ExportAttr : cmd.IsExport && !cmd.IsLocal ? 1 : 0;
        if (exportAttr != 0)
        {
            var exportNames = cmd.Pairs.Where(p => p.ArrayValue is null && !p.Name.Contains('[') && IsValidVarName(p.Name))
                .Select(p => ResolveNameref(p.Name)).Distinct().ToList();
            if (exportNames.Count > 0)
                sb.Append("; ").Append(exportAttr > 0 ? PsBuild.MarkExported(exportNames) : PsBuild.MarkUnexported(exportNames));
        }
        // `declare -r a=(x y)` / `readonly a=(...)`: the array is read-only too (`${a@a}` says `ar`).
        // Every name of the list is read-only, scalars and bare names too (`readonly a=(1 2) no_value c=3`).
        if (cmd.IsReadonly)
            foreach (var pair in cmd.Pairs)
            {
                string roPair = pair.Name.Contains('[') ? pair.Name[..pair.Name.IndexOf('[')] : pair.Name;
                // `local -r x=1`: writes are refused statically in its function; the run-time mark (declare -p: `-r`) is the
                // local's, so its frame takes it back at the return. REGRESSION: a local scalar was never marked, and a local
                // array's mark outlived the function.
                if (cmd.IsLocal && _functionDepth > 0)
                    sb.Append("; [PsBash.Cmdlets.VarFrameStack]::LocalAttributes(").Append(PsBuild.SingleQuote(roPair)).Append(")");
                else if (cmd.IsLocal) continue;
                sb.Append("; [PsBash.Cmdlets.BashShellState]::MarkReadonly(").Append(PsBuild.SingleQuote(roPair)).Append(")");
                if (!cmd.IsLocal) _readonlyVars?.Add(roPair);
                if (!cmd.IsLocal && _functionDepth > 0) _runtimeReadonly = true;
            }
        if (badSubscript) sb.Append("; ").Append(PsBuild.SetStatus(1));
        return sb.ToString();
    }

    // Env-var prefix (`VAR=val cmd`) must wrap the ENTIRE command — including
    // the mapped (Invoke-Bash*), heredoc, and special-form paths, all of which
    // return early below. The save/set/restore block further down only wraps
    // the general fallback, so `IFS=, read ...`, `X=1 cat <<< ...`, and any
    // `VAR=val <mapped-command>` silently DROPPED the assignment. Strip the
    // pairs, re-emit the bare command through every path, then wrap once.
    private static bool TryEmitEnvPairsWrap(Command.Simple cmd, out string result)
    {
        if (cmd.EnvPairs.IsEmpty)
        {
            result = "";
            return false;
        }

        // `a[1]=v cmd`: an element is not an environment binding (it cannot be exported), so it is not wrapped around the command.
        if (cmd.EnvPairs.Any(p => p.Name.Contains('[')))
        {
            var kept = cmd.EnvPairs.RemoveAll(p => p.Name.Contains('['));
            result = EmitSimple(cmd with { EnvPairs = kept });
            return true;
        }

        // `readonly r=1; r=3 cmd`: bash reports the binding and runs the command without it (its status is the command's;
        // the line goes on). REGRESSION: nothing was reported.
        if (!cmd.Words.IsDefaultOrEmpty && _readonlyVars is { Count: > 0 } && cmd.EnvPairs.Any(p => _readonlyVars.Contains(p.Name)))
        {
            var refused = cmd.EnvPairs.Where(p => _readonlyVars.Contains(p.Name)).ToList();
            var sbRo = new StringBuilder();
            foreach (var pair in refused)
                sbRo.Append(PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"{pair.Name}: readonly variable"))).Append("; ");
            result = sbRo.Append(EmitSimple(cmd with { EnvPairs = cmd.EnvPairs.RemoveAll(p => refused.Contains(p)) })).ToString();
            return true;
        }

        // `x=v <<EOF`: with no command word the assignments are the shell's own (they persist) and nothing reads the
        // here-document, exactly as without it.
        if (cmd.Words.IsEmpty && !cmd.HereDocs.IsDefaultOrEmpty && cmd.HereDocs.All(h => h.Fd < 3))
        {
            result = EmitShAssignment(new Command.ShAssignment(
                cmd.EnvPairs.Select(p => new Assignment(p.Name, AssignOp.Equal, p.Value)).ToImmutableArray()));
            return true;
        }

        // `v=t readonly v` / `v=t export v`: a declaration that names its own prefix keeps the binding's value (bash 5.2).
        if (cmd.Words.Length > 1 && GetLiteralValue(cmd.Words[0]) is "readonly" or "export")
        {
            var named = cmd.EnvPairs.Where(p => cmd.Words.Skip(1).Any(w => GetLiteralValue(w) == p.Name)).ToImmutableArray();
            if (!named.IsEmpty)
            {
                // Written as the binding itself would be (no readonly check: the declaration that follows may already
                // be recorded, when the POSIX form of this command was emitted first).
                result = string.Concat(named.Select(p => $"$env:{p.Name} = {EmitAssignmentValue(p.Value)}; "))
                    + EmitSimple(cmd with { EnvPairs = cmd.EnvPairs.RemoveAll(p => named.Contains(p)) });
                return true;
            }
        }

        var bare = cmd with { EnvPairs = ImmutableArray<EnvPair>.Empty };
        // In a stdin scope the bare command is fed as any reader is: the save/restore around it is a statement list, which
        // EmitSimpleFed leaves alone. REGRESSION: `echo q | { X=1 cat; }` printed nothing.
        result = WrapEnvPairs(cmd.EnvPairs, WithEnvShadow(cmd.EnvPairs, () => EmitSimpleFed(bare)), TempFrameKind(cmd));
        // `foo=bar $unset`: a command word that expands to NOTHING leaves no command, so the assignment persists
        // (only a command that actually runs gets the temporary binding).
        if (cmd.Words.Length > 0 && IsPureUnquotedVarWord(cmd.Words[0]))
        {
            string nameWords = EmitUnquotedSplitWordArray(cmd.Words[0]);
            string assignOnly = EmitShAssignment(new Command.ShAssignment(
                cmd.EnvPairs.Select(p => new Assignment(p.Name, AssignOp.Equal, p.Value)).ToImmutableArray()));
            result = $"if (@({nameWords}).Count -eq 0) {{ {assignOnly} }} else {{ {result} }}";
        }
        return true;
    }

    /// <summary>
    /// The POSIX-mode prefix assignment (<c>set -o posix; v=t :</c>): the assignments are made first and stay, but while
    /// <paramref name="inner"/> runs each is still a temp binding frame (VarFrameStack), so <c>v=t unset v</c> and
    /// <c>v=t eval 'unset v'</c> take the frame and reveal the value under it, as in bash. Every prefix assignment that
    /// persists goes through here; a plain assignment in its place loses the hidden value.
    /// </summary>
    private static string EmitPersistentPrefix(ImmutableArray<EnvPair> pairs, Func<string> inner)
    {
        var sb = new StringBuilder();
        foreach (var p in pairs)
            if (!p.Name.Contains('[')) sb.Append(PsBuild.BindSameScope(p.Name)).Append("; ");
        sb.Append(EmitShAssignment(new Command.ShAssignment([.. pairs.Select(p => new Assignment(p.Name, AssignOp.Equal, p.Value))])));
        // The assignment is emitted before the command: `v=t readonly v` marks v readonly, and an assignment emitted
        // after it would be reported as a write to a readonly variable.
        sb.Append("; try { ").Append(inner()).Append(" } finally { ");
        foreach (var p in pairs)
            if (!p.Name.Contains('[')) sb.Append(PsBuild.PersistSameScope(p.Name)).Append("; ");
        return sb.Append('}').ToString();
    }

    /// <summary>
    /// <c>v=t f</c> with f a function of this unit: the binding is f's context; <c>v=t eval ...</c> / <c>source</c> /
    /// <c>.</c>: the current one's. Other commands cannot reach <c>local</c>/<c>unset</c> under the binding, so no
    /// frame (a function only a run-time <c>source</c> defines is not known here: no frame either).
    /// </summary>
    private static bool? TempFrameKind(Command.Simple cmd)
    {
        if (cmd.Words.IsEmpty || TryGetStaticArgValue(cmd.Words[0]) is not { } name) return null;
        if (name is "eval" or "source" or ".") return false;
        return _unitFunctions?.Contains(name) == true ? true : null;
    }

    /// <summary>
    /// Wrap an already-emitted command in the <c>VAR=val cmd</c> env-prefix
    /// save/set/restore so the assignment applies for the duration of the command
    /// and is then restored (no leak), regardless of which emission path produced
    /// <paramref name="inner"/>.
    /// </summary>
    /// <param name="pairs">The <c>VAR=val</c> bindings in front of the command.</param>
    /// <param name="inner">The command, already emitted.</param>
    /// <param name="functionCall">
    /// The temp bindings' variable-context frames (VarFrameStack): true for a call of a shell function (the binding
    /// belongs to the called function), false for eval/source/. (it belongs to the current one), null for none.
    /// </param>
    private static string WrapEnvPairs(ImmutableArray<EnvPair> pairs, string inner, bool? functionCall = null)
    {
        // Every value is evaluated against the PRE-assignment environment (`a=1 b=$a cmd` gives b the old a).
        var values = WithEnvShadow(pairs, () => pairs.Select(p => EmitAssignmentValue(p.Value)).ToArray());
        var sb = new StringBuilder();
        // eval/source/. run in this PowerShell scope, where a binding inside them (`v=1 eval 'v=2 eval ...'`) would
        // overwrite `$__saved_v`: their saved values live on the runtime's binding stack instead.
        bool sameScope = functionCall == false;
        foreach (var p in pairs)
            sb.Append(sameScope ? PsBuild.BindSameScope(p.Name) : $"$__saved_{p.Name} = $env:{p.Name}").Append("; ");
        // A word that read a prefixed name (emitted as the shadow) needs the old value parked first.
        var parked = new List<string>();
        foreach (var p in pairs)
        {
            var shadow = EnvShadowPrefix + p.Name;
            if (!inner.Contains(shadow, StringComparison.Ordinal)
                && !values.Any(v => v.Contains(shadow, StringComparison.Ordinal)))
                continue;
            // IFS through the store: an empty IFS is set, not unset (a `$env:` write of '' removes the variable).
            sb.Append(p.Name == "IFS" ? PsBuild.ParkShellVariable(shadow, p.Name) : $"$env:{shadow} = $env:{p.Name}").Append("; ");
            parked.Add(shadow);
        }
        // The binding is exported for the command, whatever the name's attribute was.
        sb.Append(PsBuild.TempExportBegin(pairs.Select(p => p.Name))).Append("; ");
        sb.Append("try { ");
        for (int i = 0; i < pairs.Length; i++)
            sb.Append($"$env:{pairs[i].Name} = {values[i]}; ");
        if (pairs.Any(p => p.Name == "PATH"))
            sb.Append(PsBuild.NormalizePathVariable).Append("; ");
        if (functionCall == true)
            foreach (var p in pairs)
                sb.Append(PsBuild.PushTempFrame(p.Name)).Append("; ");
        sb.Append(inner);
        sb.Append(" } finally { ");
        sb.Append(PsBuild.TempExportEnd).Append("; ");
        // A binding whose frame `unset` took is not put back (bash: later writes went to the outer variable).
        foreach (var p in pairs)
            sb.Append(sameScope ? PsBuild.UnbindSameScope(p.Name)
                : functionCall == true ? PsBuild.RestoreTempBinding(p.Name)
                : $"$env:{p.Name} = $__saved_{p.Name}").Append("; ");
        foreach (var shadow in parked)
            sb.Append($"$env:{shadow} = $null; ");
        sb.Append('}');
        return sb.ToString();
    }
    private static string EmitAssignmentValue(CompoundWord? value)
    {
        if (value is null)
            return "\"\"";

        // Brace expansion does not happen on the right of an assignment: `v={X,Y}` stores the text `{X,Y}`.
        if (value.Parts.Any(p => p is WordPart.BracedTuple or WordPart.BracedRange))
            value = new CompoundWord(value.Parts.Select(p => p switch
            {
                WordPart.BracedTuple t => (WordPart)new WordPart.Literal("{" + string.Join(",", t.Items) + "}"),
                WordPart.BracedRange r => new WordPart.Literal("{" + r.Start.ToString().PadLeft(r.ZeroPad, '0') + ".." + r.End.ToString().PadLeft(r.ZeroPad, '0')
                    + (r.Step != 0 ? ".." + r.Step : "") + "}"),
                _ => p,
            }).ToImmutableArray());

        // If the value is a single double-quoted part, emit it directly (already has quotes).
        if (value.Parts.Length == 1 && value.Parts[0] is WordPart.DoubleQuoted)
            return EmitWordPart(value.Parts[0]);

        // If the value is a single single-quoted part, emit it directly.
        if (value.Parts.Length == 1 && value.Parts[0] is WordPart.SingleQuoted)
            return EmitWordPart(value.Parts[0]);

        // A command substitution anywhere in the value (`y=$(cmd)`, `y=a"$(cmd)"`): one join
        // expression, never `$( )` text inside the flattened "…" (see TryEmitJoinedWord).
        if (TryEmitJoinedValue(value.Parts, out var joined))
            return joined;

        // Multi-part value: flatten into one PS double-quoted string.
        // EmitWord wraps each DoubleQuoted part in its own "...", which produces
        // ""segment1":"segment2"" when combined — invalid PowerShell.
        // Instead open one outer double-quote and inline the content of each part.
        return FlattenPartsToDoubleQuotedString(value.Parts);
    }

    /// <summary>
    /// <c>VAR=v</c> prefix on a pipe-target stage. The save/set/restore block is a statement list, so it
    /// needs a script block to sit in a pipeline — and a script block does not hand the stage's pipeline
    /// input to the command inside, so the input is forwarded explicitly (<c>$input | stage</c>). The
    /// assignment is visible to that stage only and restored afterwards (no leak).
    /// </summary>
    private static string WrapEnvPairsForPipeStage(ImmutableArray<EnvPair> pairs, string stage)
        => "& { " + WrapEnvPairs(pairs, PsBuild.ForwardStageInput(stage)) + " }";
}
