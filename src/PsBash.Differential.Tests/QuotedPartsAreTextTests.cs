using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// What a script quotes is text: no pattern, no home directory, no PowerShell drive. Three faults that could make a command
/// act on files the script never named, side by side with bash's recorded answers. Every script works in a new folder
/// with files it made itself, and only prints, reads and writes there: no word is ever given to a command that removes or
/// moves. That those get the same operands is in <c>Cmdlets.Tests/LiteralOperandTests</c>. The words themselves, about 700
/// of them, are in <see cref="WordShapeTests"/>.
/// </summary>
public class QuotedPartsAreTextTests
{
    private static Task Eq(string script, bool allowNonWindowsNames = false)
        => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(60), allowNonWindowsNames: allowNonWindowsNames);

    /// <summary>The words of <see cref="WordShapeTests"/>, wherever bash expands a word: a list, an array, a function's arguments, the positional parameters.</summary>
    [SkippableFact]
    public Task ListsArraysAndArguments()
        => Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir sub \"d[1]\" d1; for n in \"a[b]\" ab \"photo[1].jpg\" photo1.jpg z.txt sub/m.txt \"d[1]/f\" d1/f; do echo \"in $n\" > \"$n\"; done; p() { printf '<%s>' \"$@\"; echo; }; x='a[b]'; e=; s='*'; f='photo[1]'; ext=.jpg; pat='*.txt'; d=sub; for i in \"$x\"$e; do p \"$i\"; done; for i in \"$f\"$ext '*'$e \"$d\"/$pat; do p \"$i\"; done\n"
            + "a=(\"$x\"$e '*'$e); a+=(\"$f\"$ext); a[5]=\"$x\"$e; p \"${a[@]}\"; declare -a b=(\"$x\"$e \\*$e); p \"${b[@]}\"\n"
            + "g() { local v=\"$x\"$e; p \"$v\" \"$x\"$1 \"$1\"$2; }; g ''; g '*' ''; set -- \"$x\"$e '*'$e; p $# \"$@\"");

    /// <summary>What another command, a program and a nested command receive.</summary>
    [SkippableFact]
    public Task CommandsThatRunCommands()
        => Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir sub \"d[1]\" d1; for n in \"a[b]\" ab \"photo[1].jpg\" photo1.jpg z.txt sub/m.txt \"d[1]/f\" d1/f; do echo \"in $n\" > \"$n\"; done; p() { printf '<%s>' \"$@\"; echo; }; x='a[b]'; e=; s='*'; f='photo[1]'; ext=.jpg; pat='*.txt'; d=sub; printf '%s\\n' \"$x\"$e '*'$e | cat; command printf '%s\\n' \"$x\"$e; env printf '%s\\n' \"$x\"$e '*'$e; c=printf; $c '%s\\n' \"$f\"$ext\n"
            + "eval 'p \"$x\"$e \"*\"$e'; p $(printf '%s ' \"$x\"$e); echo q | xargs printf '%s-%s\\n' \"$x\"$e '*'$e; find z.txt -exec printf '%s\\n' \"$x\"$e {} \\;\n"
            + "cat \"$x\"$e \"$f\"$ext; cat < \"$f\"$ext; wc -c < \"$x\"$e; echo \"$(< 'a[b]')\" \"$(<\"$f\"$ext)\"; [ \"$x\"$e = 'a[b]' ] && echo same; V='*'$e printenv V");

    /// <summary>Where bash does not expand a pattern at all, or matches text with it.</summary>
    [SkippableFact]
    public Task AssignmentsCaseAndRedirects()
        => Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir sub \"d[1]\" d1; for n in \"a[b]\" ab \"photo[1].jpg\" photo1.jpg z.txt sub/m.txt \"d[1]/f\" d1/f; do echo \"in $n\" > \"$n\"; done; p() { printf '<%s>' \"$@\"; echo; }; x='a[b]'; e=; s='*'; f='photo[1]'; ext=.jpg; pat='*.txt'; d=sub; v=\"$x\"$e; p \"$v\"; export w='*'$e; p \"$w\"; declare r=\"$f\"$ext; p \"$r\"; case \"$x\"$e in 'a[b]') echo text;; *) echo other;; esac\n"
            + "case ab in \"$x\"$e) echo match;; *) echo no;; esac; [[ ab == \"$x\"$e ]] || echo no; [[ 'a[b]' == \"$x\"$e ]] && echo same\n"
            + "echo new > \"out[1]\"$e; ls out*; cat 'out[1]'; cat <<< \"$s\"$e; t=ab; case b in [$t]) echo in;; esac; [[ a == [$t] ]] && echo in; case a in [\"$t\"]) echo in;; esac");

    /// <summary>What the fix must leave alone.</summary>
    [SkippableFact]
    public Task TheUnquotedPart_IsStillSplitAndAPattern()
        => Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir sub \"d[1]\" d1; for n in \"a[b]\" ab \"photo[1].jpg\" photo1.jpg z.txt sub/m.txt \"d[1]/f\" d1/f; do echo \"in $n\" > \"$n\"; done; p() { printf '<%s>' \"$@\"; echo; }; x='a[b]'; e=; s='*'; f='photo[1]'; ext=.jpg; pat='*.txt'; d=sub; p \"$d\"/$pat \"$d/\"$pat $pat\"$e\"; y='q *.txt'; p \"$x\"$y; p \"$x\"$y\"$x\"; (IFS=:; z=':*.txt'; p \"$x\"$z); (IFS=; p \"$x\"$e $pat\"$e\"); t=ab; p [$t]\"\" a[$t]\"\"\n"
            + "(set -f; p \"$x\"$pat); (shopt -s nullglob; p \"$x\"$e '*.zz'$e \"no\"$pat \"$d\"/$pat); (GLOBIGNORE=z.txt; p \"$d\"/$pat \"\"$pat)");

    /// <summary>A quoted <c>+(</c> or <c>|</c> is text as well.</summary>
    [SkippableFact]
    public Task Extglob()
        => Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir sub \"d[1]\" d1; for n in \"a[b]\" ab \"photo[1].jpg\" photo1.jpg z.txt sub/m.txt \"d[1]/f\" d1/f; do echo \"in $n\" > \"$n\"; done; p() { printf '<%s>' \"$@\"; echo; }; x='a[b]'; e=; s='*'; f='photo[1]'; ext=.jpg; pat='*.txt'; d=sub; shopt -s extglob\n"
            + "q='+(a)*'; p \"+(a)b\"$e \"$q\"$e \"+(a)\"b* \"@(ab|z)\"*; k='a|b'; case 'a|b' in @(\"$k\"|c)) echo same;; esac; case a in @(\"$k\"|c)) echo match;; *) echo no;; esac; case a in @(\"a|b\"|c)) echo match;; *) echo no;; esac\n"
            + "t=b; p a+($t) \"a\"@(b|\"[b]\")");

    /// <summary>bash expands braces first; a quoted item, or quoted text beside the braces, stays text: <c>rm {'*',c}</c> removed every file.</summary>
    [SkippableFact]
    public Task BraceItems()
        => Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir sub \"d[1]\" d1; for n in \"a[b]\" ab \"photo[1].jpg\" photo1.jpg z.txt sub/m.txt \"d[1]/f\" d1/f; do echo \"in $n\" > \"$n\"; done; p() { printf '<%s>' \"$@\"; echo; }; x='a[b]'; e=; s='*'; f='photo[1]'; ext=.jpg; pat='*.txt'; d=sub; p {'a[b]',c} {\"a[b]\",c} {a\\[b\\],c} {'*',c} {\"$x\",c}* {'*',c}* '*'{a,b} '*'{z,a}* \"$x\"{,*} {*.txt,'*.txt'} {'photo[1]',\"a*\"}{.jpg,} \"$d\"/{*.txt,'*'} {\"$s\",z}*\n"
            + "for i in '*'{a,b}*; do p \"$i\"; done; for i in {z,q}.*; do p \"$i\"; done; for i in {'a[b]',c} \"$x\"{,*}; do p \"$i\"; done; a=({'*',\"$x\"} {z,q}*); p \"${a[@]}\"; printf '%s\\n' {'*',c} | cat");

    /// <summary><c>[ -e 'q[b]' ]</c> was true because of a file <c>qb</c>.</summary>
    [SkippableFact]
    public Task FileTests_TakeAName()
        => Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir sub \"d[1]\" d1; for n in \"a[b]\" ab \"photo[1].jpg\" photo1.jpg z.txt sub/m.txt \"d[1]/f\" d1/f; do echo \"in $n\" > \"$n\"; done; echo q > qb; for t in 'q[b]' 'q*' '*' 'd[1]' 'a[b]' 'd?'; do for o in -e -f -d -s -r -L; do [ $o \"$t\" ] && printf '%s ' \"$t$o\"; test $o \"$t\" && printf '%s ' \"$t$o\"; done; [[ -e $t ]] && printf '%s ' \"[[-e $t\"; [[ -f \"$t\" ]] && printf '%s ' \"[[-f $t\"; [[ -d $t ]] && printf '%s ' \"[[-d $t\"; done; echo");

    // No match, one, two; a name that is no file, a folder, an empty file; the pattern beside a quoted variable.
    private static readonly string[] PatternWords =
        ["*.none", "*.log", "*.txt", "fold*", "dirs*", "*.empty", "?ne.log", "[o]ne.log", "sub/*", "\"$d\"/*.log", "$d/*.log", "\"$d\"/*.txt", "\"$d\"/*.none"];

    private const string PatternFiles =
        "cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir folder dirs1 dirs2 sub two; for n in one.log a.txt b.txt sub/m.log two/a.txt two/b.txt; do echo x > $n; done; : > no.empty; d=sub; s() { printf '%s ' $1; }; ";

    /// <summary>
    /// <c>[ -e *.log ]</c>: the shell expands the pattern before <c>[</c> sees it, so one match is that file, and two are
    /// one word too many (status 2, also behind <c>!</c>). <c>[[ -e *.log ]]</c> expands nothing.
    /// </summary>
    [SkippableTheory]
    [InlineData("-e")]
    [InlineData("-f")]
    [InlineData("-d")]
    [InlineData("-s")]
    public Task FileTests_ExpandAPattern(string op)
        => Eq(PatternFiles + "{\n" + string.Concat(PatternWords.Select(w => (w.Contains("*.txt") && w != "*.txt" ? "d=two; " : "")
            + $"[ {op} {w} ]; s $?; [ ! {op} {w} ]; s $?; test {op} {w}; s $?; if [ {op} {w} ]; then s y; else s n; fi; [[ {op} {w} ]]; s $?; [[ ! {op} {w} ]]; s $?; echo\n"))
            + "} 2>/dev/null");

    /// <summary>The same words in the other places of an expression.</summary>
    [SkippableFact]
    public Task Tests_ExpandAPattern_WhereverItStands()
        => Eq(PatternFiles + "{\n"
            + "[ -n *.log ]; s $?; [ -z *.log ]; s $?; [ *.log ]; s $?; [ *.none ]; s $?; [ *.txt ]; s $?; [ *.log = one.log ]; s $?; [ one.log = *.log ]; s $?; [ one.log != *.log ]; s $?; [ '*.log' = *.log ]; s $?; [ '*.none' = *.none ]; s $?; echo\n"
            + "[ -e *.log -a -f a.txt ]; s $?; [ -d *.log -o -d fold* ]; s $?; [ -e *.log ] && s and; [ -e *.none ] || s or; [ \\( -e *.log \\) ]; s $?; [ ! \\( -e *.log \\) ]; s $?; while [ -d fold* ]; do s loop; break; done; echo\n"
            + "p='*.log'; [ -e $p ]; s $?; [ -e \"$p\" ]; s $?; [ -e '*.log' ]; s $?; [ -e \\*.log ]; s $?; [ \"$d\"/*.log = sub/m.log ]; s $?; set -f; [ -e *.log ]; s $?; set +f; echo\n"
            + "} 2>/dev/null", allowNonWindowsNames: true);

    /// <summary><c>pushd 'd[1]'</c> entered <c>d1</c>.</summary>
    [SkippableFact]
    public Task EnteringAFolder_TakesAName()
        => Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; mkdir sub \"d[1]\" d1; for n in \"a[b]\" ab \"photo[1].jpg\" photo1.jpg z.txt sub/m.txt \"d[1]/f\" d1/f; do echo \"in $n\" > \"$n\"; done; (cd 'd[1]'; cat f); (pushd 'd[1]' > /dev/null; cat f; echo \"${PWD##*/}\"; pushd ../sub > /dev/null; popd > /dev/null; cat f; pushd > /dev/null; pushd > /dev/null; cat f); (cd 'd?') 2>/dev/null || echo none; (pushd 'd?') 2>/dev/null || echo none");

    /// <summary>In bash the shell expands <c>~</c>, and only an unquoted one. Every command here read the file in the home directory.</summary>
    [SkippableFact]
    public Task Tilde_InAnOperand_IsAName()
        => Eq("cd \"$(mktemp -d)\" || exit 1; t='~'; read -r r <<< '~'; echo '~' > names; l=$(cat names); [ -e \"$HOME\" ] && echo home\n"
            + "for o in \"$t\" \"$r\" \"$l\" '~' \"~\" \\~ '~/'; do [ -e \"$o\" ] && echo \"test $o\"; [[ -d $o ]] && echo \"cond $o\"; ls -d \"$o\" 2>/dev/null; stat -c %F \"$o\" 2>/dev/null; find \"$o\" -maxdepth 0 2>/dev/null; du -s \"$o\" 2>/dev/null; readlink -f \"$o\" | grep -c '~'; (cd \"$o\") 2>/dev/null && echo \"cd $o\"; (pushd \"$o\") >/dev/null 2>&1 && echo \"pushd $o\"; done; echo done");

    /// <summary>A file whose name begins with <c>~</c>, in the current folder, is that file.</summary>
    [SkippableFact]
    public Task Tilde_FilesOfThatName()
        => Eq("cd \"$(mktemp -d)\" || exit 1; mkdir ./'~'; echo 'in here' > '~/x'; echo two >> \"~/x\"; t='~/x'; cat \"$t\"; cat < \"$t\"; cat $t; head -n 1 '~/x'; tail -n 1 \"$t\"; wc -l \"$t\"; grep two \"$t\"; sed -n 2p \"$t\"; awk 'NR==1' \"$t\"; sort \"$t\"; cut -c1 \"$t\"; md5sum \"$t\"; nl \"$t\"; tac \"$t\"; rev \"$t\"; uniq \"$t\"; paste \"$t\"; base64 \"$t\"; stat -c '%n %s' \"$t\"; ls \"$t\" '~'; find '~' -name x; echo \"$t\" | xargs cat; mapfile -t m < \"$t\"; echo \"${m[1]}\"; echo \"$(<\"$t\")\"\n"
            + "[ -f \"$t\" ] && [ -s \"$t\" ] && [ -d '~' ] && echo tests; echo 'echo sourced' > '~/s'; . '~/s'; source \"~/s\"; (cd '~' && cat x); (pushd '~' > /dev/null && cat x); touch '~n'; ls '~n' ./~n; echo t | tee '~t'; cat '~t'; cat ./~/x \"$PWD/~/x\"");

    /// <summary>The file of a redirect is a name: <c>$(&lt; -)</c> read stdin, and <c>&lt; -n</c> was an option.</summary>
    [SkippableFact]
    public Task Redirects_FilesNamedLikeAnOption()
        => Eq("cd \"$(mktemp -d)\" || exit 1; echo one > ./-n; echo two > ./-; f=-n; g=-; x=$(< -n); echo \"[$x]\"; x=$(< -); echo \"[$x]\"; x=$(< \"$f\"); echo \"[$x]\"; x=$(< $g); echo \"[$x]\"\n"
            + "cat < -n; cat < '-'; cat < \"$f\"; cat < $g; wc -l < -n; head -n 1 < -; grep -c two < \"$g\"; printenv HOME < -n > /dev/null; echo $?\n"
            + "read -r r < -; echo \"$r\"; while read -r l; do echo \"line $l\"; done < \"$f\"; mapfile -t a < -; echo \"${a[0]}\"; { cat; } < -n; (exec cat < \"$g\")");

    /// <summary>PowerShell's drives and providers: <c>Temp:x</c> read <c>/tmp/x</c>, <c>FileSystem::f</c> the file f.</summary>
    [SkippableFact]
    public Task DriveNames_AreNames()
        => Eq("cd \"$(mktemp -d)\" || exit 1; echo in > f; for o in Temp: Temp:/ Env:PATH Env: Variable:x Function: FileSystem::f FileSystem::. Alias:ls 'Microsoft.PowerShell.Core\\FileSystem::f'; do [ -e \"$o\" ] && echo \"test $o\"; ls \"$o\" 2>/dev/null; stat -c %F \"$o\" 2>/dev/null; cat \"$o\" 2>/dev/null; head -1 \"$o\" 2>/dev/null; wc -c \"$o\" 2>/dev/null; find \"$o\" 2>/dev/null; . \"$o\" 2>/dev/null; (cd \"$o\") 2>/dev/null && echo cd; done; echo done");

    /// <summary>A name with a colon is a file name; Windows keeps it for its streams.</summary>
    [SkippableFact]
    public Task ColonNames_AreFiles()
    {
        Skip.If(OperatingSystem.IsWindows(), "a colon is no file name character on Windows");
        return Eq("cd \"$(mktemp -d)\" || exit 1; LC_ALL=C; echo one > Temp:x; echo two > 'Env:PATH'; touch a:b; mkdir Temp:d; echo three | tee Temp:d/y; printf '%s\\n' *; cat Temp:x Env:PATH Temp:d/y; wc -c Env:PATH; stat -c '%n %s' Temp:x; grep one Temp:x; find Temp:d; ls Temp:d; cat a:b/../../../../../../../../../../nosuch 2>/dev/null || echo none", allowNonWindowsNames: true);
    }
}
