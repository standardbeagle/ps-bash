namespace PsBash.Core.Parser;

// The PowerShell text of one shell variable: read, assigned, exported, readonly, integer, local to a call, bound for one
// command, or reached through a name reference; and the positional and special parameters. Arrays: PsBuild.Arrays.cs.
public static partial class PsBuild
{
    /// <summary>Follows every bash write to PATH: on Windows the <c>:</c> separators a script wrote become <c>;</c>.</summary>
    public const string NormalizePathVariable = "[PsBash.Cmdlets.BashRuntime]::NormalizePathVariable()";

    /// <summary><c>$SECONDS</c> (<c>BashRuntime.Seconds</c>): since the shell started, or the last assignment.</summary>
    public const string SecondsRead = "$([PsBash.Cmdlets.BashRuntime]::Seconds($ExecutionContext.SessionState))";

    /// <summary>Emitted after a write to SECONDS: the count restarts from the value assigned (<c>BashRuntime.SecondsAssigned</c>).</summary>
    public const string SecondsAssigned = "[PsBash.Cmdlets.BashRuntime]::SecondsAssigned($ExecutionContext.SessionState)";

    // ─────────────────── the export attribute (PsBash.Core.ShellExports, via BashVariableStore) ───────────────────
    // Every scalar variable is `$env:NAME`, exported or not; these calls are what makes one exported. The only
    // text the emitter writes for the attribute (guard: ChildEnvironmentGuardTests).

    private static string NameList(IEnumerable<string> names) => string.Join(", ", names.Select(SingleQuote));

    /// <summary><c>export NAME...</c> / <c>declare -x NAME...</c>: the names get the export attribute.</summary>
    public static string MarkExported(IEnumerable<string> names)
        => "[PsBash.Cmdlets.BashVariableStore]::Export(" + NameList(names) + ")";

    /// <summary><see cref="MarkExported"/> for a name known only at run time (<paramref name="nameExpression"/> is PowerShell).</summary>
    public static string MarkExportedAtRunTime(string nameExpression)
        => "[PsBash.Cmdlets.BashVariableStore]::Export(" + nameExpression + ")";

    /// <summary><c>export -n NAME...</c> / <c>declare +x NAME...</c>: the names lose the export attribute.</summary>
    public static string MarkUnexported(IEnumerable<string> names)
        => "[PsBash.Cmdlets.BashVariableStore]::Unexport(" + NameList(names) + ")";

    /// <summary><c>set -a</c> / <c>set +a</c>.</summary>
    public static string SetAllExport(bool on)
        => "[PsBash.Cmdlets.BashVariableStore]::SetAllExport(" + (on ? "$true" : "$false") + ")";

    /// <summary>
    /// <c>NAME=v cmd</c>: the names are exported for the command. Goes BEFORE the binding's <c>try</c>; its
    /// <c>finally</c> starts with <see cref="TempExportEnd"/>.
    /// </summary>
    public static string TempExportBegin(IEnumerable<string> names)
        => "[PsBash.Cmdlets.BashVariableStore]::TempExport(" + NameList(names) + ")";

    /// <summary>Ends <see cref="TempExportBegin"/>: each name has the attribute it had before the command.</summary>
    public const string TempExportEnd = "[PsBash.Cmdlets.BashVariableStore]::EndTempExport()";

    /// <summary>
    /// One value under the integer attribute, as a WORD (a failed expression drops the line, as in bash). Under
    /// <paramref name="nounset"/> an unbound name ends the command (<see cref="ArithNounsetGuard"/>; bash 5.2: a script exits 1).
    /// </summary>
    public static string IntegerValue(string valueExpr, bool nounset)
        => "[string]" + (nounset ? ArithNounsetGuard("Invoke-BashArith ([string](" + valueExpr + "))")
                                 : "$(Invoke-BashArith ([string](" + valueExpr + ")))");

    /// <summary>
    /// A scalar's value under the integer attribute (<c>declare -i n; n=x+1</c>): <c>Invoke-BashArith ARGUMENT</c> as a
    /// value, not a word (a failed expression sets status 1 and the line goes on). Under <paramref name="nounset"/> an
    /// unbound name ends the command (<see cref="ArithNounsetGuard"/>). REGRESSION: it printed the error and went on.
    /// </summary>
    public static string IntegerScalar(string argument, bool nounset)
        => nounset ? "[string]" + ArithNounsetGuard("Invoke-BashArith " + argument, word: false)
                   : "[string](Invoke-BashArith " + argument + ")";

    /// <summary>
    /// A refused assignment (<c>r=2</c> with r read-only, <c>a[]=1</c>, a write through a circular nameref):
    /// <c>NAME: line N: MESSAGE</c>, status 1, then the rest of the input line is dropped. Inside a line scope the discard
    /// error ends the line, a loop or the functions it called included (<c>g() { readonly y=1; y=2; echo no; }; g; echo no</c>);
    /// outside one the line mark skips the commands after it on its line. Unlike <see cref="UsageDiscard"/>, <c>bash -c</c>
    /// goes on with its next line. Under <c>set -e</c>, or in a non-interactive posix-mode shell, the shell ends with 1
    /// instead, even in an errexit-exempt context (<c>r=2 || echo</c>; <c>BashParamErrorException.AssignmentEnd</c>). REGRESSION: in a function the refusal only set
    /// the status, and the function and its caller's line went on; under set -e the script went on to its next line.
    /// </summary>
    public static string AssignmentError(string message) =>
        ShellDiagnosticLine(SingleQuote(message)) + "; " + SetStatus(1) + "; " + AssignmentDiscardMark;

