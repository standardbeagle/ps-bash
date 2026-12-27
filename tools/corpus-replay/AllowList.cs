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
        var functions = Syntax.Nodes(command).OfType<Command.ShFunction>().Select(f => f.Name).ToHashSet();
        foreach (var node in Syntax.Nodes(command))
        {
            var refusal = node switch
            {
                Command.Background => "background job",
                Command.Select => "select",
                Command.Pipeline { Time: not PipelineTime.None } => "time",
                Command.Simple s => Simple(s, functions),
                Redirect r => Target(r),
                CaseArm a when a.Patterns.Any(Opaque) => "nested command in a pattern",
                WordPart.BracedVarSub v when v.Suffix is { } x && Opaque(x) => "nested command in ${…}",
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

    private static bool Opaque(string text) => text.Contains("$(") && !text.Contains("$((") || text.Contains('`') || text.Contains("<(");

    private static string? Target(Redirect r)
    {
        if (r.Here is not null || r.Op is "<" or "<<<" or "<<" or "<<-" && !r.ReadWrite) return null;
        return Syntax.StaticText(r.Target) is { } t && (Regex.IsMatch(t, @"^&?\d+-?$|^/dev/(null|stdout|stderr)$|^-$") || PickLayer.IsCaseFile(t))
            ? null : "writes a file";
    }

    private static string? Simple(Command.Simple s, HashSet<string> functions)
    {
        if (s.EnvPairs is { IsDefaultOrEmpty: false } env && env.Any(e => e.Name is "PATH" or "LD_PRELOAD" or "BASH_ENV" or "ENV"))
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
            // a script that comes from a variable cannot be judged
            "sed" when Has(@"^(-[a-zA-Z]*i|--in-place|-f|--file)") || Has(@"(^|[;}/\d\s])[wWr]\s+\S|/[gIp\d]*[ew]\b") || rest.FirstOrDefault(w => w is null || !w.StartsWith('-')) is null => "sed that writes, runs or is unknown",
            "awk" or "gawk" when Has(@"system\s*\(|\|\s*(getline|&|""|')|getline\s*<|>\s*[""\w$(]+.*[""]|^-f|^-i|--file|print[^;}]*\|") => "awk that writes or runs",
            "awk" or "gawk" when rest.Any(w => w is null) && rest.FirstOrDefault(w => w is null || !w.StartsWith('-')) is null => "awk that writes or runs",
            "sort" when Has("^(-o|--output|-R|--random)") => "sort that writes",
            "find" when rest.Any(w => w is not null && FindWrites.Contains(w)) => "find that writes",
            "find" when Array.FindIndex(rest, w => w is "-exec" or "-execdir") is >= 0 and var at =>
                Words([.. rest[(at + 1)..].TakeWhile(w => w is not (";" or "+"))], functions),
            "xargs" => Xargs(rest, functions),
            "timeout" => Words(rest.SkipWhile(w => w is not null && (w.StartsWith('-') || Regex.IsMatch(w, @"^[\d.]+[smhd]?$"))).ToArray(), functions),
            "command" => rest is ["-v" or "-V", ..] ? null : Words(rest, functions),
            "tee" when rest.Any(w => w is null || !(w.StartsWith('-') || w == "/dev/null" || PickLayer.IsCaseFile(w))) => "writes a file",
            "git" => Git(rest),
            "tail" when Has(@"^(-[a-zA-Z0-9]*[fF]|--follow)") => "tail that follows",
            "yes" => "endless",
            "rg" when Has("^--pre") => "rg that runs",
            "tree" when Has("^-o") => "writes a file",
            _ => null,
        };
    }

    private static string? Xargs(string?[] rest, HashSet<string> functions)
    {
        var i = 0;
        while (i < rest.Length && rest[i] is { } w && w.StartsWith('-'))
            i += w is "-n" or "-I" or "-P" or "-L" or "-d" or "-s" or "-a" or "-E" ? 2 : 1;
        return i >= rest.Length ? null : Words(rest[i..], functions);
    }

    private static string? Git(string?[] rest)
    {
        var i = 0;
        while (i < rest.Length && rest[i] is { } w && w.StartsWith('-'))
        {
            if (w is "-c" or "--exec-path" or "--git-dir" or "--work-tree") return "git with other settings";
            i += w is "-C" ? 2 : 1;
        }
        if (i >= rest.Length || rest[i] is not { } verb) return "git verb unknown";
        if (rest[i..].Any(w => w is not null && Regex.IsMatch(w, "^(--output|--ext-diff|--textconv|-O|--open-files)"))) return "git that writes or runs";
        if (GitReaders.Contains(verb)) return null;
        return GitListers.Contains(verb) && rest[(i + 1)..].All(w => w is not null && GitListing.Contains(w)) && !(verb == "stash" && i + 1 >= rest.Length)
            ? null : "git that changes";
    }
}
