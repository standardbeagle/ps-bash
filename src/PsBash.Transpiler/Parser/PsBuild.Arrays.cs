namespace PsBash.Core.Parser;

// The PowerShell text of an array: the variable that holds it, one element, a whole list, its integer attribute and its kind.
// One variable, and an array declared local to a call: PsBuild.Variables.cs.
public static partial class PsBuild
{
    /// <summary>
    /// One element of an array that may be unset: <c>$(if ($null -ne $a) { $a[index] })</c>. Indexing <c>$null</c>
    /// throws "Cannot index into a null array" (it aborted the whole command line); bash reads an element of an
    /// unset array as empty.
    /// <paramref name="scalarExpr"/>: `s=abc; ${s[k]}`, a name that may hold a plain string, which is its own element 0;
    /// the subscript is evaluated once. <paramref name="badSubscriptName"/>: a negative subscript of such a name has no
    /// element to count back from, which bash reports as `s: bad array subscript`.
    /// </summary>
    public static string NullSafeElement(string arrayVar, string index, string? scalarExpr = null, string? badSubscriptName = null)
        => scalarExpr is not null
            ? $"$($__psbI = {index}; if ($null -ne {arrayVar}) {{ {arrayVar}[$__psbI] }} elseif ($__psbI -eq 0) {{ {scalarExpr} }}{(badSubscriptName is null ? "" : " elseif ($__psbI -lt 0) { " + ShellDiagnosticLine(SingleQuote(badSubscriptName + ": bad array subscript")) + " }")})"
            : $"$(if ($null -ne {arrayVar}) {{ {arrayVar}[{index}] }}{(badSubscriptName is null ? "" : " else { " + ShellDiagnosticLine(SingleQuote(badSubscriptName + ": bad array subscript")) + " }")})";

    /// <summary>
    /// `c=s; c[1]=t`: before an element write, a variable that so far holds only a scalar becomes an array whose
    /// element 0 is that scalar (bash: `declare -a c=([0]="s" [1]="t")`).
    /// </summary>
    /// <summary>
    /// A function's write target for array <paramref name="name"/> it did not declare local: a calling function's local
    /// array of that name, else the global (<c>VarFrameStack.ArraySlot</c>). Reads and assigns like a variable.
    /// </summary>
    public static string ArraySlot(string name)
        => "[PsBash.Cmdlets.VarFrameStack]::ArraySlot($ExecutionContext.SessionState, " + SingleQuote(name) + ").Value";

    /// <summary>
    /// The write target of <c>declare -g a=(…)</c>: the shell's global array, also while a running function holds a local
    /// array of the name (<c>VarFrameStack.GlobalArraySlot</c>; a subshell's journal still puts it back). An
    /// <see cref="IsArraySlot"/> target. REGRESSION: <c>f() { local -a g=(l); declare -ga g=(x); }; f</c> wrote the local.
    /// </summary>
    public static string GlobalArraySlot(string name)
        => "[PsBash.Cmdlets.VarFrameStack]::GlobalArraySlot($ExecutionContext.SessionState, " + SingleQuote(name) + ").Value";

    /// <summary>
    /// A write target as a COMMAND argument (<c>Set-BashElement T ...</c>): an <see cref="ArraySlot"/> is wrapped in
    /// parentheses, since argument mode reads <c>[Type]::M()</c> as text; a variable stays as it is.
    /// </summary>
    public static string TargetArg(string target) => IsArraySlot(target) ? "(" + target + ")" : target;

    /// <summary>True for a write target <see cref="ArraySlot"/> or <see cref="GlobalArraySlot"/> made, or the one <see cref="BindArraySlot"/> bound.</summary>
    public static bool IsArraySlot(string target)
        => target.StartsWith("[PsBash.Cmdlets.VarFrameStack]::ArraySlot(", StringComparison.Ordinal)
           || target.StartsWith("[PsBash.Cmdlets.VarFrameStack]::GlobalArraySlot(", StringComparison.Ordinal) || target == BoundArraySlot;

    /// <summary>The write target after <see cref="BindArraySlot"/>: the bound slot's value.</summary>
    public const string BoundArraySlot = "$__psbSlot.Value";

