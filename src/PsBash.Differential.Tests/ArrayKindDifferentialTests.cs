using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// An array assignment takes the kind bash gives it, even where the emitter cannot see a declaration:
/// <list type="bullet">
/// <item><c>s=world; s+=(x)</c> keeps the string as element 0, and <c>declare -A s+=([k]=v)</c> keeps it as key 0.
/// The append started from nothing, because the scalar lives in the environment.</item>
/// <item><c>a=([k1]=v1)</c> with no <c>declare -A</c> is an INDEXED array with arithmetic subscripts (k1 unset is 0).
/// It was an associative table. A variable that is associative at run time, declared in a sourced file, still takes
/// string keys, and a subscript's side effect (<c>[i++]</c>) runs once.</item>
/// <item>Mixed <c>b=([n]=x [0]=z)</c> stored the text <c>[n]=x</c>.</item>
/// <item><c>declare -A a; eval 'a=(1 2 3 4)'</c> takes the words as key/value pairs (bash 5.1+). eval'd text
/// cannot see the declare, and the words became an indexed array.</item>
/// </list>
/// </summary>
public class ArrayKindDifferentialTests
{
    [SkippableTheory]
    [InlineData("s1=hello; s2=world\ns1=(1 2 3 4); declare -p s1\ns2+=(1 2 3 4); declare -p s2\nt=world; declare -A t+=([a]=x [b]=y); declare -p t\nf() { local q=lv; q+=(z); declare -p q; }; f\nu=one; eval 'u+=(two)'; declare -p u\nw+=(fresh); declare -p w")]
    [InlineData("a=([k1]=v1 [k2]=v2)\necho ${a[\"k1\"]} ${a[\"k2\"]} ${#a[@]}\nn=3; b=([n]=x [n+1]=y [0]=z); declare -p b\nf=([2]=two [k]=kk); declare -p f\ni=0; c=([i++]=p [i++]=q); declare -p c; echo \"i=$i\"\ne=([x]=only); declare -p e")]
    [InlineData("cd \"$(mktemp -d)\"\nprintf 'declare -A M\\n' > decl.sh\nsource ./decl.sh\nM=([k]=v [j]=w); declare -p M\ndeclare -A N; N=([n]=x); declare -p N")]
    [InlineData("declare -A a=([a]=b)\neval \"a=(1 2 3 4)\"\ndeclare -p a\neval 'a=()'; declare -p a\nb=(x); eval 'b=(1 2)'; declare -p b\neval 'c=(p q)'; declare -p c\nf() { declare -A m; eval 'm=(k v j)'; declare -p m; }; f\neval 'd=(one)'; echo \"${#d[@]} ${d[0]}\"")]
    // Keys and values are data: `;` and `$( )` inside them never run.
    [InlineData("declare -A m\nm=(['a;echo pwned']='$(echo pwned2)')\ndeclare -p m\nk='x;echo pwned3'; eval 'm+=(\"$k\" v)' 2>/dev/null; echo \"s=$?\"")]
    public Task Array_TakesBashsKind(string script) => AssertOracle.EqualAsync(script);

    // `declare -A f; declare -p f` is `declare -A f`: declared, no value. It printed `=()`, which bash keeps for a table
    // that was assigned (`=()`) or written and emptied.
    [SkippableFact]
    public Task DeclaredAssocWithNoValue_PrintsNoParens() => AssertOracle.EqualAsync(
        "declare -A f; declare -p f\ndeclare -A g; g=(); declare -p g\ndeclare -A d; d[k]=1; unset 'd[k]'; declare -p d\n"
        + "declare -A e=(); declare -p e\ndeclare -A h; declare -A h; declare -p h\nx=1; declare -A x; declare -p x\n"
        + "fn() { declare -A l; declare -p l; }; fn");

