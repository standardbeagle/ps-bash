using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A word whose quoted part is not all of it, in a test or a <c>case</c>: <c>[ -f ./"$name" ]</c> was false for a file that is
/// there, because the quote marks were taken for part of the name. Each line is one way to write <c>abc</c> or <c>a c</c>, each
/// letter one test (y or n), beside bash's recorded answers.
/// </summary>
public class QuotedTestOperandTests
{
    private const string Setup =
        "cd \"$(mktemp -d)\" || exit 1; mkdir dir; echo old > old; touch -t 200001010000 old; for i in abc \"a c\" dir/abc; do echo \"$i\" > \"$i\"; done; x=b; x0=a; xc=c; n=abc; d=dir; sp=\" \"\n"
        + "y() { if [ $? = 0 ]; then printf y; else printf n; fi; }\n";

    private static Task Eq(string script) => AssertOracle.EqualAsync(Setup + script, timeout: TimeSpan.FromSeconds(90));

    /// <summary><c>[ ]</c></summary>
    [SkippableFact]
    public Task FileTests_Single()
        => Eq("[ -e a'b'c ] 2>/dev/null; y; [ -f a'b'c ] 2>/dev/null; y; [ -s a'b'c ] 2>/dev/null; y; [ -r a'b'c ] 2>/dev/null; y; [ -d a'b'c ] 2>/dev/null; y; [ ! -f a'b'c ] 2>/dev/null; y; [ -f x-a'b'c ] 2>/dev/null; y; echo\n"
            + "[ -e a\"b\"c ] 2>/dev/null; y; [ -f a\"b\"c ] 2>/dev/null; y; [ -s a\"b\"c ] 2>/dev/null; y; [ -r a\"b\"c ] 2>/dev/null; y; [ -d a\"b\"c ] 2>/dev/null; y; [ ! -f a\"b\"c ] 2>/dev/null; y; [ -f x-a\"b\"c ] 2>/dev/null; y; echo\n"
            + "[ -e 'a'bc ] 2>/dev/null; y; [ -f 'a'bc ] 2>/dev/null; y; [ -s 'a'bc ] 2>/dev/null; y; [ -r 'a'bc ] 2>/dev/null; y; [ -d 'a'bc ] 2>/dev/null; y; [ ! -f 'a'bc ] 2>/dev/null; y; [ -f x-'a'bc ] 2>/dev/null; y; echo\n"
            + "[ -e ab'c' ] 2>/dev/null; y; [ -f ab'c' ] 2>/dev/null; y; [ -s ab'c' ] 2>/dev/null; y; [ -r ab'c' ] 2>/dev/null; y; [ -d ab'c' ] 2>/dev/null; y; [ ! -f ab'c' ] 2>/dev/null; y; [ -f x-ab'c' ] 2>/dev/null; y; echo\n"
            + "[ -e a\\bc ] 2>/dev/null; y; [ -f a\\bc ] 2>/dev/null; y; [ -s a\\bc ] 2>/dev/null; y; [ -r a\\bc ] 2>/dev/null; y; [ -d a\\bc ] 2>/dev/null; y; [ ! -f a\\bc ] 2>/dev/null; y; [ -f x-a\\bc ] 2>/dev/null; y; echo\n"
            + "[ -e a\"$x\"c ] 2>/dev/null; y; [ -f a\"$x\"c ] 2>/dev/null; y; [ -s a\"$x\"c ] 2>/dev/null; y; [ -r a\"$x\"c ] 2>/dev/null; y; [ -d a\"$x\"c ] 2>/dev/null; y; [ ! -f a\"$x\"c ] 2>/dev/null; y; [ -f x-a\"$x\"c ] 2>/dev/null; y; echo\n"
            + "[ -e \"$x0\"bc ] 2>/dev/null; y; [ -f \"$x0\"bc ] 2>/dev/null; y; [ -s \"$x0\"bc ] 2>/dev/null; y; [ -r \"$x0\"bc ] 2>/dev/null; y; [ -d \"$x0\"bc ] 2>/dev/null; y; [ ! -f \"$x0\"bc ] 2>/dev/null; y; [ -f x-\"$x0\"bc ] 2>/dev/null; y; echo\n"
            + "[ -e ab\"$xc\" ] 2>/dev/null; y; [ -f ab\"$xc\" ] 2>/dev/null; y; [ -s ab\"$xc\" ] 2>/dev/null; y; [ -r ab\"$xc\" ] 2>/dev/null; y; [ -d ab\"$xc\" ] 2>/dev/null; y; [ ! -f ab\"$xc\" ] 2>/dev/null; y; [ -f x-ab\"$xc\" ] 2>/dev/null; y; echo\n"
            + "[ -e ./\"$n\" ] 2>/dev/null; y; [ -f ./\"$n\" ] 2>/dev/null; y; [ -s ./\"$n\" ] 2>/dev/null; y; [ -r ./\"$n\" ] 2>/dev/null; y; [ -d ./\"$n\" ] 2>/dev/null; y; [ ! -f ./\"$n\" ] 2>/dev/null; y; [ -f x-./\"$n\" ] 2>/dev/null; y; echo\n"
            + "[ -e ./'abc' ] 2>/dev/null; y; [ -f ./'abc' ] 2>/dev/null; y; [ -s ./'abc' ] 2>/dev/null; y; [ -r ./'abc' ] 2>/dev/null; y; [ -d ./'abc' ] 2>/dev/null; y; [ ! -f ./'abc' ] 2>/dev/null; y; [ -f x-./'abc' ] 2>/dev/null; y; echo\n"
            + "[ -e $x0\"b\"c ] 2>/dev/null; y; [ -f $x0\"b\"c ] 2>/dev/null; y; [ -s $x0\"b\"c ] 2>/dev/null; y; [ -r $x0\"b\"c ] 2>/dev/null; y; [ -d $x0\"b\"c ] 2>/dev/null; y; [ ! -f $x0\"b\"c ] 2>/dev/null; y; [ -f x-$x0\"b\"c ] 2>/dev/null; y; echo\n"
            + "[ -e ab$xc ] 2>/dev/null; y; [ -f ab$xc ] 2>/dev/null; y; [ -s ab$xc ] 2>/dev/null; y; [ -r ab$xc ] 2>/dev/null; y; [ -d ab$xc ] 2>/dev/null; y; [ ! -f ab$xc ] 2>/dev/null; y; [ -f x-ab$xc ] 2>/dev/null; y; echo\n"
            + "[ -e \"$d\"/'abc' ] 2>/dev/null; y; [ -f \"$d\"/'abc' ] 2>/dev/null; y; [ -s \"$d\"/'abc' ] 2>/dev/null; y; [ -r \"$d\"/'abc' ] 2>/dev/null; y; [ -d \"$d\"/'abc' ] 2>/dev/null; y; [ ! -f \"$d\"/'abc' ] 2>/dev/null; y; [ -f x-\"$d\"/'abc' ] 2>/dev/null; y; echo\n"
            + "[ -e $d/\"$n\" ] 2>/dev/null; y; [ -f $d/\"$n\" ] 2>/dev/null; y; [ -s $d/\"$n\" ] 2>/dev/null; y; [ -r $d/\"$n\" ] 2>/dev/null; y; [ -d $d/\"$n\" ] 2>/dev/null; y; [ ! -f $d/\"$n\" ] 2>/dev/null; y; [ -f x-$d/\"$n\" ] 2>/dev/null; y; echo\n"
            + "[ -e a\"$(echo b)\"c ] 2>/dev/null; y; [ -f a\"$(echo b)\"c ] 2>/dev/null; y; [ -s a\"$(echo b)\"c ] 2>/dev/null; y; [ -r a\"$(echo b)\"c ] 2>/dev/null; y; [ -d a\"$(echo b)\"c ] 2>/dev/null; y; [ ! -f a\"$(echo b)\"c ] 2>/dev/null; y; [ -f x-a\"$(echo b)\"c ] 2>/dev/null; y; echo\n"
            + "[ -e a$(echo b)'c' ] 2>/dev/null; y; [ -f a$(echo b)'c' ] 2>/dev/null; y; [ -s a$(echo b)'c' ] 2>/dev/null; y; [ -r a$(echo b)'c' ] 2>/dev/null; y; [ -d a$(echo b)'c' ] 2>/dev/null; y; [ ! -f a$(echo b)'c' ] 2>/dev/null; y; [ -f x-a$(echo b)'c' ] 2>/dev/null; y; echo\n"
            + "[ -e a$'b'c ] 2>/dev/null; y; [ -f a$'b'c ] 2>/dev/null; y; [ -s a$'b'c ] 2>/dev/null; y; [ -r a$'b'c ] 2>/dev/null; y; [ -d a$'b'c ] 2>/dev/null; y; [ ! -f a$'b'c ] 2>/dev/null; y; [ -f x-a$'b'c ] 2>/dev/null; y; echo\n"
            + "[ -e abc'' ] 2>/dev/null; y; [ -f abc'' ] 2>/dev/null; y; [ -s abc'' ] 2>/dev/null; y; [ -r abc'' ] 2>/dev/null; y; [ -d abc'' ] 2>/dev/null; y; [ ! -f abc'' ] 2>/dev/null; y; [ -f x-abc'' ] 2>/dev/null; y; echo\n"
            + "[ -e a' 'c ] 2>/dev/null; y; [ -f a' 'c ] 2>/dev/null; y; [ -s a' 'c ] 2>/dev/null; y; [ -r a' 'c ] 2>/dev/null; y; [ -d a' 'c ] 2>/dev/null; y; [ ! -f a' 'c ] 2>/dev/null; y; [ -f x-a' 'c ] 2>/dev/null; y; echo\n"
            + "[ -e a\\ c ] 2>/dev/null; y; [ -f a\\ c ] 2>/dev/null; y; [ -s a\\ c ] 2>/dev/null; y; [ -r a\\ c ] 2>/dev/null; y; [ -d a\\ c ] 2>/dev/null; y; [ ! -f a\\ c ] 2>/dev/null; y; [ -f x-a\\ c ] 2>/dev/null; y; echo\n"
            + "[ -e 'a c' ] 2>/dev/null; y; [ -f 'a c' ] 2>/dev/null; y; [ -s 'a c' ] 2>/dev/null; y; [ -r 'a c' ] 2>/dev/null; y; [ -d 'a c' ] 2>/dev/null; y; [ ! -f 'a c' ] 2>/dev/null; y; [ -f x-'a c' ] 2>/dev/null; y; echo\n"
            + "[ -e ./'a c' ] 2>/dev/null; y; [ -f ./'a c' ] 2>/dev/null; y; [ -s ./'a c' ] 2>/dev/null; y; [ -r ./'a c' ] 2>/dev/null; y; [ -d ./'a c' ] 2>/dev/null; y; [ ! -f ./'a c' ] 2>/dev/null; y; [ -f x-./'a c' ] 2>/dev/null; y; echo\n"
            + "[ -e a\"$sp\"c ] 2>/dev/null; y; [ -f a\"$sp\"c ] 2>/dev/null; y; [ -s a\"$sp\"c ] 2>/dev/null; y; [ -r a\"$sp\"c ] 2>/dev/null; y; [ -d a\"$sp\"c ] 2>/dev/null; y; [ ! -f a\"$sp\"c ] 2>/dev/null; y; [ -f x-a\"$sp\"c ] 2>/dev/null; y; echo\n"
            + "[ -e 'a '\"c\" ] 2>/dev/null; y; [ -f 'a '\"c\" ] 2>/dev/null; y; [ -s 'a '\"c\" ] 2>/dev/null; y; [ -r 'a '\"c\" ] 2>/dev/null; y; [ -d 'a '\"c\" ] 2>/dev/null; y; [ ! -f 'a '\"c\" ] 2>/dev/null; y; [ -f x-'a '\"c\" ] 2>/dev/null; y; echo");