    /// <summary>The discard step of <see cref="AssignmentError"/> (and the run-time readonly guard); <see cref="CanDiscardLine"/> recognises it.</summary>
    internal const string AssignmentDiscardMark =
        "if ($global:__BashErrexit -or (" + PosixOn + " -and -not [PsBash.Cmdlets.InvokeBashShoptCommand]::InteractiveShell)) { throw [PsBash.Cmdlets.BashParamErrorException]::AssignmentEnd() }; "
        + "if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard('', 'assignment error') }; $global:__BashFailGlob = $true";
    /// <summary>
    /// <c>readonly NAME=VALUE</c>: <paramref name="declaration"/> (mark and assign) unless NAME is read-only already, which
    /// bash refuses with <c>NAME: readonly variable</c> and status 1 (<see cref="ReadonlyGuardStatus"/>). Decided at run
    /// time: a name made read-only on one branch only, or in another unit, is known only then.
    /// </summary>
    public static string ReadonlyValueGuard(string name, string declaration) =>
        "if ([PsBash.Cmdlets.BashShellState]::FirstReadonly(" + SingleQuote(name) + ")) { "
        + ShellDiagnosticLine(SingleQuote(name + ": readonly variable")) + "; $__psbash_rb = 1 } else { " + declaration + " }";

    /// <summary>Starts a <c>readonly</c> command with a <see cref="ReadonlyValueGuard"/>: no name refused yet.</summary>
    public const string ReadonlyGuardStart = "$__psbash_rb = 0; ";

    /// <summary>The status of a <c>readonly</c> command with a <see cref="ReadonlyValueGuard"/>: 1 when a name was refused.</summary>
    public static string ReadonlyGuardStatus(bool refusedStatically) =>
        refusedStatically ? SetStatus(1) : "$global:LASTEXITCODE = $__psbash_rb";

    /// <summary>
    /// A plain assignment to <paramref name="names"/> in a script that made names read-only at run time
    /// (<c>readonly $names</c>, <c>readonly</c> in a function): when one of them is read-only now, report
    /// <c>NAME: readonly variable</c> and set status 1 instead of assigning.
    /// </summary>
    public static string RuntimeReadonlyGuard(IEnumerable<string> names, string assignment) =>
        "if ($__psbRo = [PsBash.Cmdlets.BashShellState]::FirstReadonly(" + string.Join(", ", names.Select(SingleQuote))
        + ")) { Write-Error -Message (" + DiagnosticPrefix + " + $__psbRo + ': readonly variable') -ErrorAction Continue; $global:LASTEXITCODE = 1; "
        + AssignmentDiscardMark + " } else { "
        + assignment + " }";

    /// <summary>
    /// <c>local</c> with no operand: bash's error outside a function (status 1), else status 0. Decided at run time, so a
    /// run-time <c>local</c> (<see cref="BuiltinAsSourceScript"/>) sees the caller's function. (bash also lists the
    /// function's locals: the emitter does that only for locals it sees declared, PsEmitter.EmitLocalListing.)
    /// </summary>
    public static string BareLocal => LocalInFunction(SetStatus(0));

    /// <summary>
    /// After a declaration builtin whose value ran a command substitution (<c>local x=$(exit 3)</c>,
    /// <c>export e=$(false)</c>): its status is the builtin's 0, not the substitution's. <c>local</c> outside a function
    /// keeps the 1 of its refusal (<see cref="LocalInFunction"/>).
    /// </summary>
    public static string DeclarationSucceeded(bool local) =>
        local ? "if ([PsBash.Cmdlets.VarFrameStack]::Current.Depth -ne 0) { " + SetStatus(0) + " }" : SetStatus(0);

    /// <summary>
    /// <paramref name="inFunction"/> when a function is running, else bash's <c>local: can only be used in a function</c>
    /// (status 1), which bash reports before it looks at any option or operand (<c>local -Q</c> at the top level).
    /// </summary>
    public static string LocalInFunction(string inFunction) =>
        "if ([PsBash.Cmdlets.VarFrameStack]::Current.Depth -eq 0) { " + ShellDiagnosticLine("'local: can only be used in a function'")
        + "; " + SetStatus(1) + " } else { " + inFunction + " }";

    /// <summary>
    /// Parks a shell variable's value under <paramref name="parkName"/> through the variable store, which keeps a set but
    /// empty value apart from an unset one (a <c>$env:</c> write of '' removes the variable). For <c>IFS=: cmd $x</c>: the
    /// words read the IFS from before the binding. One store call (<c>Copy</c>): a value read in script and passed back
    /// to <c>Set</c> turns unset (null) into '' at the string parameter, so an unset IFS parked as an empty one.
    /// </summary>
    public static string ParkShellVariable(string parkName, string name) =>
        "[PsBash.Cmdlets.BashVariableStore]::Copy(" + SingleQuote(name) + ", " + SingleQuote(parkName) + ")";

    /// <summary>The reverse of <see cref="ParkShellVariable"/>: <paramref name="name"/> becomes the value parked under
    /// <paramref name="parkName"/> (unset when it was unset). A substitution inside <c>VAR=v cmd</c> starts with the
    /// values from before the binding (<c>PsEmitter.SubstitutionBody</c>).</summary>
    public static string UnparkShellVariable(string name, string parkName) =>
        "[PsBash.Cmdlets.BashVariableStore]::Copy(" + SingleQuote(parkName) + ", " + SingleQuote(name) + ")";

