using PsBash.Core;
using System.Globalization;
using System.Linq;
using System.Management.Automation;
using System.Text;
using System.Text.RegularExpressions;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet <c>Invoke-BashFind</c>: walks directory trees and evaluates GNU find 4.9's expression language,
/// emitting typed <c>PsBash.FindEntry</c> PSObjects (<c>BashText</c> = the printed path) for the implicit/explicit
/// <c>-print</c> and exact-bytes text records for <c>-printf</c>/<c>-print0</c>.
///
/// <para><b>Expression model.</b> Tests AND actions are both members of one boolean expression (GNU precedence
/// <c>! &gt; AND &gt; OR &gt; ,</c>), compiled to per-item delegates over <see cref="FindCtx"/>. Actions
/// (<c>-print -print0 -printf -fprint* -ls -fls -exec -execdir -ok -okdir -delete -quit -prune</c>) perform their side effect
/// when the evaluator reaches them and return their truth value, so <c>-name a -o -name b -print</c> prints only what the
/// <c>-print</c> is reached for. If the expression contains no action other than <c>-prune</c>/<c>-quit</c>, GNU's implicit
/// <c>( expr ) -print</c> is added. <c>-maxdepth -mindepth -depth -daystart -follow -xdev -mount -noleaf -ignore_readdir_race
/// -warn -nowarn</c> are options (always true, applied globally); <c>-xdev</c>/<c>-mount</c> keep the walk on each
/// starting point's filesystem (<see cref="CrossesDevice"/>).</para>
///
/// <para><b>Walk.</b> Lazy depth-first: a directory is listed when the walk reaches it and every action runs as it is found,
/// so <c>find / -name x | head -1</c> stops at the first hit (<see cref="FindWalker"/>). <c>-P</c> (default) never follows a
/// link, <c>-H</c> follows command-line links only, <c>-L</c>/<c>-follow</c> follows all (with GNU's file-system-loop
/// detection). Unix stat facts and the Windows mapping are documented on <see cref="FindStat"/>.</para>
///
/// <para>The <c>-regextype</c> syntaxes are translated by <see cref="FindRegexDialect"/>; <c>-printf</c> is
/// <see cref="FindPrintf"/>; <c>-perm</c> is <see cref="FindPerm"/>.</para>
///
/// Common-parameter audit: find's words are long names that do not prefix-collide with a common parameter, and the cmdlet is on
/// <c>PsEmitter.OrderedArgCommands</c> (every dash word reaches <see cref="Arguments"/> verbatim and in order). It reads
/// pipeline input only as the answers of <c>-ok</c>/<c>-okdir</c>.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashFind")]
[OutputType(typeof(PSObject))]
public sealed class InvokeBashFindCommand : BashCmdlet
{
    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    /// <summary>Standard input, read only to answer <c>-ok</c>/<c>-okdir</c> prompts.</summary>
    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    private readonly List<PSObject> _stdinRecords = new();

    protected override void ProcessRecord()
    {
        if (InputObject != null) _stdinRecords.Add(InputObject);
    }

    // ───────────── per-run state ─────────────

    private int _exit;
    private readonly FindWalker _walker;
    private DateTime _now, _origin;

    /// <summary>
    /// Tests: the "now" a run started in a registered directory measures ages from (-mmin, -mtime, ...), so a test can
    /// age its files against a fixed instant instead of racing the wall clock between setting a file's time and find
    /// reading it. Inert (one empty check per run) unless a test registers its directory.
    /// </summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> NowInDirectory =
        new(StringComparer.OrdinalIgnoreCase);

    private DateTime Now()
    {
        if (NowInDirectory.IsEmpty) return DateTime.Now;
        string here = Path.TrimEndingDirectorySeparator(SessionDirectory.StartOf(SessionState));
        return NowInDirectory.TryGetValue(here, out var fixedNow) ? fixedNow : DateTime.Now;
    }
    private readonly List<Action> _finalizers = new();
    private readonly Dictionary<string, FindSink> _sinks = new(StringComparer.Ordinal);
    private StdinLineSource? _answers;

    public InvokeBashFindCommand() => _walker = new FindWalker(this);

    protected override void EndProcessing()
    {
        try { Run(); }
        catch (Exception ex) when (RegexTimeout.Is(ex))
        {
            // `-regex` ran out of its match budget: find stops with its failure status, as on any fatal error.
            FileSystemHelpers.WriteBashError(this, "find: " + RegexTimeout.Message);
            _exit = 1;
        }
        finally
        {
            foreach (var sink in _sinks.Values) { try { sink.Dispose(); } catch { /* best-effort */ } }
            try { FileSystemHelpers.SetLastExitCode(this, _walker.HadError ? 1 : _exit); } catch (Exception ex) when (FileSystemHelpers.IsPipelineStop(ex)) { /* stopping */ }
        }
    }

