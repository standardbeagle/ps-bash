using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

public static partial class PsEmitter
{
    /// <summary>
    /// <c>exec &gt;&amp;2; rest</c> / <c>exec &gt;log; rest</c> / <c>exec &lt;in; rest</c> / <c>exec &lt;&lt;&lt; w; rest</c>: a command-less <c>exec</c> that
    /// redirects the shell's own stdin, stdout or stderr applies to every later command. The host has no process
    /// descriptors to move, so the rest of the statement list runs as a brace group under those redirections:
    /// <c>{ rest; } &gt;&amp;2</c>. Null when <paramref name="cmd"/> is not such an <c>exec</c> (a numbered descriptor,
    /// a close, <c>{fd}</c>, a here-text on a descriptor other than stdin): <see cref="TryEmitExec"/> handles it alone. In a function body the redirection
    /// ends with the body; bash keeps it for the caller too.
    /// </summary>
    private static ImmutableArray<Redirect>? StdExecRedirects(Command cmd)
    {
        if (cmd is not Command.Simple { Words.Length: 1 } s || GetLiteralValue(s.Words[0]) != "exec"
            || s.Redirects.IsDefaultOrEmpty || !s.HereDocs.IsDefaultOrEmpty)
            return null;
        foreach (var r in s.Redirects)
        {
            // A here-text on stdin (`exec <<< w`, `exec <<EOF`) is the rest's stdin, as `exec < f` is; on another
            // descriptor it is opened by TryEmitExec.
            if (r.Fd is < 0 or > 2 || r.FdVar is not null || (r.Here is not null && r.Fd != 0)
                || (r.Here is null && GetLiteralValue(r.Target) == "-"))
                return null;
        }
        return s.Redirects;
    }

    /// <summary>
    /// The redirections of a simple command on a numbered descriptor (3+) that <see cref="WithScopedHighFds"/> opens around
    /// it, as it does for a compound command: <c>9&gt;f</c>, <c>9&gt;&gt;f</c>, <c>7&lt;f</c>, <c>7&lt;&gt;f</c>, <c>9&gt;&amp;1</c>,
    /// <c>9&gt;&amp;-</c>, <c>4&gt;&amp;3-</c>, <c>3&lt;&lt;&lt; w</c>, <c>3&lt;&lt;EOF</c> (<see cref="FdOpenStep"/>). Not <c>exec</c> (its
    /// descriptors stay open), <c>{fd}</c>, or a dup of stdin (<c>3&lt;&amp;0</c>: the table has no stdin to name). Empty when
    /// there are none. The command's own stdin here-document (<see cref="Command.Simple.HereDocs"/>) is the inner emission's.
    /// </summary>
    private static List<Redirect> ScopedHighFdRedirects(Command.Simple cmd)
    {
        var high = new List<Redirect>();
        if (cmd.Redirects.IsDefaultOrEmpty
            || (cmd.Words.Length > 0 && GetLiteralValue(cmd.Words[0]) == "exec"))
            return high;
        foreach (var r in cmd.Redirects)
        {
            if (r.Fd < 3 || r.FdVar is not null) continue;
            if (r.Here is not null || r.Op is ">" or ">>" or "<" || MovedFd(r) is not null
                || (r.Op is ">&" or "<&" && GetLiteralValue(r.Target) is { } t && (t == "-" || IsAllDigits(t))))
                high.Add(r);
        }
        return high;
    }

    /// <summary>
    /// A simple command that opens descriptors of its own around itself: numbered ones (<see cref="ScopedHighFdRedirects"/>)
    /// or a <c>{name}</c> one. Not <c>exec</c>, whose descriptors stay open.
    /// </summary>
    private static bool OpensDescriptorsAroundItself(Command.Simple cmd)
        => ScopedHighFdRedirects(cmd).Count > 0
           || (!cmd.Redirects.IsDefaultOrEmpty && cmd.Words.Length > 0 && GetLiteralValue(cmd.Words[0]) != "exec"
               && cmd.Redirects.Any(r => r.FdVar is not null));

    /// <summary>
    /// True when a command-less <c>exec</c> anywhere in <paramref name="body"/> (not in a nested subshell, which has its own)
    /// redirects fd 1 (<c>exec &gt;f</c>, <c>exec &gt;&amp;2</c>, <c>exec &gt;&amp;-</c>, <c>exec &amp;&gt;f</c>): the subshell's
    /// output then goes through <see cref="PsBuild.SubshellStdoutStage"/>.
    /// </summary>
    private static bool ExecMovesStdout(Command body)
    {
        bool found = false;
        VisitCommands(body, c =>
        {
            if (!found && c is Command.Simple { Words.Length: 1 } s && GetLiteralValue(s.Words[0]) == "exec"
                && !s.Redirects.IsDefaultOrEmpty && s.Redirects.Any(r => r.Fd == 1 && r.FdVar is null))
                found = true;
        }, c => c is not Command.Subshell);
        return found;
    }