    /// <summary>
    /// Move each <c>$__lsd_NAME</c> slot (a <c>local</c>'s parked caller value) parked in this scope up to the nearest bash
    /// function's scope (the one holding <c>$__bp</c>, <see cref="FunctionPrologue"/>), whose end restores it. Run where a
    /// <c>local</c> may have run in a scope of its own: <c>h() { c=local; $c v=7; }</c> leaked v past h.
    /// </summary>
    public const string PublishParkedLocals =
        "foreach ($__psbash_lsd in @(Get-Variable -Name '__lsd_*' -Scope 0 -ErrorAction Ignore)) { "
        + "for ($__psbash_s = 0; $__psbash_s -lt 64; $__psbash_s++) { "
        + "try { $__psbash_fn = Get-Variable -Name __bp -Scope $__psbash_s -ErrorAction Ignore } catch { break }; if ($null -eq $__psbash_fn) { continue }; "
        + "if ($__psbash_s -gt 0 -and $null -eq (Get-Variable -Name $__psbash_lsd.Name -Scope $__psbash_s -ValueOnly -ErrorAction Ignore)) { "
        + "Set-Variable -Name $__psbash_lsd.Name -Value $__psbash_lsd.Value -Scope $__psbash_s }; break } }";

    // ─────────────────── bash variable contexts (PsBash.Cmdlets.VarFrameStack) ───────────────────

    /// <summary>
    /// <c>local -A m</c> / <c>local -a q</c> with no value: a new local of that kind in this call's scope (an empty
    /// <c>BashAssoc</c> / array), unless this call already holds <paramref name="name"/> as that kind (bash keeps a
    /// redeclared local's elements). Held as the other kind: bash's <c>local: q: cannot convert associative to indexed
    /// array</c>, status 1, the local unchanged; else status 0. A caller's variable of either kind is shadowed, not converted.
    /// <paramref name="builtin"/> is the word as invoked (<c>local</c>, or <c>declare</c> in a function).
    /// </summary>
    public static string DeclareLocalArray(string builtin, string name, bool assoc)
    {
        string held = "$__psbLk.Value";
        string other = "[PsBash.Cmdlets.BashAssoc]::" + (assoc ? "IsIndexedValue(" : "IsAssocValue(") + held + ")";
        string same = assoc ? "[PsBash.Cmdlets.BashAssoc]::IsAssocValue(" + held + ")" : "(" + held + " -is [System.Collections.IList])";
        return "$__psbLk = Get-Variable -Name " + SingleQuote(name) + " -Scope 0 -ErrorAction Ignore; "
            + "if ($null -eq $__psbLk) { [PsBash.Cmdlets.VarFrameStack]::LocalAttributes(" + SingleQuote(name) + ") }; "
            + "if ($null -ne $__psbLk -and " + other + ") { "
            + ShellDiagnosticLine(SingleQuote(builtin + ": " + name + ": cannot convert "
                + (assoc ? "indexed to associative" : "associative to indexed") + " array"))
            + "; $global:LASTEXITCODE = 1 } else { if ($null -eq $__psbLk -or -not " + same + ") { $" + name + " = "
            // Declared, not yet assigned: `declare -p` shows `declare -A m` (no `=()`), as for a top-level `declare -A m`.
            + (assoc ? "[PsBash.Cmdlets.BashAssoc]::Unset()" : "@(); [PsBash.Cmdlets.BashShellState]::MarkAttribute(" + SingleQuote(name) + ", '~')")
            + " }; $global:LASTEXITCODE = 0 }";
    }

    /// <summary>Text of every <see cref="DeclareLocalArray"/>, which sets the status itself on each path.</summary>
    public const string DeclareLocalArrayMark = "$__psbLk = Get-Variable -Name ";

    /// <summary>
    /// <c>local name</c>: records the local's frame and yields the value a <c>local</c> without an initializer leaves
    /// ($null = unset). Called with the name's current value, so it must run before any assignment.
    /// </summary>
    public static string DeclareLocal(string name)
        => "[PsBash.Cmdlets.VarFrameStack]::DeclareLocal(" + SingleQuote(name) + ", $env:" + name + ")";

    /// <summary>
    /// The run-time <c>local NAME</c> (a shell-variable local, and every local of text whose function is unknown when it is
    /// emitted: eval text, a sourced file, <c>local "$1"</c>): park the caller's value in this call's <c>$__lsd_NAME</c>
    /// once (the function's finally puts it back, PsEmitter.EmitFunction), then take the frame (<see cref="DeclareLocal"/>).
    /// With <paramref name="keepsValue"/> an initializer follows and assigns (it may still read the caller's value);
    /// without, the name takes the value a bare <c>local</c> leaves. <paramref name="inWrittenFunction"/>: see
    /// <see cref="NotParked"/>. One source for <c>local</c> and <see cref="LocalWhenInFunction"/>.
    /// </summary>
    public static string RunTimeLocal(string name, bool keepsValue, bool inWrittenFunction) =>
        "if (" + NotParked(name, inWrittenFunction) + ") { $__lsd_" + name + " = @{ v = $env:" + name + " } }; "
        + (keepsValue ? "[void]" + DeclareLocal(name) : "$env:" + name + " = " + DeclareLocal(name));

    /// <summary>
    /// A scalar <c>local NAME</c> where NAME may be an array of a caller or of the shell: this call's own array variable, empty,
    /// unless it has one already (<c>local -a a=(1); local a</c> keeps it). Reads then no longer see the outer array and a
    /// write finds this one (<see cref="ArraySlot"/>). REGRESSION: <c>declare -A w=([k]=v); f() { local w; w=(a b); }</c>
    /// asked the shell's w for the kind and stored the pair a -> b.
    /// </summary>
    public static string OwnArrayVariable(string name) =>
        "if ($null -eq (Get-Variable -Name " + SingleQuote(name) + " -Scope 0 -ErrorAction Ignore)) { $" + name + " = $null }";