    /// <summary><c>[[ ]]</c></summary>
    [SkippableFact]
    public Task FileTests_Double()
        => Eq("[[ -e a'b'c ]] 2>/dev/null; y; [[ -f a'b'c ]] 2>/dev/null; y; [[ -s a'b'c ]] 2>/dev/null; y; [[ -d a'b'c ]] 2>/dev/null; y; [[ ! -f a'b'c ]] 2>/dev/null; y; [[ -f a'b'c && -n a'b'c ]] 2>/dev/null; y; [[ -f x-a'b'c ]] 2>/dev/null; y; echo\n"
            + "[[ -e a\"b\"c ]] 2>/dev/null; y; [[ -f a\"b\"c ]] 2>/dev/null; y; [[ -s a\"b\"c ]] 2>/dev/null; y; [[ -d a\"b\"c ]] 2>/dev/null; y; [[ ! -f a\"b\"c ]] 2>/dev/null; y; [[ -f a\"b\"c && -n a\"b\"c ]] 2>/dev/null; y; [[ -f x-a\"b\"c ]] 2>/dev/null; y; echo\n"
            + "[[ -e 'a'bc ]] 2>/dev/null; y; [[ -f 'a'bc ]] 2>/dev/null; y; [[ -s 'a'bc ]] 2>/dev/null; y; [[ -d 'a'bc ]] 2>/dev/null; y; [[ ! -f 'a'bc ]] 2>/dev/null; y; [[ -f 'a'bc && -n 'a'bc ]] 2>/dev/null; y; [[ -f x-'a'bc ]] 2>/dev/null; y; echo\n"
            + "[[ -e ab'c' ]] 2>/dev/null; y; [[ -f ab'c' ]] 2>/dev/null; y; [[ -s ab'c' ]] 2>/dev/null; y; [[ -d ab'c' ]] 2>/dev/null; y; [[ ! -f ab'c' ]] 2>/dev/null; y; [[ -f ab'c' && -n ab'c' ]] 2>/dev/null; y; [[ -f x-ab'c' ]] 2>/dev/null; y; echo\n"
            + "[[ -e a\\bc ]] 2>/dev/null; y; [[ -f a\\bc ]] 2>/dev/null; y; [[ -s a\\bc ]] 2>/dev/null; y; [[ -d a\\bc ]] 2>/dev/null; y; [[ ! -f a\\bc ]] 2>/dev/null; y; [[ -f a\\bc && -n a\\bc ]] 2>/dev/null; y; [[ -f x-a\\bc ]] 2>/dev/null; y; echo\n"
            + "[[ -e a\"$x\"c ]] 2>/dev/null; y; [[ -f a\"$x\"c ]] 2>/dev/null; y; [[ -s a\"$x\"c ]] 2>/dev/null; y; [[ -d a\"$x\"c ]] 2>/dev/null; y; [[ ! -f a\"$x\"c ]] 2>/dev/null; y; [[ -f a\"$x\"c && -n a\"$x\"c ]] 2>/dev/null; y; [[ -f x-a\"$x\"c ]] 2>/dev/null; y; echo\n"
            + "[[ -e \"$x0\"bc ]] 2>/dev/null; y; [[ -f \"$x0\"bc ]] 2>/dev/null; y; [[ -s \"$x0\"bc ]] 2>/dev/null; y; [[ -d \"$x0\"bc ]] 2>/dev/null; y; [[ ! -f \"$x0\"bc ]] 2>/dev/null; y; [[ -f \"$x0\"bc && -n \"$x0\"bc ]] 2>/dev/null; y; [[ -f x-\"$x0\"bc ]] 2>/dev/null; y; echo\n"
            + "[[ -e ab\"$xc\" ]] 2>/dev/null; y; [[ -f ab\"$xc\" ]] 2>/dev/null; y; [[ -s ab\"$xc\" ]] 2>/dev/null; y; [[ -d ab\"$xc\" ]] 2>/dev/null; y; [[ ! -f ab\"$xc\" ]] 2>/dev/null; y; [[ -f ab\"$xc\" && -n ab\"$xc\" ]] 2>/dev/null; y; [[ -f x-ab\"$xc\" ]] 2>/dev/null; y; echo\n"
            + "[[ -e ./\"$n\" ]] 2>/dev/null; y; [[ -f ./\"$n\" ]] 2>/dev/null; y; [[ -s ./\"$n\" ]] 2>/dev/null; y; [[ -d ./\"$n\" ]] 2>/dev/null; y; [[ ! -f ./\"$n\" ]] 2>/dev/null; y; [[ -f ./\"$n\" && -n ./\"$n\" ]] 2>/dev/null; y; [[ -f x-./\"$n\" ]] 2>/dev/null; y; echo\n"
            + "[[ -e ./'abc' ]] 2>/dev/null; y; [[ -f ./'abc' ]] 2>/dev/null; y; [[ -s ./'abc' ]] 2>/dev/null; y; [[ -d ./'abc' ]] 2>/dev/null; y; [[ ! -f ./'abc' ]] 2>/dev/null; y; [[ -f ./'abc' && -n ./'abc' ]] 2>/dev/null; y; [[ -f x-./'abc' ]] 2>/dev/null; y; echo\n"
            + "[[ -e $x0\"b\"c ]] 2>/dev/null; y; [[ -f $x0\"b\"c ]] 2>/dev/null; y; [[ -s $x0\"b\"c ]] 2>/dev/null; y; [[ -d $x0\"b\"c ]] 2>/dev/null; y; [[ ! -f $x0\"b\"c ]] 2>/dev/null; y; [[ -f $x0\"b\"c && -n $x0\"b\"c ]] 2>/dev/null; y; [[ -f x-$x0\"b\"c ]] 2>/dev/null; y; echo\n"
            + "[[ -e ab$xc ]] 2>/dev/null; y; [[ -f ab$xc ]] 2>/dev/null; y; [[ -s ab$xc ]] 2>/dev/null; y; [[ -d ab$xc ]] 2>/dev/null; y; [[ ! -f ab$xc ]] 2>/dev/null; y; [[ -f ab$xc && -n ab$xc ]] 2>/dev/null; y; [[ -f x-ab$xc ]] 2>/dev/null; y; echo\n"
            + "[[ -e \"$d\"/'abc' ]] 2>/dev/null; y; [[ -f \"$d\"/'abc' ]] 2>/dev/null; y; [[ -s \"$d\"/'abc' ]] 2>/dev/null; y; [[ -d \"$d\"/'abc' ]] 2>/dev/null; y; [[ ! -f \"$d\"/'abc' ]] 2>/dev/null; y; [[ -f \"$d\"/'abc' && -n \"$d\"/'abc' ]] 2>/dev/null; y; [[ -f x-\"$d\"/'abc' ]] 2>/dev/null; y; echo\n"
            + "[[ -e $d/\"$n\" ]] 2>/dev/null; y; [[ -f $d/\"$n\" ]] 2>/dev/null; y; [[ -s $d/\"$n\" ]] 2>/dev/null; y; [[ -d $d/\"$n\" ]] 2>/dev/null; y; [[ ! -f $d/\"$n\" ]] 2>/dev/null; y; [[ -f $d/\"$n\" && -n $d/\"$n\" ]] 2>/dev/null; y; [[ -f x-$d/\"$n\" ]] 2>/dev/null; y; echo\n"
            + "[[ -e a\"$(echo b)\"c ]] 2>/dev/null; y; [[ -f a\"$(echo b)\"c ]] 2>/dev/null; y; [[ -s a\"$(echo b)\"c ]] 2>/dev/null; y; [[ -d a\"$(echo b)\"c ]] 2>/dev/null; y; [[ ! -f a\"$(echo b)\"c ]] 2>/dev/null; y; [[ -f a\"$(echo b)\"c && -n a\"$(echo b)\"c ]] 2>/dev/null; y; [[ -f x-a\"$(echo b)\"c ]] 2>/dev/null; y; echo\n"
            + "[[ -e a$(echo b)'c' ]] 2>/dev/null; y; [[ -f a$(echo b)'c' ]] 2>/dev/null; y; [[ -s a$(echo b)'c' ]] 2>/dev/null; y; [[ -d a$(echo b)'c' ]] 2>/dev/null; y; [[ ! -f a$(echo b)'c' ]] 2>/dev/null; y; [[ -f a$(echo b)'c' && -n a$(echo b)'c' ]] 2>/dev/null; y; [[ -f x-a$(echo b)'c' ]] 2>/dev/null; y; echo\n"
            + "[[ -e a$'b'c ]] 2>/dev/null; y; [[ -f a$'b'c ]] 2>/dev/null; y; [[ -s a$'b'c ]] 2>/dev/null; y; [[ -d a$'b'c ]] 2>/dev/null; y; [[ ! -f a$'b'c ]] 2>/dev/null; y; [[ -f a$'b'c && -n a$'b'c ]] 2>/dev/null; y; [[ -f x-a$'b'c ]] 2>/dev/null; y; echo\n"
            + "[[ -e abc'' ]] 2>/dev/null; y; [[ -f abc'' ]] 2>/dev/null; y; [[ -s abc'' ]] 2>/dev/null; y; [[ -d abc'' ]] 2>/dev/null; y; [[ ! -f abc'' ]] 2>/dev/null; y; [[ -f abc'' && -n abc'' ]] 2>/dev/null; y; [[ -f x-abc'' ]] 2>/dev/null; y; echo\n"
            + "[[ -e a' 'c ]] 2>/dev/null; y; [[ -f a' 'c ]] 2>/dev/null; y; [[ -s a' 'c ]] 2>/dev/null; y; [[ -d a' 'c ]] 2>/dev/null; y; [[ ! -f a' 'c ]] 2>/dev/null; y; [[ -f a' 'c && -n a' 'c ]] 2>/dev/null; y; [[ -f x-a' 'c ]] 2>/dev/null; y; echo\n"
            + "[[ -e a\\ c ]] 2>/dev/null; y; [[ -f a\\ c ]] 2>/dev/null; y; [[ -s a\\ c ]] 2>/dev/null; y; [[ -d a\\ c ]] 2>/dev/null; y; [[ ! -f a\\ c ]] 2>/dev/null; y; [[ -f a\\ c && -n a\\ c ]] 2>/dev/null; y; [[ -f x-a\\ c ]] 2>/dev/null; y; echo\n"
            + "[[ -e 'a c' ]] 2>/dev/null; y; [[ -f 'a c' ]] 2>/dev/null; y; [[ -s 'a c' ]] 2>/dev/null; y; [[ -d 'a c' ]] 2>/dev/null; y; [[ ! -f 'a c' ]] 2>/dev/null; y; [[ -f 'a c' && -n 'a c' ]] 2>/dev/null; y; [[ -f x-'a c' ]] 2>/dev/null; y; echo\n"
            + "[[ -e ./'a c' ]] 2>/dev/null; y; [[ -f ./'a c' ]] 2>/dev/null; y; [[ -s ./'a c' ]] 2>/dev/null; y; [[ -d ./'a c' ]] 2>/dev/null; y; [[ ! -f ./'a c' ]] 2>/dev/null; y; [[ -f ./'a c' && -n ./'a c' ]] 2>/dev/null; y; [[ -f x-./'a c' ]] 2>/dev/null; y; echo\n"
            + "[[ -e a\"$sp\"c ]] 2>/dev/null; y; [[ -f a\"$sp\"c ]] 2>/dev/null; y; [[ -s a\"$sp\"c ]] 2>/dev/null; y; [[ -d a\"$sp\"c ]] 2>/dev/null; y; [[ ! -f a\"$sp\"c ]] 2>/dev/null; y; [[ -f a\"$sp\"c && -n a\"$sp\"c ]] 2>/dev/null; y; [[ -f x-a\"$sp\"c ]] 2>/dev/null; y; echo\n"
            + "[[ -e 'a '\"c\" ]] 2>/dev/null; y; [[ -f 'a '\"c\" ]] 2>/dev/null; y; [[ -s 'a '\"c\" ]] 2>/dev/null; y; [[ -d 'a '\"c\" ]] 2>/dev/null; y; [[ ! -f 'a '\"c\" ]] 2>/dev/null; y; [[ -f 'a '\"c\" && -n 'a '\"c\" ]] 2>/dev/null; y; [[ -f x-'a '\"c\" ]] 2>/dev/null; y; echo");