    /// <summary>
    /// A statement binding an <see cref="ArraySlot"/> target's variable to <c>$__psbSlot</c>, so a write that mentions
    /// the target more than once (<c>a+=(x)</c> reads and assigns it; <c>a[1]=x</c> seeds, reads and assigns it) looks
    /// it up once (<see cref="BoundArraySlot"/>). REGRESSION: every mention was a run-time lookup.
    /// </summary>
    public static string BindArraySlot(string slotTarget)
        => "$__psbSlot = " + slotTarget[..^".Value".Length];

    /// <summary>A function body's first statement: the locals it holds as PowerShell variables, which its callees' array writes reach (<see cref="ArraySlot"/>).</summary>
    public static string LocalArrays(IEnumerable<string> names)
    {
        var list = string.Join(", ", names.Select(SingleQuote));
        return list.Length == 0 ? "" : "[PsBash.Cmdlets.VarFrameStack]::LocalArrays(" + list + "); ";
    }

    public static string SeedArrayFromScalar(string arrayVar, string scalarVar)
        => "if ($null -eq " + arrayVar + " -and $null -ne " + scalarVar + ") { " + arrayVar + " = @(" + scalarVar + ") }";

    /// <summary>
    /// `a=z` / `a+=z` where a may be an array: an array (or associative array) takes the value as element 0 (key "0");
    /// otherwise <paramref name="scalarWrite"/>, the ordinary scalar assignment, runs.
    /// <paramref name="scopeZero"/>: only an array of the running function itself counts, not one of a caller.
    /// </summary>
    public static string WriteElementZeroOrScalar(string arrayVar, string value, bool append, string scalarWrite, bool integer, bool scopeZero = false) =>
        (scopeZero ? "$__psbLa = (Get-Variable -Name " + SingleQuote(arrayVar[1..]) + " -Scope 0 -ErrorAction Ignore).Value; " : "")
        + "if (" + (scopeZero ? "$__psbLa" : arrayVar) + " -is [System.Collections.IList] -or " + (scopeZero ? "$__psbLa" : arrayVar) + " -is [System.Collections.IDictionary]) { "
           + SetElement(arrayVar, "'0'", "(" + value + ")", append, integer) + " } else { " + scalarWrite + " }";

    /// <summary>
    /// The one emitted element write, <c>NAME[KEY]=VALUE</c> / <c>+=</c> (<c>Set-BashElement</c>), assigning the
    /// container back to <paramref name="target"/>. <paramref name="integer"/>: NAME has the integer attribute
    /// (<c>declare -ai</c>), so the value is arithmetic, evaluated after the subscript, and <c>+=</c> adds. Every element
    /// write the emitter makes goes through here, and every array-literal write through <see cref="IntegerListStore"/>,
    /// <see cref="EntriesStore"/> or <see cref="IntegerElements"/> (PsEmitter.ElementValues, IntegerArrayAround):
    /// the attribute is decided in one place (guard IntegerArrayWriteGuardTests).
    /// </summary>
    public static string SetElement(string target, string key, string value, bool append, bool integer, string? written = null)
        => target + " = Set-BashElement " + TargetArg(target) + " " + key + " " + value + (append ? " -Append" : "")
           + (written is null ? "" : " -Written " + SingleQuote(written)) + (integer ? " " + IntegerElementSwitch : "");

    /// <summary>The switch that makes <see cref="SetElement"/> an integer array's write.</summary>
    public const string IntegerElementSwitch = "-Integer";

    /// <summary>
    /// The elements a builtin or a keyed table write stores into an integer array (<c>read -a</c>, <c>mapfile</c>,
    /// <c>declare -Ai c=([k]=1+1)</c>): each one's text as arithmetic, in order, once every word is expanded
    /// (<c>ConvertTo-BashIntegerArray</c>). <paramref name="keepStatus"/>: the command's status stands (read, mapfile).
    /// <paramref name="sinceBefore"/>: only the elements that differ from <see cref="IntegerBefore"/>'s copy
    /// (<c>mapfile -O N</c> keeps the others). A list write stores its elements one at a time instead
    /// (<see cref="IntegerListStore"/>, <see cref="EntriesStore"/>).
    /// </summary>
    public static string IntegerElements(string elementsExpr, bool keepStatus = false, bool sinceBefore = false)
        => "(" + IntegerElementsFunction + " (" + elementsExpr + ")" + (keepStatus ? " -KeepStatus" : "")
           + (sinceBefore ? " -Before " + IntegerBeforeVariable : "") + ")";

