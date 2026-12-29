using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>A redirected compound (<c>{ …; } 2&gt;/dev/null</c>, <c>if …; fi &gt;f</c>, <c>while …; done &lt;&lt;&lt; x</c>)
/// runs in the current shell: an array element it assigns survives. It ran in a child PowerShell scope, which kept
/// scalars (in <c>$env:</c>) but dropped arrays.</summary>
public class RedirectedCompoundScopeTests
{
    [SkippableFact]
    public Task RedirectedCompound_KeepsArrayAssignments() => AssertOracle.EqualAsync(
        "if true; then a[1]=x; fi 2>/dev/null; declare -p a\n{ b[1]=y; b+=(z); } >/dev/null; declare -p b\n"
        + "for i in 1 2; do c[i]=$i; done 2>&1; declare -p c\n"
        + "f() { { q[2]=w; } 2>/dev/null; declare -p q; }; f\n"
        + "(d[1]=sub) 2>/dev/null; declare -p d 2>/dev/null || echo d-unset\n"
        + "case k in k) e=(1 2) ;; esac 2>/dev/null; declare -p e");

    // `{ ...; } < file` and `< "$f"` run in the current shell: array and associative-array writes survive, a `return`
    // in the body leaves an enclosing function, a missing file fails with status 1 without running the body, and
    // `( ... ) < file` remains isolated. REGRESSION: PsBuild.InputRedirectGuard ran in `& { }`, dropping array writes.
    [SkippableFact]
    public Task InputRedirectedBraceGroup_KeepsArrayWritesAndStillHonorsReturnAndMissingFile() => AssertOracle.EqualAsync(
        """
        cd "$(mktemp -d)"
        printf '1\n2\n' > p
        a=(); { while read l; do a+=("$l"); done; } < p; echo "1 ${#a[@]} ${a[*]}"
        a=(); { read x; a[0]=$x; } < p; echo "2 ${#a[@]} ${a[*]}"
        f=p
        a=(); { while read l; do a+=("$l"); done; } < "$f"; echo "3 ${#a[@]} ${a[*]}"
        a=(); { read x; a[0]=$x; } < "$f"; echo "4 ${#a[@]} ${a[*]}"
        declare -A m=(); { while read l; do m[$l]="v$l"; done; } < p; echo "5 ${#m[@]} ${m[1]} ${m[2]}"
        declare -A m2=(); { while read l; do m2[$l]="v$l"; done; } < "$f"; echo "6 ${#m2[@]} ${m2[1]} ${m2[2]}"
        fn() {
          local -a la=()
          { while read l; do la+=("$l"); done; } < p
          echo "7 ${#la[@]} ${la[*]}"
          { read y; return 6; } < p
          echo "never"
        }
        fn; echo "8 $?"
        ran=0; { ran=1; a=(bad); } < missing 2>/dev/null; echo "9 $? $ran ${#a[@]}"
        a=(); ( while read l; do a+=("$l"); done ) < p; echo "10 ${#a[@]}"
        declare -A m3=(); ( while read l; do m3[$l]=x; done ) < p; echo "11 ${#m3[@]}"
        printf 'q1\nq2\n' > q
        printf 'r1\n' > r
        b=(); { { { read a; b[0]=$a; } < p; read c; b[1]=$c; } < q; read d; b[2]=$d; } < r; echo "12 ${#b[@]} ${b[*]}"
        exec 3< p
        a=(); { read x; a[0]=$x; read y; a[1]=$y; } <&3; echo "13 ${#a[@]} ${a[*]}"
        exec 3<&-
        a=(); { read x; a[0]=$x; echo "$x"; } < p > out; echo "14 ${#a[@]} ${a[*]} $(cat out)"
        printf 'hi\n' | { read x; echo "15 $x"; }
        """);
}