    /// <summary><c>test</c>, which was right.</summary>
    [SkippableFact]
    public Task FileTests_Command()
        => Eq("test -e a'b'c 2>/dev/null; y; test -f a'b'c 2>/dev/null; y; test a'b'c -nt old 2>/dev/null; y; test a'b'c = 'abc' 2>/dev/null; y; echo\n"
            + "test -e a\"b\"c 2>/dev/null; y; test -f a\"b\"c 2>/dev/null; y; test a\"b\"c -nt old 2>/dev/null; y; test a\"b\"c = 'abc' 2>/dev/null; y; echo\n"
            + "test -e 'a'bc 2>/dev/null; y; test -f 'a'bc 2>/dev/null; y; test 'a'bc -nt old 2>/dev/null; y; test 'a'bc = 'abc' 2>/dev/null; y; echo\n"
            + "test -e ab'c' 2>/dev/null; y; test -f ab'c' 2>/dev/null; y; test ab'c' -nt old 2>/dev/null; y; test ab'c' = 'abc' 2>/dev/null; y; echo\n"
            + "test -e a\\bc 2>/dev/null; y; test -f a\\bc 2>/dev/null; y; test a\\bc -nt old 2>/dev/null; y; test a\\bc = 'abc' 2>/dev/null; y; echo\n"
            + "test -e a\"$x\"c 2>/dev/null; y; test -f a\"$x\"c 2>/dev/null; y; test a\"$x\"c -nt old 2>/dev/null; y; test a\"$x\"c = 'abc' 2>/dev/null; y; echo\n"
            + "test -e \"$x0\"bc 2>/dev/null; y; test -f \"$x0\"bc 2>/dev/null; y; test \"$x0\"bc -nt old 2>/dev/null; y; test \"$x0\"bc = 'abc' 2>/dev/null; y; echo\n"
            + "test -e ab\"$xc\" 2>/dev/null; y; test -f ab\"$xc\" 2>/dev/null; y; test ab\"$xc\" -nt old 2>/dev/null; y; test ab\"$xc\" = 'abc' 2>/dev/null; y; echo\n"
            + "test -e ./\"$n\" 2>/dev/null; y; test -f ./\"$n\" 2>/dev/null; y; test ./\"$n\" -nt old 2>/dev/null; y; test ./\"$n\" = 'abc' 2>/dev/null; y; echo\n"
            + "test -e ./'abc' 2>/dev/null; y; test -f ./'abc' 2>/dev/null; y; test ./'abc' -nt old 2>/dev/null; y; test ./'abc' = 'abc' 2>/dev/null; y; echo\n"
            + "test -e $x0\"b\"c 2>/dev/null; y; test -f $x0\"b\"c 2>/dev/null; y; test $x0\"b\"c -nt old 2>/dev/null; y; test $x0\"b\"c = 'abc' 2>/dev/null; y; echo\n"
            + "test -e ab$xc 2>/dev/null; y; test -f ab$xc 2>/dev/null; y; test ab$xc -nt old 2>/dev/null; y; test ab$xc = 'abc' 2>/dev/null; y; echo\n"
            + "test -e \"$d\"/'abc' 2>/dev/null; y; test -f \"$d\"/'abc' 2>/dev/null; y; test \"$d\"/'abc' -nt old 2>/dev/null; y; test \"$d\"/'abc' = 'abc' 2>/dev/null; y; echo\n"
            + "test -e $d/\"$n\" 2>/dev/null; y; test -f $d/\"$n\" 2>/dev/null; y; test $d/\"$n\" -nt old 2>/dev/null; y; test $d/\"$n\" = 'abc' 2>/dev/null; y; echo\n"
            + "test -e a\"$(echo b)\"c 2>/dev/null; y; test -f a\"$(echo b)\"c 2>/dev/null; y; test a\"$(echo b)\"c -nt old 2>/dev/null; y; test a\"$(echo b)\"c = 'abc' 2>/dev/null; y; echo\n"
            + "test -e a$(echo b)'c' 2>/dev/null; y; test -f a$(echo b)'c' 2>/dev/null; y; test a$(echo b)'c' -nt old 2>/dev/null; y; test a$(echo b)'c' = 'abc' 2>/dev/null; y; echo\n"
            + "test -e a$'b'c 2>/dev/null; y; test -f a$'b'c 2>/dev/null; y; test a$'b'c -nt old 2>/dev/null; y; test a$'b'c = 'abc' 2>/dev/null; y; echo\n"
            + "test -e abc'' 2>/dev/null; y; test -f abc'' 2>/dev/null; y; test abc'' -nt old 2>/dev/null; y; test abc'' = 'abc' 2>/dev/null; y; echo\n"
            + "test -e a' 'c 2>/dev/null; y; test -f a' 'c 2>/dev/null; y; test a' 'c -nt old 2>/dev/null; y; test a' 'c = 'a c' 2>/dev/null; y; echo\n"
            + "test -e a\\ c 2>/dev/null; y; test -f a\\ c 2>/dev/null; y; test a\\ c -nt old 2>/dev/null; y; test a\\ c = 'a c' 2>/dev/null; y; echo\n"
            + "test -e 'a c' 2>/dev/null; y; test -f 'a c' 2>/dev/null; y; test 'a c' -nt old 2>/dev/null; y; test 'a c' = 'a c' 2>/dev/null; y; echo\n"
            + "test -e ./'a c' 2>/dev/null; y; test -f ./'a c' 2>/dev/null; y; test ./'a c' -nt old 2>/dev/null; y; test ./'a c' = 'a c' 2>/dev/null; y; echo\n"
            + "test -e a\"$sp\"c 2>/dev/null; y; test -f a\"$sp\"c 2>/dev/null; y; test a\"$sp\"c -nt old 2>/dev/null; y; test a\"$sp\"c = 'a c' 2>/dev/null; y; echo\n"
            + "test -e 'a '\"c\" 2>/dev/null; y; test -f 'a '\"c\" 2>/dev/null; y; test 'a '\"c\" -nt old 2>/dev/null; y; test 'a '\"c\" = 'a c' 2>/dev/null; y; echo");