    /// <summary>The run-time function <see cref="IntegerElements"/> calls.</summary>
    public const string IntegerElementsFunction = "ConvertTo-BashIntegerArray";

    /// <summary>The array as it was before a builtin that writes some of its elements (<see cref="IntegerElements"/>).</summary>
    public const string IntegerBeforeVariable = "$__psbash_iold";

    /// <summary>Keeps <paramref name="target"/> as it is now, for <see cref="IntegerElements"/>' <c>sinceBefore</c>.</summary>
    public static string IntegerBefore(string target) => IntegerBeforeVariable + " = " + target + "; ";

    /// <summary>
    /// An integer array's list write (<c>a=(x y)</c>, <c>a+=(x y)</c>, <c>declare -ai a=(…)</c>): every word is expanded
    /// first (<paramref name="elementsExpr"/>, <c>@(…)</c>), then each element is evaluated and stored in written order,
    /// so an element sees the ones before it (bash: <c>a=(1 a[0]+1)</c> is <c>1 2</c>; <c>=</c> empties the array before
    /// the first one, and a failed element keeps those already stored). <paramref name="appendBase"/>: what <c>+=</c>
    /// appends to (<see cref="ArrayAppendBase"/>); null for <c>=</c>. REGRESSION: the list was evaluated as a whole after it
    /// was built, so <c>a+=(a[0]+1 a[1]+1)</c> read no a[1].
    /// </summary>
    public static string IntegerListStore(string target, string elementsExpr, string? appendBase, bool nounset)
        => "$__psbash_ie = " + elementsExpr + "; $__psbash_ib = " + (appendBase ?? "@()") + "; "
           + (appendBase is null ? target + " = $__psbash_ib; " : "")
           + "foreach ($__psbash_iv in $__psbash_ie) { $__psbash_ib = Add-BashArray $__psbash_ib @(" + IntegerValue("$__psbash_iv", nounset)
           + "); " + target + " = $__psbash_ib }";

    /// <summary>
    /// An integer array's keyed list write (<c>a=([2]=i++ [0]=i++)</c>): the subscript/value
    /// <paramref name="entries"/> (comma-joined, every word expanded first), then the array emptied and each value
    /// evaluated and stored in written order (bash: a[2]=5, a[0]=6 for i=5). REGRESSION: the values were evaluated in
    /// subscript order. <paramref name="clear"/> false is <c>+=</c>: the array keeps its elements;
    /// <paramref name="integer"/> false stores the values as written.
    /// </summary>
    public static string EntriesStore(string target, string entries, bool nounset, bool clear = true, bool integer = true)
        => "$__psbash_ie = @(" + entries + "); " + (clear ? target + " = @(); " : "")
           + "for ($__psbash_ii = 0; $__psbash_ii + 1 -lt $__psbash_ie.Count; $__psbash_ii += 2) { "
           + SetElement(target, "($__psbash_ie[$__psbash_ii])",
               integer ? "(" + IntegerValue("$__psbash_ie[$__psbash_ii + 1]", nounset) + ")" : "($__psbash_ie[$__psbash_ii + 1])",
               append: false, integer: false)
           + " }";

    /// <summary><c>a=([2]=p [5]=q)</c>: the subscript/value <paramref name="entries"/> (comma-joined) as a sparse array.</summary>
    public static string SparseLiteral(string entries) => "[PsBash.Cmdlets.BashSparseArray]::FromEntries(" + entries + ")";

    /// <summary>
    /// The current value an array append (<c>s+=(x)</c>, <c>declare -A s+=([k]=v)</c>) builds on: the array, else the
    /// variable's SCALAR value, which lives in the environment. bash keeps it as element 0
    /// (<c>s=world; s+=(x)</c> is <c>([0]="world" [1]="x")</c>); the append started from nothing and lost it.
    /// <paramref name="scalarExpr"/> is that scalar value (<c>${env:s}</c>, or the target's for a run-time nameref).
    /// </summary>
    public static string ArrayAppendBase(string arrayTarget, string scalarExpr) =>
        "(" + arrayTarget + " ?? " + scalarExpr + ")";

