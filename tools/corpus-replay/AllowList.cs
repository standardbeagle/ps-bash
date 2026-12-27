using System.Text.RegularExpressions;
using PsBash.Core.Parser.Ast;

namespace PsBash.CorpusReplay;

/// <summary>
/// Which commands layer 3 may run: only those made wholly of programs that read. Anything not understood is refused with
/// a reason. The container (live.py) is the second wall: no network, no home, a read-only repository.
/// </summary>
internal static class AllowList
{
    private static readonly HashSet<string> Programs = new(StringComparer.Ordinal)
    {
        // programs
        "cat", "head", "tail", "grep", "egrep", "fgrep", "rg", "sed", "awk", "gawk", "cut", "sort", "uniq", "tr", "wc", "ls", "find",
        "stat", "file", "basename", "dirname", "realpath", "readlink", "seq", "tac", "rev", "nl", "paste", "comm", "diff", "cmp",
        "join", "fold", "column", "jq", "md5sum", "sha1sum", "sha256sum", "cksum", "tree", "xargs", "od", "xxd", "hexdump", "strings",
        "expr", "base64", "git", "expand", "unexpand", "fmt", "timeout", "egrep", "yes", "tee",
        // builtins that change nothing outside the shell
        "echo", "printf", "test", "[", "[[", "true", "false", ":", "cd", "pwd", "export", "set", "local", "declare", "typeset", "readonly",
        "read", "shift", "return", "break", "continue", "exit", "let", "mapfile", "readarray", "type", "command", "unset", "shopt", "pushd", "popd",
    };
    private static readonly HashSet<string> GitReaders = new(StringComparer.Ordinal)
    {
        "log", "show", "diff", "status", "ls-files", "ls-tree", "rev-parse", "rev-list", "blame", "grep", "cat-file", "merge-base",
        "describe", "shortlog", "name-rev", "for-each-ref", "show-ref", "diff-tree", "count-objects", "check-ignore",
    };
    // `git branch x` makes a branch and `git branch` lists them, so those verbs pass only with reading operands.
    private static readonly HashSet<string> GitListers = new(StringComparer.Ordinal) { "branch", "tag", "remote", "worktree", "stash" };
    private static readonly HashSet<string> GitListing = new(StringComparer.Ordinal)
    { "list", "-v", "-vv", "-a", "-r", "-l", "--list", "--show-current", "--all", "--merged", "--no-merged", "--contains", "--porcelain" };
    private static readonly HashSet<string> FindWrites = new(StringComparer.Ordinal)
    { "-delete", "-ok", "-okdir", "-fprint", "-fprint0", "-fprintf", "-fls" };

    /// <summary>Null when the command may run, else why not.</summary>
    public static string? Refusal(Command command, string source)
    {
        if (source.Contains("/dev/tcp") || source.Contains("/dev/udp")) return "network device";
        if (Regex.IsMatch(source, @"/(?:proc|sys|dev/(?!null|stdin|stdout|stderr|fd))")) return "reads the system";
        var functions = new HashSet<string>(StringComparer.Ordinal); // those defined above the node, as the walk goes in source order
        foreach (var node in Syntax.Nodes(command))
        {
            if (node is Command.ShFunction f) functions.Add(f.Name);
            var refusal = node switch
            {
                Command.Background => "background job",
                Command.Select => "select",
                Command.Pipeline { Time: not PipelineTime.None } => "time",
                Command.Simple s => Simple(s, functions),
                Redirect r => Target(r),
                Assignment a when SearchPath(a.Name) => "changes the program search",
                Assignment a when Opaque(a.Name) => "nested command in a subscript",
                // Arithmetic runs a command in the subscript of a name that a value holds: x='a[$(cmd)]'; $((x)).
                Assignment a when Texts(a).Any(t => t.Contains('[') && Opaque(t)) => "nested command in a value",
                Command.BoolExpr b when Texts(b).Any(Opaque) => "nested command in a test",
                CaseArm a when a.Patterns.Any(Opaque) => "nested command in a pattern",
                WordPart.BracedVarSub v when Opaque(v.Name) || v.Suffix is { } x && Opaque(x) => "nested command in ${…}",
                WordPart.BracedVarSub v when Changing(v.Name) => "value that changes",
                WordPart.SimpleVarSub v when Changing(v.Name) => "value that changes",
                WordPart.ArithSub a when Opaque(a.Expr.Source) => "nested command in $((…))",
                Command.ArithCommand a when Opaque(a.Expr.Source) => "nested command in ((…))",
                Command.ForArith a when Opaque($"{a.Init?.Source}{a.Cond?.Source}{a.Step?.Source}") => "nested command in ((…))",
                WordPart.BracedTuple t when t.Items.Any(Opaque) => "nested command in {…}",
                HereDoc { Expand: true } h when Opaque(h.Body) => "nested command in a here-document",
                _ => null,
            };
            if (refusal is not null) return refusal;
        }
        return null;
    }