    /// <summary>Newer, older, the same file.</summary>
    [SkippableFact]
    public Task TwoFiles()
        => Eq("[ a'b'c -nt old ] 2>/dev/null; y; [ old -ot a'b'c ] 2>/dev/null; y; [ a'b'c -ef a'b'c ] 2>/dev/null; y; [[ a'b'c -nt old ]] 2>/dev/null; y; [[ old -ot a'b'c ]] 2>/dev/null; y; [[ a'b'c -ef a'b'c ]] 2>/dev/null; y; echo\n"
            + "[ a\"b\"c -nt old ] 2>/dev/null; y; [ old -ot a\"b\"c ] 2>/dev/null; y; [ a\"b\"c -ef a\"b\"c ] 2>/dev/null; y; [[ a\"b\"c -nt old ]] 2>/dev/null; y; [[ old -ot a\"b\"c ]] 2>/dev/null; y; [[ a\"b\"c -ef a\"b\"c ]] 2>/dev/null; y; echo\n"
            + "[ 'a'bc -nt old ] 2>/dev/null; y; [ old -ot 'a'bc ] 2>/dev/null; y; [ 'a'bc -ef 'a'bc ] 2>/dev/null; y; [[ 'a'bc -nt old ]] 2>/dev/null; y; [[ old -ot 'a'bc ]] 2>/dev/null; y; [[ 'a'bc -ef 'a'bc ]] 2>/dev/null; y; echo\n"
            + "[ ab'c' -nt old ] 2>/dev/null; y; [ old -ot ab'c' ] 2>/dev/null; y; [ ab'c' -ef ab'c' ] 2>/dev/null; y; [[ ab'c' -nt old ]] 2>/dev/null; y; [[ old -ot ab'c' ]] 2>/dev/null; y; [[ ab'c' -ef ab'c' ]] 2>/dev/null; y; echo\n"
            + "[ a\\bc -nt old ] 2>/dev/null; y; [ old -ot a\\bc ] 2>/dev/null; y; [ a\\bc -ef a\\bc ] 2>/dev/null; y; [[ a\\bc -nt old ]] 2>/dev/null; y; [[ old -ot a\\bc ]] 2>/dev/null; y; [[ a\\bc -ef a\\bc ]] 2>/dev/null; y; echo\n"
            + "[ a\"$x\"c -nt old ] 2>/dev/null; y; [ old -ot a\"$x\"c ] 2>/dev/null; y; [ a\"$x\"c -ef a\"$x\"c ] 2>/dev/null; y; [[ a\"$x\"c -nt old ]] 2>/dev/null; y; [[ old -ot a\"$x\"c ]] 2>/dev/null; y; [[ a\"$x\"c -ef a\"$x\"c ]] 2>/dev/null; y; echo\n"
            + "[ \"$x0\"bc -nt old ] 2>/dev/null; y; [ old -ot \"$x0\"bc ] 2>/dev/null; y; [ \"$x0\"bc -ef \"$x0\"bc ] 2>/dev/null; y; [[ \"$x0\"bc -nt old ]] 2>/dev/null; y; [[ old -ot \"$x0\"bc ]] 2>/dev/null; y; [[ \"$x0\"bc -ef \"$x0\"bc ]] 2>/dev/null; y; echo\n"
            + "[ ab\"$xc\" -nt old ] 2>/dev/null; y; [ old -ot ab\"$xc\" ] 2>/dev/null; y; [ ab\"$xc\" -ef ab\"$xc\" ] 2>/dev/null; y; [[ ab\"$xc\" -nt old ]] 2>/dev/null; y; [[ old -ot ab\"$xc\" ]] 2>/dev/null; y; [[ ab\"$xc\" -ef ab\"$xc\" ]] 2>/dev/null; y; echo\n"
            + "[ ./\"$n\" -nt old ] 2>/dev/null; y; [ old -ot ./\"$n\" ] 2>/dev/null; y; [ ./\"$n\" -ef ./\"$n\" ] 2>/dev/null; y; [[ ./\"$n\" -nt old ]] 2>/dev/null; y; [[ old -ot ./\"$n\" ]] 2>/dev/null; y; [[ ./\"$n\" -ef ./\"$n\" ]] 2>/dev/null; y; echo\n"
            + "[ ./'abc' -nt old ] 2>/dev/null; y; [ old -ot ./'abc' ] 2>/dev/null; y; [ ./'abc' -ef ./'abc' ] 2>/dev/null; y; [[ ./'abc' -nt old ]] 2>/dev/null; y; [[ old -ot ./'abc' ]] 2>/dev/null; y; [[ ./'abc' -ef ./'abc' ]] 2>/dev/null; y; echo\n"
            + "[ $x0\"b\"c -nt old ] 2>/dev/null; y; [ old -ot $x0\"b\"c ] 2>/dev/null; y; [ $x0\"b\"c -ef $x0\"b\"c ] 2>/dev/null; y; [[ $x0\"b\"c -nt old ]] 2>/dev/null; y; [[ old -ot $x0\"b\"c ]] 2>/dev/null; y; [[ $x0\"b\"c -ef $x0\"b\"c ]] 2>/dev/null; y; echo\n"
            + "[ ab$xc -nt old ] 2>/dev/null; y; [ old -ot ab$xc ] 2>/dev/null; y; [ ab$xc -ef ab$xc ] 2>/dev/null; y; [[ ab$xc -nt old ]] 2>/dev/null; y; [[ old -ot ab$xc ]] 2>/dev/null; y; [[ ab$xc -ef ab$xc ]] 2>/dev/null; y; echo\n"
            + "[ \"$d\"/'abc' -nt old ] 2>/dev/null; y; [ old -ot \"$d\"/'abc' ] 2>/dev/null; y; [ \"$d\"/'abc' -ef \"$d\"/'abc' ] 2>/dev/null; y; [[ \"$d\"/'abc' -nt old ]] 2>/dev/null; y; [[ old -ot \"$d\"/'abc' ]] 2>/dev/null; y; [[ \"$d\"/'abc' -ef \"$d\"/'abc' ]] 2>/dev/null; y; echo\n"
            + "[ $d/\"$n\" -nt old ] 2>/dev/null; y; [ old -ot $d/\"$n\" ] 2>/dev/null; y; [ $d/\"$n\" -ef $d/\"$n\" ] 2>/dev/null; y; [[ $d/\"$n\" -nt old ]] 2>/dev/null; y; [[ old -ot $d/\"$n\" ]] 2>/dev/null; y; [[ $d/\"$n\" -ef $d/\"$n\" ]] 2>/dev/null; y; echo\n"
            + "[ a\"$(echo b)\"c -nt old ] 2>/dev/null; y; [ old -ot a\"$(echo b)\"c ] 2>/dev/null; y; [ a\"$(echo b)\"c -ef a\"$(echo b)\"c ] 2>/dev/null; y; [[ a\"$(echo b)\"c -nt old ]] 2>/dev/null; y; [[ old -ot a\"$(echo b)\"c ]] 2>/dev/null; y; [[ a\"$(echo b)\"c -ef a\"$(echo b)\"c ]] 2>/dev/null; y; echo\n"
            + "[ a$(echo b)'c' -nt old ] 2>/dev/null; y; [ old -ot a$(echo b)'c' ] 2>/dev/null; y; [ a$(echo b)'c' -ef a$(echo b)'c' ] 2>/dev/null; y; [[ a$(echo b)'c' -nt old ]] 2>/dev/null; y; [[ old -ot a$(echo b)'c' ]] 2>/dev/null; y; [[ a$(echo b)'c' -ef a$(echo b)'c' ]] 2>/dev/null; y; echo\n"
            + "[ a$'b'c -nt old ] 2>/dev/null; y; [ old -ot a$'b'c ] 2>/dev/null; y; [ a$'b'c -ef a$'b'c ] 2>/dev/null; y; [[ a$'b'c -nt old ]] 2>/dev/null; y; [[ old -ot a$'b'c ]] 2>/dev/null; y; [[ a$'b'c -ef a$'b'c ]] 2>/dev/null; y; echo\n"
            + "[ abc'' -nt old ] 2>/dev/null; y; [ old -ot abc'' ] 2>/dev/null; y; [ abc'' -ef abc'' ] 2>/dev/null; y; [[ abc'' -nt old ]] 2>/dev/null; y; [[ old -ot abc'' ]] 2>/dev/null; y; [[ abc'' -ef abc'' ]] 2>/dev/null; y; echo\n"
            + "[ a' 'c -nt old ] 2>/dev/null; y; [ old -ot a' 'c ] 2>/dev/null; y; [ a' 'c -ef a' 'c ] 2>/dev/null; y; [[ a' 'c -nt old ]] 2>/dev/null; y; [[ old -ot a' 'c ]] 2>/dev/null; y; [[ a' 'c -ef a' 'c ]] 2>/dev/null; y; echo\n"
            + "[ a\\ c -nt old ] 2>/dev/null; y; [ old -ot a\\ c ] 2>/dev/null; y; [ a\\ c -ef a\\ c ] 2>/dev/null; y; [[ a\\ c -nt old ]] 2>/dev/null; y; [[ old -ot a\\ c ]] 2>/dev/null; y; [[ a\\ c -ef a\\ c ]] 2>/dev/null; y; echo\n"
            + "[ 'a c' -nt old ] 2>/dev/null; y; [ old -ot 'a c' ] 2>/dev/null; y; [ 'a c' -ef 'a c' ] 2>/dev/null; y; [[ 'a c' -nt old ]] 2>/dev/null; y; [[ old -ot 'a c' ]] 2>/dev/null; y; [[ 'a c' -ef 'a c' ]] 2>/dev/null; y; echo\n"
            + "[ ./'a c' -nt old ] 2>/dev/null; y; [ old -ot ./'a c' ] 2>/dev/null; y; [ ./'a c' -ef ./'a c' ] 2>/dev/null; y; [[ ./'a c' -nt old ]] 2>/dev/null; y; [[ old -ot ./'a c' ]] 2>/dev/null; y; [[ ./'a c' -ef ./'a c' ]] 2>/dev/null; y; echo\n"
            + "[ a\"$sp\"c -nt old ] 2>/dev/null; y; [ old -ot a\"$sp\"c ] 2>/dev/null; y; [ a\"$sp\"c -ef a\"$sp\"c ] 2>/dev/null; y; [[ a\"$sp\"c -nt old ]] 2>/dev/null; y; [[ old -ot a\"$sp\"c ]] 2>/dev/null; y; [[ a\"$sp\"c -ef a\"$sp\"c ]] 2>/dev/null; y; echo\n"
            + "[ 'a '\"c\" -nt old ] 2>/dev/null; y; [ old -ot 'a '\"c\" ] 2>/dev/null; y; [ 'a '\"c\" -ef 'a '\"c\" ] 2>/dev/null; y; [[ 'a '\"c\" -nt old ]] 2>/dev/null; y; [[ old -ot 'a '\"c\" ]] 2>/dev/null; y; [[ 'a '\"c\" -ef 'a '\"c\" ]] 2>/dev/null; y; echo");