    /// <summary>
    /// <c>a=([k]=v …)</c> on a variable the emitter does not know to be associative: an associative <c>a</c> (declared
    /// in a sourced file, a caller) takes the keys as strings, anything else is an INDEXED array whose subscripts are
    /// arithmetic. Only the chosen branch runs, so a subscript's side effects (<c>[i++]</c>) happen only for the indexed
    /// form. The <c>,</c> keeps a one-element array an array through <c>$( )</c>.
    /// </summary>
    public static string AssocOrIndexed(string arrayTarget, string assocExpr, string indexedExpr) =>
        "$(if (" + arrayTarget + " -is [PsBash.Cmdlets.BashAssoc]) { " + assocExpr + " } else { ,(" + indexedExpr + ") })";

    /// <summary><see cref="AssocOrIndexed"/> for two statements: <paramref name="assocStmt"/> runs when the target is associative.</summary>
    public static string IfAssoc(string arrayTarget, string assocStmt, string indexedStmt) =>
        "if (" + arrayTarget + " -is [PsBash.Cmdlets.BashAssoc]) { " + assocStmt + " } else { " + indexedStmt + " }";
    /// <summary>
    /// <c>declare -A a</c> when <c>a</c> is an indexed array (<c>declare -a</c> when it is associative): bash reports
    /// <c>declare: a: cannot convert indexed to associative array</c> (the <paramref name="builtin"/> as invoked, after
    /// the source prefix), sets status 1 and leaves <c>a</c> as it was; otherwise
    /// <paramref name="declaration"/> runs.
    /// </summary>
    public static string ArrayKindGuard(string builtin, string name, bool toAssoc, string declaration) =>
        "if ([PsBash.Cmdlets.BashAssoc]::" + (toAssoc ? "IsIndexedValue" : "IsAssocValue") + "((Get-Variable -Name " + SingleQuote(name)
        + " -ValueOnly -ErrorAction Ignore))) { "
        + ShellDiagnosticLine(SingleQuote(builtin + ": " + name + ": cannot convert " + (toAssoc ? "indexed to associative" : "associative to indexed") + " array"))
        + "; $global:LASTEXITCODE = 1 } else { " + declaration + " }";
    /// <summary>The end of the message <see cref="KeyOnlySubscriptGuard"/> reports (callers recognise a refused write by it).</summary>
    public const string BadArithSubscriptMessage = ": arithmetic syntax error in array subscript";
    /// <summary>
    /// <c>a['2']=3</c> / <c>b[0+]=y</c>: a subscript that is no arithmetic expression is a KEY for an associative
    /// <paramref name="name"/> (<paramref name="assignment"/> runs, status 0), and for anything else an arithmetic syntax
    /// error: status 1 and nothing assigned. Which one it is is known only when it runs.
    /// </summary>
    public static string KeyOnlySubscriptGuard(string name, string written, string assignment) =>
        "if ([PsBash.Cmdlets.BashAssoc]::IsAssocValue((Get-Variable -Name " + SingleQuote(name) + " -ValueOnly -ErrorAction Ignore))) { "
        + assignment + "; " + SetStatus(0) + " } else { " + ShellDiagnosticLine(SingleQuote(written + BadArithSubscriptMessage))
        + "; " + SetStatus(1) + " }";

    /// <summary>
    /// The PowerShell value of an array bash computes (<see cref="PsBash.Core.ShellVariables.Computed"/>): the call
    /// stack, the version parts, the groups, the directory stack, the alias table. Null for any other name, whose
    /// elements are its own PowerShell variable. The one table for these: every array read the emitter writes asks it,
    /// and so does <c>Get-BashIndirectValue</c> for <c>${!ref}</c>.
    /// </summary>
    public static string? ShellArrayExpr(string name) => name switch
    {
        "BASH_VERSINFO" => "$global:BashVersionInfo",
        "BASH_SOURCE" => "@(" + BashSourceArray + ")",
        "FUNCNAME" => "@(Get-BashFuncNames)",
        "BASH_LINENO" => "@(" + BashLineNoArray + ")",
        "GROUPS" => "@([PsBash.Cmdlets.ShellArrays]::Groups())",
        "DIRSTACK" => "@([PsBash.Cmdlets.ShellArrays]::DirStack($ExecutionContext.SessionState))",
        "BASH_ALIASES" => "$([PsBash.Cmdlets.ShellArrays]::Aliases($ExecutionContext.SessionState))",
        _ => null,
    };
}
