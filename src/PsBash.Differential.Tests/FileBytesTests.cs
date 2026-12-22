using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// What ends in a file is what bash puts there, byte for byte: every way a program's output, a file or a ps-bash command's
/// lines reach one, with CRLF text (<c>crlf</c>), no final line end (<c>nofinal</c>), binary data that is not UTF-8
/// (<c>bin</c>), nothing (<c>empty</c>), more than a pipe holds (<c>big</c>) and a program that fails half way (<c>half</c>).
/// <c>$PY emit.py K</c> is a program that is not part of ps-bash and writes the bytes of file K to stdout (to stderr with
/// <c>err</c>); <c>$PY copy.py</c> copies its stdin. Rule: <c>docs/specs/stdio-messaging.md</c> section 5.
/// </summary>
public class FileBytesTests
{
    // One script a line; each runs with every kind of data for K. The oracle recorder reads the same text.
    private const string Scripts = """
        $PY emit.py K > f
        printf x > f; $PY emit.py K >> f
        printf 'longer than what comes\n' > f; $PY emit.py K >| f
        $PY emit.py K > f; echo $?
        $PY emit.py K | cat > f
        $PY emit.py K | cat | cat > f
        $PY emit.py K | tee f > g; cmp f g && echo same
        $PY emit.py K | tee g | $PY copy.py > f
        $PY emit.py K | $PY copy.py > f
        $PY copy.py < K > f
        cat K > f
        cat < K > f
        cat K | $PY copy.py > f
        cat K K > f
        cp K f
        tee f < K > g
        $PY emit.py K err 2> f
        $PY emit.py K err 2>> f
        $PY emit.py K &> f
        $PY emit.py K err > f 2>&1
        { $PY emit.py K; } > f
        ($PY emit.py K) > f
        { $PY emit.py K err; } 2> f
        $PY emit.py K > f && $PY emit.py K >> f
        bash -c '$PY emit.py K > f'
        $PY emit.py K > f & wait
        exec 7>f; $PY emit.py K >&7; exec 7>&-
        for i in 1 2; do $PY emit.py K; done > f
        if true; then $PY emit.py K; fi > f
        command $PY emit.py K > f
        env A=1 $PY emit.py K > f
        A=1 $PY emit.py K > f
        set -- emit.py K; $PY "$@" > f
        set -- $PY emit.py K; "$@" > f
        "$PY" emit.py K > f
        head -c 100 K > f
        sed s/zz/y/ K > f
        tr z y < K > f
        head -n 9 K > f
        tail -n 9 K > f
        cp K f; sed -i.bak s/zz/y/ f
        """;

    private const string Setup = """
        cd "$(mktemp -d)" || exit 1
        export PY=$(command -v python3 || command -v python)
        printf '%s\n' 'import sys' 'd = open(sys.argv[1], "rb").read()' 's = sys.stderr if "err" in sys.argv else sys.stdout' 's.buffer.write(d)' 's.buffer.flush()' 'sys.exit(3 if sys.argv[1] == "half" else 0)' > emit.py
        printf '%s\n' 'import sys' 'while True:' '    b = sys.stdin.buffer.raw.read(4096)' '    if not b: break' '    sys.stdout.buffer.write(b)' '    sys.stdout.buffer.flush()' > copy.py
        printf 'a\r\nb\r\n' > crlf; printf 'a\r\nb' > nofinal; printf '\000\001\377\r\nA\r\n\n\000\310' > bin; : > empty; printf 'a\r\nb' > half
        $PY -c 'open("big", "wb").write(b"".join(b"line %d\r\n" % i for i in range(30000)) + b"end")'

        """;

    private const string Show = "\nwc -c < f | tr -d ' '; head -c 40 f | od -An -tx1 | tr -d ' \\n'; echo; tail -c 20 f | od -An -tx1 | tr -d ' \\n'; echo; cksum < f\n";

    public static TheoryData<string, string> Matrix()
    {
        var data = new TheoryData<string, string>();
        foreach (var script in Scripts.Split('\n'))
            foreach (var kind in new[] { "crlf", "nofinal", "bin", "empty", "big", "half" })
                data.Add(script, kind);
        return data;
    }

    [SkippableTheory]
    [MemberData(nameof(Matrix))]
    public Task File_HoldsTheBytesBashPutsThere(string script, string kind)
        => AssertOracle.EqualAsync(Setup + System.Text.RegularExpressions.Regex.Replace(script, @"\bK\b", kind) + Show, timeout: TimeSpan.FromSeconds(60));

    /// <summary>A word that turns out to be a function (defined where the emitter cannot see it), a builtin or nothing at all runs
    /// as it does without the redirect: its input, its variables, its status, its errors.</summary>
    [SkippableTheory]
    [InlineData("printf 'f() { v=1; echo a; echo e >&2; return 4; }\n' > lib; . ./lib; f > o 2> e; echo $? $v; cat o e")]
    [InlineData("printf 'f() { while read -r l; do echo \"[$l]\"; done; }\n' > lib; . ./lib; printf 'a\\nb\\n' | f > o; cat o")]
    [InlineData("printf 'f() { cat; }\n' > lib; . ./lib; printf 'a\\nb' | f > o; od -An -c o")]
    [InlineData("printf 'f() { cat; }\n' > lib; . ./lib; printf 'a\\nb' | f | tee o; echo; od -An -c o")]
    [InlineData("printf 'f() { exit 3; }\n' > lib; (. ./lib; f > o; echo no); echo $?")]
    [InlineData("printf 'f() { echo $# \"$@\"; }\n' > lib; . ./lib; f -a 'b c' '' '*' -x:y > o; cat o")]
    [InlineData("c=echo; $c -n a > o; od -An -c o; c=false; $c > o; echo $?; c='head -n 1'; printf 'a\\nb\\n' | $c > o; cat o")]
    [InlineData("'[' a = b ] > o; echo $?; '[' a = a ] > o; echo $?; '[' a = a > o 2> e; echo $?; b='['; $b a = a ] > o; echo $?")]
    [InlineData("c=cat; printf 'a\\nb\\n' | $c > o; od -An -c o; printf 'a\\r\\nb' | $c > o; od -An -c o; c=wc; printf 'a\\n\\n' | $c -l > o; tr -d ' ' < o")]
    [InlineData("nosuchprog_zz > o 2> e; echo $?; wc -c < o | tr -d ' '; grep -c 'command not found' e")]
    [InlineData("n=nosuchprog_zz; $n > o 2> e; echo $?; grep -c 'command not found' e")]
    [InlineData("printf 'f() { head -n 1; }\n' > lib; . ./lib; seq 1 2000 | f > o; echo $?; cat o; echo after")]
    [InlineData("yes | sh -c 'head -n 1' > o; cat o; echo $?")]
    [InlineData("set -o pipefail; sh -c 'echo a; exit 3' | cat > o; echo $?; cat o")]
    public Task AnyOtherCommand_IsUnchangedByWhereItsOutputGoes(string script)
        => AssertOracle.EqualAsync("cd \"$(mktemp -d)\" || exit 1; " + script, timeout: TimeSpan.FromSeconds(60));
}