    /// <summary>
    /// "This call has not parked NAME yet". A written function sets its <c>$__lsd_NAME</c> to $null on entry, so the plain
    /// read sees its own slot. Text built at run time has no such entry: PowerShell's dynamic scope would show it the
    /// CALLING function's slot, so it looks in its own scope only. REGRESSION: <c>d3(){ declare "$1"; d4 "$2"; }; d4(){
    /// declare "$1"; }</c> took d3's slot as d4's own, so d4's declaration wrote d3's local (bash: each its own).
    /// </summary>
    public static string NotParked(string name, bool inWrittenFunction) =>
        inWrittenFunction ? "$null -eq $__lsd_" + name
            : "$null -eq (Get-Variable -Name '__lsd_" + name + "' -Scope 0 -ValueOnly -ErrorAction Ignore)";

    /// <summary>
    /// <c>declare</c>/<c>typeset</c> (no <c>-g</c>) in text that cannot know whether a function runs it: while one runs,
    /// NAME becomes its local (<see cref="RunTimeLocal"/>, the run-time <c>local</c>'s own frame); at the top level the
    /// declaration that follows is global. Emitted before the declaration's write.
    /// </summary>
    public static string LocalWhenInFunction(string name, bool keepsValue) =>
        InFunctionAtRunTime + RunTimeLocal(name, keepsValue, inWrittenFunction: false) + " }";

    /// <summary>
    /// A declaration in text that cannot know whether a function runs it, whose two forms differ in more than a frame:
    /// <paramref name="inFunction"/> while one runs (<c>local -a a=(1 2)</c>, <c>declare -A m</c>: the function's own
    /// array, PsBuild.DeclareLocalArray), else <paramref name="atTop"/> (the shell's global).
    /// </summary>
    public static string WhenInFunction(string inFunction, string atTop) =>
        InFunctionAtRunTime + inFunction + " } else { " + atTop + " }";

    /// <summary>The opening of a block that runs only while a bash function runs (<see cref="LocalWhenInFunction"/>).</summary>
    private const string InFunctionAtRunTime = "if ([PsBash.Cmdlets.VarFrameStack]::Current.Depth -gt 0) { ";

    /// <summary>
    /// A function call's temp binding frame (<c>name=v f</c>, owned by the called function), pushed once the binding is
    /// in force; the value it hides is the <c>$__saved_name</c> the binding restores.
    /// </summary>
    public static string PushTempFrame(string name)
        => "$__ptf_" + name + " = [PsBash.Cmdlets.VarFrameStack]::Temp(" + SingleQuote(name) + ", $__saved_" + name + ", $true)";

    /// <summary>
    /// <c>name=v eval ...</c> / <c>source</c> / <c>.</c>: saves name's value on the runtime's binding stack (these run in
    /// this PowerShell scope, where a nested binding would overwrite a <c>$__saved_name</c>) and pushes its frame.
    /// </summary>
    public static string BindSameScope(string name)
        => "[PsBash.Cmdlets.VarFrameStack]::BindSameScope(" + SingleQuote(name) + ", $env:" + name + ")";

    /// <summary>Ends <see cref="BindSameScope"/>: restores name's saved value, unless <c>unset</c> took the binding's frame.</summary>
    public static string UnbindSameScope(string name)
        => "$env:" + name + " = [PsBash.Cmdlets.VarFrameStack]::UnbindSameScope(" + SingleQuote(name) + ", $env:" + name + ")";

    /// <summary>
    /// Ends <see cref="BindSameScope"/> in POSIX mode, before a special builtin: the name keeps the value it has now
    /// (<c>set -o posix; v=t :</c> leaves v=t), unless <c>unset</c> took the binding's frame during the builtin.
    /// </summary>
    public static string PersistSameScope(string name)
        => "[PsBash.Cmdlets.VarFrameStack]::PersistSameScope(" + SingleQuote(name) + ")";

    /// <summary>
    /// Ends <see cref="PushTempFrame"/>: restores <c>$__saved_name</c>, unless <c>unset</c> took the frame (then later
    /// writes went to the outer variable and stay: <c>v=t f</c>, f: <c>unset v; v=new</c> leaves new).
    /// </summary>
    public static string RestoreTempBinding(string name)
        => "$env:" + name + " = [PsBash.Cmdlets.VarFrameStack]::EndTemp(" + SingleQuote(name) + ", $__ptf_" + name
           + ", $__saved_" + name + ", $env:" + name + ")";

    /// <summary>
    /// A function's local <c>name</c> ends (its <c>$__lsd_name</c> holds the caller's value): restored unless a helper
    /// unset the local (<c>unlocal v; v=new</c> leaves new).
    /// </summary>
    public static string RestoreLocal(string name)
        => "$env:" + name + " = [PsBash.Cmdlets.VarFrameStack]::LeaveLocal(" + SingleQuote(name) + ", $__lsd_" + name + ".v, $env:" + name + ")";

    /// <summary>
    /// A loop binds its variable for one pass: the shell variable (its one storage, environment-model.md section 8),
    /// set to <paramref name="valueExpr"/> as a string. Through .NET directly: a fifth of the cost of a
    /// <c>$env:name =</c> provider write, which a loop pays on every pass. Through the store, never
    /// <c>System.Environment</c>: in a background job the store is the job's own (background-jobs.md section 3).
    /// </summary>
    public static string SetShellScalar(string name, string valueExpr)
        => "[PsBash.Cmdlets.BashVariableStore]::Set(" + SingleQuote(name) + ", [string](" + valueExpr + "))";