    /// <summary>Equal, not equal, empty.</summary>
    [SkippableFact]
    public Task Strings()
        => Eq("[ a'b'c = 'abc' ] 2>/dev/null; y; [ 'abc' = a'b'c ] 2>/dev/null; y; [ a'b'c != 'abc' ] 2>/dev/null; y; [ -n a'b'c ] 2>/dev/null; y; [ -z a'b'c ] 2>/dev/null; y; [ xa'b'c = 'xabc' ] 2>/dev/null; y; [[ a'b'c == 'abc' ]] 2>/dev/null; y; [[ 'abc' == a'b'c ]] 2>/dev/null; y; [[ a'b'c != 'abc' ]] 2>/dev/null; y; [[ a'b'c == a*c ]] 2>/dev/null; y; [[ xa'b'c = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ a\"b\"c = 'abc' ] 2>/dev/null; y; [ 'abc' = a\"b\"c ] 2>/dev/null; y; [ a\"b\"c != 'abc' ] 2>/dev/null; y; [ -n a\"b\"c ] 2>/dev/null; y; [ -z a\"b\"c ] 2>/dev/null; y; [ xa\"b\"c = 'xabc' ] 2>/dev/null; y; [[ a\"b\"c == 'abc' ]] 2>/dev/null; y; [[ 'abc' == a\"b\"c ]] 2>/dev/null; y; [[ a\"b\"c != 'abc' ]] 2>/dev/null; y; [[ a\"b\"c == a*c ]] 2>/dev/null; y; [[ xa\"b\"c = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ 'a'bc = 'abc' ] 2>/dev/null; y; [ 'abc' = 'a'bc ] 2>/dev/null; y; [ 'a'bc != 'abc' ] 2>/dev/null; y; [ -n 'a'bc ] 2>/dev/null; y; [ -z 'a'bc ] 2>/dev/null; y; [ x'a'bc = 'xabc' ] 2>/dev/null; y; [[ 'a'bc == 'abc' ]] 2>/dev/null; y; [[ 'abc' == 'a'bc ]] 2>/dev/null; y; [[ 'a'bc != 'abc' ]] 2>/dev/null; y; [[ 'a'bc == a*c ]] 2>/dev/null; y; [[ x'a'bc = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ ab'c' = 'abc' ] 2>/dev/null; y; [ 'abc' = ab'c' ] 2>/dev/null; y; [ ab'c' != 'abc' ] 2>/dev/null; y; [ -n ab'c' ] 2>/dev/null; y; [ -z ab'c' ] 2>/dev/null; y; [ xab'c' = 'xabc' ] 2>/dev/null; y; [[ ab'c' == 'abc' ]] 2>/dev/null; y; [[ 'abc' == ab'c' ]] 2>/dev/null; y; [[ ab'c' != 'abc' ]] 2>/dev/null; y; [[ ab'c' == a*c ]] 2>/dev/null; y; [[ xab'c' = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ a\\bc = 'abc' ] 2>/dev/null; y; [ 'abc' = a\\bc ] 2>/dev/null; y; [ a\\bc != 'abc' ] 2>/dev/null; y; [ -n a\\bc ] 2>/dev/null; y; [ -z a\\bc ] 2>/dev/null; y; [ xa\\bc = 'xabc' ] 2>/dev/null; y; [[ a\\bc == 'abc' ]] 2>/dev/null; y; [[ 'abc' == a\\bc ]] 2>/dev/null; y; [[ a\\bc != 'abc' ]] 2>/dev/null; y; [[ a\\bc == a*c ]] 2>/dev/null; y; [[ xa\\bc = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ a\"$x\"c = 'abc' ] 2>/dev/null; y; [ 'abc' = a\"$x\"c ] 2>/dev/null; y; [ a\"$x\"c != 'abc' ] 2>/dev/null; y; [ -n a\"$x\"c ] 2>/dev/null; y; [ -z a\"$x\"c ] 2>/dev/null; y; [ xa\"$x\"c = 'xabc' ] 2>/dev/null; y; [[ a\"$x\"c == 'abc' ]] 2>/dev/null; y; [[ 'abc' == a\"$x\"c ]] 2>/dev/null; y; [[ a\"$x\"c != 'abc' ]] 2>/dev/null; y; [[ a\"$x\"c == a*c ]] 2>/dev/null; y; [[ xa\"$x\"c = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ \"$x0\"bc = 'abc' ] 2>/dev/null; y; [ 'abc' = \"$x0\"bc ] 2>/dev/null; y; [ \"$x0\"bc != 'abc' ] 2>/dev/null; y; [ -n \"$x0\"bc ] 2>/dev/null; y; [ -z \"$x0\"bc ] 2>/dev/null; y; [ x\"$x0\"bc = 'xabc' ] 2>/dev/null; y; [[ \"$x0\"bc == 'abc' ]] 2>/dev/null; y; [[ 'abc' == \"$x0\"bc ]] 2>/dev/null; y; [[ \"$x0\"bc != 'abc' ]] 2>/dev/null; y; [[ \"$x0\"bc == a*c ]] 2>/dev/null; y; [[ x\"$x0\"bc = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ ab\"$xc\" = 'abc' ] 2>/dev/null; y; [ 'abc' = ab\"$xc\" ] 2>/dev/null; y; [ ab\"$xc\" != 'abc' ] 2>/dev/null; y; [ -n ab\"$xc\" ] 2>/dev/null; y; [ -z ab\"$xc\" ] 2>/dev/null; y; [ xab\"$xc\" = 'xabc' ] 2>/dev/null; y; [[ ab\"$xc\" == 'abc' ]] 2>/dev/null; y; [[ 'abc' == ab\"$xc\" ]] 2>/dev/null; y; [[ ab\"$xc\" != 'abc' ]] 2>/dev/null; y; [[ ab\"$xc\" == a*c ]] 2>/dev/null; y; [[ xab\"$xc\" = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ ./\"$n\" = 'abc' ] 2>/dev/null; y; [ 'abc' = ./\"$n\" ] 2>/dev/null; y; [ ./\"$n\" != 'abc' ] 2>/dev/null; y; [ -n ./\"$n\" ] 2>/dev/null; y; [ -z ./\"$n\" ] 2>/dev/null; y; [ x./\"$n\" = 'xabc' ] 2>/dev/null; y; [[ ./\"$n\" == 'abc' ]] 2>/dev/null; y; [[ 'abc' == ./\"$n\" ]] 2>/dev/null; y; [[ ./\"$n\" != 'abc' ]] 2>/dev/null; y; [[ ./\"$n\" == a*c ]] 2>/dev/null; y; [[ x./\"$n\" = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ ./'abc' = 'abc' ] 2>/dev/null; y; [ 'abc' = ./'abc' ] 2>/dev/null; y; [ ./'abc' != 'abc' ] 2>/dev/null; y; [ -n ./'abc' ] 2>/dev/null; y; [ -z ./'abc' ] 2>/dev/null; y; [ x./'abc' = 'xabc' ] 2>/dev/null; y; [[ ./'abc' == 'abc' ]] 2>/dev/null; y; [[ 'abc' == ./'abc' ]] 2>/dev/null; y; [[ ./'abc' != 'abc' ]] 2>/dev/null; y; [[ ./'abc' == a*c ]] 2>/dev/null; y; [[ x./'abc' = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ $x0\"b\"c = 'abc' ] 2>/dev/null; y; [ 'abc' = $x0\"b\"c ] 2>/dev/null; y; [ $x0\"b\"c != 'abc' ] 2>/dev/null; y; [ -n $x0\"b\"c ] 2>/dev/null; y; [ -z $x0\"b\"c ] 2>/dev/null; y; [ x$x0\"b\"c = 'xabc' ] 2>/dev/null; y; [[ $x0\"b\"c == 'abc' ]] 2>/dev/null; y; [[ 'abc' == $x0\"b\"c ]] 2>/dev/null; y; [[ $x0\"b\"c != 'abc' ]] 2>/dev/null; y; [[ $x0\"b\"c == a*c ]] 2>/dev/null; y; [[ x$x0\"b\"c = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ ab$xc = 'abc' ] 2>/dev/null; y; [ 'abc' = ab$xc ] 2>/dev/null; y; [ ab$xc != 'abc' ] 2>/dev/null; y; [ -n ab$xc ] 2>/dev/null; y; [ -z ab$xc ] 2>/dev/null; y; [ xab$xc = 'xabc' ] 2>/dev/null; y; [[ ab$xc == 'abc' ]] 2>/dev/null; y; [[ 'abc' == ab$xc ]] 2>/dev/null; y; [[ ab$xc != 'abc' ]] 2>/dev/null; y; [[ ab$xc == a*c ]] 2>/dev/null; y; [[ xab$xc = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ \"$d\"/'abc' = 'abc' ] 2>/dev/null; y; [ 'abc' = \"$d\"/'abc' ] 2>/dev/null; y; [ \"$d\"/'abc' != 'abc' ] 2>/dev/null; y; [ -n \"$d\"/'abc' ] 2>/dev/null; y; [ -z \"$d\"/'abc' ] 2>/dev/null; y; [ x\"$d\"/'abc' = 'xabc' ] 2>/dev/null; y; [[ \"$d\"/'abc' == 'abc' ]] 2>/dev/null; y; [[ 'abc' == \"$d\"/'abc' ]] 2>/dev/null; y; [[ \"$d\"/'abc' != 'abc' ]] 2>/dev/null; y; [[ \"$d\"/'abc' == a*c ]] 2>/dev/null; y; [[ x\"$d\"/'abc' = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ $d/\"$n\" = 'abc' ] 2>/dev/null; y; [ 'abc' = $d/\"$n\" ] 2>/dev/null; y; [ $d/\"$n\" != 'abc' ] 2>/dev/null; y; [ -n $d/\"$n\" ] 2>/dev/null; y; [ -z $d/\"$n\" ] 2>/dev/null; y; [ x$d/\"$n\" = 'xabc' ] 2>/dev/null; y; [[ $d/\"$n\" == 'abc' ]] 2>/dev/null; y; [[ 'abc' == $d/\"$n\" ]] 2>/dev/null; y; [[ $d/\"$n\" != 'abc' ]] 2>/dev/null; y; [[ $d/\"$n\" == a*c ]] 2>/dev/null; y; [[ x$d/\"$n\" = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ a\"$(echo b)\"c = 'abc' ] 2>/dev/null; y; [ 'abc' = a\"$(echo b)\"c ] 2>/dev/null; y; [ a\"$(echo b)\"c != 'abc' ] 2>/dev/null; y; [ -n a\"$(echo b)\"c ] 2>/dev/null; y; [ -z a\"$(echo b)\"c ] 2>/dev/null; y; [ xa\"$(echo b)\"c = 'xabc' ] 2>/dev/null; y; [[ a\"$(echo b)\"c == 'abc' ]] 2>/dev/null; y; [[ 'abc' == a\"$(echo b)\"c ]] 2>/dev/null; y; [[ a\"$(echo b)\"c != 'abc' ]] 2>/dev/null; y; [[ a\"$(echo b)\"c == a*c ]] 2>/dev/null; y; [[ xa\"$(echo b)\"c = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ a$(echo b)'c' = 'abc' ] 2>/dev/null; y; [ 'abc' = a$(echo b)'c' ] 2>/dev/null; y; [ a$(echo b)'c' != 'abc' ] 2>/dev/null; y; [ -n a$(echo b)'c' ] 2>/dev/null; y; [ -z a$(echo b)'c' ] 2>/dev/null; y; [ xa$(echo b)'c' = 'xabc' ] 2>/dev/null; y; [[ a$(echo b)'c' == 'abc' ]] 2>/dev/null; y; [[ 'abc' == a$(echo b)'c' ]] 2>/dev/null; y; [[ a$(echo b)'c' != 'abc' ]] 2>/dev/null; y; [[ a$(echo b)'c' == a*c ]] 2>/dev/null; y; [[ xa$(echo b)'c' = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ a$'b'c = 'abc' ] 2>/dev/null; y; [ 'abc' = a$'b'c ] 2>/dev/null; y; [ a$'b'c != 'abc' ] 2>/dev/null; y; [ -n a$'b'c ] 2>/dev/null; y; [ -z a$'b'c ] 2>/dev/null; y; [ xa$'b'c = 'xabc' ] 2>/dev/null; y; [[ a$'b'c == 'abc' ]] 2>/dev/null; y; [[ 'abc' == a$'b'c ]] 2>/dev/null; y; [[ a$'b'c != 'abc' ]] 2>/dev/null; y; [[ a$'b'c == a*c ]] 2>/dev/null; y; [[ xa$'b'c = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ abc'' = 'abc' ] 2>/dev/null; y; [ 'abc' = abc'' ] 2>/dev/null; y; [ abc'' != 'abc' ] 2>/dev/null; y; [ -n abc'' ] 2>/dev/null; y; [ -z abc'' ] 2>/dev/null; y; [ xabc'' = 'xabc' ] 2>/dev/null; y; [[ abc'' == 'abc' ]] 2>/dev/null; y; [[ 'abc' == abc'' ]] 2>/dev/null; y; [[ abc'' != 'abc' ]] 2>/dev/null; y; [[ abc'' == a*c ]] 2>/dev/null; y; [[ xabc'' = 'xabc' ]] 2>/dev/null; y; echo\n"
            + "[ a' 'c = 'a c' ] 2>/dev/null; y; [ 'a c' = a' 'c ] 2>/dev/null; y; [ a' 'c != 'a c' ] 2>/dev/null; y; [ -n a' 'c ] 2>/dev/null; y; [ -z a' 'c ] 2>/dev/null; y; [ xa' 'c = 'xa c' ] 2>/dev/null; y; [[ a' 'c == 'a c' ]] 2>/dev/null; y; [[ 'a c' == a' 'c ]] 2>/dev/null; y; [[ a' 'c != 'a c' ]] 2>/dev/null; y; [[ a' 'c == a*c ]] 2>/dev/null; y; [[ xa' 'c = 'xa c' ]] 2>/dev/null; y; echo\n"
            + "[ a\\ c = 'a c' ] 2>/dev/null; y; [ 'a c' = a\\ c ] 2>/dev/null; y; [ a\\ c != 'a c' ] 2>/dev/null; y; [ -n a\\ c ] 2>/dev/null; y; [ -z a\\ c ] 2>/dev/null; y; [ xa\\ c = 'xa c' ] 2>/dev/null; y; [[ a\\ c == 'a c' ]] 2>/dev/null; y; [[ 'a c' == a\\ c ]] 2>/dev/null; y; [[ a\\ c != 'a c' ]] 2>/dev/null; y; [[ a\\ c == a*c ]] 2>/dev/null; y; [[ xa\\ c = 'xa c' ]] 2>/dev/null; y; echo\n"
            + "[ 'a c' = 'a c' ] 2>/dev/null; y; [ 'a c' = 'a c' ] 2>/dev/null; y; [ 'a c' != 'a c' ] 2>/dev/null; y; [ -n 'a c' ] 2>/dev/null; y; [ -z 'a c' ] 2>/dev/null; y; [ x'a c' = 'xa c' ] 2>/dev/null; y; [[ 'a c' == 'a c' ]] 2>/dev/null; y; [[ 'a c' == 'a c' ]] 2>/dev/null; y; [[ 'a c' != 'a c' ]] 2>/dev/null; y; [[ 'a c' == a*c ]] 2>/dev/null; y; [[ x'a c' = 'xa c' ]] 2>/dev/null; y; echo\n"
            + "[ ./'a c' = 'a c' ] 2>/dev/null; y; [ 'a c' = ./'a c' ] 2>/dev/null; y; [ ./'a c' != 'a c' ] 2>/dev/null; y; [ -n ./'a c' ] 2>/dev/null; y; [ -z ./'a c' ] 2>/dev/null; y; [ x./'a c' = 'xa c' ] 2>/dev/null; y; [[ ./'a c' == 'a c' ]] 2>/dev/null; y; [[ 'a c' == ./'a c' ]] 2>/dev/null; y; [[ ./'a c' != 'a c' ]] 2>/dev/null; y; [[ ./'a c' == a*c ]] 2>/dev/null; y; [[ x./'a c' = 'xa c' ]] 2>/dev/null; y; echo\n"
            + "[ a\"$sp\"c = 'a c' ] 2>/dev/null; y; [ 'a c' = a\"$sp\"c ] 2>/dev/null; y; [ a\"$sp\"c != 'a c' ] 2>/dev/null; y; [ -n a\"$sp\"c ] 2>/dev/null; y; [ -z a\"$sp\"c ] 2>/dev/null; y; [ xa\"$sp\"c = 'xa c' ] 2>/dev/null; y; [[ a\"$sp\"c == 'a c' ]] 2>/dev/null; y; [[ 'a c' == a\"$sp\"c ]] 2>/dev/null; y; [[ a\"$sp\"c != 'a c' ]] 2>/dev/null; y; [[ a\"$sp\"c == a*c ]] 2>/dev/null; y; [[ xa\"$sp\"c = 'xa c' ]] 2>/dev/null; y; echo\n"
            + "[ 'a '\"c\" = 'a c' ] 2>/dev/null; y; [ 'a c' = 'a '\"c\" ] 2>/dev/null; y; [ 'a '\"c\" != 'a c' ] 2>/dev/null; y; [ -n 'a '\"c\" ] 2>/dev/null; y; [ -z 'a '\"c\" ] 2>/dev/null; y; [ x'a '\"c\" = 'xa c' ] 2>/dev/null; y; [[ 'a '\"c\" == 'a c' ]] 2>/dev/null; y; [[ 'a c' == 'a '\"c\" ]] 2>/dev/null; y; [[ 'a '\"c\" != 'a c' ]] 2>/dev/null; y; [[ 'a '\"c\" == a*c ]] 2>/dev/null; y; [[ x'a '\"c\" = 'xa c' ]] 2>/dev/null; y; echo");

