using PsBash.Differential.Tests.Oracle;
using PsBash.Testing;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// Silent wrong output found by replaying recorded agent commands: an empty pipe into <c>rg</c> searched the folder and
/// into <c>paste -s</c> wrote nothing; <c>fold</c> counted characters; <c>grep -c x DIR</c> left out its count;
/// <c>ls</c> did not follow the locale's order.
/// </summary>
public class TextToolEdgeDifferentialTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60));

    // The oracle may have no rg, so this one states what ripgrep 14 does.
    [SkippableFact]
    public async Task Rg_AnEmptyPipe_IsAnEmptyInput()
    {
        var runner = PsBashRunner.Create().WithTimeout(60);
        Skip.If(runner.TryResolveBinary() is null, "ps-bash binary not found -- build PsBash.Shell first");
        var ps = await runner.RunScriptAsync("d=$(mktemp -d); cd \"$d\"; echo needle > f.txt; true | rg needle; echo \"rc=$?\"; cd /; rm -r \"$d\"");
        Assert.Equal("rc=1\n", ps.Stdout.Replace("\r\n", "\n"));
    }

    [SkippableTheory]
    [InlineData("true | paste -sd' '")]
    [InlineData("true | paste -sd, -")]
    [InlineData("true | paste -s - -")]
    [InlineData("true | paste")]
    [InlineData("x=$(true | paste -sd+); echo \"[$x]\"")]
    public Task Paste_AnEmptyPipe(string script) => Eq(script);

    [SkippableTheory]
    [InlineData(@"printf 'a\tbcdefghijk\n' | fold -w 9")]
    [InlineData(@"printf 'a\tb\n' | fold -w 4")]
    [InlineData(@"printf 'a\tbcd\n' | fold -b -w 3")]
    [InlineData(@"printf 'aa bb cc\n' | fold -s -w 4")]
    [InlineData(@"printf 'aa\tbb cc\n' | fold -s -w 9")]
    [InlineData(@"printf 'é é—x\n' | fold -w 3")]
    [InlineData(@"printf 'é\n' | fold -w 1 | od -An -tx1")]
    [InlineData(@"printf 'abc\b\bdef\n' | fold -w 4 | od -An -c")]
    [InlineData(@"printf 'abcdefgh ij' | fold -s -w 4")]
    [InlineData(@"printf '\n\nab\n   abc\n' | fold -s -w 4")]
    [InlineData(@"cd ""$(mktemp -d)""; printf 'aaaa bbbb\n' > f; fold -s -w 5 f")]
    public Task Fold_CountsBytesAndColumns(string script) => Eq(script);

    [SkippableTheory]
    [InlineData("grep -c x d")]
    [InlineData("grep -L x d")]
    [InlineData("grep -l x d")]
    [InlineData("grep -c x d f")]
    [InlineData("grep -s -c x d f")]
    public Task Grep_AFolder_IsReadAsEmpty(string command) => Eq("cd \"$(mktemp -d)\"; mkdir d; echo x > f; " + command + "; echo $?");

    // `... | xargs grep x 2>/dev/null` printed grep's errors: a nested command's error stream is not its wrapper's.
    [SkippableTheory]
    [InlineData("printf 'n1\\nn2\\n' | xargs grep -l x 2>/dev/null; echo $?")]
    [InlineData("printf 'n1\\nn2\\n' | xargs cat 2>&1 | sed 's/^/E:/'")]
    [InlineData("printf 'n1\\n' | xargs cat 2> err; echo $?; cat err")]
    [InlineData("printf 'n1\\n' | xargs -I{} cat {} 2>/dev/null; echo $?")]
    [InlineData("{ printf 'n1\\n' | xargs cat; } 2>/dev/null; echo $?")]
    [InlineData("x=$(printf 'f\\nn1\\n' | xargs -n1 cat 2>/dev/null); echo \"[$x]\"")]
    [InlineData("find f -exec cat nofile {} \\; 2>/dev/null; echo $?")]
    [InlineData("find f -exec cat nofile {} + 2> err; echo $?; cat err")]
    [InlineData("find f -exec sh -c 'echo out; echo err >&2' \\; 2>/dev/null")]
    [InlineData("printf 'f\\n' | xargs sh -c 'echo out; echo err >&2' 2>/dev/null")]
    public Task AChildsErrors_FollowTheRedirectOfItsWrapper(string command) =>
        Eq("cd \"$(mktemp -d)\"; echo x > f; " + command);

    // head, tail, sort and uniq took the producer's lines for file names when `<( )` was their only file.
    [SkippableTheory]
    [InlineData("tail -c 5 <(printf abcdefg)")]
    [InlineData("tail -n 3 <(true); echo $?")]
    [InlineData("head -c 5 <(true); echo $?")]
    [InlineData("head -n 1 <(printf 'f\\ng\\n')")]
    [InlineData("sort <(printf 'f\\nb\\n')")]
    [InlineData("sort -u <(cat f f) | uniq -c")]
    [InlineData("uniq <(printf 'a\\na\\nb')")]
    public Task AProcessSubstitution_IsAFileOperand(string command) =>
        Eq("cd \"$(mktemp -d)\"; echo x > f; " + command);

    [SkippableTheory]
    [InlineData("printf 'a\\nb\\n' | sed 's/a/x/g;zz'; echo $?")]
    [InlineData("printf 'a\\nb\\n' | sed 'pp'; echo $?")]
    [InlineData("printf 'a\\nb\\n' | sed -n '1{p # c\n}'; echo $?")]
    [InlineData("printf 'a\\nb\\n' | sed -n '1 p ; 2 {p}'; echo $?")]
    public Task Sed_ACommandEndsAtItsLetter(string command) => Eq(command);

    [SkippableFact]
    public Task Find_PrintsEveryDigitOfATime() =>
        Eq("cd \"$(mktemp -d)\"; echo x > f; [ \"$(stat -c %.9Y f)0\" = \"$(find f -printf %T@)\" ] && echo same");

    [SkippableTheory]
    [InlineData("C")]
    [InlineData("C.UTF-8")]
    public Task Ls_FollowsTheLocale(string locale) =>
        Eq("cd \"$(mktemp -d)\"; touch b A c.x B2 _d a1 Z.a; mkdir q; touch q/r q/S; export LC_ALL=" + locale
            + "; ls; ls -r; ls -X; ls b A c.x B2; ls -d q A; ls q");

    /// <summary>A pipeline's status is its LAST command's: an error of an earlier one, hidden or not, leaves it alone.</summary>
    [SkippableTheory]
    [InlineData("cat nofile 2>/dev/null | head -5 || echo fell-back")]
    [InlineData("ls nofile 2>/dev/null | sort || echo fell-back")]
    [InlineData("cat nofile 2>/dev/null | cat && echo went-on")]
    [InlineData("grep q nofile 2>/dev/null | wc -l && echo went-on")]
    [InlineData("cat nofile 2>/dev/null | grep q || echo fell-back")]
    [InlineData("! cat nofile 2>/dev/null | head -1 || echo fell-back")]
    [InlineData("set -o pipefail; cat nofile 2>/dev/null | head -5 || echo fell-back")]
    public Task PipelineStatus_IgnoresAnEarlierStagesError(string script) =>
        Eq("cd \"$(mktemp -d)\"; " + script);

    /// <summary>A lone quoted parenthesis in an assignment after an operator: PowerShell counted it.</summary>
    [SkippableTheory]
    [InlineData("true && p=\"a ( b\"; echo \"$p\"")]
    [InlineData("false || p=\")\" && echo \"$p\"")]
    [InlineData("cd / && p='(' q=\"($HOME\" && echo \"$p${#q}\" | cut -c1")]
    [InlineData("p=x; true && p+=\") (\"; echo \"$p\"")]
    public Task AssignmentAfterAnOperator_MayHoldALoneParenthesis(string script) => Eq(script);

    /// <summary>A directory opens and only its read fails, so its header stands before the error.</summary>
    [SkippableTheory]
    [InlineData("head -n 1 a d a; echo $?")]
    [InlineData("tail -n 1 a d a; echo $?")]
    [InlineData("tail -n 1 a nofile a; echo $?")]
    [InlineData("head -c 1 a d; echo $?")]
    [InlineData("cat d a; echo $?")]
    [InlineData("sed -n 1p d a; echo $?")]
    [InlineData("sed p a d a; echo $?")]
    [InlineData("sed -s -n p a d a; echo $?")]
    public Task DirectoryOperand_HasItsHeaderAndReason(string command) =>
        Eq("cd \"$(mktemp -d)\"; mkdir d; printf '1\\n2\\n' > a; " + command);

    /// <summary>A link is listed as a link, with its target, also one to a directory (it was shown as that directory).</summary>
    [SkippableTheory]
    [InlineData("ls -l . | awk 'NR > 1 { print $1, $1 ~ /^d/ ? \"size\" : $5, $9, $10, $11 }' | cut -c1,11-")]
    [InlineData("ls -lF | awk 'NR > 1 { print $9, $10, $11 }'; ls -lp | awk 'NR > 1 { print $9, $10, $11 }'")]
    [InlineData("ls -l file dir none | awk '{ print substr($1, 1, 1), $9, $10, $11 }'")]
    [InlineData("ls; ls -F; ls -p; ls --group-directories-first")]
    [InlineData("ls dir; echo -; ls -F dir; echo -; ls -d dir; echo -; ls -p dir none; echo -; ls -1 dir/")]
    [InlineData("ls -ld dir/ dir | awk '{ print substr($1, 1, 1), $9, $10, $11 }'")]
    [InlineData("ls none; echo $?; ls nothing 2>/dev/null; echo $?; ls -R")]
    [InlineData("cd dir; ls -l | wc -l; ls -F .; ls -ld . | cut -c1; ls -lF ../dir/. | awk '{ print $9, $10 }'; ls -ld ../dir/. | cut -c1")]
    [InlineData("touch -d '2020-01-01' plain; touch -h -d '2021-02-03' file; ls -l file | awk '{ print $6, $7, $8 }'; ls -t plain file")]
    [InlineData("ls -d none/ 2>/dev/null; echo $?; ls -l none/ 2>/dev/null; echo $?; chmod +x plain; ln -s file two; ls -lF two | awk '{ print $9, $10, $11 }'")]
    [InlineData("ln -s loop loop; ls loop; ls -l loop | awk '{ print $9, $10, $11 }'; ls -l --group-directories-first plain dir | awk '{ print $9 }'")]
    [InlineData("mkdir real/sub; ls -ap dir; ls -aF dir/sub; ls -la dir/sub | awk 'NR > 1 { print substr($1, 1, 1), $9, $10 }'; cd dir; ls -aF; ls -la | awk 'NR > 1 { print substr($1, 1, 1), $9, $10 }'")]
    [InlineData("mkdir -p far/away; chmod 700 far; ln -s far/away near; ls -la near/ | awk 'NR > 1 { print $1, $9 }' | cut -c1-10,11-; cd near; ls -ld .. | cut -c1-10; ls -la ./ | awk 'NR == 3 { print $1 }' | cut -c1-10")]
    [InlineData("i() { ls -di \"$1\" | awk '{ print $1 }'; }; [ $(i dir) = $(i real) ] || echo own; [ $(i dir/) = $(i real) ] && echo same; [ $(ls -ai dir | awk 'NR == 1 { print $1 }') = $(i real) ] && echo dot; ls -i dir/ | awk '{ print $2 }'")]
    [InlineData("touch -h -d 2021-02-03 dir; [ \"$(ls -ldc --full-time dir/ | cut -d' ' -f6,7)\" = \"$(ls -ldc --full-time real | cut -d' ' -f6,7)\" ] && echo same; ls file/. plain/. plain/ 2>&1; echo $?")]
    [InlineData("ln -s 'a b' space; ls -l space | cut -c1; ls -l space | awk '{ print $9, $10, $11, $12 }'; ls -s dir; ls -R dir; ls -lR . | grep -c in")]
    public Task Ls_ShowsLinksAsLinks(string list)
    {
        Skip.If(OperatingSystem.IsWindows(), "making a symbolic link needs a privilege on Windows");
        return Eq("cd \"$(mktemp -d)\"; mkdir real; echo text > real/in; printf abc > plain; "
            + "ln -s real dir; ln -s plain file; ln -s gone none; ln -s real/in deep; " + list);
    }

    /// <summary>A directory's own size, checked inside the script: it depends on the filesystem.</summary>
    [SkippableFact]
    public Task LsDirectorySize_IsTheFilesystems() => Eq(
        "cd \"$(mktemp -d)\"; mkdir d; for i in $(seq 1 300); do : > d/a_long_name_that_fills_the_directory_$i; done; "
        + "[ \"$(ls -ld d | awk '{print $5}')\" = \"$(stat -c %s d)\" ] && echo same");

    /// <summary>An absolute pattern gives absolute names, whether it matched or not.</summary>
    [SkippableFact]
    public Task FileCommand_KeepsAnAbsolutePatternsNames() => Eq(
        "d=$(mktemp -d); cd \"$d\"; echo hi > a.txt; file \"$d\"/*.txt \"$d\"/zz*.png | sed \"s#$d#D#g\"; file *.txt zz*.png");

    /// <summary>After a group too, only the exit status decides.</summary>
    [SkippableTheory]
    [InlineData("{ cat nofile 2>/dev/null | head -5; } || echo X; echo $?")]
    [InlineData("if true; then cat nofile 2>/dev/null | head -5; else echo b; fi && echo ok")]
    [InlineData("for f in a; do cat nofile 2>/dev/null | head -5; done || echo X")]
    [InlineData("case a in a) cat nofile 2>/dev/null | head -5;; esac || echo X")]
    [InlineData("{ x=$(cat nofile 2>/dev/null | head -1); } || echo X")]
    [InlineData("{ echo a | grep -q b; } || echo X; { false; } || echo Y; (exit 3) || echo $?")]
    [InlineData("f() { local IFS=; v='a b'; set -- $v x; echo \"$#$*\"; read -r a b <<< 'a b'; echo \"[$a][$b]\"; }; f")]
    public Task GroupStatus_IgnoresAnEarlierStagesError(string command) => Eq(command);

    /// <summary>A file or folder without read permission is not opened: no header, and the next one is read.</summary>
    [SkippableTheory]
    [InlineData("echo x > f; chmod 000 f; head -n 1 f a; tail -n 1 f a")]
    [InlineData("mkdir f; chmod 000 f; sed p f a; echo $?; cat f; head -n 1 a f; tail -n 1 a f")]
    public Task AFileThatMayNotBeRead_HasNoHeader(string command)
    {
        Skip.If(OperatingSystem.IsWindows(), "chmod takes no read permission away on Windows");
        Skip.If(Environment.IsPrivilegedProcess, "root reads everything");
        return Eq("cd \"$(mktemp -d)\"; echo ok > a; " + command);
    }
}