    private static readonly HashSet<string> UnsupportedValuePredicates = new(StringComparer.Ordinal)
    {
        "-used", "-context",
    };

    private static readonly HashSet<string> NoOpOptions = new(StringComparer.Ordinal)
    {
        "-noleaf", "-ignore_readdir_race", "-noignore_readdir_race", "-warn", "-nowarn",
    };

    private void Run()
    {
        var args = Arguments ?? Array.Empty<string>();

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "find", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript("param($n) Show-BashHelp $n", "find"))
                WriteObject(line);
            return;
        }

        _now = Now();
        _origin = _now;
        var operands = new List<string>();
        var exprTokens = new List<FindTok>();
        bool hasAction = false, sawPrune = false, sawDelete = false, sawExplicitDepth = false;
        var rxDialect = FindRegexDialect.Dialect.Emacs;
        _answers = new StdinLineSource(this, _stdinRecords);

        // GNU find is NOT getopt: `find [-H|-L|-P] [-D opts] [-Olevel] [PATH...] [EXPRESSION]`.
        int i = 0;
        while (i < args.Length)
        {
            string o = args[i];
            if (o == "-P") { _walker.FollowMode = 0; i++; continue; }
            if (o == "-H") { _walker.FollowMode = 1; i++; continue; }
            if (o == "-L") { _walker.FollowMode = 2; i++; continue; }
            if (o == "-D") { i += 2; continue; }                      // debug options: accepted, ignored
            if (o.Length >= 2 && o[0] == '-' && o[1] == 'O' && o.Skip(2).All(char.IsDigit)) { i++; continue; }
            break;
        }
        while (i < args.Length && !StartsExpression(args[i]))
        {
            operands.Add(args[i]);
            i++;
        }

        bool TryArg(string predicate, out string value)
        {
            if (++i < args.Length) { value = args[i]; return true; }
            EmitError($"find: missing argument to `{predicate}'");
            value = string.Empty;
            return false;
        }

        void Add(Func<FindCtx, bool> pred, string text = "") => exprTokens.Add(new FindTok(FTk.Leaf, pred, text));
        void AddAction(Func<FindCtx, bool> pred) { hasAction = true; Add(pred); }

        bool NumCmp(string predicate, string text, out char op, out double n)
        {
            op = '='; n = 0;
            var m = Regex.Match(text, @"^([+-]?)(\d+(?:\.\d+)?)$");
            if (!m.Success) { EmitError($"find: invalid argument `{text}' to `{predicate}'"); return false; }
            n = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (m.Groups[1].Length > 0) op = m.Groups[1].Value[0];
            return true;
        }

        FindSink? SinkFor(string path)
        {
            if (_sinks.TryGetValue(path, out var existing)) return existing;
            FindSink? sink = null;
            var device = DevicePath.Classify(path);
            if (device == DeviceKind.Stdout) sink = new FindStdoutSink(this);
            else if (device == DeviceKind.Stderr) sink = new FindStderrSink(this);
            else
            {
                try
                {
                    var full = FileSystemHelpers.ProviderPath(this, path);
                    sink = new FindFileSink(RedirectFileWriter.OpenText(full, append: false, this));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    string why = FileSystemHelpers.ReadErrorMessage(ex);
                    EmitError($"find: ‘{path}’: {why}");
                    return null;
                }
            }
            _sinks[path] = sink;
            return sink;
        }

        while (i < args.Length)
        {
            string arg = args[i];
            switch (arg)
            {
                // ── options (global, always true) ──
                case "-maxdepth":
                case "-mindepth":
                {
                    if (!TryArg(arg, out var depthText)) return;
                    if (depthText.Length == 0 || !depthText.All(char.IsDigit) || !int.TryParse(depthText, out var depthValue))
                    {
                        EmitError($"find: Expected a positive decimal integer argument to {arg}, but got ‘{depthText}’");
                        return;
                    }
                    if (arg == "-maxdepth") _walker.MaxDepth = depthValue; else _walker.MinDepth = depthValue;
                    i++;
                    continue;
                }
                case "-depth":
                case "-d":
                    _walker.DepthFirst = true; sawExplicitDepth = true;
                    Add(static _ => true);
                    i++;
                    continue;
                case "--no-index":   // ps-bash: sizes and times from each file, not the directory listing
                    _walker.NoIndex = true;
                    Add(static _ => true);
                    i++;
                    continue;
                case "-daystart":
                    _origin = DateTime.Today.AddDays(1);          // GNU: the midnight that ENDS today
                    Add(static _ => true);
                    i++;
                    continue;
                case "-follow":
                    _walker.FollowMode = 2;
                    Add(static _ => true);
                    i++;
                    continue;
                // ── boolean operators ──
                case "-a":
                case "-and":
                    exprTokens.Add(new FindTok(FTk.And, null, arg)); i++; continue;
                case "-o":
                case "-or":
                    exprTokens.Add(new FindTok(FTk.Or, null, arg)); i++; continue;
                case "!":
                case "-not":
                    exprTokens.Add(new FindTok(FTk.Not, null, arg)); i++; continue;
                case "(":
                    exprTokens.Add(new FindTok(FTk.LParen, null, arg)); i++; continue;
                case ")":
                    exprTokens.Add(new FindTok(FTk.RParen, null, arg)); i++; continue;
                case ",":
                    exprTokens.Add(new FindTok(FTk.Comma, null, arg)); i++; continue;

                // ── actions ──
                case "-print":
                    AddAction(c => { EmitEntry(c); return true; });
                    i++;
                    continue;
                case "-print0":
                case "--print0":
                    AddAction(c => { WriteExact(c.Display + "\0"); return true; });
                    i++;
                    continue;
                case "-printf":
                {
                    if (!TryArg(arg, out var fmt)) return;
                    var f = FindPrintf.TryCompile(fmt, out var perr);
                    if (f is null) { EmitError("find: " + perr); return; }
                    foreach (var w in f.Warnings) FileSystemHelpers.WriteStderr(this, "find: " + w);
                    AddAction(c => { WriteExact(f.Render(PrintItem(c), out _)); return true; });
                    i++;
                    continue;
                }
                case "-fprint":
                case "-fprint0":
                {
                    if (!TryArg(arg, out var file)) return;
                    var sink = SinkFor(file);
                    if (sink is null) return;
                    string term = arg == "-fprint0" ? "\0" : "\n";
                    AddAction(c => { sink.Write(c.Display + term); return true; });
                    i++;
                    continue;
                }
                case "-fprintf":
                {
                    if (!TryArg(arg, out var file)) return;
                    if (!TryArg(arg, out var fmt)) return;
                    var f = FindPrintf.TryCompile(fmt, out var perr);
                    if (f is null) { EmitError("find: " + perr); return; }
                    foreach (var w in f.Warnings) FileSystemHelpers.WriteStderr(this, "find: " + w);
                    var sink = SinkFor(file);
                    if (sink is null) return;
                    AddAction(c => { sink.Write(f.Render(PrintItem(c), out _)); return true; });
                    i++;
                    continue;
                }
                case "-ls":
                    AddAction(c => { WriteLine(LsLine(c)); return true; });
                    i++;
                    continue;
                case "-fls":
                {
                    if (!TryArg(arg, out var file)) return;
                    var sink = SinkFor(file);
                    if (sink is null) return;
                    AddAction(c => { sink.Write(LsLine(c) + "\n"); return true; });
                    i++;
                    continue;
                }
                case "-delete":
                    _walker.DepthFirst = true; sawDelete = true; _walker.ListAhead = false;
                    AddAction(DeleteAction);
                    i++;
                    continue;
                case "-prune":
                    sawPrune = true; _walker.ListAhead = false;
                    Add(c => { c.Prune = true; return true; });
                    i++;
                    continue;
                case "-quit":
                    Add(c => { _walker.Quit = true; return true; });
                    i++;
                    continue;
                case "-exec":
                case "-execdir":
                case "-ok":
                case "-okdir":
                {
                    _walker.ListAhead = false;
                    bool plusAllowed = arg is "-exec" or "-execdir";
                    var cmd = new List<string>();
                    string? terminator = null;
                    i++;
                    while (i < args.Length)
                    {
                        string ea = args[i];
                        if (ea == ";") { terminator = ";"; i++; break; }
                        if (ea == "+" && plusAllowed && cmd.Count > 0 && cmd[^1] == "{}") { terminator = "+"; i++; break; }
                        cmd.Add(ea);
                        i++;
                    }
                    if (terminator == null || cmd.Count == 0)
                    {
                        EmitError($"find: missing argument to `{arg}'");
                        return;
                    }
                    if (terminator == "+")
                    {
                        for (int k = 0; k < cmd.Count - 1; k++)
                            if (cmd[k].Contains("{}", StringComparison.Ordinal))
                            {
                                EmitError($"find: Only one instance of {{}} is supported with {arg} ... +");
                                return;
                            }
                    }
                    AddAction(MakeExecAction(arg, cmd, terminator));
                    continue;
                }

                // ── tests ──
                case "-true": Add(static _ => true); i++; continue;
                case "-false": Add(static _ => false); i++; continue;
                case "-name":
                case "-iname":
                {
                    if (!TryArg(arg, out var p)) return;
                    bool ci = arg == "-iname";
                    Add(c => FindExpression.GlobMatch(c.Item.Name, p, ci));
                    i++;
                    continue;
                }
                case "-path":
                case "-wholename":
                case "-ipath":
                case "-iwholename":
                {
                    if (!TryArg(arg, out var p)) return;
                    bool ci = arg is "-ipath" or "-iwholename";
                    Add(c => FindExpression.PathGlobMatch(c.Display, p, ci));
                    i++;
                    continue;
                }
                case "-lname":
                case "-ilname":
                {
                    if (!TryArg(arg, out var p)) return;
                    bool ci = arg == "-ilname";
                    Add(c =>
                    {
                        if (!c.LinkLeaf && !(c.Resolved)) { if (!FindStat.IsLinkEntry(c.Item)) return false; }
                        string? t;
                        try { t = c.Item.LinkTarget; } catch { return false; }
                        return t is not null && FindExpression.PathGlobMatch(BashPath.ToShell(t), p, ci);
                    });
                    i++;
                    continue;
                }
                case "-regextype":
                {
                    if (!TryArg(arg, out var name)) return;
                    if (!FindRegexDialect.TryDialect(name, out rxDialect))
                    {
                        EmitError("find: " + FindRegexDialect.UnknownTypeMessage(name));
                        return;
                    }
                    i++;
                    continue;
                }
                case "-regex":
                case "-iregex":
                {
                    if (!TryArg(arg, out var p)) return;
                    if (!FindRegexDialect.TryCompile(p, rxDialect, arg == "-iregex", out var rx, out var rerr))
                    {
                        EmitError($"find: failed to compile regular expression '{p}': {rerr}");
                        return;
                    }
                    Add(c => rx!.IsMatch(c.Display));
                    i++;
                    continue;
                }
                case "-type":
                case "-xtype":
                {
                    if (!TryArg(arg, out var tf)) return;
                    var letters = tf.Split(',');
                    foreach (var tc in letters)
                    {
                        if (tc.Length != 1 || "bcdflpsD".IndexOf(tc[0]) < 0)
                        {
                            EmitError($"find: Unknown argument to {arg}: {tc}");
                            return;
                        }
                    }
                    bool x = arg == "-xtype";
                    Add(c =>
                    {
                        // -type: the entry as found (a link that is not followed is `l`); -xtype: the other view
                        bool link = c.LinkLeaf, dir = c.IsDir;
                        if (x)
                        {
                            if (c.LinkLeaf) { var t = FindStat.TryResolveLink(c.Item); link = t is null; dir = t is DirectoryInfo; if (t is null) { link = true; } else link = false; }
                            else if (FindStat.IsLinkEntry(c.Item) && c.Resolved) { link = true; dir = false; }
                        }
                        foreach (var letter in letters)
                        {
                            bool hit = letter switch
                            {
                                "f" => !link && !dir,
                                "d" => !link && dir,
                                "l" => link,
                                _ => false,   // b c p s D: no Windows analogue (Unix: from stat below)
                            };
                            if (!hit && !OperatingSystem.IsWindows() && letter is "b" or "c" or "p" or "s")
                                hit = c.Stat.TypeChar == letter[0];
                            if (hit) return true;
                        }
                        return false;
                    });
                    i++;
                    continue;
                }
                case "-size":
                {
                    if (!TryArg(arg, out var e)) return;
                    if (!FindExpression.TryParseSize(e, out var op, out var units, out var unitSize, out var serr)) { EmitError("find: " + serr); return; }
                    Add(c => FindExpression.SizeMatch(c, op, units, unitSize));
                    i++;
                    continue;
                }
                case "-empty":
                    Add(FindExpression.EmptyMatch); i++; continue;
                case "-perm":
                {
                    if (!TryArg(arg, out var m)) return;
                    if (!FindPerm.TryParse(m, out var perm, out var warn)) { EmitError($"find: invalid mode ‘{m}’"); return; }
                    if (warn is not null) FileSystemHelpers.WriteStderr(this, "find: " + warn);
                    Add(c => perm.Matches(c.Stat.Mode));
                    i++;
                    continue;
                }
                case "-user":
                case "-group":
                {
                    if (!TryArg(arg, out var name)) return;
                    bool isUser = arg == "-user";
                    if (!FindIdentity.TryResolve(name, isUser, out var id))
                    {
                        EmitError($"find: ‘{name}’ is not the name of a known {(isUser ? "user" : "group")}");
                        return;
                    }
                    Add(c => isUser
                        ? (id.Sid is not null && c.Stat.OwnerSid == id.Sid) || (id.Id is { } u && c.Stat.Uid == u && (id.Sid is null || c.Stat.OwnerSid.Length == 0))
                        : (id.Sid is not null && c.Stat.GroupSid == id.Sid) || (id.Id is { } g && c.Stat.Gid == g && (id.Sid is null || c.Stat.GroupSid.Length == 0)));
                    i++;
                    continue;
                }
                case "-uid":
                case "-gid":
                case "-links":
                case "-inum":
                {
                    if (!TryArg(arg, out var text)) return;
                    if (!NumCmp(arg, text, out var op, out _)) return;
                    // decimal, not double: an NTFS file index fills all 64 bits (sequence number on top), past a
                    // double's 53-bit mantissa, so two files with nearby indexes rounded to one value and `-inum N`
                    // matched both (Windows CI, intermittently). Every stat field here converts to decimal exactly.
                    if (!decimal.TryParse(text.TrimStart('+', '-'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n))
                        n = decimal.MaxValue;
                    string which = arg;
                    Add(c =>
                    {
                        decimal v = which switch
                        {
                            "-uid" => c.Stat.Uid, "-gid" => c.Stat.Gid, "-links" => c.Stat.Nlink, _ => c.Stat.Inode,
                        };
                        return op switch { '+' => v > n, '-' => v < n, _ => v == n };
                    });
                    i++;
                    continue;
                }
                case "-nouser": Add(c => !c.Stat.UserKnown); i++; continue;
                case "-nogroup": Add(c => !c.Stat.GroupKnown); i++; continue;
                case "-samefile":
                {
                    if (!TryArg(arg, out var f)) return;
                    string refPath;
                    try
                    {
                        refPath = FileSystemHelpers.ProviderPath(this, f);
                        if (!File.Exists(refPath) && !Directory.Exists(refPath) && !FindStat.IsLinkEntry(new FileInfo(refPath))) throw new FileNotFoundException();
                    }
                    catch { EmitError($"find: ‘{f}’: No such file or directory"); return; }
                    Add(c => _walker.FollowMode == 2
                        ? FileIdentity.SameFileFollowingLinks(refPath, c.Eff.FullName)
                        : FileIdentity.SameEntryNotFollowing(refPath, c.Item.FullName));
                    i++;
                    continue;
                }
                case "-executable":
                case "-readable":
                case "-writable":
                {
                    string kind = arg;
                    Add(c => FindAccess.Check(c.Eff, kind));
                    i++;
                    continue;
                }
                case "-fstype":
                {
                    if (!TryArg(arg, out var ft)) return;
                    Add(c => string.Equals(FindExpression.FsTypeOf(c.Eff.FullName), ft, StringComparison.OrdinalIgnoreCase));
                    i++;
                    continue;
                }
                case "-amin": case "-cmin": case "-mmin":
                case "-atime": case "-ctime": case "-mtime":
                {
                    if (!TryArg(arg, out var text)) return;
                    if (!NumCmp(arg, text, out var op, out var n)) return;
                    bool days = arg.EndsWith("time", StringComparison.Ordinal);
                    char which = arg[1];
                    double w = days ? 86400 : 60;
                    Add(c =>
                    {
                        DateTime t = which switch { 'a' => c.Eff.LastAccessTime, 'c' => c.Stat.Ctime, _ => c.Eff.LastWriteTime };
                        double age = (_origin - t).TotalSeconds;
                        return days
                            ? op switch { '-' => age < n * w, '+' => age > (n + 1) * w, _ => age >= n * w && age < (n + 1) * w }
                            : op switch { '-' => age < n * w, '+' => age > n * w, _ => age > (n - 1) * w && age <= n * w };
                    });
                    i++;
                    continue;
                }
                default:
                    if (arg is "-newer" or "-anewer" or "-cnewer" || (arg.StartsWith("-newer", StringComparison.Ordinal) && arg.Length == 8))
                    {
                        char x = arg switch { "-newer" => 'm', "-anewer" => 'a', "-cnewer" => 'c', _ => arg[6] };
                        char y = arg is "-newer" or "-anewer" or "-cnewer" ? 'm' : arg[7];
                        if ("aBcm".IndexOf(x) < 0 || "aBcmt".IndexOf(y) < 0)
                        {
                            EmitError($"find: invalid predicate `{arg}'");
                            return;
                        }
                        if (!TryArg(arg, out var refArg)) return;
                        DateTime refTime;
                        if (y == 't')
                        {
                            if (!GnuDateParser.TryParse(refArg, DateTimeOffset.Now, TimeZoneInfo.Local, out var parsed))
                            {
                                EmitError($"find: I cannot figure out how to interpret ‘{refArg}’ as a date or time");
                                return;
                            }
                            refTime = parsed.LocalDateTime;
                        }
                        else
                        {
                            try
                            {
                                var full = FileSystemHelpers.ProviderPath(this, refArg);
                                FileSystemInfo info = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
                                if (!info.Exists && !FindStat.IsLinkEntry(info)) throw new FileNotFoundException();
                                refTime = y switch { 'a' => info.LastAccessTime, 'B' => info.CreationTime, 'c' => FindStat.ChangeTimeOf(info), _ => info.LastWriteTime };
                            }
                            catch { EmitError($"find: ‘{refArg}’: No such file or directory"); return; }
                        }
                        char xx = x;
                        Add(c =>
                        {
                            DateTime t = xx switch { 'a' => c.Eff.LastAccessTime, 'B' => c.Eff.CreationTime, 'c' => c.Stat.Ctime, _ => c.Eff.LastWriteTime };
                            return t > refTime;
                        });
                        i++;
                        continue;
                    }
                    if (NoOpOptions.Contains(arg)) { Add(static _ => true); i++; continue; }
                    if (arg is "-xdev" or "-mount") { _walker.OneFilesystem = true; Add(static _ => true); i++; continue; }
                    if (UnsupportedValuePredicates.Contains(arg))
                    {
                        EmitError($"find: unsupported predicate '{arg}'");
                        return;
                    }
                    // Any other dash-led token is a predicate find does not know at all: GNU rejects it
                    // ("unknown predicate"); a non-dash token after the expression began is a misplaced path.
                    if (FileSystemHelpers.IsOptionLike(arg))
                    {
                        EmitError($"find: unknown predicate `{arg}'");
                        return;
                    }
                    EmitError($"find: paths must precede expression: `{arg}'");
                    return;
            }
        }

        if (sawDelete && sawPrune && !sawExplicitDepth)
        {
            EmitError("find: The -delete action automatically turns on -depth, but -prune does nothing when -depth is in effect.  If you want to carry on anyway, just explicitly use the -depth option.");
            return;
        }

        try { _walker.Expression = FindExpression.ParseFindExpr(exprTokens); }
        catch (FindSyntaxException ex)
        {
            EmitError($"find: {ex.Message}");
            return;
        }
        if (!hasAction)
        {
            // GNU: no action other than -prune/-quit => `( expr ) -print`
            var inner = _walker.Expression;
            _walker.Expression = c => inner(c) && !_walker.Quit && Emit(c);
        }

        // GNU find walks every listed search-path operand as its own root, in order. A missing root prints the
        // "No such file or directory" error, sets exit 1, and CONTINUES with the remaining roots.
        var searchPaths = operands.Count > 0 ? operands : new List<string> { "." };
        foreach (var rootSearchPath in searchPaths)
        {
            if (_walker.Quit) break;
            string display = BashPath.ToShell(rootSearchPath);
            FileSystemInfo rootItem;
            try
            {
                string rootPath = FileSystemHelpers.ProviderPath(this, rootSearchPath);
                if (rootPath.Length == 0) throw new FileNotFoundException(); // the empty name has no file
                rootItem = Directory.Exists(rootPath) ? new DirectoryInfo(rootPath) : new FileInfo(rootPath);
                if (!rootItem.Exists && rootItem.LinkTarget is null) throw new FileNotFoundException();
            }
            catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
            {
                EmitError($"find: {GnuQuote.Locale(display)}: {FileSystemHelpers.ReadErrorMessage(ex)}");
                continue;
            }
            _walker.Walk(rootItem, display);
        }

        foreach (var fin in _finalizers) fin();
    }

    private bool Emit(FindCtx c) { EmitEntry(c); return true; }

    /// <summary>
    /// <c>-xdev</c>'s decision: a directory whose device (<see cref="FileIdentity.TryGetDeviceId"/>: st_dev on Unix,
    /// the volume serial on Windows, so a mounted volume or a junction onto another volume differs) is not the
    /// starting point's is not entered. An unreadable device on either side is not a crossing.
    /// </summary>
    internal static bool CrossesDevice(string? rootDevice, string? entryDevice) =>
        rootDevice is not null && entryDevice is not null && !string.Equals(rootDevice, entryDevice, StringComparison.Ordinal);

    // ───────────── actions ─────────────

    private FindPrintItem PrintItem(FindCtx c) => new() { Path = c.Display, FullPath = c.Eff.FullName, Start = c.Start, Depth = c.Depth, StatFn = () => c.Stat };

    /// <summary>The default action: a typed <c>PsBash.FindEntry</c> per match.</summary>
    private void EmitEntry(FindCtx c)
    {
        // Mode, link count, owner and group come from the SAME FindStat that -printf %M/%n/%u/%g, -ls, -perm and
        // -user read (one source: on Windows the object said USERNAME and an approximated mode while -printf read the
        // ACL owner). They are lazy: a plain `find` listing prints BashText and never pays for the stat.
        var obj = new PSObject();
        obj.TypeNames.Insert(0, "PsBash.FindEntry");
        obj.Properties.Add(new PSNoteProperty("Path", c.Display));
        obj.Properties.Add(new PSNoteProperty("Name", c.Item.Name));
        obj.Properties.Add(new PSNoteProperty("FullPath", c.Item.FullName));
        obj.Properties.Add(new PSNoteProperty("IsDirectory", c.IsDir));
        obj.Properties.Add(new PSNoteProperty("SizeBytes", c.IsDir ? 4096L : c.Item is FileInfo fi ? fi.Length : 0L));
        obj.Properties.Add(new LazyNoteProperty("Permissions", typeof(string), () => FindStat.SymbolicMode(c.Stat.TypeChar, c.Stat.Mode)));
        obj.Properties.Add(new LazyNoteProperty("LinkCount", typeof(int), () => (int)c.Stat.Nlink));
        obj.Properties.Add(new LazyNoteProperty("Owner", typeof(string), () => c.Stat.User));
        obj.Properties.Add(new LazyNoteProperty("Group", typeof(string), () => c.Stat.Group));
        obj.Properties.Add(new PSNoteProperty("LastModified", c.Item.LastWriteTime));
        obj.Properties.Add(new PSNoteProperty("BashText", c.Display));
        WriteObject(obj);
    }

    /// <summary>Exact bytes (no terminator is added): <c>-print0</c>, <c>-printf</c>.</summary>
    internal void WriteExact(string text)
    {
        if (text.Length == 0) return;
        var rec = new PSObject();
        rec.TypeNames.Insert(0, "PsBash.TextOutput");
        rec.Properties.Add(new PSNoteProperty("BashText", text));
        rec.Properties.Add(new PSNoteProperty("NoTrailingNewline", true));
        WriteObject(rec);
    }

    internal void WriteLine(string line)
    {
        var rec = new PSObject();
        rec.TypeNames.Insert(0, "PsBash.TextOutput");
        rec.Properties.Add(new PSNoteProperty("BashText", line));
        WriteObject(rec);
    }

    /// <summary>The <c>-ls</c> line: inode(9) blocks(6) mode links(3) owner(-8) group(-8) size(8) date name [-&gt; target].</summary>
    private string LsLine(FindCtx c)
    {
        var s = c.Stat;
        var m = s.Mtime;
        double age = (_now - m).TotalSeconds;
        bool recent = age < 15778476 && age > -3600;
        string date = m.ToString("MMM", CultureInfo.InvariantCulture) + " " + m.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2) + " "
            + (recent ? m.ToString("HH:mm", CultureInfo.InvariantCulture) : " " + m.Year.ToString(CultureInfo.InvariantCulture));
        var sb = new StringBuilder();
        sb.Append(s.Inode.ToString(CultureInfo.InvariantCulture).PadLeft(9)).Append(' ')
          .Append(s.BlocksK.ToString(CultureInfo.InvariantCulture).PadLeft(6)).Append(' ')
          .Append(FindStat.SymbolicMode(s.TypeChar, s.Mode)).Append(' ')
          .Append(s.Nlink.ToString(CultureInfo.InvariantCulture).PadLeft(3)).Append(' ')
          .Append(s.User.PadRight(8)).Append(' ').Append(s.Group.PadRight(8)).Append(' ')
          .Append(s.Size.ToString(CultureInfo.InvariantCulture).PadLeft(8)).Append(' ')
          .Append(date).Append(' ').Append(c.Display);
        if (s.IsLink && s.LinkTarget is not null) sb.Append(" -> ").Append(BashPath.ToShell(s.LinkTarget));
        return sb.ToString();
    }

    private bool DeleteAction(FindCtx c)
    {
        try
        {
            if (c.Item is DirectoryInfo)
            {
                // Non-recursive on purpose: GNU `find -delete` fails on a non-empty directory (matched contents are
                // deleted first, depth-first). Clear the read-only bit so an empty read-only dir still deletes on Windows.
                FileSystemHelpers.ClearReadOnly(c.Item.FullName);
                Directory.Delete(c.Item.FullName, recursive: false);
                WorkspaceCache.NotifyEntryChange(c.Item.FullName);
            }
            else FileSystemHelpers.DeleteFileForce(c.Item.FullName);
            return true;
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            EmitError($"find: cannot delete ‘{c.Display}’: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// <c>-exec</c>/<c>-execdir</c>/<c>-ok</c>/<c>-okdir</c> with <c>;</c> (run now, the test is the exit status) or <c>+</c>
    /// (collect: one run at the end, or per directory for <c>-execdir</c>; true). <c>{}</c> is replaced inside every word of a
    /// <c>;</c> command. <c>-execdir</c> runs in the directory of the entry with <c>./name</c>.
    /// </summary>
    private Func<FindCtx, bool> MakeExecAction(string kind, List<string> cmd, string terminator)
    {
        bool inDir = kind is "-execdir" or "-okdir";
        bool ask = kind is "-ok" or "-okdir";

        string Subst(string token, string path) => token.Replace("{}", path, StringComparison.Ordinal);

        if (terminator == ";")
        {
            return c =>
            {
                string path = c.Display, dir = "";
                if (inDir) { var (d, name) = FindPrintf.ExecDirParts(c.Display); dir = d; path = "./" + name; }
                var argv = cmd.Select(t => Subst(t, path)).ToList();
                if (ask)
                {
                    FileSystemHelpers.WriteStderr(this, $"< {argv[0]} ... {path} > ? ");
                    if (!StdinLineSource.IsYes(_answers!.ReadLine())) return false;
                }
                return RunCommand(argv, inDir ? dir : null);
            };
        }

        // '+': the last word is the single {}.
        var batch = new List<string>();
        string? batchDir = null;
        void Flush()
        {
            if (batch.Count == 0) return;
            var argv = new List<string>();
            foreach (var t in cmd) { if (t == "{}") argv.AddRange(batch); else argv.Add(t); }
            string? dir = batchDir;
            batch.Clear(); batchDir = null;
            if (!RunCommand(argv, inDir ? dir : null)) _exit = 1;
        }
        _finalizers.Add(Flush);
        return c =>
        {
            if (inDir)
            {
                var (d, name) = FindPrintf.ExecDirParts(c.Display);
                if (batchDir is not null && !string.Equals(batchDir, d, StringComparison.Ordinal)) Flush();
                batchDir = d;
                batch.Add("./" + name);
            }
            else batch.Add(c.Display);
            return true;
        };
    }

    /// <summary>
    /// Run an external command (or ps-bash cmdlet) whose name and arguments come from user input. Name and each argument are
    /// passed as positional <c>$args</c> through a fixed script body — never concatenated into it — so a path or token
    /// containing <c>;</c>, <c>$(...)</c>, scriptblock chars or backticks cannot be re-parsed as PowerShell
    /// (qa-rubric Directive 12). Returns true when the command exited 0.
    /// </summary>
    private bool RunCommand(IReadOnlyList<string> argv, string? workDir)
    {
        if (argv.Count == 0) return true;
        const string body =
            "$rest = @(); if ($args.Count -gt 1) { $rest = $args[1..($args.Count-1)] }; " +
            "& $args[0] @rest";
        const string status = "; if (-not $?) { if (-not $global:LASTEXITCODE) { $global:LASTEXITCODE = 1 } }";
        var boxed = new object[argv.Count];
        for (int k = 0; k < argv.Count; k++) boxed[k] = argv[k];

        ChildDirectory? childDir = null;
        try
        {
            if (workDir is not null)
            {
                // -execdir: the command runs in the entry's directory, `pwd` included (ChildDirectory).
                string here = SessionDirectory.StartOf(SessionState);
                childDir = ChildDirectory.Enter(this, Path.GetFullPath(workDir.Length == 0 ? "/" : workDir, here));
            }
            FileSystemHelpers.SetLastExitCode(this, 0);
            // `find -exec prog {} \; 2>&1`: a program gets ONE pipe for stdout and stderr (docs/specs/stdio-messaging.md §4).
            if (InvokeBashNativeCommand.MergedProgramPath(this, argv[0], argv.Skip(1)) is { } program)
            {
                int exit = InvokeBashNativeCommand.RunMerged(this, program, argv.Skip(1), inheritStdin: true);
                FileSystemHelpers.SetLastExitCode(this, exit);
                return exit == 0;
            }
            InnerCommand.Forward(this, InvokeCommand.InvokeScript(body + InnerCommand.ErrorCapture(this) + status, boxed));
            var code = SessionState.PSVariable.GetValue("LASTEXITCODE");
            return code is null || (code is int ci && ci == 0) || (code is long cl && cl == 0);
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            if (ex is CommandNotFoundException || ex.InnerException is CommandNotFoundException)
                FileSystemHelpers.WriteStderr(this, $"find: ‘{argv[0]}’: No such file or directory");
            else
                FileSystemHelpers.WriteStderr(this, $"find: -exec failed: {ex.Message}");
            return false;
        }
        finally
        {
            childDir?.Dispose();
        }
    }

    /// <summary>A read-only note property whose value is computed on first read (never, for a plain `find` listing).</summary>
    private sealed class LazyNoteProperty : PSPropertyInfo
    {
        private readonly Type _type;
        private readonly Func<object> _compute;
        private object? _value;

        public LazyNoteProperty(string name, Type type, Func<object> compute) { SetMemberName(name); _type = type; _compute = compute; }

        public override PSMemberTypes MemberType => PSMemberTypes.NoteProperty;
        public override string TypeNameOfValue => _type.FullName!;
        public override bool IsSettable => false;
        public override bool IsGettable => true;
        public override object Value { get => _value ??= _compute(); set => throw new SetValueException(Name); }
        public override PSMemberInfo Copy() => new LazyNoteProperty(Name, _type, _compute);
    }

    // ── error sink ──

    /// <summary>
    /// GNU find: the path list ends at the first word that starts an expression — anything beginning with
    /// a dash, or one of <c>( ) ! ,</c>.
    /// </summary>
    internal static bool StartsExpression(string word) =>
        word.Length > 0 && (word[0] == '-' || word is "(" or ")" or "!" or ",");

    private void EmitError(string message)
    {
        _exit = 1;
        FileSystemHelpers.WriteBashError(this, message);
    }
}