    // `local -A u` ends with its function. REGRESSION: u stayed associative for the rest of the script, so another
    // function's `local -a u; u=(y z)` stored one pair, y -> z, with no error.
    [SkippableFact]
    public Task LocalAssoc_EndsWithItsFunction() => AssertOracle.EqualAsync(
        """
        f2() { local -A u=([k]=v); echo "${u[k]}"; }; f2
        f5() { local -a u=(1 2); u=(y z); echo "5 ${u[*]}|${#u[@]}"; }; f5
        f6() { local u; u=(y z); echo "6 ${u[*]}|${#u[@]}"; }; f6
        u=(y z); echo "7 ${u[*]}|${#u[@]}"
        declare -A w=([k]=v); f8() { local -a w; w=(a b); echo "8 ${w[*]}|${#w[@]}"; }; f8
        w=(a b); echo "9 ${w[a]}|${#w[@]}"
        f10() { w=(c d); }; f10; echo "10 ${w[c]}|${#w[@]}"
        f11() { declare -gA x; }; f11; x=(p q); echo "11 ${x[p]}|${#x[@]}"
        f12() { declare -gA y=([k]=v); }; f12; y=(p q); echo "12 ${y[p]}|${#y[@]}"
        f13() { (local -A z; z=(a b); echo "13 ${z[a]}|${#z[@]}"); z=(a b); echo "13 ${z[*]}|${#z[@]}"; }; f13
        f14() { local -a u=(1); eval 'u=(y z)'; echo "14 ${u[*]}|${#u[@]}"; }; f14
        f15() { local -A u; eval 'u=(y z)'; echo "15 ${u[y]}|${#u[@]}"; }; f15
        """);

    // A function writes the caller's local array in the kind the caller gave it.
    [SkippableFact]
    public Task ACalleesWrite_TakesTheKindOfTheCallersArray() => AssertOracle.EqualAsync(
        """
        f1() { local -A m; m[a]=1; g1; echo "1 ${m[k]}|${#m[@]}"; }
        g1() { m=(k v); }; f1
        f2() { local -A m; g2; echo "2 ${m[2]}|${m[05]}|${#m[@]}"; }
        g2() { m=([2]=x [05]=y); }; f2
        f3() { local -a m=(1); g1; echo "3 ${m[*]}|${#m[@]}"; }; f3
        f4() { local -a m=(1); g2; echo "4 ${!m[*]}|${m[*]}"; }; f4
        g3() { m+=([n]=w); }; f5() { local -A m=([k]=v); g3; echo "5 ${m[n]}|${#m[@]}"; }; f5
        g4() { m[x]=z; }; f6() { local -A m=([k]=v); g4; echo "6 ${m[x]}|${#m[@]}"; }; f6
        """);

    // Where the text does not settle the kind (a subshell's array, both kinds in one body, a hidden associative name), the
    // write asks at run time.
    [SkippableFact]
    public Task AKindTheTextDoesNotSettle_IsAskedAtRunTime() => AssertOracle.EqualAsync(
        """
        count() { n=$(declare -A seen; for w in a b a; do seen[$w]=1; done; echo ${#seen[@]}); echo "1 $n"; }; count
        seen=(p q); echo "1 ${seen[*]}|${#seen[@]}"
        f2() { ( declare -gA x2; x2[a]=1 ); }; f2; x2=(p q); echo "2 ${x2[*]}|${#x2[@]}"
        f3() { if [ $1 = a ]; then local -A u; else local -a u; fi; u=(y z); echo "3 ${u[*]}|${#u[@]}"; }; f3 a; f3 i
        f4() { if [ $1 = i ]; then local -a u; else local -A u; fi; u=(y z); echo "4 ${u[*]}|${#u[@]}"; }; f4 a; f4 i
        f5() { local -A m; g5; echo "5 ${m[k]}|${#m[@]}"; }
        PROMPT_COMMAND='echo hi'
        g5() { m=(k v); }; f5
        f6() { declare -gA x6; PROMPT_COMMAND='echo hi'; }; f6; x6=(p q); echo "6 ${x6[p]}|${#x6[@]}"
        declare -A m7; f7() { local -a m7; g7() { m7=(k v); }; }; f7; g7; echo "7 ${m7[k]}|${#m7[@]}"
        f8() { local -A m; local -a m; m=(k v); echo "8 ${m[k]}|${#m[@]}"; }; f8 2>/dev/null
        f9() { (declare -A s9; g9; echo "9 ${s9[k]}|${#s9[@]}"); }
        g9() { s9=(k v); }; f9
        """);
}