    /// <summary>On either side of <c>=~</c>.</summary>
    [SkippableFact]
    public Task Regex()
        => Eq("[[ 'abc' =~ a'b'c ]] 2>/dev/null; y; [[ 'xabcy' =~ a'b'c ]] 2>/dev/null; y; [[ 'abc' =~ ^a'b'c$ ]] 2>/dev/null; y; [[ a'b'c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ a\"b\"c ]] 2>/dev/null; y; [[ 'xabcy' =~ a\"b\"c ]] 2>/dev/null; y; [[ 'abc' =~ ^a\"b\"c$ ]] 2>/dev/null; y; [[ a\"b\"c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ 'a'bc ]] 2>/dev/null; y; [[ 'xabcy' =~ 'a'bc ]] 2>/dev/null; y; [[ 'abc' =~ ^'a'bc$ ]] 2>/dev/null; y; [[ 'a'bc =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ ab'c' ]] 2>/dev/null; y; [[ 'xabcy' =~ ab'c' ]] 2>/dev/null; y; [[ 'abc' =~ ^ab'c'$ ]] 2>/dev/null; y; [[ ab'c' =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ a\\bc ]] 2>/dev/null; y; [[ 'xabcy' =~ a\\bc ]] 2>/dev/null; y; [[ 'abc' =~ ^a\\bc$ ]] 2>/dev/null; y; [[ a\\bc =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ a\"$x\"c ]] 2>/dev/null; y; [[ 'xabcy' =~ a\"$x\"c ]] 2>/dev/null; y; [[ 'abc' =~ ^a\"$x\"c$ ]] 2>/dev/null; y; [[ a\"$x\"c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ \"$x0\"bc ]] 2>/dev/null; y; [[ 'xabcy' =~ \"$x0\"bc ]] 2>/dev/null; y; [[ 'abc' =~ ^\"$x0\"bc$ ]] 2>/dev/null; y; [[ \"$x0\"bc =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ ab\"$xc\" ]] 2>/dev/null; y; [[ 'xabcy' =~ ab\"$xc\" ]] 2>/dev/null; y; [[ 'abc' =~ ^ab\"$xc\"$ ]] 2>/dev/null; y; [[ ab\"$xc\" =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ ./\"$n\" ]] 2>/dev/null; y; [[ 'xabcy' =~ ./\"$n\" ]] 2>/dev/null; y; [[ 'abc' =~ ^./\"$n\"$ ]] 2>/dev/null; y; [[ ./\"$n\" =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ ./'abc' ]] 2>/dev/null; y; [[ 'xabcy' =~ ./'abc' ]] 2>/dev/null; y; [[ 'abc' =~ ^./'abc'$ ]] 2>/dev/null; y; [[ ./'abc' =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ $x0\"b\"c ]] 2>/dev/null; y; [[ 'xabcy' =~ $x0\"b\"c ]] 2>/dev/null; y; [[ 'abc' =~ ^$x0\"b\"c$ ]] 2>/dev/null; y; [[ $x0\"b\"c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ ab$xc ]] 2>/dev/null; y; [[ 'xabcy' =~ ab$xc ]] 2>/dev/null; y; [[ 'abc' =~ ^ab$xc$ ]] 2>/dev/null; y; [[ ab$xc =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ \"$d\"/'abc' ]] 2>/dev/null; y; [[ 'xabcy' =~ \"$d\"/'abc' ]] 2>/dev/null; y; [[ 'abc' =~ ^\"$d\"/'abc'$ ]] 2>/dev/null; y; [[ \"$d\"/'abc' =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ $d/\"$n\" ]] 2>/dev/null; y; [[ 'xabcy' =~ $d/\"$n\" ]] 2>/dev/null; y; [[ 'abc' =~ ^$d/\"$n\"$ ]] 2>/dev/null; y; [[ $d/\"$n\" =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ a\"$(echo b)\"c ]] 2>/dev/null; y; [[ 'xabcy' =~ a\"$(echo b)\"c ]] 2>/dev/null; y; [[ 'abc' =~ ^a\"$(echo b)\"c$ ]] 2>/dev/null; y; [[ a\"$(echo b)\"c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ a$(echo b)'c' ]] 2>/dev/null; y; [[ 'xabcy' =~ a$(echo b)'c' ]] 2>/dev/null; y; [[ 'abc' =~ ^a$(echo b)'c'$ ]] 2>/dev/null; y; [[ a$(echo b)'c' =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ a$'b'c ]] 2>/dev/null; y; [[ 'xabcy' =~ a$'b'c ]] 2>/dev/null; y; [[ 'abc' =~ ^a$'b'c$ ]] 2>/dev/null; y; [[ a$'b'c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'abc' =~ abc'' ]] 2>/dev/null; y; [[ 'xabcy' =~ abc'' ]] 2>/dev/null; y; [[ 'abc' =~ ^abc''$ ]] 2>/dev/null; y; [[ abc'' =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'a c' =~ a' 'c ]] 2>/dev/null; y; [[ 'xa cy' =~ a' 'c ]] 2>/dev/null; y; [[ 'a c' =~ ^a' 'c$ ]] 2>/dev/null; y; [[ a' 'c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'a c' =~ a\\ c ]] 2>/dev/null; y; [[ 'xa cy' =~ a\\ c ]] 2>/dev/null; y; [[ 'a c' =~ ^a\\ c$ ]] 2>/dev/null; y; [[ a\\ c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'a c' =~ 'a c' ]] 2>/dev/null; y; [[ 'xa cy' =~ 'a c' ]] 2>/dev/null; y; [[ 'a c' =~ ^'a c'$ ]] 2>/dev/null; y; [[ 'a c' =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'a c' =~ ./'a c' ]] 2>/dev/null; y; [[ 'xa cy' =~ ./'a c' ]] 2>/dev/null; y; [[ 'a c' =~ ^./'a c'$ ]] 2>/dev/null; y; [[ ./'a c' =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'a c' =~ a\"$sp\"c ]] 2>/dev/null; y; [[ 'xa cy' =~ a\"$sp\"c ]] 2>/dev/null; y; [[ 'a c' =~ ^a\"$sp\"c$ ]] 2>/dev/null; y; [[ a\"$sp\"c =~ ^a.*c$ ]] 2>/dev/null; y; echo\n"
            + "[[ 'a c' =~ 'a '\"c\" ]] 2>/dev/null; y; [[ 'xa cy' =~ 'a '\"c\" ]] 2>/dev/null; y; [[ 'a c' =~ ^'a '\"c\"$ ]] 2>/dev/null; y; [[ 'a '\"c\" =~ ^a.*c$ ]] 2>/dev/null; y; echo");