    /// <summary>
    /// True when every <c>exec</c> in the text of <paramref name="bash"/> is a command that only redirects
    /// (<c>exec 3&gt;g</c>, <c>exec 2&gt;&amp;1</c>, <c>exec 3&gt;&amp;-</c>): none can replace the shell with a program. Counted against
    /// the words in the text, so an <c>exec</c> this does not see as a command of its own (in <c>eval</c> text, a
    /// <c>$( )</c>, <c>find -exec</c>, a comment, a function's name) makes it false. Throws <see cref="ParseException"/>
    /// when the text does not parse.
    /// </summary>
    public static bool ExecOnlyRedirects(string bash)
    {
        int words = ExecWord.Count(bash);
        if (words == 0) return true;
        int redirecting = 0;
        VisitCommands(BashParser.Parse(bash), c =>
        {
            if (c is Command.Simple { Words.Length: 1 } s && GetLiteralValue(s.Words[0]) == "exec"
                && !(s.Redirects.IsDefaultOrEmpty && s.HereDocs.IsDefaultOrEmpty))
                redirecting++;
        });
        return redirecting == words;
    }

    private static readonly System.Text.RegularExpressions.Regex ExecWord = new(
        @"\bexec\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The statements after a standard-descriptor <c>exec</c>, as one brace group under its redirections.</summary>
    private static Command RestUnderExecRedirects(ImmutableArray<Command> rest, ImmutableArray<Redirect> redirects)
        => new Command.BraceGroup(rest.Length == 1 ? rest[0] : new Command.CommandList(rest), redirects);

    /// <summary>The body of the subshell being emitted: its top-level statements are the subshell's whole remaining life.</summary>
    [ThreadStatic] private static Command? _subshellBody;

    private static string EmitSubshellBody(Command body)
    {
        var prior = _subshellBody;
        _subshellBody = body;
        try { return EmitBody(body); }
        finally { _subshellBody = prior; }
    }

    /// <summary>
    /// Whether <c>exec &gt;f; rest</c> in <paramref name="list"/> may run as <c>{ rest; } &gt;f</c>: only where the rest
    /// of the list IS the rest of the shell's life - the script's top level, or a subshell's - or for stdin, which the
    /// table does not carry. Anywhere else (a function, loop, if, group, eval, sourced file) the exec outlives the list,
    /// so the descriptor table does it at run time (<c>Invoke-BashExecFd 1 '&gt;' f</c>, BashFdTable).
    /// </summary>
    private static bool ExecRewriteApplies(Command.CommandList list, ImmutableArray<Redirect> execRedirects, bool isRoot)
    {
        foreach (var r in execRedirects)
        {
            // `exec >&5`: fd 1 becomes a copy of what 5 names NOW; `{ rest; } >&5` would follow 5 instead, so an
            // `exec 5>&-` in the rest broke stdout ("5: Bad file descriptor").
            if (r.Fd != 0 && r.Op is ">&" or "<&" && GetLiteralValue(r.Target) is { } t && IsAllDigits(t) && t is not ("0" or "1" or "2"))
                return false;
        }
        foreach (var r in execRedirects)
            if (r.Fd == 0) return true;
        // The script's top level keeps the rewrite for every target: a background job started later (`exec >log; cmd &`)
        // must see the redirection, and a job's output does not pass through the table.
        if (isRoot && _context != TranspileContext.Eval) return true;
        if (!ReferenceEquals(list, _subshellBody)) return false;
        // In a subshell, only a redirection that cannot fail: a file that does not open leaves the descriptor as it was
        // and the rest runs (`( exec >/nonexist/f; echo x )` prints x, status 0), where `{ rest; } >f` skipped the rest.
        foreach (var r in execRedirects)
        {
            bool dup = r.Op is ">&" or "<&" && GetLiteralValue(r.Target) is { } t && IsAllDigits(t);
            if (!dup && DevicePath.Classify(GetLiteralValue(r.Target), windows: false, out _) != DeviceKind.Null) return false;
        }
        return true;
    }

    // ---- The redirect model's view of numbered descriptors (TryAppendModelledRedirectTail) --------------------------

    /// <summary>The whole redirect list of the command whose fd 3+ redirections a caller applies itself
    /// (WithScopedHighFds); the model reads it for what those descriptors name (<c>3&gt;&amp;1 1&gt;&amp;2 2&gt;&amp;3</c>).</summary>
    [ThreadStatic] private static IReadOnlyList<Redirect>? _fdPrelude;

    /// <summary>The simple command being emitted, for a closed stdout's <c>NAME: write error</c>; null for a compound.</summary>
    [ThreadStatic] private static string? _redirectCommandName;

    private static T WithFdPrelude<T>(IReadOnlyList<Redirect> all, string? commandName, Func<T> emit)
    {
        var prior = _fdPrelude;
        var priorName = _redirectCommandName;
        _fdPrelude = all;
        _redirectCommandName = commandName;
        try { return emit(); }
        finally { _fdPrelude = prior; _redirectCommandName = priorName; }
    }

    private static void WithFdPrelude(IReadOnlyList<Redirect> all, string? commandName, Action emit)
        => WithFdPrelude(all, commandName, () => { emit(); return 0; });

    /// <summary>A simple command, emitted with its name known to the redirect model (<see cref="_redirectCommandName"/>).</summary>
    private static string EmitSimpleWithRedirectName(Command.Simple cmd)
    {
        var priorName = _redirectCommandName;
        _redirectCommandName = cmd.Words.Length > 0 ? GetLiteralValue(cmd.Words[0]) : null;
        try { return EmitSimpleCore(cmd); }
        finally { _redirectCommandName = priorName; }
    }

    /// <summary>The list to apply: the prelude when <paramref name="tail"/> is part of it, else the tail itself.</summary>
    private static IReadOnlyList<Redirect> FdPreludeFor(IReadOnlyList<Redirect> tail)
    {
        if (_fdPrelude is not { Count: > 0 } prelude) return tail;
        foreach (var r in tail)
            if (!ContainsRef(prelude, r)) return tail;
        return prelude;
    }

    private static bool ContainsRef(IReadOnlyList<Redirect> list, Redirect r)
    {
        foreach (var x in list)
            if (ReferenceEquals(x, r)) return true;
        return false;
    }

    /// <summary>
    /// What descriptor <paramref name="m"/> names at this point of the list, as an absolute destination: the command's
    /// original stdout is <see cref="FdDestKind.StdoutDefault"/>, its original stderr <see cref="FdDestKind.StderrDefault"/>.
    /// </summary>
    private static FdDest AbsoluteDest(int m, FdDest fd1, FdDest fd2, Dictionary<int, FdDest>? high) => m switch
    {
        1 => fd1.Kind == FdDestKind.Default ? new FdDest(FdDestKind.StdoutDefault) : fd1,
        2 => fd2.Kind == FdDestKind.Default ? new FdDest(FdDestKind.StderrDefault) : fd2,
        _ => high is not null && high.TryGetValue(m, out var d) ? d : new FdDest(FdDestKind.Table, m),
    };

    /// <summary>An absolute destination as fd <paramref name="fd"/>'s own (its original is <see cref="FdDestKind.Default"/>).</summary>
    private static FdDest RelativeTo(int fd, FdDest abs) => (fd, abs.Kind) switch
    {
        (1, FdDestKind.StdoutDefault) => new FdDest(FdDestKind.Default),
        (2, FdDestKind.StderrDefault) => new FdDest(FdDestKind.Default),
        _ => abs,
    };

    /// <summary>A numbered descriptor's redirection that its caller applies (WithScopedHighFds): what it names after it.</summary>
    private static void TrackHighFd(Redirect r, FdDest fd1, FdDest fd2, ref Dictionary<int, FdDest>? high)
    {
        if (r.Fd < 3 || r.FdVar is not null || r.Here is not null) return;
        FdDest dest = new(FdDestKind.Table, r.Fd);
        if (r.Op is ">&" or "<&" && GetLiteralValue(r.Target) is { } t)
        {
            if (t == "-") dest = new FdDest(FdDestKind.Closed);
            else if (TryParseDescriptor(t, out int m) && m != 0) dest = AbsoluteDest(m, fd1, fd2, high);
        }
        (high ??= new Dictionary<int, FdDest>())[r.Fd] = dest;
    }

    /// <summary>
    /// A redirection target read as a descriptor number: ASCII digits only, decimal (<c>&gt;&amp;3</c>, <c>&lt;&amp;010</c> is
    /// descriptor 10, the M of <c>&gt;&amp;M-</c>). A descriptor is not an arithmetic operand: bash reads it with its own
    /// digit loop, never as octal. Every redirect-target fd parse goes through here (ArithmeticOperandGuardTests).
    /// </summary>
    private static bool TryParseDescriptor(string? text, out int fd)
    {
        fd = -1;
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
            if (c is < '0' or > '9') return false;
        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out fd);
    }

