using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>
/// `declare -A a` on an indexed array and `declare -a m` on an associative one are refused ("cannot convert indexed to
/// associative array", status 1); ps-bash replaced the array. Oracle: bash 5.2.
/// </summary>
public class ArrayKindConversionTests
{
    private static string T(string bash) => PsEmitter.Transpile(bash)!;

    [Theory]
    [InlineData("declare -a A=(1 2)", true)]
    [InlineData("declare -ra A=(1 2)", true)]
    [InlineData("declare -A A=([k]=v)", false)]
    [InlineData("declare -aA A=([k]=v)", false)]
    [InlineData("declare A=(1 2)", false)]
    public void Parse_DeclareArrayFlag_SetsIsIndexed(string bash, bool indexed)
    {
        var cmd = Assert.IsType<Command.ShAssignment>(BashParser.Parse(bash));
        Assert.Equal(indexed, cmd.IsIndexed);
    }

    [Theory]
    [InlineData("declare -A a=([k]=v)", "IsIndexedValue((Get-Variable -Name 'a'")]
    [InlineData("declare -a a=(1 2)", "IsAssocValue((Get-Variable -Name 'a'")]
    [InlineData("declare -A q", "IsIndexedValue((Get-Variable -Name 'q'")]
    [InlineData("declare -a r", "IsAssocValue((Get-Variable -Name 'r'")]
    public void Transpile_DeclareKindAtTopLevel_GuardsTheConversion(string bash, string expected)
        => Assert.Contains(expected, T(bash));

    // In a function `declare` makes a new local: a caller's array of the other kind is not converted
    // (`q=(1); h() { declare -A q; }` is fine), the function's own is (`local -a q; declare -A q`: bash refuses).
    // Known gap (environment-model.md 8.1): the `=( )` form is not guarded.
    [Fact]
    public void Transpile_DeclareKindInFunction_GuardsOnlyTheFramesOwn()
    {
        string ps = T("f() { declare -A q; }");
        Assert.Contains("Get-Variable -Name 'q' -Scope 0", ps);
        Assert.Contains("declare: q: cannot convert indexed to associative array", ps);
    }

    // The builtin's redirects cover its error: `declare -A q 2>/dev/null`, `declare -A w v=(1 2) 2>/dev/null`.
    [Theory]
    [InlineData("declare -A q 2>/dev/null")]
    [InlineData("declare -A w v=(1 2) 2>/dev/null")]
    public void Transpile_DeclareWithRedirect_RedirectsTheDeclaration(string bash)
    {
        var ps = T(bash);
        Assert.StartsWith(". {", ps);
        Assert.Contains("2>$null", ps);
    }

    [Fact]
    public void Parse_DeclareArrayInitializerRedirect_IsKept()
    {
        var cmd = Assert.IsType<Command.ShAssignment>(BashParser.Parse("declare -a v=(1 2) 2>/dev/null"));
        Assert.Single(cmd.Redirects);
    }

    // `declare -A a b=(1 2)`: each name is checked on its own, and the statement's status starts at 0.
    [Fact]
    public void Transpile_DeclareSeveralNames_GuardsEach()
    {
        var ps = T("declare -A a b=(1 2)");
        Assert.StartsWith("$global:LASTEXITCODE = 0", ps);
        Assert.Contains("-Name 'a'", ps);
        Assert.Contains("-Name 'b'", ps);
    }

    // Redeclaring a function-local array with a scalar (`local w; w=(a b); local w=z`, `local -a w=z`) checks Scope 0
    // and writes element 0 via Set-BashElement; plain scalar locals stay unchanged.
    [Fact]
    public void Transpile_LocalScalarRedeclare_ChecksScopeZeroOnlyForArrays()
    {
        string redecl = T("f() { local w; w=(a b); local w=z; }");
        Assert.Contains("Get-Variable -Name 'w' -Scope 0", redecl);
        Assert.Contains("$w = Set-BashElement $w '0' (\"z\")", redecl);

        string intRedecl = T("f() { local w; w=(a b); local -i w=2+3; }");
        Assert.Contains("$w = Set-BashElement $w '0' (\"2+3\") -Integer", intRedecl);

        string indexed = T("f() { local -a w=z; }");
        Assert.Contains("Get-Variable -Name 'w' -Scope 0", indexed);
        Assert.Contains("$w = Set-BashElement $w '0'", indexed);

        string plain = T("f() { local w=a; local w=b; }");
        Assert.DoesNotContain("Set-BashElement", plain);
        Assert.DoesNotContain("Get-Variable -Name 'w' -Scope 0", plain);
    }