    /// <summary>
    /// <c>name=value</c> / <c>name+=value</c> (<paramref name="append"/>) whose attributes may have been set by text built at
    /// run time (<c>declare "$1"</c>, <c>eval "$c"</c>, <c>$d x</c>), which the emitter cannot see: the write consults the
    /// run-time attribute table (<c>BashShellState.AssignScalar</c>: nameref target, <c>-u</c>/<c>-l</c>); for an <c>-i</c>
    /// target the value is evaluated as arithmetic here (the sum, for <c>+=</c>) and stored with <c>AssignEvaluated</c>.
    /// <paramref name="resetStatus"/>: the statement's status is 0 (a plain write; the arithmetic path keeps what the
    /// evaluation left, as a static <c>declare -i</c> write does). Emitted only in a unit that runs such text
    /// (PsEmitter._runTimeAttrs); every other unit keeps the plain write.
    /// </summary>
    public static string AssignAttributed(string name, string valueExpr, bool append, bool resetStatus)
    {
        string quoted = SingleQuote(name);
        string arith = append
            ? "Invoke-BashArith (" + SingleQuote(name + "+(") + " + $__psbAv + ')')"
            : "Invoke-BashArith $__psbAv";
        return "if ([PsBash.Cmdlets.BashShellState]::AssignScalar(" + quoted + ", ($__psbAv = [string](" + valueExpr + ")), "
            + (append ? "$true" : "$false") + ")) { " + (resetStatus ? "$global:LASTEXITCODE = 0" : "") + " } "
            + "else { [PsBash.Cmdlets.BashShellState]::AssignEvaluated(" + quoted + ", [string](" + arith + ")) }";
    }

    /// <summary>
    /// <c>name=value</c> / <c>name+=value</c> where <paramref name="name"/> is a nameref whose target is known only at run
    /// time (declared with no target, or a <c>for</c> variable): <c>BashVariableLookup.AssignThroughNameref</c> names the
    /// target on the first write and writes it after. A value that names no variable is an assignment error
    /// (<c>`5': not a valid identifier</c>, status 1, the rest of the line dropped, as bash does).
    /// </summary>
    public static string AssignThroughNameref(string name, string valueExpr, bool append)
        => "if ($__psbNr = [PsBash.Cmdlets.BashVariableLookup]::AssignThroughNameref($ExecutionContext.SessionState, " + SingleQuote(name)
           + ", [string](" + valueExpr + "), " + (append ? "$true" : "$false") + ")) { "
           + ShellDiagnosticLine("$__psbNr") + "; " + SetStatus(1) + "; "
           // A target `a[1/0]`: bash's subscript expansion error, which also ends `bash -c` (BashArrayElement.FailSubscript).
           + "if ([PsBash.Cmdlets.BashArrayElement]::TakeSubscriptError()) { " + UsageDiscardMark + " }; "
           + AssignmentDiscardMark + " }";

    /// <summary>
    /// Before <c>name=(...)</c> / <c>name+=(...)</c> where <paramref name="name"/> is a nameref the run time resolves: one
    /// with no target yet stops being a nameref, with bash's warning, and the array is its own
    /// (<c>typeset -n ref; ref=(x y); echo $ref</c> warns "ref: removing nameref attribute" and prints x). One with a
    /// target is left alone: the write goes to the target. REGRESSION: the array went nowhere and <c>$ref</c> was empty.
    /// </summary>
    public static string ArrayAssignToNameref(string name)
        => "if ([PsBash.Cmdlets.BashVariableLookup]::DropTargetlessNameref(" + SingleQuote(name) + ")) { "
           + ShellDiagnosticLine(SingleQuote("warning: " + name + ": removing nameref attribute")) + " }";

    /// <summary>
    /// <c>$name</c> where <paramref name="name"/> is a nameref whose target is known only at run time: the target's value.
    /// THE scalar read of such a name: every scalar expansion form (<c>${r:-x}</c>, <c>${#r}</c>, <c>${r#p}</c>,
    /// <c>${r/a/b}</c>, <c>${r^^}</c>, <c>${r@Q}</c>, a slice) applies its operator to this value, and the assigning
    /// (<c>${r:=x}</c>) and error (<c>${r?}</c>) forms recognize it (<see cref="ReadThroughNamerefName"/>). Its array
    /// forms read <c>$name</c>, which follows the reference (<c>BashVariableLookup.ViewNameref</c>).
    /// </summary>
    public static string ReadThroughNameref(string name)
        => ReadThroughNamerefPrefix + SingleQuote(name) + "))";

    private const string ReadThroughNamerefPrefix = "$([PsBash.Cmdlets.BashVariableLookup]::ReadThroughNameref($ExecutionContext.SessionState, ";

    /// <summary>The name a <see cref="ReadThroughNameref"/> expression reads, or null when <paramref name="varRef"/> is none.</summary>
    public static string? ReadThroughNamerefName(string varRef)
    {
        if (!varRef.StartsWith(ReadThroughNamerefPrefix + "'", StringComparison.Ordinal) || !varRef.EndsWith("'))", StringComparison.Ordinal))
            return null;
        string name = varRef[(ReadThroughNamerefPrefix.Length + 1)..^3];
        return name.Length > 0 && name.AsSpan().IndexOfAny('\'', ')') < 0 ? name : null;
    }

    /// <summary>
    /// <c>${name=word}</c> / <c>${name:=word}</c>'s assignment where <paramref name="name"/> is a nameref whose target is
    /// known only at run time: the value goes to the target (or names it, while there is none), and is the expansion.
    /// A target <c>a[1/0]</c> is bash's subscript expansion error, as for <see cref="AssignThroughNameref"/>: the line is
    /// dropped and <c>bash -c</c> ends. REGRESSION: the error mark was never taken here, so it outlived the expansion and a
    /// later, unrelated failure (<c>declare -n q; q=1bad</c>) ended the shell.
    /// </summary>
    public static string AssignDefaultThroughNameref(string name, string valueExpr)
        => "$($__psbV = [string](" + valueExpr + "); if ($__psbNr = [PsBash.Cmdlets.BashVariableLookup]::AssignThroughNameref($ExecutionContext.SessionState, "
           + SingleQuote(name) + ", $__psbV, $false)) { " + ShellDiagnosticLine("$__psbNr") + "; "
           + "if ([PsBash.Cmdlets.BashArrayElement]::TakeSubscriptError()) { " + SetStatus(1) + "; " + UsageDiscardMark + " } }; $__psbV)";