    /// <summary>True when the final fd 1 / fd 2 need the route stage: a table descriptor, a closed stdout, or a swap.</summary>
    private static bool NeedsFdRoute(FdDest fd1, FdDest fd2)
        => fd1.Kind is FdDestKind.Table or FdDestKind.Closed || fd2.Kind is FdDestKind.Table or FdDestKind.Closed
           || (fd1.Kind == FdDestKind.StderrDefault && fd2.Kind == FdDestKind.StdoutDefault);

    /// <summary>
    /// <c>cmd 2&gt;&amp;3</c>, <c>cmd 2&gt;&amp;1 1&gt;&amp;3</c>, <c>cmd 3&gt;&amp;1 1&gt;&amp;2 2&gt;&amp;3</c>, <c>echo hi &gt;&amp;-</c>: the command's
    /// stderr joins the stream (unless it stays where it is), <c>Invoke-BashFdRoute</c> sends each stream to its final
    /// destination, and a file destination is left to the <c>Invoke-BashRedirect</c> stage after it.
    /// </summary>
    private static void AppendRoutedRedirectTail(StringBuilder sb, List<(string Target, bool Append, bool Force, bool ReadWrite)> opened,
        FdDest fd1, FdDest fd2, List<string> truncate, List<string> touch, string? openPlan)
    {
        if (fd2.Kind == FdDestKind.Null) sb.Append(" 2>$null");
        else if (fd2.Kind != FdDestKind.Default) sb.Append(" 2>&1");
        sb.Append(PsBuild.FdRouteStage(RouteName(fd1, stdout: true), RouteName(fd2, stdout: false), _redirectCommandName));
        string? stdoutPath = fd1.Kind == FdDestKind.File ? opened[fd1.File].Target : null;
        string? errorPath = fd2.Kind == FdDestKind.File && !(fd1.Kind == FdDestKind.File && fd1.File == fd2.File)
            ? opened[fd2.File].Target : null;
        // A stage that only checks a dup'd descriptor (`>&3`: -OpenPlan 'd3') still runs, before the command.
        if (stdoutPath is null && errorPath is null && truncate.Count == 0 && touch.Count == 0 && openPlan is null) return;
        sb.Append(PsBuild.RedirectStage(
            stdoutPath, stdoutPath is not null && opened[fd1.File].Append,
            errorPath, errorPath is not null && opened[fd2.File].Append,
            passErrors: false, truncate, touch,
            force: stdoutPath is not null && opened[fd1.File].Force,
            errorForce: errorPath is not null && opened[fd2.File].Force,
            openPlan: openPlan,
            readWrite: stdoutPath is not null && opened[fd1.File].ReadWrite));
    }

