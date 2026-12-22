using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A word stays what bash makes of it all the way to a real program, whatever starts the program. PowerShell expanded words
/// for programs a second time on Linux and macOS: <c>"$@"</c> with an argument <c>*</c> named every file, and
/// <c>$dir\\*</c> with an empty dir everything in the root. The folder holds files, so a second expansion shows.
/// <para>
/// SHOW is the ps-bash launcher, started as an external program that prints its own arguments, so the cases run on Windows
/// too. Only printing: no word is ever handed to a program that deletes or overwrites. The expected lines are bash 5.2's, with
/// bash itself as the program (<c>sudo</c> is a program like any other and is not started).
/// </para>
/// </summary>
public class StartedProgramTests
{
    private const string Setup = @"cd ""$(mktemp -d)"" || exit 1; : > a.txt; : > b.txt; mkdir sub; : > sub/c.txt; v='*'; e=; set -- '*' '~' 'a b' '?.txt'; ";

    [SkippableTheory]
    [InlineData("quoted words",
        @"SHOW '*' ""*"" \* '~' \~ ""$v"" ""$v.txt"" '[ab].txt' ""~/x""; SHOW . -name '*.txt'",
        @"<*><*><*><~><~><*><*.txt><[ab].txt><~/x>", @"<.><-name><*.txt>")]
    [InlineData("a pattern the shell expands once",
        @"SHOW *.txt '*'.txt ""$v""*; SHOW *; for i in *.txt; do SHOW ""$i"" '*'; done",
        @"<a.txt><b.txt><*.txt><**>", @"<a.txt><b.txt><sub>", @"<a.txt><*>", @"<b.txt><*>")]
    [InlineData("a backslash before a pattern",
        @"SHOW \\* $e\\* ""$e""\\* \\\\* $e\\*/x",
        @"<\*><\*><\*><\\*><\*/x>")]
    [InlineData("positional parameters",
        @"SHOW ""$@""; SHOW x""$@""y",
        @"<*><~><a b><?.txt>", @"<x*><~><a b><?.txty>")]
    [InlineData("beside a substitution that makes a matching file",
        @"set -- '*.new' ; SHOW ""$@"" ""$(: > made.new)"" ""$(echo '*' x)"" end",
        @"<*.new><><* x><end>")]
    [InlineData("an array",
        @"a=(""$@"" '*.txt'); SHOW ""${a[@]}""; SHOW ""${a[@]:1:2}"" ""${a[1]}""",
        @"<*><~><a b><?.txt><*.txt>", @"<~><a b><~>")]
    [InlineData("a split variable",
        @"set -f; w='* ~ ?.txt'; SHOW $w; set +f; t='~ x'; SHOW $t",
        @"<*><~><?.txt>", @"<~><x>")]
    [InlineData("assignment in front",
        @"A=1 SHOW '*' ""$@""",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("reading a pipe",
        @"echo in | SHOW '*' ""$@""",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("writing to a pipe",
        @"SHOW '*' ""$@"" | cat",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("in a substitution",
        @"x=$(SHOW '*' ""$@""); echo ""$x""",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("redirected",
        @"SHOW '*' ""$@"" > out; cat out; SHOW '*' ""$@"" 2>&1 | grep -v '^.ps-bash. '; SHOW ""$@"" 2>/dev/null; SHOW ""$@"" <<< in",
        @"<*><*><~><a b><?.txt>", @"<*><*><~><a b><?.txt>", @"<*><~><a b><?.txt>", @"<*><~><a b><?.txt>")]
    [InlineData("xargs",
        @"printf '%s\n' '*' '~' | xargs SHOW '*'",
        @"<*><*><~>")]
    [InlineData("xargs -I",
        @"printf '%s\n' '*' '~' | xargs -I{} SHOW {} '*' x{}",
        @"<*><*><x*>", @"<~><*><x~>")]
    [InlineData("find -exec",
        @"find . -name 'a.*' -exec SHOW {} '*' '~' \;; find . -name 'a.*' -exec SHOW '*' {} +",
        @"<./a.txt><*><~>", @"<*><./a.txt>")]
    [InlineData("env",
        @"env SHOW '*' ""$@""; env A=1 SHOW '*' ""$@""",
        @"<*><*><~><a b><?.txt>", @"<*><*><~><a b><?.txt>")]
    [InlineData("command",
        @"command SHOW '*' ""$@""",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("exec",
        @"(exec SHOW '*' ""$@"")",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("time",
        @"{ time SHOW '*' ""$@""; } 2>/dev/null",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("timeout",
        @"timeout 60 SHOW '*' ""$@""",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("nohup",
        @"nohup SHOW '*' ""$@"" 2>/dev/null </dev/null",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("background",
        @"SHOW '*' ""$@"" & wait",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("a function",
        @"f() { SHOW ""$@""; }; f '*' ""$@""",
        @"<*><*><~><a b><?.txt>")]
    [InlineData("a program named by a variable",
        @"p=PATH_OF; $p SCRIPT '*' ""$@""; ""$p"" SCRIPT '*' ""$@""",
        @"<*><*><~><a b><?.txt>", @"<*><*><~><a b><?.txt>")]
    [InlineData("a command in an array",
        @"c=(PATH_OF SCRIPT); ""${c[@]}"" '*' ""$@""; set -- PATH_OF SCRIPT ""$@""; ""$@""; ""$@"" $e\\*",
        @"<*><*><~><a b><?.txt>", @"<*><~><a b><?.txt>", @"<*><~><a b><?.txt><\*>")]
    [InlineData("operands of the program find",
        @"find . -name '*.txt' | sort; find . -name ""$v.txt"" -path './s*'",
        @"./a.txt", @"./b.txt", @"./sub/c.txt", @"./sub/c.txt")]
    public Task Arguments_AreBashs(string way, string script, params string[] expected) => Compare(way, script, expected);

    /// <summary>No Windows file can have these names.</summary>
    [SkippableTheory]
    [InlineData("a file whose name is a pattern",
        @": > '*'; : > '~'; SHOW *; for i in *; do SHOW ""$i""; done; find . -name '[*]' -exec SHOW {} \;; set -- *; SHOW ""$@""",
        @"<*><a.txt><b.txt><sub><~>", @"<*>", @"<a.txt>", @"<b.txt>", @"<sub>", @"<~>", @"<./*>", @"<*><a.txt><b.txt><sub><~>")]
    public Task Arguments_AreBashs_Unix(string way, string script, params string[] expected)
    {
        Skip.If(OperatingSystem.IsWindows(), "no file on Windows can be called *");
        return Compare(way, script, expected);
    }

    private static async Task Compare(string way, string script, string[] expected)
    {
        Skip.If(AssertOracle.PsBashPath is null, "ps-bash binary not built");
        string program = "'" + AssertOracle.PsBashPath!.Replace('\\', '/') + "'";
        string text = (Setup + script).Replace("SHOW", "PATH_OF SCRIPT")
            .Replace("SCRIPT", "-c 'printf \"<%s>\" \"$@\"; echo' show").Replace("PATH_OF", program);
        var result = await AssertOracle.RunPsBashOnlyAsync(text, TimeSpan.FromMinutes(2));
        var lines = result.Stdout.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        Assert.True(expected.SequenceEqual(lines), $"{way}: {script}\nbash:\n{string.Join('\n', expected)}\nps-bash:\n{result.Stdout}\n{result.Stderr}");
    }
}