    /// <summary>
    /// <c>${!name}</c> where <paramref name="name"/> is a nameref whose target is known only at run time: the name of the
    /// variable it stands for (bash inverts <c>!</c> for a nameref); one with no target is "invalid indirect expansion".
    /// </summary>
    public static string IndirectThroughNameref(string name)
        => "$(if ($null -ne ($__psbNn = [PsBash.Cmdlets.BashVariableLookup]::NamerefName(" + SingleQuote(name) + "))) { $__psbNn } else { "
           + ExpansionError(SingleQuote(name + ": "), "'invalid indirect expansion'") + " })";

    /// <summary>The name of the variable <paramref name="name"/> stands for at run time (itself when it is no nameref), as a PowerShell expression.</summary>
    public static string NamerefTargetName(string name)
        => "([PsBash.Cmdlets.BashShellState]::ResolveNameref(" + SingleQuote(name) + "))";

    /// <summary>
    /// <c>declare -n name</c> / <c>local -n name</c> with no target: <c>$name</c> follows the reference from here on
    /// (<c>BashVariableLookup.ViewNameref</c>), in the scope of the declaration. Dot-sourced on purpose: a script block
    /// that dot-sources anything is compiled without local slots, and in a block WITH them (a subshell's or function's
    /// body that assigns <c>$name</c>, as <c>r+=(z)</c> does) <c>$name</c> would hold a copy of the view's value taken when it
    /// was made, and an assignment would replace the view instead of writing the target.
    /// </summary>
    public static string ViewNameref(string name)
        => ". { [PsBash.Cmdlets.BashVariableLookup]::ViewNameref($ExecutionContext.SessionState, " + SingleQuote(name) + ") }";

    /// <summary>
    /// <c>declare -n name=$v</c> / <c>local -n name=$1</c> (<paramref name="builtin"/>): a reference to the variable the value
    /// names at run time (<c>BashVariableLookup.DeclareNameref</c>), whose <c>$name</c> follows it (<see cref="ViewNameref"/>,
    /// made first so the block is compiled without local slots). A value that names no variable is bash's diagnostic and
    /// status 1 (a warning and 0 for a function's reference to itself); the command goes on.
    /// </summary>
    public static string DeclareNameref(string builtin, string name, string valueExpr, bool inFunction)
        => ViewNameref(name) + "; if ($__psbNr = [PsBash.Cmdlets.BashVariableLookup]::DeclareNameref($ExecutionContext.SessionState, " + SingleQuote(name)
           + ", [string](" + valueExpr + "), " + (inFunction ? "$true" : "$false") + ")) { "
           + ShellDiagnosticLine(SingleQuote(builtin + ": ") + " + $__psbNr") + "; " + SetStatusTo("($__psbNr -like 'warning:*' ? 0 : 1)")
           + " } else { " + SetStatus(0) + " }";

    /// <summary>
    /// One pass of <c>for name in ...</c> where <paramref name="name"/> is a nameref: the word (<paramref name="valueExpr"/>)
    /// becomes its target. A word that names no variable ends the loop with bash's diagnostic, status 1.
    /// </summary>
    public static string BindLoopNameref(string name, string valueExpr)
        => "if (-not [PsBash.Cmdlets.BashVariableLookup]::BindLoopNameref($ExecutionContext.SessionState, " + SingleQuote(name) + ", [string](" + valueExpr + "))) { "
           + ShellDiagnosticLine("('`' + " + valueExpr + " + ''': not a valid identifier')") + "; " + SetStatus(1) + "; break }; ";

    /// <summary><c>typeset +n name</c>: no longer a nameref; the variable takes the reference's target name as its value.</summary>
    public static string ClearNameref(string name)
        => "$env:" + name + " = [PsBash.Cmdlets.BashShellState]::ClearNameref(" + SingleQuote(name) + ", $env:" + name + ")";

    // ───────────────────────── Positional-parameter expansion ──────────────────────────

    /// <summary>
    /// The positional parameters are the shell's own list (<c>$global:BashPositional</c>: set by a function call,
    /// <c>set --</c>, <c>shift</c>, <c>source</c> with arguments), not the script's <c>$args</c>. A <c>$null</c> test, never
    /// truthiness: an EMPTY list is still the shell's. The truthiness test read <c>shift</c>-ed-to-empty as "none" and fell
    /// back to the function's own <c>$args</c>, so <c>while [ "$1" ]; do shift; done</c> in a function never ended and
    /// <c>set --; echo "$1"</c> printed the script's first argument. Every positional site tests through this
    /// (guard <c>PositionalFallbackGuardTests</c>).
    /// </summary>
    public const string PositionalIsShells = "$null -ne $global:BashPositional";

    /// <summary>
    /// The PowerShell subexpression for a bash positional-parameter expansion:
    /// <c>$@</c>/<c>$*</c> (the whole list), <c>$#</c> (the count), or a 1-based
    /// positional index (<c>$1</c>..<c>$9</c>, <c>${10}</c>, …). Every site prefers
    /// <c>$global:BashPositional</c> — set inside function bodies (see
    /// <c>EmitFunction</c> save/restore) and by <c>set --</c> — falling back to the
    /// script's own <c>$args</c> at top level. This is the ONE source for that
    /// preference-fallback shape; it used to be hand-copied at every positional call
    /// site and had to change in lockstep.
    /// </summary>
    /// <param name="sigil"><c>"@"</c>, <c>"*"</c>, <c>"#"</c>, or a base-10 positional index string.</param>
    public static string BuildPositionalExpansion(string sigil) =>
        sigil switch
        {
            "@" or "*" => "$(if (" + PsBuild.PositionalIsShells + ") { $global:BashPositional } else { $args })",
            "#" => "$(if (" + PsBuild.PositionalIsShells + ") { $global:BashPositional.Count } else { $args.Count })",
            _ when PositionalIndex.TryParse(sigil, out int oneBased) =>
                "$(if (" + PsBuild.PositionalIsShells + ") { $global:BashPositional[" + (oneBased - 1) + "] } "
                + "else { $args[" + (oneBased - 1) + "] })",
            _ => throw new System.ArgumentException($"Not a positional sigil: '{sigil}'", nameof(sigil)),
        };