    /// <summary>
    /// The <c>-OpenPlan</c> of an <c>Invoke-BashRedirect</c> stage (PsBash.Cmdlets.RedirectOpenPlan reads it): the stage's
    /// targets in the order bash opens them and the table descriptors the list dups (<paramref name="checks"/>, each placed
    /// after the opens before it), each with where its error is reported -- fd 2 as it is at that point of the list. Null
    /// when that is what the stage does without a plan (no check; superseded <c>-Truncate</c> then <c>-Touch</c> targets,
    /// <c>-Path</c>, <c>-ErrorPath</c>, every error on stderr), which keeps the common tails unchanged. A role is <c>p</c>
    /// (-Path), <c>e</c> (-ErrorPath), <c>tN</c> / <c>aN</c> (-Truncate / -Touch element N) or <c>dN</c> (descriptor N must
    /// be open); a report target after <c>:</c> is <c>null</c>, <c>out</c> (the original stdout, after <c>2&gt;&amp;1</c>),
    /// <c>fdM</c> (table descriptor M, after <c>2&gt;&amp;M</c>) or the role of a target opened earlier.
    /// </summary>
    private static string? RedirectOpenPlan(List<(string Target, bool Append, bool Force, bool ReadWrite)> opened, List<FdDest> openDiag,
        List<(int Fd, int OpensBefore, FdDest Diag)> checks, FdDest fd1, FdDest fd2)
    {
        if (opened.Count == 0 && checks.Count == 0) return null;
        // The roles, numbered as the stage's -Truncate / -Touch lists are built (in open order).
        var roles = new string[opened.Count];
        var ranks = new int[opened.Count];
        int truncates = 0, touches = 0;
        for (int i = 0; i < opened.Count; i++)
        {
            if (fd1.Kind == FdDestKind.File && fd1.File == i) { roles[i] = "p"; ranks[i] = 2 * opened.Count; }
            else if (fd2.Kind == FdDestKind.File && fd2.File == i) { roles[i] = "e"; ranks[i] = 2 * opened.Count + 1; }
            else if (opened[i].Append || opened[i].ReadWrite) { roles[i] = "a" + touches; ranks[i] = opened.Count + touches++; }
            else { roles[i] = "t" + truncates; ranks[i] = truncates++; }
        }
        bool needed = checks.Count > 0;
        var steps = new List<string>(opened.Count + checks.Count);
        int c = 0;
        for (int i = 0; i <= opened.Count; i++)
        {
            for (; c < checks.Count && checks[c].OpensBefore == i; c++)
                steps.Add(PlanStep("d" + checks[c].Fd.ToString(System.Globalization.CultureInfo.InvariantCulture), PlanReport(checks[c].Diag, roles)));
            if (i == opened.Count) break;
            // The stage's own order is ascending rank; any inversion means bash opens them in a different order.
            if (i > 0 && ranks[i] < ranks[i - 1]) needed = true;
            string? report = PlanReport(openDiag[i], roles);
            if (report is not null) needed = true;
            steps.Add(PlanStep(roles[i], report));
        }
        return needed ? string.Join(' ', steps) : null;
    }

