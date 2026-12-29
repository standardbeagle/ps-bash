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

    // A subshell's array ends with it. Both kinds in one body, or a hidden associative name: the write asks at run time.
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
        f9() { (local -A u; u=(a b); echo "9 ${u[a]}"); local -a u=(1); u=(y z); echo "9 ${u[*]}|${#u[@]}"; }; f9
        """);

    // A declaration in a branch that is not taken, in a $( ) or of a nameref settles nothing for the rest of the body.
    [SkippableFact]
    public Task ALocalThatDoesNotHold_LeavesTheKindToTheRunTime() => AssertOracle.EqualAsync(
        """
        declare -A m1; f1() { if [ "$1" = l ]; then local -a m1; fi; m1=(k v); echo "1 ${m1[k]}|${#m1[@]}"; }; f1 g
        declare -A m2; f2() { if [ "$1" = l ]; then local m2; fi; m2=(k v); echo "2 ${m2[k]}|${#m2[@]}"; }; f2 g
        f3() { local -A m3; g3; echo "3 ${m3[k]}|${#m3[@]}"; }
        g3() { n=$(local m3=1; echo $m3); m3=(k v); }; f3
        declare -A r4; declare -A x4; f4() { local -n r4=x4; r4=(k v); }; f4; echo "4 ${x4[k]}|${#x4[@]}"
        f5() { if [ "$1" = l ]; then local -A m5; fi; m5=(k v); echo "5 ${m5[*]}|${#m5[@]}"; }; f5 g
        i6() { declare -gA x6; }; i6; f6() { local -a x6; h6() { :; }; x6=(y z); echo "6 ${x6[*]}|${#x6[@]}"; }; f6
        declare -A m7; f7() { [ "$1" = l ] && local m7; m7=(k v); echo "7 ${m7[k]}|${#m7[@]}"; }; f7 g
        """);

    // A `local` that ran hides the outer array, one that did not run leaves it the target; a nameref's kind is its target's.
    [SkippableFact]
    public Task AnArrayWrite_GoesWhereTheLocalThatRanPutsIt() => AssertOracle.EqualAsync(
        """
        declare -A w1=([k]=v); f1() { local w1; w1=(a b); echo "1 ${w1[*]}|${#w1[@]}"; }; f1; echo "1 ${w1[k]}|${#w1[@]}"
        declare -A w2=([k]=v); f2() { local w2=1; w2=(a b); echo "2 ${w2[*]}|${#w2[@]}"; }; f2; echo "2 ${w2[k]}|${#w2[@]}"
        g3() { local m3; m3=(a b); echo "3 ${m3[*]}|${#m3[@]}"; }; f3() { local -A m3=([k]=v); h3; g3; echo "3 ${m3[k]}|${#m3[@]}"; }
        h3() { local m3; m3=(c d); echo "3 ${m3[*]}|${#m3[@]}"; }; f3
        declare -A r4; x4=(1); f4() { local -n r4=x4; r4=(k v); }; f4; echo "4 ${x4[*]}|${#x4[@]}|${#r4[@]}"
        declare -A m5; f5() { if [ "$1" = l ]; then local m5; fi; m5=(k v); echo "5 ${m5[*]}|${#m5[@]}"; }; f5 g; echo "5 ${m5[k]}|${#m5[@]}"; f5 l; echo "5 ${m5[k]}|${#m5[@]}"
        f6() { local -a x6; h6() { declare -gA x6; }; x6=(y z); echo "6 ${x6[*]}|${#x6[@]}"; }; f6; echo "6 ${#x6[@]}"
        declare -A w7=([k]=v); f7() { local w7=${w7[k]}; echo "7 $w7"; w7+=(b); echo "7 ${w7[*]}|${#w7[@]}"; }; f7; echo "7 ${w7[k]}|${#w7[@]}"
        declare -A w8=([k]=v); f8() { local -a w8=(1 2); local w8; w8+=(3); echo "8 ${w8[*]}|${#w8[@]}"; }; f8; echo "8 ${w8[k]}|${#w8[@]}"
        declare -A w9=([k]=v); f9() { local w9; w9[1+1]=c; echo "9 ${!w9[*]}|${w9[*]}"; (w9=(d e); echo "9 ${w9[*]}"); echo "9 ${w9[*]}"; }; f9; echo "9 ${w9[k]}|${#w9[@]}"
        declare -A wa=([k]=v); fa() { local wa; for i in 1 2; do local wa; wa+=($i); done; echo "10 ${wa[*]}|${#wa[@]}"; }; fa; echo "10 ${wa[k]}|${#wa[@]}"
        fb() { declare -gA xb; }; xb=(p q); echo "11 ${xb[*]}|${#xb[@]}"
        fc() { local -A event; event[type]=click; event+=([b]=2); echo "12 ${event[type]}|${#event[@]}"; }; fc; echo "12 ${#event[@]}"
        declare -n rd=md; declare -A rd=([a]=1); rd=(k v); echo "13 ${md[k]}|${#md[@]}"
        fe() { local -A me=([a]=1); { :; } 2>/dev/null; unset me; me[0]=x; echo "14 ${me[0]}|${#me[@]}"; }; fe; echo "14 ${#me[@]}"
        declare -A wf=([k]=v); ff() { local wf; { :; } 2>/dev/null; unset wf; wf=(a b); echo "15 ${wf[*]}|${#wf[@]}"; }; ff; echo "15 ${wf[k]}|${#wf[@]}"
        declare -A wg=([k]=v); fg1() { local wg; echo "16 ${wg[*]-none}|${wg[@]:-none}|${wg[*]+some}|${#wg[@]}"; local -a wh=(1); unset wh; echo "16 ${wh[*]-none}|${wh[@]+some}"; }; fg1; echo "16 ${wg[*]-none}"
        """);

    // The operators on a whole array see a scalar as its one element; `declare -gA` through a nameref is its target's kind
    // after the function too. REGRESSION: `declare -A o; f() { local o=v; echo "${o[*]+some}"; }` said nothing.
    [SkippableFact]
    public Task AScalarIsOneElement_AndAGlobalKindGoesToTheNamerefsTarget() => AssertOracle.EqualAsync(
        """
        declare -A o1=([a]=1); f1() { local o1=$1; echo "1 ${o1[*]+some}|${o1[@]:+some}|${o1[*]-none}|${o1[@]:-none}|${o1[*]}"; }; f1 v; f1 ''; echo "1 ${o1[*]-none}"
        s2=abc; echo "2 ${s2[@]+some}|${s2[*]:-none}|${u2[@]+some}|${u2[*]-none}"
        (set -u; s3=x; echo "3 ${s3[@]+some}|${u3[@]+some}|${u3[*]-none}|${u3[@]:-none}")
        declare -n q4=z4; k4() { declare -gA q4=([a]=1); }; k4; q4=(k v); echo "4 ${z4[k]}|${#z4[@]}"
        declare -n q5=z5; k5() { declare -gA q5; }; k5; q5=(k v); echo "5 ${z5[k]}|${#z5[@]}"
        declare -n q6=z6; declare -A q6; q6=(k v); echo "6 ${z6[k]}|${#z6[@]}"
        z7=s; declare -n q7=z7; declare -A q7; q7[k]=v; echo "7 ${z7[0]}|${z7[k]}|${#z7[@]}"
        """);

    // In a function, redeclaring a local array with a scalar initializer (`local w; w=(a b); local w=z`, also with
    // `local -a` and `+=`) keeps the array and writes element 0, while a first-time `local w=z` shadows a caller's
    // array with a scalar.
    [SkippableFact]
    public Task LocalRedeclareWithScalar_WritesElementZeroOfLocalArray() => AssertOracle.EqualAsync(
        """
        f1() { local w; w=(a b); local w=z; declare -p w; }; f1
        f2() { local -a w; w=(a b); local w=z; declare -p w; }; f2
        f3() { local -a w=(a b); local -a w=z; declare -p w; }; f3
        f4() { local -a w=(a b); local w=z; declare -p w; }; f4
        f5() { local w; w=(a b); local w+=z; declare -p w; }; f5
        f6() { local -a w=(a b); local w+=z; declare -p w; }; f6
        f7() { local -a w=z; declare -p w; }; f7
        f8() { local w; w=(a b); local -i w=2+3; declare -p w; }; f8
        w=(outer1 outer2); f9() { local w=z; declare -p w; }; f9; declare -p w
        w2=(o1 o2); f10() { local -a w2=z; declare -p w2; }; f10; declare -p w2
        """);

    // `m+=([5]=x)` on an indexed array keeps the existing elements and applies the subscripts (whether or not the name
    // was associative in another function). REGRESSION: after a function's `local -A m`, `BashAssoc.Merge` dropped the
    // indexed elements (0 1); without the function, `[5]=x` was appended as literal text.
    [SkippableFact]
    public Task KeyedAppend_OnAnIndexedArray_PreservesElementsAndAppliesSubscripts() => AssertOracle.EqualAsync(
        """
        f1() { local -A m; m[a]=1; }; f1; m=(1 2); m+=([5]=x); echo "1 ${!m[*]}|${m[*]}"
        m2=(1 2); m2+=([5]=x); echo "2 ${!m2[*]}|${m2[*]}"
        m3=([1]=a [3]=b); m3+=([5]=x [1]=c); echo "3 ${!m3[*]}|${m3[*]}"
        s4=hi; s4+=([2]=x); echo "4 ${!s4[*]}|${s4[*]}"
        m5=(a b); m5+=([0]=z); echo "5 ${!m5[*]}|${m5[*]}"
        m6=(a b); m6+=([-1]=z); echo "6 ${!m6[*]}|${m6[*]}"
        m7=(1 2); n=5; m7+=([n]=x [0]=a); echo "7 ${!m7[*]}|${m7[*]}"
        m8=(1 2); i=3; m8+=([$i]=x); echo "8 ${!m8[*]}|${m8[*]}"
        m9=(a b); m9+=([010]=x); echo "9 ${!m9[*]}|${m9[*]}"
        declare -ai m10=(1 2); m10+=([5]=2+3); echo "10 ${!m10[*]}|${m10[*]}"
        g11() { m11+=([5]=x); }
        f11a() { local -A m11=([a]=1); g11; echo "11a ${m11[a]}|${m11[5]}|${#m11[@]}"; }; f11a
        f11b() { local -a m11=(1 2); g11; echo "11b ${!m11[*]}|${m11[*]}"; }; f11b
        declare -A m12=([a]=1); eval 'm12+=([010]=x)'; echo "12 ${m12[010]}|${#m12[@]}"
        i=0; m13=(a); m13+=([i++]=x [i++]=y); echo "13 $i|${m13[*]}"
        """);
}
