using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// <c>cd</c> to a name with a quoted or escaped part. <c>cd my\ dir</c> stayed where it was and said it had succeeded, so the
/// next command worked in the wrong folder. The scripts print the status and the folder they are in, in folders of
/// their own; nothing is removed.
/// </summary>
public class CdQuotedWordTests
{
    private const string Setup =
        "cd \"$(mktemp -d)\" || exit 1; mkdir -p top/\"my dir\"/sub top/ab \"top/x(1)\" top/\"~\" cdp/\"far dir\"; cd top; top=$PWD; n=\"my dir\"; b=b\n"
        + "r() { s=$?; p=${PWD%/}; case \"$p\" in \"$top\") echo \"$1 $s stayed\";; *) echo \"$1 $s in ${p##*/}\";; esac; cd \"$top\"; }\n";

    private static Task Eq(string script, string? sinceBash = null)
        => AssertOracle.EqualAsync(Setup + script, timeout: TimeSpan.FromSeconds(60), sinceBash: sinceBash);

    /// <summary>Every way to quote a part. The unquoted beginning made it wrong.</summary>
    [SkippableFact]
    public Task AQuotedOrEscapedPart_EntersThatFolder()
        => Eq("cd my\\ dir 2>/dev/null; r 1\n"
            + "cd my\\ dir/ 2>/dev/null; r 2\n"
            + "cd my\\ dir/sub 2>/dev/null; r 3\n"
            + "cd ./my\\ dir 2>/dev/null; r 4\n"
            + "cd ./'my dir' 2>/dev/null; r 5\n"
            + "cd ./\"my dir\" 2>/dev/null; r 6\n"
            + "cd my' 'dir 2>/dev/null; r 7\n"
            + "cd my\\ dir/'sub' 2>/dev/null; r 8\n"
            + "cd a'b' 2>/dev/null; r 9\n"
            + "cd a\"b\" 2>/dev/null; r 10\n"
            + "cd a''b 2>/dev/null; r 11\n"
            + "cd ab'' 2>/dev/null; r 12\n"
            + "cd a$'b' 2>/dev/null; r 13\n"
            + "cd ab/../'my dir' 2>/dev/null; r 14\n"
            + "cd -- my\\ dir 2>/dev/null; r 15\n"
            + "cd -- ./'ab' 2>/dev/null; r 16\n"
            + "cd -P my\\ dir 2>/dev/null; r 17\n"
            + "cd -L ./'my dir' 2>/dev/null; r 18\n"
            + "cd ../top/'ab' 2>/dev/null; r 19\n"
            + "cd \"$top\"/my\\ dir 2>/dev/null; r 20\n"
            + "cd 'my dir' 2>/dev/null; r 21\n"
            + "cd \"a\"b 2>/dev/null; r 22\n"
            + "cd ./\"$n\" 2>/dev/null; r 23\n"
            + "cd a\"$b\" 2>/dev/null; r 24\n"
            + "cd \"$n\"/'sub' 2>/dev/null; r 25\n"
            + "cd ./'x(1)' 2>/dev/null; r 26\n"
            + "cd x\\(1\\) 2>/dev/null; r 27\n"
            + "cd \\~ 2>/dev/null; r 28\n"
            + "cd '~' 2>/dev/null; r 29\n"
            + "cd ./~ 2>/dev/null; r 30\n"
            + "cd ./\\~ 2>/dev/null; r 31");

    /// <summary>It was status 0, and the script went on where it was.</summary>
    [SkippableFact]
    public Task AFolderThatIsNotThere_IsStatus1()
        => Eq("cd ./'nosuch' 2>/dev/null; r 1; cd no\\ such 2>/dev/null; r 2; cd nosuch'x'/sub 2>/dev/null && echo went on; r 3\n"
            + "(set -e; cd ./'nosuch' 2>/dev/null; echo went on); echo $?; if cd ab'x' 2>/dev/null; then echo went on; else echo refused; fi; cd ./'nosuch' 2>/dev/null || echo or");

    /// <summary>A subshell, a substitution, a function, conditions, a redirect, eval and a sourced file.</summary>
    [SkippableFact]
    public Task EveryPlaceAScriptChangesFolder()
        => Eq("(cd my\\ dir; echo \"1 $? ${PWD##*/}\"); echo \"2 $(cd ./'my dir'; echo \"$? ${PWD##*/}\")\"; f() { cd my\\ dir/sub || return 9; echo \"3 ${PWD##*/}\"; }; f; cd \"$top\"\n"
            + "if cd ./my\\ dir; then echo \"4 ${PWD##*/}\"; fi; cd \"$top\"; cd my\\ dir || exit 1; echo \"5 ${PWD##*/}\"; cd \"$top\"; cd ./'my dir' >/dev/null; r 6\n"
            + "cd my\\ dir > /dev/null 2>&1 && echo \"7 ${PWD##*/}\"; cd \"$top\"; printf '%s\\n' 'cd my\\ dir' > s.sh; . ./s.sh; r 8; eval 'cd ./\"my dir\"'; r 9\n"
            + "{ cd a'b'; echo \"10 ${PWD##*/}\"; }; cd \"$top\"; for i in 1; do cd my\\ dir; done; r 11; cd my\\ dir && cd - >/dev/null; r 12; ! cd ./'my dir'; r 13");

    /// <summary>Through CDPATH and from the home folder.</summary>
    [SkippableFact]
    public Task CdPathAndTilde()
        => Eq("CDPATH=\"$top/../cdp\"; cd far\\ dir >/dev/null; r 1; cd f'ar dir' >/dev/null; r 2; cd ./'far dir' 2>/dev/null; r 3; unset CDPATH\n"
            + "cd ~/'no such folder here' 2>/dev/null; r 4; cd ~/no\\ such\\ folder\\ here 2>/dev/null; r 5");

    /// <summary>They were right, and stay so.</summary>
    [SkippableFact]
    public Task PushdAndPopd()
        => Eq("pushd my\\ dir >/dev/null; r 1; pushd ./'my dir' >/dev/null; echo \"${PWD##*/}\"; popd >/dev/null; r 2; pushd ./'nosuch' 2>/dev/null; r 3");

    /// <summary>PowerShell started a program of that name, and cd went where its output said. The program here writes one file.</summary>
    [SkippableFact]
    public Task TheNameIsNeverRunAsACommand()
        => Eq("printf '#!/bin/sh\\necho x > \"%s/started\"\\necho \"%s/ab\"\\n' \"$top\" \"$top\" > 'my tool'; cat 'my tool' > tool; chmod +x 'my tool' tool; PATH=\"$top:$PATH\"\n"
            + "cd ./'my tool' 2>/dev/null; r 1; cd ./my\\ tool 2>/dev/null; r 2; cd to'ol' 2>/dev/null; r 3; cd my\\ tool 2>/dev/null; r 4; x=$(cd ./'my tool' 2>/dev/null); echo \"[$x]\"; cd to*l 2>/dev/null; r 5; [ -e started ] && echo started || echo not started");

    /// <summary>bash 5.3: <c>cd: null directory</c>. bash 5.2.21 answers 0 for 1 to 4 and stays.</summary>
    [SkippableFact]
    public Task AnEmptyTarget_IsAnError()
        => Eq("e=; cd '' 2>/dev/null; r 1; cd \"$e\" 2>/dev/null; r 2; cd \"$(echo)\" 2>/dev/null; r 3; cd \"$nope\" 2>/dev/null && echo went on; cd \"$e$e\" 2>/dev/null; r 4; cd .; r 5; cd ./; r 6; cd ./''; r 7", sinceBash: "5.3");
}