    /// <summary>As the word and as a pattern.</summary>
    [SkippableFact]
    public Task CaseWordsAndPatterns()
        => Eq("case a'b'c in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in a'b'c) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|a'b'c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a\"b\"c in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in a\"b\"c) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|a\"b\"c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case 'a'bc in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in 'a'bc) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|'a'bc) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case ab'c' in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in ab'c') true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|ab'c') true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a\\bc in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in a\\bc) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|a\\bc) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a\"$x\"c in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in a\"$x\"c) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|a\"$x\"c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case \"$x0\"bc in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in \"$x0\"bc) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|\"$x0\"bc) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case ab\"$xc\" in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in ab\"$xc\") true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|ab\"$xc\") true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case ./\"$n\" in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in ./\"$n\") true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|./\"$n\") true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case ./'abc' in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in ./'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|./'abc') true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case $x0\"b\"c in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in $x0\"b\"c) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|$x0\"b\"c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case ab$xc in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in ab$xc) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|ab$xc) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case \"$d\"/'abc' in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in \"$d\"/'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|\"$d\"/'abc') true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case $d/\"$n\" in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in $d/\"$n\") true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|$d/\"$n\") true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a\"$(echo b)\"c in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in a\"$(echo b)\"c) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|a\"$(echo b)\"c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a$(echo b)'c' in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in a$(echo b)'c') true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|a$(echo b)'c') true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a$'b'c in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in a$'b'c) true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|a$'b'c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case abc'' in 'abc') true;; *) false;; esac 2>/dev/null; y; case 'abc' in abc'') true;; *) false;; esac 2>/dev/null; y; case 'abc' in x|abc'') true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a' 'c in 'a c') true;; *) false;; esac 2>/dev/null; y; case 'a c' in a' 'c) true;; *) false;; esac 2>/dev/null; y; case 'a c' in x|a' 'c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a\\ c in 'a c') true;; *) false;; esac 2>/dev/null; y; case 'a c' in a\\ c) true;; *) false;; esac 2>/dev/null; y; case 'a c' in x|a\\ c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case 'a c' in 'a c') true;; *) false;; esac 2>/dev/null; y; case 'a c' in 'a c') true;; *) false;; esac 2>/dev/null; y; case 'a c' in x|'a c') true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case ./'a c' in 'a c') true;; *) false;; esac 2>/dev/null; y; case 'a c' in ./'a c') true;; *) false;; esac 2>/dev/null; y; case 'a c' in x|./'a c') true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case a\"$sp\"c in 'a c') true;; *) false;; esac 2>/dev/null; y; case 'a c' in a\"$sp\"c) true;; *) false;; esac 2>/dev/null; y; case 'a c' in x|a\"$sp\"c) true;; *) false;; esac 2>/dev/null; y; echo\n"
            + "case 'a '\"c\" in 'a c') true;; *) false;; esac 2>/dev/null; y; case 'a c' in 'a '\"c\") true;; *) false;; esac 2>/dev/null; y; case 'a c' in x|'a '\"c\") true;; *) false;; esac 2>/dev/null; y; echo");