    [Theory]
    [InlineData("declare -A m", "$global:m = [PsBash.Cmdlets.BashAssoc]::Unset()")]
    [InlineData("declare -A m=x", "$global:m = [PsBash.Cmdlets.BashAssoc]::new()")]
    [InlineData("declare -a a", "$global:a = @()")]
    public void Transpile_DeclareArrayAtTopLevel_KeepsGlobalVariable(string bash, string expected)
    {
        var ps = T(bash);
        Assert.Contains(expected, ps);
        Assert.DoesNotContain("ArraySlot(", ps);
    }

    [Theory]
    [InlineData("( declare -A m )", "m", "$__psbSlot = [PsBash.Cmdlets.VarFrameStack]::ArraySlot($ExecutionContext.SessionState, 'm'); if ($__psbSlot.Value -isnot [System.Collections.IDictionary])")]
    [InlineData("f() { n=$(declare -A s); }", "s", "$__psbSlot = [PsBash.Cmdlets.VarFrameStack]::ArraySlot($ExecutionContext.SessionState, 's'); if ($__psbSlot.Value -isnot [System.Collections.IDictionary])")]
    [InlineData("echo hi | { declare -A pa; }", "pa", "$__psbSlot = [PsBash.Cmdlets.VarFrameStack]::ArraySlot($ExecutionContext.SessionState, 'pa'); if ($__psbSlot.Value -isnot [System.Collections.IDictionary])")]
    [InlineData("( declare -a ia )", "ia", "[PsBash.Cmdlets.VarFrameStack]::ArraySlot($ExecutionContext.SessionState, 'ia').Value = @()")]
    [InlineData("( declare -A m=x )", "m", "[PsBash.Cmdlets.VarFrameStack]::ArraySlot($ExecutionContext.SessionState, 'm').Value = [PsBash.Cmdlets.BashAssoc]::new()")]
    public void Transpile_DeclareArrayInSubshell_UsesJournaledSlotOnce(string bash, string name, string expected)
    {
        var ps = T(bash);
        Assert.Contains(expected, ps);
        Assert.DoesNotContain("$global:" + name, ps);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ps, System.Text.RegularExpressions.Regex.Escape("[PsBash.Cmdlets.VarFrameStack]::ArraySlot(")));
    }

    [Theory]
    [InlineData("g() { declare -gA ga; }", "$__psbSlot = [PsBash.Cmdlets.VarFrameStack]::GlobalArraySlot($ExecutionContext.SessionState, 'ga'); if ($__psbSlot.Value -isnot [System.Collections.IDictionary])")]
    [InlineData("g() { declare -ga ga; }", "[PsBash.Cmdlets.VarFrameStack]::GlobalArraySlot($ExecutionContext.SessionState, 'ga').Value = @()")]
    [InlineData("g() { declare -gA ga=x; }", "[PsBash.Cmdlets.VarFrameStack]::GlobalArraySlot($ExecutionContext.SessionState, 'ga').Value = [PsBash.Cmdlets.BashAssoc]::new()")]
    public void Transpile_DeclareGlobalArrayInFunction_UsesGlobalArraySlotOnce(string bash, string expected)
    {
        var ps = T(bash);
        Assert.Contains(expected, ps);
        Assert.DoesNotContain("$global:ga", ps);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ps, System.Text.RegularExpressions.Regex.Escape("[PsBash.Cmdlets.VarFrameStack]::GlobalArraySlot(")));
    }

    [Fact]
    public void Transpile_KeyedAppend_DispatchesByKnownOrRunTimeKind()
    {
        string assoc = T("declare -A m; m+=([k]=v)");
        Assert.Contains("[PsBash.Cmdlets.BashAssoc]::Merge(", assoc);
        Assert.DoesNotContain("-is [PsBash.Cmdlets.BashAssoc]", assoc);

        string unsure = T("f() { local -A m; }; m+=([5]=x)");
        Assert.Contains("if ($m -is [PsBash.Cmdlets.BashAssoc])", unsure);
        Assert.Contains("[PsBash.Cmdlets.BashAssoc]::Merge(", unsure);
        Assert.Contains("Set-BashElement", unsure);
        Assert.DoesNotContain("$m = @()", unsure);

        string indexed = T("m=(1 2); m+=([5]=x)");
        Assert.Contains("Set-BashElement", indexed);
        Assert.DoesNotContain("$m = @()", indexed);
    }
}
