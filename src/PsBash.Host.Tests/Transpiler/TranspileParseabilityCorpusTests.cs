using Xunit;

namespace PsBash.Host.Tests.Transpiler;

/// <summary>
/// Curated weak-spot corpus: one row per construct that this parseability layer must keep
/// emitting valid PowerShell for. Organized by the construct categories in
/// docs/specs/transpile-fuzz-grammar.md §3. Every row either guards a real fixed bug
/// (named in a comment) or pins a construct the grammar fuzzer also covers — the corpus is
/// the human-readable, deterministic floor under the randomized fuzzers.
///
/// Contract: each input must transpile to PowerShell that parses with zero errors
/// (ParseabilityContract branch A). A construct that does NOT yet satisfy that is a KnownGap_*
/// Skip fact at the bottom, not a silent omission.
/// </summary>
public class TranspileParseabilityCorpusTests
{
    [Theory]
    // ── 3.2 parameter expansion ───────────────────────────────────────
    [InlineData("echo ${x:-default}")]
    [InlineData("echo ${x:=default}")]
    [InlineData("echo ${x:+alt}")]
    [InlineData("echo ${x:?msg}")]
    [InlineData("echo ${x-default}")]
    [InlineData("echo ${x=default}")]
    [InlineData("echo ${x+alt}")]
    [InlineData("echo ${x?msg}")]
    [InlineData("echo ${#x}")]
    [InlineData("echo ${x#pre}")]
    [InlineData("echo ${x##pre}")]
    [InlineData("echo ${x%suf}")]
    [InlineData("echo ${x%%suf}")]
    [InlineData("echo ${x/find/rep}")]
    [InlineData("echo ${x//find/rep}")]
    [InlineData("echo ${x/#pre/rep}")]
    [InlineData("echo ${x/%suf/rep}")]
    [InlineData("echo ${x:2}")]
    [InlineData("echo ${x:2:3}")]
    [InlineData("echo ${x: -2}")]
    [InlineData("echo ${x^^}")]
    [InlineData("echo ${x,,}")]
    [InlineData("echo ${x^}")]
    [InlineData("echo ${x,}")]
    [InlineData("echo ${x@Q}")]
    [InlineData("echo ${x@U}")]
    [InlineData("echo ${x@L}")]
    [InlineData("echo ${!x}")]
    [InlineData("echo ${x:-$(date)}")]
    [InlineData("echo ${x:-`date`}")]
    // nested default word — fixed: inner ($env:y ?? "z") carried raw " into the outer "…".
    [InlineData("echo ${x:-${y:-z}}")]
    [InlineData("echo ${a:-${b:+${c:-d}}}")]
    [InlineData("echo \"${a:-${b}}\"")]
    [InlineData("echo ${x:-a b c}")]
    [InlineData("echo ${x:-\"quoted spaces\"}")]
    // ── 3.3 arrays ─────────────────────────────────────────────────────
    [InlineData("arr=(a b c); echo ${arr[0]}")]
    [InlineData("arr=(a b c); echo ${arr[@]}")]
    [InlineData("arr=(a b c); echo ${arr[*]}")]
    [InlineData("arr=(a b c); echo ${#arr[@]}")]
    [InlineData("arr=(a b c); echo ${!arr[@]}")]
    [InlineData("declare -A m; m[k]=v; echo ${m[k]}")]
    [InlineData("arr+=(d e)")]
    [InlineData("echo ${arr[@]:1:2}")]
    [InlineData("for x in \"${arr[@]}\"; do echo $x; done")]
    // ── 3.4 command substitution + compound bodies ─────────────────────
    [InlineData("echo $(date)")]
    [InlineData("echo `date`")]
    [InlineData("echo $(echo $(echo nested))")]
    // fixed: runtime-known paths go through the runtime path policy; `cd $d/sub` used to emit an
    // expression-mode `$env:d/sub` (a division) and fail outright.
    [InlineData("d=/tmp; cd $d/sub; [ -e \"$d/f\" ] && [[ -d $d ]]; while read l; do :; done < $d/f")]
    // `>&2` as an error-stream tail, in every redirect order, on simple + compound commands.
    [InlineData("echo x >&2 2>/dev/null; echo y 2>/dev/null >&2; echo z 2>&1 >&2; echo w >&2 2>&1")]
    [InlineData("echo x >f >&2; echo y 2>f >&2; echo z >&2 2>f; echo w >&2 >f")]
    [InlineData("{ echo e >&2; } 2>/dev/null; ( echo s >&2 ) 2>&1; f() { echo e >&2; }; f 2>&1 | cat")]
    [InlineData("v=$(echo cap >&2); w=\"$(f 2>&1)\"; echo x >&2 || echo fb; echo y >&2 && echo ok")]
    // fixed: a condition that runs a command is hoisted to statement position (its output streams);
    // condition LISTS parse; chains bridge a function's `return N` / a subshell's exit to $?.
    [InlineData("if echo in; then echo yes; elif grep -q x f; then :; else echo no; fi")]
    [InlineData("if ! cd /nope; then echo n; fi; if cd /tmp && echo ok; then :; fi")]
    [InlineData("while echo w; [ -n \"$x\" ]; do x=; done; until echo u; true; do :; done")]
    [InlineData("for i in 1 2; do grep -q x f || continue; echo $i && break; done")]
    [InlineData("f(){ return 3; }; f || echo fb; (exit 4) && echo no || echo yes")]
    [InlineData("x=$(if echo c; then echo b; fi); if echo p; then echo q; fi | cat")]
    [InlineData("a && if echo c; then echo d; fi || while echo e; false; do :; done")]
    [InlineData("f(){ local x=$(false); declare y=$(echo v); readonly z=$(echo r); }")]
    [InlineData("declare -i n=2+3; declare x=hello; readonly q=5 r=\"$x\"")]
    // fixed: PowerShell finds a string's (and a bareword's) $( ) end by NAIVE paren counting,
    // ignoring quotes/here-strings inside — one odd paren in quoted command text failed the
    // whole script ("Missing closing ')' in subexpression"). Quoted / glued $( ) is now a join
    // expression, never command text inside a PS string (PsEmitter.TryEmitJoinedWord).
    [InlineData("echo \"[$(echo 'a ) b')]\"")]
    [InlineData("echo \"[$(echo \"a ( b\")]\"")]
    [InlineData("x=\"$(printf '%s' ':)')\"; echo \"$x\"")]
    [InlineData("y=$(echo 'bare ) ok'); echo \"$y\"")]
    [InlineData("echo \"[${HOME:+$(echo 'x)')}]\"")]
    [InlineData("echo [$(echo ')')] pre$(echo '(')post")]
    [InlineData("echo \"a $(echo \"b $(echo 'c ) d')\") e\"")]
    // fixed: `\)` closed the $( ) early in the lexer's balanced scan.
    [InlineData("echo \"[$(echo \\))]\" [$(echo \\()]")]
    // fixed: a heredoc body inside $( ) was scanned as code — an apostrophe opened a quote,
    // a `)` closed the substitution. The commit-message idiom `git commit -m "$(cat <<'EOF' …)"`.
    [InlineData("m=\"$(cat <<'EOF'\nit's done :) (mostly\nEOF\n)\"; echo \"$m\"")]
    [InlineData("m=$(cat <<EOF\nps-bash's own $HOME\nEOF\n); echo \"$m\"")]
    [InlineData("m=\"$(cat <<-EOF\n\tit's ) tabbed\n\tEOF\n)\"; echo \"$m\"")]
    [InlineData("m=\"$(cat <<A; cat <<'B'\nit's a\nA\nit's ) b\nB\n)\"; echo \"$m\"")]
    [InlineData("v=$( (( n = 1 << 3 )); echo \"$n it's\" ); echo \"$v\"")]
    // fixed: a quoted/escaped paren inside an extglob closed it early (naive paren count).
    [InlineData("shopt -s extglob; case $w in @('a)'|b)) echo y ;; @(x\\(y)) echo z ;; esac")]
    // extglob matching: case → switch -Regex, [[ == ]] → -cmatch, ${v%pat} / ${v//pat/r}; a `'` in
    // a converted pattern must survive the single-quoted PS string (SqEsc).
    [InlineData("shopt -s extglob; case $w in !(*.log|x)) echo a ;; +(\"it's\")) echo b ;; *) echo c ;; esac")]
    [InlineData("[[ $w == !(*.log) ]] && [[ $w != @(a|b) ]] && echo ok")]
    [InlineData("[[ $w == @(\"it's\"|x) ]] && echo q")]
    [InlineData("v=a.tar.gz; echo ${v%.@(gz|bz2)} ${v##+(a)} ${v//@(a|z)/Y} ${v#!(a)}")]
    [InlineData("!(false); if !(false); then echo neg; fi")]
    // compound bodies — fixed: switch/foreach/if statement can't head a pipe ("empty pipe element").
    [InlineData("echo $(case $x in a) echo A;; esac)")]
    [InlineData("echo $(for i in 1 2; do echo $i; done)")]
    [InlineData("echo $(if true; then echo y; fi)")]
    [InlineData("echo $(while false; do echo x; done)")]
    [InlineData("echo $(cat <<EOF\nbody\nEOF\n)")]
    [InlineData("y=$(grep foo bar | head -1)")]
    // ── 3.5 arithmetic ─────────────────────────────────────────────────
    [InlineData("echo $((1+2))")]
    [InlineData("echo $((2**10))")]
    [InlineData("echo $((a>b?a:b))")]
    [InlineData("(( i++ ))")]
    [InlineData("(( x = 5 ))")]
    [InlineData("for ((i=0;i<3;i++)); do echo $i; done")]
    [InlineData("echo $(( ${#arr[@]} + 1 ))")]
    // ── 3.6 test expressions ───────────────────────────────────────────
    [InlineData("[ -f /etc/passwd ]")]
    // quoted operand to a unary file test — fixed: emitted ""$env:file"" (double-wrapped).
    [InlineData("[ -f \"$file\" ]")]
    [InlineData("[ -s \"$dir/x\" ]")]
    [InlineData("[ -d \"$HOME\" ]")]
    // for-in list mixing $'…' + brace expansion — fixed: FormatForItem re-quoted PS values.
    [InlineData("for f in $'a\\tb' {x.txt,y.txt}; do echo $f; done")]
    [InlineData("[ -z \"$x\" ]")]
    [InlineData("[ \"$a\" = \"$b\" ]")]
    [InlineData("[ $n -eq 0 ]")]
    [InlineData("[[ -d /tmp ]]")]
    [InlineData("[[ $x == pat* ]]")]
    [InlineData("[[ $x =~ ^[0-9]+$ ]]")]
    [InlineData("[[ $a && $b ]]")]
    [InlineData("[[ ! -e foo ]]")]
    // POSIX combinators — fixed: multi-clause -a/-o fell through to bare-operand fallback.
    [InlineData("[ a = b -a c = d ]")]
    [InlineData("[ -f x -o -d y ]")]
    [InlineData("[ -f x -a -r x -a -w x ]")]
    // ── 3.7 brace expansion ────────────────────────────────────────────
    [InlineData("echo {a,b,c}")]
    [InlineData("echo {1..5}")]
    [InlineData("echo {01..10}")]
    [InlineData("echo {1..10..2}")]
    [InlineData("echo {a,b}{1,2}")]
    [InlineData("echo pre{a,b}post")]
    [InlineData("echo {a,{b,c},d}")]
    // brace item containing a quote — fixed: @('a','b'c'd') was a PS parse error.
    [InlineData("echo {a,b'c'd}")]
    [InlineData("echo pre{a,b'c'd}post")]
    // out-of-int-range brace tuple integer — fixed: int.Parse OverflowException.
    [InlineData("echo {10000000000,2}")]
    // ── 3.1 quoting / word seams ───────────────────────────────────────
    [InlineData("echo $'ansi\\nC'")]
    [InlineData("echo \"a\"'b'\"c\"")]
    [InlineData("echo \"$x\"y")]
    [InlineData("echo \"price: \\$5\"")]
    [InlineData("echo '#notcomment'")]
    [InlineData("echo foo#bar")]
    [InlineData("x='a b'; echo $x")]
    [InlineData("x='a b'; echo \"$x\"")]
    // ── 3.9 heredocs ───────────────────────────────────────────────────
    [InlineData("cat <<EOF\nhello $USER\nEOF")]
    [InlineData("cat <<'EOF'\nliteral $x\nEOF")]
    [InlineData("cat <<-EOF\n\tindented\n\tEOF")]
    [InlineData("cat <<<\"here string\"")]
    [InlineData("cat <<EOF\nline with \"quotes\" and 'ticks' and $(cmd)\nEOF")]
    [InlineData("cat <<EOF && echo after\nbody\nEOF")]
    // expanding heredoc with parameter-expansion operators — fixed: ${x:-fb} inside
    // an expanding heredoc emitted $env:x:-fb (operator body treated as the var name).
    [InlineData("cat <<EOF\nval=${x:-fallback}\nEOF")]
    [InlineData("cat <<EOF\nu=${x^^} p=${x#pre} n=${x:-${y:-z}}\nEOF")]
    // expanding heredoc command substitution — fixed: raw $(cmd)/`cmd` leaked into
    // the interpolating @"..."@ and executed as PowerShell (injection). Now transpiled.
    [InlineData("cat <<EOF\nnow is $(echo hi)\nEOF")]
    [InlineData("cat <<EOF\nnow is `echo hi`\nEOF")]
    [InlineData("cat <<EOF\nliteral \\$(echo hi) and \\`tick\\`\nEOF")]
    // ── 3.8 redirections ───────────────────────────────────────────────
    [InlineData("cmd 2>&1")]
    [InlineData("cmd &> /tmp/f")]
    [InlineData("cmd >| /tmp/f")]
    [InlineData("cmd 1>&2")]
    [InlineData("diff <(sort a) <(sort b)")]
    [InlineData("cmd > /dev/null 2>&1")]
    // subshell input redirect — fixed: `(cmd) < file` fell to the raw 0<file
    // fallback ("'<' is reserved for future use"). Now Get-Content | & {...}.
    [InlineData("(cat foo) < bar")]
    [InlineData("(while read l; do echo $l; done) < input.txt")]
    // ── 3.10 control flow / lists ──────────────────────────────────────
    [InlineData("if true; then echo y; elif false; then echo m; else echo n; fi")]
    [InlineData("while read l; do echo $l; done")]
    [InlineData("until [ $i -gt 3 ]; do (( i++ )); done")]
    [InlineData("case $x in a|b) echo ab;; *) echo other;; esac")]
    [InlineData("f() { echo $1; }")]
    [InlineData("function g { echo hi; }")]
    [InlineData("( cd /tmp && ls )")]
    [InlineData("{ echo a; echo b; }")]
    [InlineData("a | b | c")]
    [InlineData("a |& b")]
    [InlineData("! grep foo file")]
    [InlineData("a && b || c")]
    [InlineData("true && { echo y; }")]
    // ── 3.11 special vars / env prefix / declare ───────────────────────
    [InlineData("echo $? $@ $# $1 $$ $! $- $_ $0 ${10}")]
    [InlineData("FOO=bar BAZ=qux cmd")]
    // variable in command position — fixed: emitted unparseable `$env:CMD hello`.
    [InlineData("CMD=echo; $CMD hello")]
    [InlineData("arr=(\"$x\" b)")]
    [InlineData("export PATH=/x:$PATH")]
    [InlineData("declare -i n=5")]   // fixed: emitted broken [int]$global:n=5 = 0
    [InlineData("declare -i count")]
    [InlineData("declare x=hello")]
    [InlineData("read -ra arr")]
    // ── PowerShell statement keywords + RC-7 word-split splat ──────────
    // `exit` / `return` / `break` / `continue` parse as STATEMENTS in
    // PowerShell, so a splatted argument after one ("exit @__bashsplat0") is a
    // hard parse error that poisons the ENTIRE emitted file. Found by the
    // real-world .sh corpus sweep on scripts/test.sh and a former skip-report script.
    [InlineData("exit $code")]
    [InlineData("test_exit=0; exit $test_exit")]
    [InlineData("f() { return $rc; }")]
    [InlineData("for i in 1 2; do break $n; done")]
    [InlineData("for i in 1 2; do continue $n; done")]
    // ── command-sub whose body emits a STATEMENT LIST ──────────────────
    // A Command.Simple is not automatically a valid pipeline head: an env
    // prefix or `cd` emits `stmt; stmt`, and `stmt; stmt | ForEach-Object`
    // is "An empty pipe element is not allowed" (Go's make.bash, mkerrors.sh).
    [InlineData("echo $(LC_TIME=C date)")]
    [InlineData("x=$(FOO=bar cmd)")]
    [InlineData("echo $(cd /tmp)")]
    [InlineData("y=$(cd /tmp && pwd)")]
    [InlineData("echo $(echo \"a;b\")")]
    // ── bare `@` — bash literal, PowerShell splat sigil ────────────────
    // `echo @` was "Unrecognized token"; `cmd @arg` PARSED but silently
    // splatted $arg instead of passing the literal (npm's completion.sh).
    [InlineData("echo @")]
    [InlineData("cmd -n = -n @ -n : -w words")]
    [InlineData("cmd @arg")]
    [InlineData("echo a@b")]
    [InlineData("echo @$x")]
    // ── redundant-but-legal double stderr merge (ZCode setup.sh) ───────
    [InlineData("cmd &>/dev/null 2>&1")]
    [InlineData("if python3 -m pip --version &>/dev/null 2>&1; then echo y; fi")]
    // ── [[ != ]] with a glob RHS (dotnet-install.sh) ───────────────────
    [InlineData("[[ \"$x\" != \"http\"* ]]")]
    [InlineData("[[ \"$x\" == \"a*b\" ]]")]
    // ── ZSH-only expansion in a dual-shell script's dead branch ────────
    // bash parses git-completion.bash fine, so ps-bash must too.
    [InlineData("unset ${(M)${(k)parameters[@]}:#__gitcomp_builtin_*}")]
    // ── bash user fds (opened by `exec 3>&1`) ──────────────────────────
    // PowerShell's `>&` accepts only `n>&1` with n != 1; `1>&3` / `2>&3` are
    // parse errors (dotnet-install.sh, the VS prereq scripts).
    [InlineData("printf \"x\" >&3")]
    [InlineData("cmd >&4")]
    [InlineData("cmd 2>&3")]
    [InlineData("cmd 3>&1")]
    [InlineData("echo x >&2")]
    // ── nested-context quoting of parameter expansions ─────────────────
    // A command sub resets inDoubleQuote but stays inside the enclosing
    // string; an inner `""` closed it early (git-completion.bash).
    [InlineData("echo \"$(git ${x:+--dir=$x} rev-parse)\"")]
    [InlineData("echo \"$(cmd ${y:-def})\"")]
    // ── comma flag on an EXTERNAL command (Loom's build script) ────────
    [InlineData("cc -Wp,-v -x c++ -")]
    // ── positional-parameter slices ────────────────────────────────────
    // `@`/`*` are not var chars, so these read an EMPTY braced-var name and
    // emitted the bare `$env:` (zoxide's shell hook uses `${@: -1}`).
    [InlineData("echo \"${@: -1}\"")]
    [InlineData("echo \"${@:1}\"")]
    [InlineData("echo \"${@:1:2}\"")]
    [InlineData("echo \"${*: -2}\"")]
    [InlineData("[[ \"${@: -1}\" == \"${_ZO_ECHO:=0}\" ]]")]
    // ── composed command words (need `&` AND one token) ────────────────
    [InlineData("$gobin/go help")]
    [InlineData("$dir/$name x")]
    [InlineData("\"$d\"/go v")]
    [InlineData("~/bin/foo a")]
    [InlineData("$CMD hi")]
    // ── subshell with a trailing redirect ──────────────────────────────
    [InlineData("(echo a; echo b) > f")]
    [InlineData("(cd /x) > f")]
    [InlineData("(cat x) 2>&1")]
    // ── file-comparison test operators ─────────────────────────────────
    [InlineData("[ \"$a\" -ef \"$b\" ]")]
    [InlineData("[ a -nt b ]")]
    [InlineData("[ ! \"$x\" -ef \"$y\" ]")]
    [InlineData("if [ f1 -ot f2 ]; then echo y; fi")]
    // ── Bash-tool wrapper fragments ────────────────────────────────────
    [InlineData("shopt -u extglob 2>/dev/null || true")]
    [InlineData("eval 'echo hi' < /dev/null")]
    [InlineData("pwd -P >| /tmp/cwd")]
    public void Corpus_EmitsValidPowerShell(string bashInput)
    {
        Assert.Equal(
            ParseabilityContract.Outcome.ValidPowerShell,
            ParseabilityContract.Assert(bashInput));
    }
}