    /// <summary>
    /// PowerShell expression for the separator `"$*"` / `"${a[*]}"` join with: the first character of IFS, a space
    /// when IFS is unset, nothing when it is empty (bash). `local IFS=...` is the shell variable too, as any scalar local.
    /// </summary>
    public const string IfsJoinSeparator =
        "$(& { $__psbash_ifs = $env:IFS; "
        + "if ($null -eq $__psbash_ifs) { ' ' } elseif ($__psbash_ifs.Length -eq 0) { '' } else { [PsBash.Cmdlets.BashWordFields]::FirstIfsCharacter($__psbash_ifs) } })";

    // ───────────────────────────── Special-variable mapping ────────────────────────────

    /// <summary>A bare <c>$PWD</c>: the shell variable, else PowerShell's location.</summary>
    public const string PwdRead = "$(if ($null -ne $env:PWD) { $env:PWD } else { [PsBash.Cmdlets.BashRuntime]::ToShellPath([PsBash.Cmdlets.BashRuntime]::StartFolder($ExecutionContext.SessionState)) })";

    /// <summary><c>$BASHPID</c>. A <c>$( )</c> whose text reads it must take the subshell scope that sets it.</summary>
    /// <summary><c>$$</c>: the shell's pid, a nested shell's own (BashRuntime.ShellPid; PowerShell's <c>$PID</c> is a constant).</summary>
    public const string ShellPidRead = "$([PsBash.Cmdlets.BashRuntime]::ShellPid())";

    public const string BashPidRead = "$([PsBash.Cmdlets.BashRuntime]::BashPid($ExecutionContext.SessionState))";

    /// <summary>The read of <c>$BASH_SUBSHELL</c>: the depth <c>BashShellState.Save</c> counts. A substitution that reads it
    /// gets the subshell scope (PsEmitter.PipelineHead), as one that reads <see cref="BashPidRead"/> does.</summary>
    public const string SubshellDepthRead = "[PsBash.Cmdlets.BashRuntime]::SubshellDepth($ExecutionContext.SessionState)";

    /// <summary>
    /// The single source of truth for how a bash special variable (<c>$?</c>, <c>$$</c>,
    /// <c>$RANDOM</c>, positional params, …) maps to PowerShell. Returns <c>null</c> when
    /// <paramref name="name"/> is not a recognized special variable OR when the braced
    /// (<c>${name}</c>) form of a recognized special variable has no dedicated mapping —
    /// in both cases the caller falls back to its own plain/braced <c>$env:</c> reference.
    /// <para>
    /// <paramref name="braced"/> selects between the plain-<c>$name</c> emission (used for
    /// a bare <c>$name</c> word) and the brace-quoted <c>${name}</c> emission (used inside
    /// double quotes when the following character would otherwise be misparsed, e.g.
    /// <c>"$x:suffix"</c>). A computed variable reads the same in both forms (<c>${RANDOM}</c> once fell through to
    /// <c>${env:RANDOM}</c>, empty). Only <c>BASH_VERSINFO</c> (an array, whose element reads go through
    /// <c>PsEmitter.ShellArrayExpr</c>) and multi-digit positionals have a plain mapping alone.
    /// The variables bash binds at shell start are ordinary variables (<see cref="PsBash.Core.ShellVariables"/>); the
    /// ones mapped here read the variable first and fall back to the start value outside a shell host.
    /// </para>
    /// <para>
    /// <paramref name="inDoubleQuote"/> only affects <c>$0</c>: inside double quotes (or
    /// always, for the braced form) it must be wrapped as <c>$(...)</c> so PowerShell's
    /// string interpolation invokes the property access rather than treating
    /// <c>$MyInvocation.MyCommand.Name</c> literally.
    /// </para>
    /// </summary>