    private static bool Changing(string name) => name is "$" or "!" or "PPID" or "RANDOM" or "SRANDOM" or "SECONDS" or "BASHPID"
        or "EPOCHSECONDS" or "EPOCHREALTIME" or "HOSTNAME";

    private static readonly Regex PlainArithmetic = new(
        @"\$\(\((?:[^()`'""\\$]|\$(?!\()|\((?:[^()`'""\\$]|\$(?!\())*\))*\)\)", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Text the parser keeps as text, which holds a command. Of the <c>$((</c> only one that closes with <c>))</c> and
    /// holds plain arithmetic is none: <c>$((cmd) )</c> is a command.
    /// </summary>
    private static bool Opaque(string text) => Regex.IsMatch(PlainArithmetic.Replace(text, ""), @"\$\(|`|[<>]\(");

    /// <summary>The unexpanded text below a node.</summary>
    private static IEnumerable<string> Texts(BashNode node) => Syntax.Nodes(node).Select(n => n switch
    {
        WordPart.Literal l => l.Value,
        WordPart.SingleQuoted l => l.Value,
        WordPart.AnsiCQuoted l => l.Value,
        _ => "",
    });

    private static bool SearchPath(string name) => name is "PATH" or "BASH_ENV" or "ENV" or "PAGER" || name.StartsWith("LD_") || name.StartsWith("GIT_");

    private static string? Target(Redirect r)
    {
        if (r.Here is not null || r.Op is "<" or "<<<" or "<<" or "<<-" && !r.ReadWrite) return null;
        return Syntax.StaticText(r.Target) is { } t
            && (Regex.IsMatch(t, r.Op is ">&" or "<&" ? @"^(\d+-?|-)$" : "^/dev/(null|stdout|stderr)$") || PickLayer.IsCaseFile(t))
            ? null : "writes a file";
    }

    private static string? Simple(Command.Simple s, HashSet<string> functions)
    {
        if (s.EnvPairs is { IsDefaultOrEmpty: false } env && env.Any(e => SearchPath(e.Name)))
            return "changes the program search";
        return s.Words.IsDefaultOrEmpty ? null : Words([.. s.Words.Select(Syntax.StaticText)], functions);
    }

    private static string? Words(string?[] words, HashSet<string> functions)
    {
        if (words.Length == 0) return null;
        if (words[0] is not { } name) return "program name from a variable";
        if (functions.Contains(name)) return null;
        if (name.Contains('/')) return "program by path";
        if (!Programs.Contains(name)) return "program " + (Regex.IsMatch(name, @"^[a-z][\w.-]{0,20}$") ? name : "(other)");
        var rest = words[1..];
        bool Has(string pattern) => rest.Any(w => w is not null && Regex.IsMatch(w, pattern));
        return name switch
        {
            "export" or "declare" or "typeset" or "readonly" or "local" or "read" or "mapfile" or "readarray" or "printf" or "unset"
                when rest.Any(w => w is not null && SearchPath(w.Split('=')[0])) => "changes the program search",
            "[" or "[[" or "test" or "let" or "declare" or "typeset" or "local" or "export" or "readonly" or "unset" or "read" or "printf"
                when rest.Any(w => w is not null && Opaque(w)) => "nested command in a word",
            "sed" => Sed(rest),
            "awk" or "gawk" => Awk(rest),
            "sort" when Has("^(-o|--output|-R|--random)") => "sort that writes",
            "find" when rest.Any(w => w is not null && FindWrites.Contains(w)) => "find that writes",
            "find" => Enumerable.Range(0, rest.Length).Where(i => rest[i] is "-exec" or "-execdir")
                .Select(i => Program([.. rest[(i + 1)..].TakeWhile(w => w is not (";" or "+"))])).FirstOrDefault(why => why is not null),
            "xargs" => Xargs(rest),
            "timeout" => Program(rest.SkipWhile(w => w is not null && (w.StartsWith('-') || Regex.IsMatch(w, @"^[\d.]+[smhd]?$"))).ToArray()),
            "command" => rest is ["-v" or "-V", ..] ? null : Program(rest),
            "tee" when rest.Any(w => w is null || !(w.StartsWith('-') || w == "/dev/null" || PickLayer.IsCaseFile(w))) => "writes a file",
            "git" => Git(rest),
            "tail" when Has(@"^(-[a-zA-Z0-9]*[fF]|--follow)") => "tail that follows",
            "yes" => "endless",
            "rg" when Has("^--pre") => "rg that runs",
            "tree" when Has("^-o") => "writes a file",
            _ => null,
        };
    }

    /// <summary>A program another program starts: a function of the script does not stand for it.</summary>
    private static string? Program(string?[] words) => Words(words, []);

    private static readonly Regex SedReads = new(
        @"^(?:\s|;|\{|\}|!|(?:\d+|\$|/(?:[^/\\\n]|\\.)*/I?)(?:\s*,\s*(?:[+~]?\d+|\$|/(?:[^/\\\n]|\\.)*/I?))?|\d+~\d+"
        + @"|[dDgGhHlnNpPqQxz=](?=[\s;}]|$)|[aic]\\?[^\n]*"
        + @"|(?:s([/|,#@:!%])(?:(?!\1)[^\\\n]|\\.)*\1(?:(?!\1)[^\\]|\\.)*\1|y([/|,#])(?:(?!\2)[^\\\n]|\\.)*\2(?:(?!\2)[^\\\n]|\\.)*\2)[gIip\d]*(?=[\s;}]|$))*$",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>A sed script is let through only when all of it is understood: commands that print, change or skip text.</summary>
    private static string? Sed(string?[] rest)
    {
        const string no = "sed that writes, runs or is unknown";
        var scripts = new List<string?>();
        var files = new List<string?>();
        for (var i = 0; i < rest.Length; i++)
        {
            var w = rest[i];
            if (w is "-e" or "--expression" or "-ne" or "-nEe" or "-nre" or "-Ee" or "-re") scripts.Add(++i < rest.Length ? rest[i] : null);
            else if (w is not null && w.StartsWith("--expression=")) scripts.Add(w["--expression=".Length..]);
            else if (w is "-n" or "-E" or "-r" or "-s" or "-u" or "-z" or "-nE" or "-En" or "-nr" or "-rn" or "--quiet" or "--silent" or "--regexp-extended") { }
            else if (w is not null && w.StartsWith('-') && w.Length > 1) return no;
            else files.Add(w);
        }
        if (scripts.Count == 0) scripts.AddRange(files.Take(1));
        try { return scripts.Count > 0 && scripts.All(s => s is not null && SedReads.IsMatch(s)) ? null : no; }
        catch (RegexMatchTimeoutException) { return no; }
    }

    // Strings first: `print "a;b" > f` is one statement.
    private static readonly Regex AwkText = new(@"""(?:[^""\\]|\\.)*""", RegexOptions.Compiled | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex AwkActs = new(
        @"\bsystem\s*\(|\|\s*(?:getline|&)|getline[^;}\n]*<|\bprintf?\b[^;}\n]*(?:>|\|(?!\|))|@\s*\w", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>An awk script passes when it is known text without a way to write, to read another file or to run a program.</summary>
    private static string? Awk(string?[] rest)
    {
        const string no = "awk that writes, runs or is unknown";
        var scripts = new List<string?>();
        var i = 0;
        for (; i < rest.Length && (rest[i] is not { } w || w.StartsWith('-') && w.Length > 1); i++)
        {
            if (rest[i] is not { } option) return no;
            if (option == "--") { i++; break; }
            if (option is "-F" or "-v") i++;
            else if (option is "-e" or "--source") scripts.Add(++i < rest.Length ? rest[i] : null);
            else if (!Regex.IsMatch(option, "^-[Fv].|^--(posix|re-interval|field-separator=.*|assign=.*)$")) return no;
        }
        if (scripts.Count == 0) scripts.Add(i < rest.Length ? rest[i] : null);
        try { return scripts.All(s => s is not null && !AwkActs.IsMatch(AwkText.Replace(s, "\"\"").Replace("\\\n", " "))) ? null : no; }
        catch (RegexMatchTimeoutException) { return no; }
    }

    private static string? Xargs(string?[] rest)
    {
        var i = 0;
        while (i < rest.Length && rest[i] is { } w && w.StartsWith('-'))
            i += w is "-n" or "-I" or "-P" or "-L" or "-d" or "-s" or "-a" or "-E" ? 2 : 1;
        return i >= rest.Length ? null : Program(rest[i..]);
    }

    private static string? Git(string?[] rest)
    {
        var i = 0;
        while (i < rest.Length && rest[i] is { } w && w.StartsWith('-'))
        {
            if (w is not ("-C" or "--no-pager" or "-P" or "--no-optional-locks" or "--literal-pathspecs")) return "git with other settings";
            i += w is "-C" ? 2 : 1;
        }
        if (i >= rest.Length || rest[i] is not { } verb) return "git verb unknown";
        if (rest[i..].Any(w => w is not null && Regex.IsMatch(w, "^(--out|--ext-|--textc|-O|--open)"))) return "git that writes or runs";
        if (GitReaders.Contains(verb)) return null;
        return GitListers.Contains(verb) && rest[(i + 1)..].All(w => w is not null && GitListing.Contains(w)) && !(verb == "stash" && i + 1 >= rest.Length)
            ? null : "git that changes";
    }
}