    /// <summary>A backslash before <c>_</c>, in the word (it quotes) and in a variable's value (regex syntax): .NET knows no <c>\_</c>.</summary>
    [SkippableFact]
    public Task RegexMatch_BackslashBeforeAnUnderscore()
        => Eq("[[ a_b =~ a\\_b ]]; echo $?; [[ a_b =~ ^a\\_b$ ]]; echo $?; [[ 'a\\_b' =~ ^a\\_b$ ]]; echo $?; [[ a__ =~ ^a\\_+$ ]]; echo $?; [[ a_b =~ a(\\_)b ]]; echo $? ${BASH_REMATCH[1]}; [[ _ =~ ^[a\\_]$ ]]; echo $?; [[ '\\' =~ ^[a\\_]$ ]]; echo $?\n"
            + "r='^a\\_b$'; [[ a_b =~ $r ]]; echo $?; [[ 'a\\_b' =~ $r ]]; echo $?; r='a\\_{2}'; [[ a__ =~ $r ]]; echo $?; r='^[a\\_]$'; [[ _ =~ $r ]]; echo $?; [[ '\\' =~ $r ]]; echo $?");

    /// <summary>A pattern beside quoted text is still expanded in <c>[ ]</c>, and only there.</summary>
    [SkippableFact]
    public Task FileTests_APatternBesideQuotedText()
        => Eq("{\n[ -f \"$d\"/* ]; echo $?; [ -f ./\"$x0\"b* ]; echo $?; [ -f 'a'* ]; echo $?; [ ! -f 'a'* ]; echo $?; [ -f \"$d\"/*.none ]; echo $?; [ ! -f \"$d\"/'a'* ]; echo $?; [ -s ./'o'?d ]; echo $?; [ \"$d\"/a* = dir/abc ]; echo $?; [[ -f \"$d\"/* ]]; echo $?; [[ -f ./'o'?d ]]; echo $?\n} 2>/dev/null");

    /// <summary><c>[[ ]]</c> and the word of a <c>case</c> expand no pattern: it is text of the word.</summary>
    [SkippableFact]
    public Task APatternThatIsText_StaysInTheWord()
        => Eq("t() { echo $?; }; [[ \"$d\"/a* == 'dir/a*' ]]; t; [[ \"$d\"/a* == dir/abc ]]; t; [[ \"$d\"/a* != 'dir/a*' ]]; t; [[ -n \"$d\"/* ]]; t; [[ -z \"$d\"/* ]]; t; [[ \"$d\"/a* ]]; t; [[ a*'b' == 'a*b' ]]; t; [[ $d/a? == 'dir/a?' ]]; t; [[ \"$d\"/[a]* =~ ^dir/.a.. ]]; t; [[ \"$d\"/a* < dir/b ]]; t\n"
            + "case \"$d\"/a* in dir/abc) echo file;; 'dir/a*') echo text;; *) echo other;; esac; case a*'b' in 'a*b') echo text;; *) echo other;; esac; case $d/a? in 'dir/a?') echo text;; *) echo other;; esac; case *'c' in '*c') echo text;; *) echo other;; esac");

    /// <summary>Beside the tests.</summary>
    [SkippableFact]
    public Task ForItemsAndHereStrings()
        => Eq("for i in a'b'c; do echo \"[$i]\"; done; for i in a'b'c z; do echo \"[$i]\"; done; cat <<< a'b'c\n"
            + "for i in a\"b\"c; do echo \"[$i]\"; done; for i in a\"b\"c z; do echo \"[$i]\"; done; cat <<< a\"b\"c\n"
            + "for i in 'a'bc; do echo \"[$i]\"; done; for i in 'a'bc z; do echo \"[$i]\"; done; cat <<< 'a'bc\n"
            + "for i in ab'c'; do echo \"[$i]\"; done; for i in ab'c' z; do echo \"[$i]\"; done; cat <<< ab'c'\n"
            + "for i in a\\bc; do echo \"[$i]\"; done; for i in a\\bc z; do echo \"[$i]\"; done; cat <<< a\\bc\n"
            + "for i in a\"$x\"c; do echo \"[$i]\"; done; for i in a\"$x\"c z; do echo \"[$i]\"; done; cat <<< a\"$x\"c\n"
            + "for i in \"$x0\"bc; do echo \"[$i]\"; done; for i in \"$x0\"bc z; do echo \"[$i]\"; done; cat <<< \"$x0\"bc\n"
            + "for i in ab\"$xc\"; do echo \"[$i]\"; done; for i in ab\"$xc\" z; do echo \"[$i]\"; done; cat <<< ab\"$xc\"\n"
            + "for i in ./\"$n\"; do echo \"[$i]\"; done; for i in ./\"$n\" z; do echo \"[$i]\"; done; cat <<< ./\"$n\"\n"
            + "for i in ./'abc'; do echo \"[$i]\"; done; for i in ./'abc' z; do echo \"[$i]\"; done; cat <<< ./'abc'\n"
            + "for i in $x0\"b\"c; do echo \"[$i]\"; done; for i in $x0\"b\"c z; do echo \"[$i]\"; done; cat <<< $x0\"b\"c\n"
            + "for i in ab$xc; do echo \"[$i]\"; done; for i in ab$xc z; do echo \"[$i]\"; done; cat <<< ab$xc\n"
            + "for i in \"$d\"/'abc'; do echo \"[$i]\"; done; for i in \"$d\"/'abc' z; do echo \"[$i]\"; done; cat <<< \"$d\"/'abc'\n"
            + "for i in $d/\"$n\"; do echo \"[$i]\"; done; for i in $d/\"$n\" z; do echo \"[$i]\"; done; cat <<< $d/\"$n\"\n"
            + "for i in a\"$(echo b)\"c; do echo \"[$i]\"; done; for i in a\"$(echo b)\"c z; do echo \"[$i]\"; done; cat <<< a\"$(echo b)\"c\n"
            + "for i in a$(echo b)'c'; do echo \"[$i]\"; done; for i in a$(echo b)'c' z; do echo \"[$i]\"; done; cat <<< a$(echo b)'c'\n"
            + "for i in a$'b'c; do echo \"[$i]\"; done; for i in a$'b'c z; do echo \"[$i]\"; done; cat <<< a$'b'c\n"
            + "for i in abc''; do echo \"[$i]\"; done; for i in abc'' z; do echo \"[$i]\"; done; cat <<< abc''\n"
            + "for i in a' 'c; do echo \"[$i]\"; done; for i in a' 'c z; do echo \"[$i]\"; done; cat <<< a' 'c\n"
            + "for i in a\\ c; do echo \"[$i]\"; done; for i in a\\ c z; do echo \"[$i]\"; done; cat <<< a\\ c\n"
            + "for i in 'a c'; do echo \"[$i]\"; done; for i in 'a c' z; do echo \"[$i]\"; done; cat <<< 'a c'\n"
            + "for i in ./'a c'; do echo \"[$i]\"; done; for i in ./'a c' z; do echo \"[$i]\"; done; cat <<< ./'a c'\n"
            + "for i in a\"$sp\"c; do echo \"[$i]\"; done; for i in a\"$sp\"c z; do echo \"[$i]\"; done; cat <<< a\"$sp\"c\n"
            + "for i in 'a '\"c\"; do echo \"[$i]\"; done; for i in 'a '\"c\" z; do echo \"[$i]\"; done; cat <<< 'a '\"c\"");
}