    public static string? TryMapSpecialVar(string name, bool braced, bool inDoubleQuote)
    {
        switch (name)
        {
            case "null":
            case "true":
            case "false":
            case "HOME":
            case "LASTEXITCODE":
                return braced ? "${" + name + "}" : "$" + name;
            case "PWD":
                // The shell variable (`cd` and each invocation write $env:PWD in the shell form C:/x; `PWD=foo` assigns
                // it and does not move the shell: bash prints foo, `pwd` still prints the directory). The current
                // location, in the same shell form, is only the fallback when no PWD was ever set.
                return braced ? null : PwdRead;
            case "?":
                return braced ? "${global:LASTEXITCODE}" : "$global:LASTEXITCODE";
            case "RANDOM":
                return "$(Get-Random -Maximum 32768)";
            case "SRANDOM":
                // 32 random bits from the system generator (bash: getrandom(2)), never repeating a seed.
                return "$([System.BitConverter]::ToUInt32([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(4), 0))";
            case "BASH_SUBSHELL":
                return "$(" + SubshellDepthRead + ")";
            case "LINENO" when TrapLine > 0:
                // The line of the statement being emitted. The lexer writes it in for `$LINENO` / `${LINENO}`; an
                // operator form (`${LINENO+set}`, `${LINENO:-x}`, `${#LINENO}`) reaches here.
                return SingleQuote(TrapLine.ToString(System.Globalization.CultureInfo.InvariantCulture));
            case "*" when inDoubleQuote:
                // "$*" joins the positionals with the first character of IFS (a space by default).
                return "$(@(if (" + PsBuild.PositionalIsShells + ") { $global:BashPositional } else { $args }) -join " + IfsJoinSeparator + ")";
            case "@":
            case "*":
            case "#":
                return BuildPositionalExpansion(name);
            case "0":
                // $0 is the name the launcher was given (`-c CMD NAME`, or the script path as typed;
                // $global:BashPositional0), default `bash`. $MyInvocation.MyCommand.Name was the
                // CALLING function/script's command name: empty at top level, the function's name in
                // a function. Always a $(...) subexpression, so quoted and bare uses share one text.
                return "$(if ($global:BashPositional0) { $global:BashPositional0 } else { 'bash' })";
            case "FUNCNAME":
                // A bare `$FUNCNAME` is element 0 of the call stack: the running function ('' outside one).
                // Outside a function it is unset: empty, or "unbound variable" under `set -u`.
                return "$($__psbash_fn = @(Get-BashFuncNames)[0]; if ($null -eq $__psbash_fn -and $global:__BashNounset) { "
                    + ParamErrorThrowStatements(SingleQuote("FUNCNAME: "), "'unbound variable'") + " }; $__psbash_fn)";
            case "BASH_LINENO":
                // Element 0 of the call-line stack: the line the running function was called from.
                return "$(@(" + BashLineNoArray + ")[0])";
            case "BASH_SOURCE":
                // A bare `$BASH_SOURCE` / `${BASH_SOURCE##*/}` is element 0: the running script file ('' under -c), in a
                // function the file it was defined in. It read the (unset) environment variable of that name.
                return "$(@(" + BashSourceArray + ")[0])";
            case "$":
                return ShellPidRead;
            case "!":
                return braced ? "${global:BashBgLastPid}" : "$global:BashBgLastPid";
            case "-":
                return "$(" + ShellFlagsExpr + ")";
            case "_":
                return braced ? "${global:BashLastArg}" : "$global:BashLastArg";
            case "SECONDS":
                return SecondsRead;
            case "PPID":
                // Bound at shell start (ShellVariables.SeedShellStart); the parent of this process outside a shell host.
                return "$(if ($null -ne $env:PPID) { $env:PPID } else { (Get-Process -Id $PID -ErrorAction SilentlyContinue).Parent.Id })";
            // Variables bash defines about the machine and the shell. Computed on read; an env variable of the
            // same name wins for HOSTNAME and OSTYPE (bash only sets those when the environment lacks them).
            case "UID":
            case "EUID":
                return "$(if ($IsWindows) { [long][System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value.Split('-')[-1] } else { [long](id -u) })";
            case "OSTYPE":
                return "$(if ($null -ne $env:OSTYPE) { $env:OSTYPE } elseif ($IsWindows) { 'msys' } elseif ($IsMacOS) { 'darwin' } else { 'linux-gnu' })";
            case "HOSTTYPE":
                return "$(if ($null -ne $env:HOSTTYPE) { $env:HOSTTYPE } else { [PsBash.Core.ShellVariables]::HostType() })";
            case "MACHTYPE":
                return "$(if ($null -ne $env:MACHTYPE) { $env:MACHTYPE } else { [PsBash.Core.ShellVariables]::MachType() })";
            case "HOSTNAME":
                return "$(if ($null -ne $env:HOSTNAME) { $env:HOSTNAME } else { [System.Environment]::MachineName.ToLowerInvariant() })";
            case "SHELL":
                // bash sets SHELL at startup, unexported, when the environment lacks it (BashRuntime.DefaultShell); `unset SHELL`
                // (Invoke-BashUnset) hides that value.
                return "$(if ($null -ne $env:SHELL) { $env:SHELL } elseif (-not $global:__BashShellUnset) { [PsBash.Cmdlets.BashRuntime]::DefaultShell() })";
            case "PS4":
                return "$(if ($null -ne $env:PS4) { $env:PS4 } else { '+ ' })";
            case "BASHPID":
                // A subshell's own id (BashRuntime.SubshellPidVariable, set by the subshell scope); $PID outside one.
                return BashPidRead;
            case "SHELLOPTS":
                return "$(" + ShellOptsExpr + ")";
            case "BASHOPTS":
                return "$([PsBash.Cmdlets.InvokeBashShoptCommand]::BashOpts())";
            case "EPOCHSECONDS":
                return "$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())";
            case "EPOCHREALTIME":
                return "$(([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() * 1000).ToString().Insert(([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() * 1000).ToString().Length - 6, '.'))";
            case "BASH_VERSION":
                return "$(if ($null -ne $env:BASH_VERSION) { $env:BASH_VERSION } else { $global:BashVersion })";
            case "BASH_VERSINFO":
                return braced ? null : "$global:BashVersionInfo";
            default:
                // Single-digit positional ($1..$9): identical in both plain and braced form.
                if (name.Length == 1 && name[0] is >= '1' and <= '9')
                    return BuildPositionalExpansion(name);

                // Multi-digit positional (${10}, ${11}, …) only arises from the braced form
                // — a bare $10 lexes as $1 followed by literal "0" (see BashParser.ParseSimpleVar)
                // — and the plain-form call site is the only one that ever handles it. A bash
                // variable name can never be all-digits, so an all-digit name here is
                // unambiguously a positional index. An index beyond int range is an unset
                // parameter -> empty string in bash (PositionalIndex saturates it).
                if (!braced && name.Length >= 2 && IsAllDigits(name))
                    return BuildPositionalExpansion(name);

                return null;
        }
    }

    private static bool IsAllDigits(string s)
    {
        foreach (char c in s)
        {
            if (c is < '0' or > '9')
                return false;
        }
        return true;
    }
}