    private static string PlanStep(string role, string? report) => report is null ? role : role + ":" + report;

    /// <summary>Where a redirect error goes when fd 2 is <paramref name="diag"/>; null = stderr.</summary>
    private static string? PlanReport(FdDest diag, string[] roles) => diag.Kind switch
    {
        FdDestKind.Null or FdDestKind.Closed => "null",
        FdDestKind.StdoutDefault => "out",
        FdDestKind.File => roles[diag.File],
        FdDestKind.Table => "fd" + diag.File.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary><c>&lt;&amp;N</c> with N &gt;= 3: stdin is table descriptor <paramref name="fd"/> (<c>cat &lt;&amp;5</c>,
    /// <c>while read l; do ...; done &lt;&amp;5</c>). The one test of that form.</summary>
    private static bool IsDescriptorInput(Redirect r, out int fd)
    {
        fd = -1;
        return r.Fd == 0 && r.Op == "<&" && r.FdVar is null && r.Here is null
               && TryParseDescriptor(GetLiteralValue(r.Target), out fd) && fd >= 3;
    }

    /// <summary>
    /// <c>&gt;&amp;N</c>, <c>2&gt;&amp;N</c> or <c>&lt;&amp;N</c> (N &gt;= 3) copying a table descriptor that no earlier redirect of
    /// <paramref name="all"/> opened (or one it closed): whether N is open is only known when the list reaches it.
    /// <paramref name="anyDescriptor"/>: also a numbered descriptor's own copy (<c>3&gt;&amp;5</c>, <c>3&lt;&amp;5</c>, opened by
    /// PsBuild.ScopedDescriptors), for the question "can this command's redirection fail?" (PsEmitter.HasOpenableRedirect).
    /// </summary>
    private static bool IsUncheckedDescriptorCopy(IReadOnlyList<Redirect> all, Redirect r, out int fd, bool anyDescriptor = false)
    {
        fd = -1;
        if (r.FdVar is not null || r.Here is not null) return false;
        if (!(r.Op == ">&" && r.Fd is 1 or 2) && !IsDescriptorInput(r, out _)
            && !(anyDescriptor && r.Fd >= 3 && r.Op is ">&" or "<&")) return false;
        if (!TryParseDescriptor(GetLiteralValue(r.Target), out fd) || fd < 3) return false;
        bool open = false;
        foreach (var earlier in all)
        {
            if (ReferenceEquals(earlier, r)) break;
            if (earlier.FdVar is null && earlier.Fd == fd)
                open = !(earlier.Op is ">&" or "<&" && GetLiteralValue(earlier.Target) == "-");
        }
        return !open;
    }

    private static string RouteName(FdDest dest, bool stdout) => dest.Kind switch
    {
        FdDestKind.Default => stdout ? "out" : "err",
        FdDestKind.StdoutDefault => "out",
        FdDestKind.StderrDefault => "err",
        FdDestKind.Null => "null",
        FdDestKind.Closed => "close",
        FdDestKind.File => "pass",
        _ => dest.File.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
