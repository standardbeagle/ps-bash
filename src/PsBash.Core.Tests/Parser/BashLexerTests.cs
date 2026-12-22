using Xunit;
using PsBash.Core.Parser;

namespace PsBash.Core.Tests.Parser;

public class BashLexerTests
{
    private static List<BashToken> Tokenize(string input) => BashLexer.Tokenize(input);

    private static void AssertTokens(List<BashToken> tokens, params (BashTokenKind Kind, string Value)[] expected)
    {
        // Strip the trailing Eof for comparison convenience.
        var withoutEof = tokens.Where(t => t.Kind != BashTokenKind.Eof).ToList();
        Assert.Equal(expected.Length, withoutEof.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Kind, withoutEof[i].Kind);
            Assert.Equal(expected[i].Value, withoutEof[i].Value);
        }
    }

    // --- Required red-then-green tests from task description ---

    [Fact]
    public void Tokenize_EchoHello_ReturnsTwoWords()
    {
        var tokens = Tokenize("echo hello");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "hello"));
    }

    [Fact]
    public void Tokenize_PipelineGrepFoo_ReturnsWordsAndPipe()
    {
        var tokens = Tokenize("ls | grep foo");

        AssertTokens(tokens,
            (BashTokenKind.Word, "ls"),
            (BashTokenKind.Pipe, "|"),
            (BashTokenKind.Word, "grep"),
            (BashTokenKind.Word, "foo"));
    }

    [Fact]
    public void Tokenize_LineContinuationBeforeIndentedFlag_NoSpuriousEmptyWord()
    {
        // `ls \<newline>  -l` — the backslash-newline is joined away; the indented
        // continued line must NOT produce a zero-length Word between `ls` and `-l`.
        var tokens = Tokenize("ls \\\n  -l");

        AssertTokens(tokens,
            (BashTokenKind.Word, "ls"),
            (BashTokenKind.Word, "-l"));
    }

    [Fact]
    public void Tokenize_LineContinuationBeforePipe_JoinsToPipeline()
    {
        // `cmd \<newline>| grep` joins to `cmd | grep` with no empty Word, no Newline.
        var tokens = Tokenize("cmd \\\n| grep");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.Pipe, "|"),
            (BashTokenKind.Word, "grep"));
    }

    [Fact]
    public void Tokenize_LineContinuationCrlf_JoinsLines()
    {
        // Windows CRLF continuation: `ls \<CRLF>-l`.
        var tokens = Tokenize("ls \\\r\n-l");

        AssertTokens(tokens,
            (BashTokenKind.Word, "ls"),
            (BashTokenKind.Word, "-l"));
    }

    [Fact]
    public void Tokenize_BackslashBeforeNonNewline_StaysInWord()
    {
        // A backslash NOT before a newline (e.g. `\$`) must still flow to ScanWord
        // as part of the word — the top-level continuation case must not intercept it.
        var tokens = Tokenize("echo \\$x");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "\\$x"));
    }

    [Fact]
    public void Tokenize_TrailingBackslashAtEof_NoCrash()
    {
        // A lone trailing backslash with no following newline must not crash or hang
        // (it has no continuation partner; ScanWord consumes it as a literal word char).
        var tokens = Tokenize("echo \\");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "\\"));
    }

    // A heredoc body inside $( ) is raw text: an apostrophe must not open a quote and a `)`
    // must not close the substitution (`git commit -m "$(cat <<'EOF' … EOF)"` with "it's").
    // A `(( … << … ))` shift is not a heredoc; `\)` is an escaped literal, not the closer.
    [Theory]
    [InlineData("x=$(cat <<'EOF'\nit's ) here\nEOF\n)")]
    [InlineData("x=\"$(cat <<'EOF'\nit's ) here\nEOF\n)\"")]
    [InlineData("x=$(cat <<EOF\nps-bash's\nEOF\n)")]
    [InlineData("x=$(cat <<-EOF\n\tit's )\n\tEOF\n)")]
    [InlineData("x=$(cat <<A; cat <<'B'\nit's\nA\n) it's\nB\n)")]
    [InlineData("x=$( (( n = 1 << 3 )); echo it )")]
    [InlineData("x=$(echo \\))")]
    // `<<<` is a here-string: taken as `<<` + delimiter `word`, the scan would skip to a line
    // `word` that never comes and swallow the closing `)`.
    [InlineData("x=$(cat <<< word\necho it)")]
    public void Tokenize_CommandSubWithRawRegions_CapturedAsSingleToken(string input)
    {
        // A trailing word proves the region ends exactly at its own `)`: an unbalanced quote
        // swallows the rest of the input, an early close splits the substitution.
        var words = Tokenize(input + " tail").Where(t => t.Kind != BashTokenKind.Eof).ToList();
        Assert.Equal(new[] { input, "tail" }, words.Select(t => t.Value));
    }

    // An extglob list holds quoted / escaped parens as literals: a naive paren count closed
    // `@('a)'|b)` at the quoted `)` and the stray `|b)` failed the whole script's parse.
    [Theory]
    [InlineData("@('a)'|b)")]
    [InlineData("@(x\\(y)")]
    [InlineData("+(\"(\"|z)")]
    [InlineData("@(case|esac)")]   // no `case` keyword handling inside a pattern list
    public void Tokenize_ExtGlobWithQuotedParens_IsOneWord(string glob)
    {
        var words = Tokenize("echo " + glob + " tail").Where(t => t.Kind != BashTokenKind.Eof).ToList();
        Assert.Equal(new[] { "echo", glob, "tail" }, words.Select(t => t.Value));
    }

    // `!(` is extglob negation in argument / pattern position, but `!` + subshell at command
    // position (oracle: `!(false); echo $?` prints 0).
    [Theory]
    [InlineData("[[ $x == !(*.log) ]]", "!(*.log)")]
    [InlineData("echo !(a|b)", "!(a|b)")]
    [InlineData("for f in !(x); do :; done", "!(x)")]
    [InlineData("case $f in !(*.o)) :;; esac", "!(*.o))")]
    [InlineData("case $f in\n  !(*.o)) :;; esac", "!(*.o))")]
    [InlineData("case $f in a) :;; !(*.o)) :;; esac", "!(*.o))")]
    [InlineData("case $f in a) :;& !(*.o)) :;; esac", "!(*.o))")]
    public void Tokenize_BangParenInArgumentPosition_IsExtGlobWord(string input, string wordStart)
    {
        var tokens = Tokenize(input);
        Assert.DoesNotContain(tokens, t => t.Kind == BashTokenKind.Bang);
        Assert.Contains(tokens, t => t.Kind == BashTokenKind.Word && t.Value.StartsWith(wordStart[..^1]));
    }

    [Theory]
    [InlineData("!(false)")]
    [InlineData("x; !(false)")]
    [InlineData("echo a\n!(false)")]
    [InlineData("if !(false); then :; fi")]
    [InlineData("true && !(false)")]
    public void Tokenize_BangParenAtCommandPosition_StaysNegation(string input)
        => Assert.Contains(Tokenize(input), t => t.Kind == BashTokenKind.Bang);

    [Fact]
    public void Tokenize_CommandSubContainingCase_CapturedAsSingleToken()
    {
        // $(case ...) has an unmatched ')' in the arm pattern. The balanced-paren scan
        // must skip it (not close the command-sub early), so the whole $(...) is one
        // token — previously it truncated at `a)` into several tokens.
        var tokens = Tokenize("x=$(case $y in a) echo MATCH;; esac)");

        var withoutEof = tokens.Where(t => t.Kind != BashTokenKind.Eof).ToList();
        Assert.Single(withoutEof);
        Assert.Equal("x=$(case $y in a) echo MATCH;; esac)", withoutEof[0].Value);
    }

    [Fact]
    public void Tokenize_AssignmentWithCommand_ReturnsAssignmentAndWord()
    {
        var tokens = Tokenize("FOO=bar cmd");

        AssertTokens(tokens,
            (BashTokenKind.AssignmentWord, "FOO=bar"),
            (BashTokenKind.Word, "cmd"));
    }

    [Fact]
    public void Tokenize_RedirectToFile_ReturnsWordsAndRedirect()
    {
        var tokens = Tokenize("echo hello > file");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "hello"),
            (BashTokenKind.Great, ">"),
            (BashTokenKind.Word, "file"));
    }

    [Fact]
    public void Tokenize_NamedFdRedirect_EmitsBraceNameAsWord_NotLBrace()
    {
        // {fd}>file — bash named-fd redirect. Must lex {fd} as one Word (not
        // LBrace Word RBrace), else the parser mis-reads a brace group and throws.
        var tokens = Tokenize("exec {fd}>output.txt");

        AssertTokens(tokens,
            (BashTokenKind.Word, "exec"),
            (BashTokenKind.Word, "{fd}"),
            (BashTokenKind.Great, ">"),
            (BashTokenKind.Word, "output.txt"));
    }

    [Fact]
    public void Tokenize_BraceGroup_StillLBrace_NotNamedFd()
    {
        // `{ echo hi; }` — a real brace group (space after `{`) must stay LBrace.
        var tokens = Tokenize("{ echo hi; }");
        Assert.Equal(BashTokenKind.LBrace, tokens[0].Kind);
    }

    [Fact]
    public void Tokenize_AmpGreat_RedirectBothStreams()
    {
        // `&>` must beat the single-char `&` (Amp): without a dedicated token
        // `cmd &> f` lexes as background `&` + bare `> f`.
        var tokens = Tokenize("cmd &> out.log");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.AmpGreat, "&>"),
            (BashTokenKind.Word, "out.log"));
    }

    [Fact]
    public void Tokenize_AmpDGreat_AppendBothStreams()
    {
        var tokens = Tokenize("cmd &>> out.log");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.AmpDGreat, "&>>"),
            (BashTokenKind.Word, "out.log"));
    }

    [Fact]
    public void Tokenize_SemiAmp_StaysSemiPlusAmp_ContextFree()
    {
        // The lexer is context-free: `;&` is Semi+Amp, NOT a dedicated token.
        // The parser detects the Semi+Amp sequence as a case fall-through
        // terminator only inside a case body (so it can't silently drop a
        // command outside case). Adjacent Position proves they're contiguous.
        var tokens = Tokenize("a ;& b");

        AssertTokens(tokens,
            (BashTokenKind.Word, "a"),
            (BashTokenKind.Semi, ";"),
            (BashTokenKind.Amp, "&"),
            (BashTokenKind.Word, "b"));
    }

    [Fact]
    public void Tokenize_DSemiAmp_StaysSemiSemiAmp_ContextFree()
    {
        var tokens = Tokenize("a ;;& b");

        AssertTokens(tokens,
            (BashTokenKind.Word, "a"),
            (BashTokenKind.Semi, ";"),
            (BashTokenKind.Semi, ";"),
            (BashTokenKind.Amp, "&"),
            (BashTokenKind.Word, "b"));
    }

    [Fact]
    public void Tokenize_AndIf_NotShadowedByAmpGreat()
    {
        // Ordering invariant: `&&` (AndIf) must not be shadowed by the new
        // `&>`/`&>>` checks (which only fire when `&` is followed by `>`).
        var tokens = Tokenize("a && b");

        AssertTokens(tokens,
            (BashTokenKind.Word, "a"),
            (BashTokenKind.AndIf, "&&"),
            (BashTokenKind.Word, "b"));
    }

    [Fact]
    public void Tokenize_TrailingAmpersand_StillBackgrounds_NotAmpGreat()
    {
        // Guard: a bare trailing `&` (not followed by `>`) stays Amp.
        var tokens = Tokenize("sleep 1 &");

        AssertTokens(tokens,
            (BashTokenKind.Word, "sleep"),
            (BashTokenKind.Word, "1"),
            (BashTokenKind.Amp, "&"));
    }

    // --- Operators ---

    [Fact]
    public void Tokenize_AndIf_ReturnsAndIfToken()
    {
        var tokens = Tokenize("a && b");

        AssertTokens(tokens,
            (BashTokenKind.Word, "a"),
            (BashTokenKind.AndIf, "&&"),
            (BashTokenKind.Word, "b"));
    }

    [Fact]
    public void Tokenize_OrIf_ReturnsOrIfToken()
    {
        var tokens = Tokenize("a || b");

        AssertTokens(tokens,
            (BashTokenKind.Word, "a"),
            (BashTokenKind.OrIf, "||"),
            (BashTokenKind.Word, "b"));
    }

    [Fact]
    public void Tokenize_PipeAmp_ReturnsPipeAmpToken()
    {
        var tokens = Tokenize("cmd1 |& cmd2");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd1"),
            (BashTokenKind.PipeAmp, "|&"),
            (BashTokenKind.Word, "cmd2"));
    }

    [Fact]
    public void Tokenize_Semicolon_ReturnsSemiToken()
    {
        var tokens = Tokenize("a; b");

        AssertTokens(tokens,
            (BashTokenKind.Word, "a"),
            (BashTokenKind.Semi, ";"),
            (BashTokenKind.Word, "b"));
    }

    [Fact]
    public void Tokenize_Ampersand_ReturnsAmpToken()
    {
        var tokens = Tokenize("sleep 1 &");

        AssertTokens(tokens,
            (BashTokenKind.Word, "sleep"),
            (BashTokenKind.Word, "1"),
            (BashTokenKind.Amp, "&"));
    }

    [Fact]
    public void Tokenize_Parens_ReturnsParenTokens()
    {
        var tokens = Tokenize("(a)");

        AssertTokens(tokens,
            (BashTokenKind.LParen, "("),
            (BashTokenKind.Word, "a"),
            (BashTokenKind.RParen, ")"));
    }

    [Fact]
    public void Tokenize_Braces_ReturnsBraceTokens()
    {
        var tokens = Tokenize("{ a; }");

        AssertTokens(tokens,
            (BashTokenKind.LBrace, "{"),
            (BashTokenKind.Word, "a"),
            (BashTokenKind.Semi, ";"),
            (BashTokenKind.RBrace, "}"));
    }

    [Fact]
    public void Tokenize_Bang_ReturnsBangToken()
    {
        var tokens = Tokenize("! cmd");

        AssertTokens(tokens,
            (BashTokenKind.Bang, "!"),
            (BashTokenKind.Word, "cmd"));
    }

    // --- Redirections ---

    [Fact]
    public void Tokenize_DGreat_ReturnsAppendRedirect()
    {
        var tokens = Tokenize("echo x >> file");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "x"),
            (BashTokenKind.DGreat, ">>"),
            (BashTokenKind.Word, "file"));
    }

    [Fact]
    public void Tokenize_DLess_ReturnsHereDocOperator()
    {
        var tokens = Tokenize("cat << EOF");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cat"),
            (BashTokenKind.DLess, "<<"),
            (BashTokenKind.Word, "EOF"));
    }

    [Fact]
    public void Tokenize_DLessDash_ReturnsStripTabsHereDoc()
    {
        var tokens = Tokenize("cat <<- EOF");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cat"),
            (BashTokenKind.DLessDash, "<<-"),
            (BashTokenKind.Word, "EOF"));
    }

    [Fact]
    public void Tokenize_LessAnd_ReturnsDupInputRedirect()
    {
        var tokens = Tokenize("cmd <& 3");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.LessAnd, "<&"),
            (BashTokenKind.Word, "3"));
    }

    [Fact]
    public void Tokenize_GreatAnd_ReturnsDupOutputRedirect()
    {
        var tokens = Tokenize("cmd >& 2");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.GreatAnd, ">&"),
            (BashTokenKind.Word, "2"));
    }

    // --- IoNumber ---

    [Fact]
    public void Tokenize_IoNumber_BeforeGreat()
    {
        var tokens = Tokenize("cmd 2> /dev/null");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.IoNumber, "2"),
            (BashTokenKind.Great, ">"),
            (BashTokenKind.Word, "/dev/null"));
    }

    [Fact]
    public void Tokenize_IoNumber_BeforeLess()
    {
        var tokens = Tokenize("cmd 0< input");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.IoNumber, "0"),
            (BashTokenKind.Less, "<"),
            (BashTokenKind.Word, "input"));
    }

    [Fact]
    public void Tokenize_IoNumber_BeforeGreatAnd()
    {
        var tokens = Tokenize("cmd 2>& 1");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.IoNumber, "2"),
            (BashTokenKind.GreatAnd, ">&"),
            (BashTokenKind.Word, "1"));
    }

    [Fact]
    public void Tokenize_DigitWord_NotBeforeRedirect_StaysWord()
    {
        var tokens = Tokenize("echo 42");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "42"));
    }

    // Proves the intent of the `<<` family's DLess reclassification (BashLexer.cs, the
    // `if (c == '<' && c2 == '<')` branch): a digit adjacent to `<<` with no gap is an
    // fd-redirect heredoc target and must reclassify to IoNumber, same as `<`/`>`/`>&`.
    [Fact]
    public void Tokenize_IoNumber_BeforeDLess_ReclassifiesAsIoNumber()
    {
        var tokens = Tokenize("cmd 2<<EOF");

        Assert.Equal(BashTokenKind.IoNumber, tokens[1].Kind);
        Assert.Equal("2", tokens[1].Value);
        Assert.Equal(BashTokenKind.DLess, tokens[2].Kind);
    }

    // Distinguishes the DLess reclassification from a non-redirect two-char operator
    // that starts with the same first character family (`&`/`<` neighbors like `&&`):
    // a digit before a NON-redirect operator must stay a plain Word, never IoNumber.
    // `IsRedirectKind` gates `&&`/`||`/`|&` out at the shared two-char dispatch (line
    // ~191); this proves the DLess-specific branch doesn't collapse that distinction.
    [Fact]
    public void Tokenize_DigitWord_BeforeAndIf_StaysWord()
    {
        var tokens = Tokenize("cmd 2&&true");

        Assert.Equal(BashTokenKind.Word, tokens[1].Kind);
        Assert.Equal("2", tokens[1].Value);
        Assert.Equal(BashTokenKind.AndIf, tokens[2].Kind);
    }

    // --- Assignment ---

    [Fact]
    public void Tokenize_AssignmentEmptyValue()
    {
        var tokens = Tokenize("X=");

        AssertTokens(tokens,
            (BashTokenKind.AssignmentWord, "X="));
    }

    [Fact]
    public void Tokenize_AssignmentWithUnderscore()
    {
        var tokens = Tokenize("_MY_VAR=hello");

        AssertTokens(tokens,
            (BashTokenKind.AssignmentWord, "_MY_VAR=hello"));
    }

    [Fact]
    public void Tokenize_WordStartingWithDigit_NotAssignment()
    {
        var tokens = Tokenize("2foo=bar");

        AssertTokens(tokens,
            (BashTokenKind.Word, "2foo=bar"));
    }

    // --- Quoting ---

    [Fact]
    public void Tokenize_SingleQuotedWord_KeepsQuotesInValue()
    {
        var tokens = Tokenize("echo 'hello world'");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "'hello world'"));
    }

    [Fact]
    public void Tokenize_DoubleQuotedWord_KeepsQuotesInValue()
    {
        var tokens = Tokenize("echo \"hello world\"");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "\"hello world\""));
    }

    [Fact]
    public void Tokenize_BackslashEscape_KeepsEscapeInValue()
    {
        var tokens = Tokenize("echo hello\\ world");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "hello\\ world"));
    }

    // --- Newline and whitespace ---

    [Fact]
    public void Tokenize_Newline_ReturnsNewlineToken()
    {
        var tokens = Tokenize("a\nb");

        AssertTokens(tokens,
            (BashTokenKind.Word, "a"),
            (BashTokenKind.Newline, "\n"),
            (BashTokenKind.Word, "b"));
    }

    [Fact]
    public void Tokenize_WindowsNewline_NormalizesToSingleToken()
    {
        var tokens = Tokenize("a\r\nb");

        AssertTokens(tokens,
            (BashTokenKind.Word, "a"),
            (BashTokenKind.Newline, "\n"),
            (BashTokenKind.Word, "b"));
    }

    // bash: a CR that does not end a line is a word character (`echo\rTEST` is one command name, status 127).
    [Fact]
    public void Tokenize_LoneCarriageReturn_IsPartOfTheWord()
    {
        var tokens = Tokenize("echo\rTEST\n");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo\rTEST"),
            (BashTokenKind.Newline, "\n"));
    }

    // --- Comments ---

    [Fact]
    public void Tokenize_Comment_IsSkipped()
    {
        var tokens = Tokenize("echo hi # this is a comment\ncmd");

        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "hi"),
            (BashTokenKind.Newline, "\n"),
            (BashTokenKind.Word, "cmd"));
    }

    // --- Reserved words ---

    [Theory]
    [InlineData("if")]
    [InlineData("then")]
    [InlineData("else")]
    [InlineData("elif")]
    [InlineData("fi")]
    [InlineData("do")]
    [InlineData("done")]
    [InlineData("case")]
    [InlineData("esac")]
    [InlineData("while")]
    [InlineData("until")]
    [InlineData("for")]
    [InlineData("in")]
    [InlineData("function")]
    public void IsReservedWord_ReturnsTrue(string word)
    {
        Assert.True(BashLexer.IsReservedWord(word));
    }

    [Theory]
    [InlineData("echo")]
    [InlineData("ls")]
    [InlineData("IF")]
    [InlineData("")]
    public void IsReservedWord_ReturnsFalse(string word)
    {
        Assert.False(BashLexer.IsReservedWord(word));
    }

    [Fact]
    public void Tokenize_ReservedWord_EmittedAsWord()
    {
        var tokens = Tokenize("if true; then echo yes; fi");

        AssertTokens(tokens,
            (BashTokenKind.Word, "if"),
            (BashTokenKind.Word, "true"),
            (BashTokenKind.Semi, ";"),
            (BashTokenKind.Word, "then"),
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "yes"),
            (BashTokenKind.Semi, ";"),
            (BashTokenKind.Word, "fi"));
    }

    // --- Eof ---

    [Fact]
    public void Tokenize_EmptyInput_ReturnsOnlyEof()
    {
        var tokens = Tokenize("");

        Assert.Single(tokens);
        Assert.Equal(BashTokenKind.Eof, tokens[0].Kind);
    }

    [Fact]
    public void Tokenize_WhitespaceOnly_ReturnsOnlyEof()
    {
        var tokens = Tokenize("   \t  ");

        Assert.Single(tokens);
        Assert.Equal(BashTokenKind.Eof, tokens[0].Kind);
    }

    // --- Position tracking ---

    [Fact]
    public void Tokenize_TracksPositions()
    {
        var tokens = Tokenize("echo hello");

        Assert.Equal(0, tokens[0].Position);  // echo
        Assert.Equal(5, tokens[1].Position);  // hello
    }

    [Fact]
    public void Tokenize_AlwaysEndsWithEof()
    {
        var tokens = Tokenize("a b c");

        Assert.Equal(BashTokenKind.Eof, tokens[^1].Kind);
    }

    // --- Complex cases ---

    [Fact]
    public void Tokenize_StderrRedirectToDevNull()
    {
        var tokens = Tokenize("cmd 2>/dev/null");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.IoNumber, "2"),
            (BashTokenKind.Great, ">"),
            (BashTokenKind.Word, "/dev/null"));
    }

    [Fact]
    public void Tokenize_MultipleAssignments()
    {
        var tokens = Tokenize("A=1 B=2 cmd");

        AssertTokens(tokens,
            (BashTokenKind.AssignmentWord, "A=1"),
            (BashTokenKind.AssignmentWord, "B=2"),
            (BashTokenKind.Word, "cmd"));
    }

    [Fact]
    public void Tokenize_PipelineWithRedirect()
    {
        var tokens = Tokenize("cat file | sort > out");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cat"),
            (BashTokenKind.Word, "file"),
            (BashTokenKind.Pipe, "|"),
            (BashTokenKind.Word, "sort"),
            (BashTokenKind.Great, ">"),
            (BashTokenKind.Word, "out"));
    }

    [Fact]
    public void Tokenize_IoNumberAdjacentToRedirect_ReclassifiesAsIoNumber()
    {
        // 2> (no space) — the 2 is an IO number for fd redirection
        var tokens = Tokenize("cmd 2>/dev/null");

        AssertTokens(tokens,
            (BashTokenKind.Word, "cmd"),
            (BashTokenKind.IoNumber, "2"),
            (BashTokenKind.Great, ">"),
            (BashTokenKind.Word, "/dev/null"));
    }

    [Fact]
    public void Tokenize_DigitWithSpaceBeforeRedirect_StaysAsWord()
    {
        // 2 << (with space) — the 2 is a regular word argument, not an IO number
        var tokens = Tokenize("head -n 2 << EOF");

        AssertTokens(tokens,
            (BashTokenKind.Word, "head"),
            (BashTokenKind.Word, "-n"),
            (BashTokenKind.Word, "2"),
            (BashTokenKind.DLess, "<<"),
            (BashTokenKind.Word, "EOF"));
    }

    [Fact]
    public void Tokenize_EmptyBraces_LexesAsWord()
    {
        var tokens = Tokenize("find -exec wc {} +");
        AssertTokens(tokens,
            (BashTokenKind.Word, "find"),
            (BashTokenKind.Word, "-exec"),
            (BashTokenKind.Word, "wc"),
            (BashTokenKind.Word, "{}"),
            (BashTokenKind.Word, "+"));
    }

    // REGRESSION: the word ended after `{}`, so `{}/build` was two arguments and `xargs -I{} rm -rf {}/build` got `/build`.
    [Theory]
    [InlineData("{}.bak")]
    [InlineData("{}/build")]
    [InlineData("{}{}")]
    [InlineData("{}\"q r\".x")]
    [InlineData("{}$x")]
    [InlineData("{},a")]
    [InlineData("{}{a,b}")]
    [InlineData("x{}y")]
    [InlineData("{}}")]
    [InlineData("{}<(b c)")]
    [InlineData("--rcfile=<(b c)")]
    [InlineData("<(b c)x")]
    [InlineData("a>(b c)/d")]
    [InlineData("{<(b c)")]
    [InlineData("a\u00a0b")]
    public void Tokenize_GluedText_StaysOneWord(string word)
    {
        AssertTokens(Tokenize($"cp {word} z"),
            (BashTokenKind.Word, "cp"),
            (BashTokenKind.Word, word),
            (BashTokenKind.Word, "z"));
    }

    // REGRESSION: a delimiter that starts with a glued brace was never registered, and the body lines ran as commands.
    [Theory]
    [InlineData("{}.end")]
    [InlineData("{a,b}")]
    [InlineData("{x}y")]
    [InlineData("}x")]
    [InlineData("<(a b)x")]
    [InlineData("{")]
    [InlineData("}")]
    [InlineData("!")]
    [InlineData("!{}.end")]
    [InlineData("{}$LINENO")]
    public void Tokenize_OddHeredocDelimiter_SkipsTheBody(string delimiter)
    {
        AssertTokens(Tokenize($"cat << {delimiter}\necho marker\n{delimiter}\nz"),
            (BashTokenKind.Word, "cat"),
            (BashTokenKind.DLess, "<<"),
            (BashTokenKind.Word, delimiter),
            (BashTokenKind.Newline, "\n"),
            (BashTokenKind.Word, "z"));
    }

    [Theory]
    [InlineData("> !x", BashTokenKind.Great, ">", "!x")]
    [InlineData(">> {", BashTokenKind.DGreat, ">>", "{")]
    [InlineData("&> }x", BashTokenKind.AmpGreat, "&>", "}x")]
    [InlineData("<<< !", BashTokenKind.TLess, "<<<", "!")]
    public void Tokenize_RedirectTarget_IsAWord(string redirect, BashTokenKind op, string opText, string target)
    {
        AssertTokens(Tokenize("echo " + redirect), (BashTokenKind.Word, "echo"), (op, opText), (BashTokenKind.Word, target));
    }

    [Theory]
    [InlineData("echo {};", BashTokenKind.Semi, ";")]
    [InlineData("echo {}|", BashTokenKind.Pipe, "|")]
    [InlineData("echo {}>", BashTokenKind.Great, ">")]
    [InlineData("echo {})", BashTokenKind.RParen, ")")]
    public void Tokenize_EmptyBraces_EndAtAnOperator(string input, BashTokenKind kind, string text)
    {
        AssertTokens(Tokenize(input), (BashTokenKind.Word, "echo"), (BashTokenKind.Word, "{}"), (kind, text));
    }

    [Fact]
    public void Tokenize_EmptyBracesInXargs_LexesAsWord()
    {
        var tokens = Tokenize("xargs -I{} echo");
        AssertTokens(tokens,
            (BashTokenKind.Word, "xargs"),
            (BashTokenKind.Word, "-I{}"),
            (BashTokenKind.Word, "echo"));
    }

    // ─────────────────────────────────────────────────────────────────────
    // Port gaps vs bash (oracle-driven). Each case encodes how bash itself
    // tokenizes; ps-bash shortcut behaviours are bugs to be forced green.
    // ─────────────────────────────────────────────────────────────────────

    // Bug A: bash starts a comment only when '#' BEGINS a word. A '#' in the
    // middle of a word is a literal. The lexer broke words on '#' and then ate
    // the rest of the line as a comment, so "abc#def" lost "#def".
    [Fact]
    public void Tokenize_HashMidWord_IsLiteralNotComment()
    {
        var tokens = Tokenize("echo abc#def");
        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "abc#def"));
    }

    [Fact]
    public void Tokenize_UrlWithFragment_KeepsFragment()
    {
        var tokens = Tokenize("echo http://x/p#section");
        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "http://x/p#section"));
    }

    // Positive control: '#' at a word boundary IS a comment (must still work).
    [Fact]
    public void Tokenize_HashAtWordStart_IsComment()
    {
        var tokens = Tokenize("echo a #b c");
        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "a"));
    }

    // Bug B: balanced-scan must be quote-aware. A ')' inside a string inside a
    // command substitution must NOT close the $( ). The whole $(...) is one word.
    [Fact]
    public void Tokenize_CmdSub_WithQuotedCloseParen_StaysOneWord()
    {
        var tokens = Tokenize("echo $(grep \")\" f)");
        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "$(grep \")\" f)"));
    }

    [Fact]
    public void Tokenize_CmdSub_WithQuotedOpenParen_StaysOneWord()
    {
        var tokens = Tokenize("echo $(grep '(' f) rest");
        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "$(grep '(' f)"),
            (BashTokenKind.Word, "rest"));
    }

    // Bug B: a $(...) inside double quotes must be scanned as part of the word
    // even though it contains its own '"' chars. The double-quote scan must
    // recurse through $(...) rather than terminating at the inner quote.
    [Fact]
    public void Tokenize_NestedDquoteInCmdSubInDquote_StaysOneWord()
    {
        var tokens = Tokenize("echo \"$(echo \"hi there\")\"");
        AssertTokens(tokens,
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "\"$(echo \"hi there\")\""));
    }

    // The lexer skips heredoc bodies entirely (they are raw text, captured by the
    // parser from source). No body or delimiter-line tokens are emitted; the
    // command after the delimiter tokenizes normally.
    [Fact]
    public void Tokenize_Heredoc_SkipsBody_TokenizesFollowingCommand()
    {
        var tokens = Tokenize("cat <<EOF\nbody line\nEOF\necho after");
        AssertTokens(tokens,
            (BashTokenKind.Word, "cat"),
            (BashTokenKind.DLess, "<<"),
            (BashTokenKind.Word, "EOF"),
            (BashTokenKind.Newline, "\n"),
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "after"));
    }

    // Regression: a lone unbalanced quote in a heredoc body must NOT start a string
    // token that swallows the delimiter line and every following command. Skipping
    // the body in raw source is what makes `echo after` survive as its own tokens.
    [Fact]
    public void Tokenize_HeredocBodyWithUnbalancedQuote_DoesNotSwallowFollowingCommand()
    {
        var tokens = Tokenize("cat <<EOF\nval=\"oops\nEOF\necho after");
        AssertTokens(tokens,
            (BashTokenKind.Word, "cat"),
            (BashTokenKind.DLess, "<<"),
            (BashTokenKind.Word, "EOF"),
            (BashTokenKind.Newline, "\n"),
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "after"));
    }

    // Stacked heredocs: both bodies are skipped (in order), then the next command.
    [Fact]
    public void Tokenize_StackedHeredocs_SkipsBothBodies()
    {
        var tokens = Tokenize("cat <<A <<B\nbody a\nA\nbody b\nB\necho done");
        AssertTokens(tokens,
            (BashTokenKind.Word, "cat"),
            (BashTokenKind.DLess, "<<"),
            (BashTokenKind.Word, "A"),
            (BashTokenKind.DLess, "<<"),
            (BashTokenKind.Word, "B"),
            (BashTokenKind.Newline, "\n"),
            (BashTokenKind.Word, "echo"),
            (BashTokenKind.Word, "done"));
    }

    // bash reads NAME[ at command position to its matching ], blanks and all (oracle: a[5 + 1]= assigns a[6]).
    [Theory]
    [InlineData("a[5 + 1]=", "a[5 + 1]=")]
    [InlineData("a[5 + 3] x", "a[5 + 3]")]
    [InlineData("x=1 b[1 + 1]=z", "x=1")]
    [InlineData("if true; then c[2 * 2]=q; fi", "if")]
    public void Tokenize_OpenSubscriptAtCommandPosition_IsOneWord(string input, string first)
    {
        var words = Tokenize(input).Where(t => t.Kind is BashTokenKind.Word or BashTokenKind.AssignmentWord).Select(t => t.Value).ToList();
        Assert.Equal(first, words[0]);
        Assert.Contains(words, w => w.Contains(" + ", StringComparison.Ordinal) || w.Contains(" * ", StringComparison.Ordinal));
    }

    [Fact]
    public void Tokenize_OpenSubscriptAsArgument_EndsAtTheBlank()
        => AssertTokens(Tokenize("echo a[1 2]"),
            (BashTokenKind.Word, "echo"), (BashTokenKind.Word, "a[1"), (BashTokenKind.Word, "2]"));

    [Theory]
    [InlineData("a[", "`]'")]
    [InlineData("a[5 +", "`]'")]
    [InlineData("echo 'abc", "`''")]
    [InlineData("echo \"abc", "`\"'")]
    [InlineData("echo $'abc", "`''")]
    public void Tokenize_UnclosedSubscriptOrQuote_IsASyntaxError(string input, string what)
    {
        var ex = Assert.Throws<ParseException>(() => Tokenize(input));
        Assert.Contains("unexpected EOF while looking for matching " + what, ex.Message);
    }

    // Without an earlier `shopt -s extglob`, [[ !(x) ]] is the negation of ( x ); once it is on, one pattern word.
    [Fact]
    public void Tokenize_BangParenAfterDoubleBracket_IsNegationUntilExtglobIsOn()
    {
        var before = Tokenize("[[ !($x) ]]");
        Assert.Equal(BashTokenKind.Bang, before[1].Kind);
        var after = Tokenize("shopt -s extglob\n[[ !($x) ]]");
        Assert.Contains(after, t => t.Kind == BashTokenKind.Word && t.Value == "!($x)");
        Assert.Contains(Tokenize("[[ $y == !($x) ]]"), t => t.Kind == BashTokenKind.Word && t.Value == "!($x)");
    }

    // A quoted item of a brace expansion may hold `}`, `#` or `&&`: the word runs to the brace that closes it.
    [Fact]
    public void Tokenize_BraceExpansionWithQuotedPunctuation_IsOneWord()
        => AssertTokens(Tokenize("touch __{aa,'<>','{}','#','&&'}"),
            (BashTokenKind.Word, "touch"), (BashTokenKind.Word, "__{aa,'<>','{}','#','&&'}"));
}
