using System.Management.Automation;
using System.Runtime.InteropServices;
using PsBash.Cmdlets.Args;
using PsBash.Core;
using PsBash.Core.Platform;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>du</c>: every option of GNU coreutils 9.4, from its manual and the behaviour of <c>du.c</c>
/// (spec <c>runtime-command-reference.md</c>; expected output in the tests is GNU's own).
/// <para>
/// ONE deliberate difference: the size of a file is always its apparent size, what GNU prints under
/// <c>--apparent-size</c>, never the disk blocks allocated to it (<c>intentional-differences.md</c>). A directory's own
/// size is 0 there, as in GNU.
/// </para>
/// <para>
/// Output: <c>PsBash.DuEntry</c> objects (<c>Size SizeBytes SizeHuman Path Depth IsTotal BashText</c>, plus <c>Inodes</c>
/// under <c>--inodes</c> and <c>Time</c> under <c>--time</c>). <c>Size</c> is the count in the block size in use.
/// </para>
/// <para>
/// <c>A C D P</c> are decoys: a bare <c>-a -c -d -p</c> of a direct PowerShell call collides with a common parameter or a
/// prefix of <see cref="Arguments"/>. They are put back as typed by <see cref="BashRuntime.TypedArguments"/>.
/// </para>
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashDu")]
[OutputType("PsBash.DuEntry")]
public sealed class InvokeBashDuCommand : BashCmdlet
{
    /// <summary>Decoy for <c>-d N</c> and, as the binder ignores case, <c>-D FILE</c>.</summary>
    [Parameter] public string? D { get; set; }

    /// <summary>Decoy for <c>-a</c>.</summary>
    [Parameter] public SwitchParameter A { get; set; }

    /// <summary>Decoy for <c>-c</c>.</summary>
    [Parameter] public SwitchParameter C { get; set; }

    /// <summary>Decoy for <c>-P</c>.</summary>
    [Parameter] public SwitchParameter P { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    /// <summary>Stdin: read only as the list of <c>--files0-from=-</c> or the patterns of <c>-X -</c>.</summary>
    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    private const string OptAll = "all", OptTotal = "total", OptHuman = "human", OptSummarize = "summarize",
        OptMaxDepth = "max-depth", OptExclude = "exclude", OptExcludeFrom = "exclude-from", OptKilo = "kilo", OptMega = "mega",
        OptBytes = "bytes", OptApparent = "apparent-size", OptBlockSize = "block-size", OptSi = "si",
        OptCountLinks = "count-links", OptOneFs = "one-file-system", OptDerefAll = "dereference",
        OptDerefArgs = "dereference-args", OptNoDeref = "no-dereference", OptSeparate = "separate-dirs",
        OptThreshold = "threshold", OptNull = "null", OptFiles0 = "files0-from", OptInodes = "inodes", OptTime = "time",
        OptTimeStyle = "time-style";

    /// <summary>GNU du 9.4 options ps-bash refuses (exit 2): none.</summary>
    private static readonly string[] DuValidButUnsupported = Array.Empty<string>();

    /// <summary>
    /// du's option surface (long names listed in du.c's table order so an ambiguous abbreviation lists candidates like
    /// GNU: <c>--s</c> = '--si' '--separate-dirs' '--summarize').
    /// </summary>
    private static readonly OptSpecSet DuSpec = new(
        new[]
        {
            new OptSpec(OptAll, 'a', "all"),
            new OptSpec(OptApparent, '\0', "apparent-size"),
            new OptSpec(OptBlockSize, 'B', "block-size", OptKind.Value),
            new OptSpec(OptBytes, 'b', "bytes"),
            new OptSpec(OptCountLinks, 'l', "count-links"),
            new OptSpec(OptDerefAll, 'L', "dereference"),
            new OptSpec(OptDerefArgs, 'D', "dereference-args"),
            new OptSpec(OptDerefArgs, 'H', null),
            new OptSpec(OptExclude, '\0', "exclude", OptKind.Value),
            new OptSpec(OptExcludeFrom, 'X', "exclude-from", OptKind.Value),
            new OptSpec(OptFiles0, '\0', "files0-from", OptKind.Value),
            new OptSpec(OptHuman, 'h', "human-readable"),
            new OptSpec(OptInodes, '\0', "inodes"),
            new OptSpec(OptSi, '\0', "si"),
            new OptSpec(OptMaxDepth, 'd', "max-depth", OptKind.Value),
            new OptSpec(OptNull, '0', "null"),
            new OptSpec(OptNoDeref, 'P', "no-dereference"),
            new OptSpec(OptOneFs, 'x', "one-file-system"),
            new OptSpec(OptSeparate, 'S', "separate-dirs"),
            new OptSpec(OptSummarize, 's', "summarize"),
            new OptSpec(OptTotal, 'c', "total"),
            new OptSpec(OptThreshold, 't', "threshold", OptKind.Value),
            new OptSpec(OptTime, '\0', "time", OptKind.OptionalValue),
            new OptSpec(OptTimeStyle, '\0', "time-style", OptKind.Value),
            new OptSpec(OptKilo, 'k', null),
            new OptSpec(OptMega, 'm', null),
            OptSpecSet.NoIndex,
        },
        DuValidButUnsupported,
        allowAbbrev: true,
        gnuInfoOptions: true,
        longOptionOrder: new[]
        {
            "all", "apparent-size", "block-size", "bytes", "count-links", "dereference", "dereference-args",
            "exclude", "exclude-from", "files0-from", "human-readable", "inodes", "si", "max-depth", "null",
            "no-dereference", "one-file-system", "separate-dirs", "summarize", "total", "threshold", "time",
            "time-style",
        });

    /// <summary>Pure argv scan (unit-test seam).</summary>
    internal static ParsedArgs ScanArgs(string[] args) => ArgParser.Parse(args, DuSpec);

    internal enum Follow { None, Operands, All }

    internal enum TimeKind { Modify, Access, Change }

    private static readonly (string, TimeKind)[] TimeWords =
    {
        ("atime", TimeKind.Access), ("access", TimeKind.Access), ("use", TimeKind.Access),
        ("ctime", TimeKind.Change), ("status", TimeKind.Change),
    };

    private static readonly (string, string)[] TimeStyles =
    {
        ("full-iso", "%Y-%m-%d %H:%M:%S.%N %z"), ("long-iso", "%Y-%m-%d %H:%M"), ("iso", "%Y-%m-%d"),
    };

    internal sealed class DuArgs
    {
        public ParsedArgs Parsed = null!;
        public bool All, Total, Summarize, Apparent, CountLinks, OneFileSystem, SeparateDirs, NulTerminate, Inodes;
        /// <summary><c>--no-index</c> (ps-bash): sizes and times from each file, not the directory listing.</summary>
        public bool NoIndex;
        public Follow Follow;
        public int MaxDepth = int.MaxValue;
        public long Threshold;
        /// <summary>Null when no option set one: the environment decides.</summary>
        public GnuBlockSize? Block;
        /// <summary>Null without <c>--time</c>.</summary>
        public TimeKind? Time;
        public string? TimeStyle, Files0From;
        public List<string> Excludes = new(), ExcludeFiles = new(), Operands = new();
        /// <summary>A usage error; <see cref="UsageHint"/> says whether GNU follows it with the "Try" line.</summary>
        public string? Error;
        public bool UsageHint;
        /// <summary>Printed before the work; the status stays 0.</summary>
        public List<string> Warnings = new();

        internal DuArgs Fail(string message, bool hint) { Error = "du: " + message; UsageHint = hint; return this; }
    }

    /// <summary>Scan + validate, in GNU's order.</summary>
    internal static DuArgs Plan(string[] args)
    {
        var p = new DuArgs { Parsed = ScanArgs(args) };
        p.Operands = p.Parsed.Operands();
        if (p.Parsed.HasError) return p;
        if (p.Parsed.Has(OptSpecSet.HelpId) || p.Parsed.Has(OptSpecSet.VersionId)) return p;

        int? depthSpecified = null;
        foreach (var tok in p.Parsed.Tokens)
        {
            if (tok.Kind != ArgTokKind.Option) continue;
            bool longForm = tok.Raw.StartsWith("--", StringComparison.Ordinal);
            switch (tok.OptId)
            {
                case OptAll: p.All = true; break;
                case OptSpecSet.NoIndexName: p.NoIndex = true; break;
                case OptTotal: p.Total = true; break;
                case OptSummarize: p.Summarize = true; break;
                case OptApparent: p.Apparent = true; break;
                case OptCountLinks: p.CountLinks = true; break;
                case OptOneFs: p.OneFileSystem = true; break;
                case OptSeparate: p.SeparateDirs = true; break;
                case OptNull: p.NulTerminate = true; break;
                case OptInodes: p.Inodes = true; break;
                case OptDerefAll: p.Follow = Follow.All; break;
                case OptDerefArgs: p.Follow = Follow.Operands; break;
                case OptNoDeref: p.Follow = Follow.None; break;
                case OptHuman: p.Block = GnuBlockSize.Human; break;
                case OptSi: p.Block = GnuBlockSize.Si; break;
                case OptKilo: p.Block = GnuBlockSize.Kibi; break;
                case OptMega: p.Block = GnuBlockSize.Mebi; break;
                case OptBytes: p.Block = GnuBlockSize.Bytes; p.Apparent = true; break;
                case OptExclude: p.Excludes.Add(tok.Value!); break;
                case OptExcludeFrom: p.ExcludeFiles.Add(tok.Value!); break;
                case OptFiles0: p.Files0From = tok.Value!; break;
                case OptTimeStyle: p.TimeStyle = tok.Value!; break;
                case OptBlockSize:
                    if (!GnuBlockSize.TryParse(tok.Value!, longForm ? "--block-size" : "-B", out var block, out var blockError))
                        return p.Fail(blockError!, hint: false);
                    p.Block = block;
                    break;
                case OptThreshold:
                    if (!TryParseThreshold(tok.Value!, longForm ? "--threshold" : "-t", out p.Threshold, out var thresholdError))
                        return p.Fail(thresholdError!, hint: false);
                    break;
                case OptTime:
                    p.Time = TimeKind.Modify;
                    if (tok.Value is { } word)
                    {
                        if (!GnuArgMatch.TryMatch("du", "time", word, TimeWords,
                                "  - 'atime', 'access', 'use'\n  - 'ctime', 'status'", out var kind, out var timeError))
                        { p.Error = timeError; return p; }
                        p.Time = kind;
                    }
                    break;
                case OptMaxDepth:
                    if (!TryParseDepth(tok.Value!, out int depth))
                        return p.Fail($"invalid maximum depth '{tok.Value}'", hint: true);
                    p.MaxDepth = depth;
                    depthSpecified = depth;
                    break;
            }
        }

        if (p.All && p.Summarize) return p.Fail("cannot both summarize and show all entries", hint: true);
        if (p.Summarize && depthSpecified is int d)
        {
            if (d != 0) return p.Fail($"warning: summarizing conflicts with --max-depth={d}", hint: true);
            p.Warnings.Add("du: warning: summarizing is the same as using --max-depth=0");
        }
        if (p.Summarize) p.MaxDepth = 0;
        if (p.Inodes && p.Apparent)
            p.Warnings.Add("du: warning: options --apparent-size and -b are ineffective with --inodes");
        if (p.Files0From is not null && p.Operands.Count > 0)
            p.Error = FileSystemHelpers.ExtraOperandMessage("du", p.Operands[0],
                why: "file operands cannot be combined with --files0-from");
        return p;
    }

    /// <summary>A negative depth is "unlimited" (GNU compares it as unsigned); one past int.MaxValue clamps.</summary>
    private static bool TryParseDepth(string s, out int depth)
    {
        depth = int.MaxValue;
        bool negative = s.StartsWith('-');
        if (negative && s.StartsWith("-+", StringComparison.Ordinal)) return false;
        if (!GnuSizeNumber.TryParse(negative ? s[1..] : s, "", s, "", long.MaxValue, out var n, out _)) return false;
        if (!negative) depth = (int)UInt128.Min(n.Value, int.MaxValue);
        return true;
    }

    /// <summary><c>-t SIZE</c>: at least SIZE, or at most -SIZE when negative; <c>-0</c> makes no sense and is refused.</summary>
    private static bool TryParseThreshold(string s, string option, out long threshold, out string? error)
    {
        threshold = 0;
        bool negative = s.StartsWith('-');
        string digits = negative ? s[1..] : s;
        if (negative && (digits.Length == 0 || !char.IsAsciiDigit(digits[0])))
        {
            error = GnuSizeNumber.Invalid(option, s);
            return false;
        }
        if (!GnuSizeNumber.TryParse(digits, "kKmMGTPEZYRQ", s, option, long.MaxValue, out var n, out error)) return false;
        threshold = negative ? -(long)n.Value : (long)n.Value;
        if (!negative || threshold != 0) return true;
        error = "invalid --threshold argument '-0'";
        return false;
    }

    /// <summary>
    /// The strftime format of <c>--time-style</c>, else of <c>$TIME_STYLE</c> (which may say <c>locale</c>, the default here,
    /// or carry <c>posix-</c> prefixes: it is shared with ls), else <c>long-iso</c>.
    /// </summary>
    internal static bool TryTimeFormat(string? option, string? variable, out string format, out string? error)
    {
        string style = option ?? "long-iso";
        if (option is null && variable is not null and not "locale")
        {
            style = variable;
            if (style.StartsWith('+')) style = style.Split('\n')[0];
            else while (style.StartsWith("posix-", StringComparison.Ordinal)) style = style["posix-".Length..];
        }
        error = null;
        if (style.StartsWith('+')) { format = style[1..]; return true; }
        return GnuArgMatch.TryMatch("du", "time-style", style, TimeStyles, "  - 'full-iso'\n  - 'long-iso'\n  - 'iso'",
            out format, out error, subject: "time style");
    }

    private readonly List<object> _stdin = new();

    protected override void ProcessRecord()
    {
        if (InputObject is not null) _stdin.Add(InputObject);
    }

    // Set once from the plan, before the walk.
    private DuArgs _plan = null!;
    private GnuBlockSize _block;
    private string? _timeFormat;
    private bool _hashAll;
    // Files (and, when _hashAll, directories) already counted, across all operands.
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    protected override void EndProcessing()
    {
        FileSystemHelpers.SetLastExitCode(this, 0);
        _plan = Plan(BashRuntime.TypedArguments(this, Arguments));
        if (FileSystemHelpers.TryWriteParseError(this, "du", _plan.Parsed)) return;
        if (FileSystemHelpers.TryHandleInfoOptions(this, "du", _plan.Parsed)) return;
        if (_plan.Error is { } planError)
        {
            if (_plan.UsageHint) FileSystemHelpers.WriteUsageError(this, "du", planError);
            else Fail(planError);
            return;
        }
        foreach (var file in _plan.ExcludeFiles)
            if (!AddExcludeFile(file)) return;
        foreach (var warning in _plan.Warnings) FileSystemHelpers.WriteStderr(this, warning);

        _block = _plan.Block ?? GnuBlockSize.FromEnvironment("DU_BLOCK_SIZE", BashVariableStore.GetExported);
        if (_plan.Inodes) _block = _block.ForCounts();
        if (_plan.Time is not null)
        {
            if (!TryTimeFormat(_plan.TimeStyle, BashVariableStore.GetExported("TIME_STYLE"), out var format, out var error))
            {
                Fail(error!);
                return;
            }
            _timeFormat = format;
        }

        IEnumerable<string> names = _plan.Operands.Count > 0 ? _plan.Operands : new[] { "." };
        if (_plan.Files0From is { } list)
        {
            if (ReadNames(list) is not { } listed) return;
            names = listed;
        }
        // With one operand and no followed links only a file with several names can be met twice.
        _hashAll = _plan.Files0From is not null || _plan.Operands.Count > 1 || _plan.Follow == Follow.All;

        var total = default(Sum);
        int number = 0;
        foreach (var name in names)
        {
            number++;
            if (Stopping) return;
            if (_plan.Files0From == "-" && name == "-")
                Fail("du: when reading file names from stdin, no file name of '-' allowed");
            else if (name.Length == 0)
                Fail(_plan.Files0From is { } from
                    ? $"du: {GnuQuote.IfNeeded(from)}:{number}: invalid zero-length file name"
                    : "du: invalid zero-length file name");
            else total = total.Add(Operand(name));
        }
        if (_plan.Total) Write(total, "total", 0, isTotal: true);
    }

    /// <summary>Reports an error; the walk goes on and du exits 1.</summary>
    private void Fail(string message) => FileSystemHelpers.WriteBashError(this, message);

    /// <summary>The patterns of <c>-X FILE</c>: one a line, trailing blanks dropped, blank lines skipped.</summary>
    private bool AddExcludeFile(string file)
    {
        try
        {
            string text = file == "-"
                ? BashRuntime.RecordStreamText(_stdin)
                : BashFileSystem.ReadAllText(FileSystemHelpers.ProviderPath(this, file));
            foreach (var line in text.Split('\n'))
                if (line.TrimEnd(' ', '\t', '\r', '\v', '\f') is { Length: > 0 } pattern) _plan.Excludes.Add(pattern);
            return true;
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            FileSystemHelpers.WriteUsageError(this, "du", $"du: {GnuQuote.IfNeeded(file)}: {FileSystemHelpers.ReadErrorMessage(ex)}");
            return false;
        }
    }

    /// <summary>The NUL-separated names of <c>--files0-from</c>; null (reported) when the list cannot be read.</summary>
    private List<string>? ReadNames(string list)
    {
        if (list == "-") return NulRecords.FromPipeline(_stdin).ToList();
        try { return NulRecords.ReadFile(FileSystemHelpers.ProviderPath(this, list)).ToList(); }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            Fail($"du: cannot open {GnuQuote.Always(list)} for reading: {FileSystemHelpers.ReadErrorMessage(ex)}");
            return null;
        }
    }

    // ───────────── the walk ─────────────

    /// <summary>What du adds up: bytes, entries, and the latest time.</summary>
    private readonly record struct Sum(long Bytes, long Inodes, StatTime? Time)
    {
        public Sum Add(Sum o) => new(Bytes + o.Bytes, Inodes + o.Inodes,
            Time is not { } a ? o.Time : o.Time is not { } b ? a
                : (b.Seconds, b.Nanoseconds).CompareTo((a.Seconds, a.Nanoseconds)) > 0 ? b : a);
    }

    /// <summary>One file system entry. <paramref name="Key"/> identifies the file whatever name led to it; null when
    /// nothing needs to know. <paramref name="Path"/> is where a directory is read from.</summary>
    private readonly record struct Node(string Path, bool IsDirectory, Sum Own, string? Key, string? Device);

    private Sum Operand(string operand)
    {
        string shown = BashPath.ToShell(operand);
        bool slash = shown.EndsWith('/');
        if (slash) shown = shown.TrimEnd('/') + "/";
        string path = FileSystemHelpers.ProviderPath(this, operand);
        if (IsExcluded(shown)) return default;
        // A trailing slash names the directory a link leads to, and nothing but a directory.
        if (!TryStat(path, null, slash || _plan.Follow != Follow.None, out var node, out var why) || (slash && !node.IsDirectory))
        {
            if (slash) why = why is null && node.Path is not null ? "Not a directory" : why ?? "No such file or directory";
            CannotAccess(shown, why);
            return default;
        }
        return Visit(node, shown, 0, node.Device, new HashSet<string>(StringComparer.Ordinal));
    }

    private void CannotAccess(string shown, string? why) =>
        Fail($"du: cannot access {GnuQuote.Always(shown)}" + (why is null ? "" : ": " + why));

    /// <summary>
    /// Counts one entry and everything below it, writing lines children first (GNU's post-order; the entries of a directory
    /// by name, where GNU takes readdir order). Returns what it adds to the totals.
    /// </summary>
    private Sum Visit(in Node node, string shown, int depth, string? rootDevice, HashSet<string> ancestors)
    {
        if (Stopping) return default;
        if (depth > 0 && _plan.OneFileSystem && node.Device is { } device && device != rootDevice) return default;
        if (!_plan.CountLinks && node.Key is { } key && !_seen.Add(key)) return default;

        if (!node.IsDirectory)
        {
            if (depth == 0 || (_plan.All && depth <= _plan.MaxDepth)) Write(node.Own, shown, depth);
            return node.Own;
        }

        // A link under -L can lead back up; with -l nothing else would notice.
        bool tracked = node.Key is { } self && ancestors.Add(self);
        if (node.Key is not null && !tracked) return default;

        var all = node.Own;
        var direct = node.Own;
        FileSystemInfo[] children;
        try
        {
            children = _listings.Take(node.Path);
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            Fail($"du: cannot read directory {GnuQuote.Always(shown)}: {FileSystemHelpers.ReadErrorMessage(ex)}");
            children = Array.Empty<FileSystemInfo>();
        }
        Array.Sort(children, (x, y) => string.CompareOrdinal(x.Name, y.Name));
        string prefix = shown.EndsWith('/') ? shown : shown + "/";
        for (int i = 0; i < children.Length; i++)
        {
            var child = children[i];
            string childShown = prefix + BashPath.ToShell(child.Name);
            if (IsExcluded(childShown)) continue;
            // Not under -x, which must not touch a mount it will not enter, nor with exclusions still to apply.
            if (child is DirectoryInfo && !_plan.OneFileSystem && _plan.Excludes.Count == 0)
                _listings.Start(FileSystemHelpers.DirectoriesFrom(children, i));
            if (_plan.NoIndex) FileSystemHelpers.AskFile(child);
            if (!TryStat(child.FullName, child, _plan.Follow == Follow.All, out var childNode, out var why))
            {
                CannotAccess(childShown, why);
                continue;
            }
            var sum = Visit(childNode, childShown, depth + 1, rootDevice, ancestors);
            all = all.Add(sum);
            if (!childNode.IsDirectory) direct = direct.Add(sum);
        }
        if (tracked) ancestors.Remove(node.Key!);

        if (depth == 0 || depth <= _plan.MaxDepth) Write(_plan.SeparateDirs ? direct : all, shown, depth);
        return all;
    }

    private readonly DirLookahead<FileSystemInfo[]> _listings = new(dir => new DirectoryInfo(dir).GetFileSystemInfos());

    /// <summary>
    /// Is the path, or any tail of it that starts at a component, matched by an <c>--exclude</c> pattern? <c>*</c> and
    /// <c>?</c> match a <c>/</c> too (gnulib <c>exclude.c</c> with no <c>EXCLUDE_ANCHORED</c> and no <c>FNM_PATHNAME</c>).
    /// </summary>
    private bool IsExcluded(string shown)
    {
        foreach (var pattern in _plan.Excludes)
        {
            if (TarGlob.IsMatch(pattern, shown)) return true;
            for (int i = 0; i + 1 < shown.Length; i++)
                if (shown[i] == '/' && shown[i + 1] != '/' && TarGlob.IsMatch(pattern, shown[(i + 1)..])) return true;
        }
        return false;
    }

    /// <summary>
    /// Reads one entry; a link itself, or with <paramref name="follow"/> what it leads to. On failure <paramref name="why"/>
    /// is the system's reason, null for a link that leads nowhere (GNU gives none there).
    /// </summary>
    private bool TryStat(string path, FileSystemInfo? info, bool follow, out Node node, out string? why)
    {
        node = default;
        why = null;
        bool wantKey = !_plan.CountLinks || _plan.Follow == Follow.All;
        if (!OperatingSystem.IsWindows() && PosixStat.Current != StatLayout.Unsupported)
        {
            if (!(follow ? PosixStat.TryStat(path, out var st) : PosixStat.TryLStat(path, out st)))
            {
                const int ENOENT = 2;
                string reason = Marshal.GetLastPInvokeErrorMessage();
                bool dangling = follow && Marshal.GetLastPInvokeError() == ENOENT
                    && PosixStat.TryLStat(path, out var link) && link.IsSymbolicLink;
                if (!dangling) why = reason;
                return false;
            }
            var time = _plan.Time switch
            {
                TimeKind.Access => new StatTime(st.AtimeSeconds, st.AtimeNanoseconds),
                TimeKind.Change => new StatTime(st.CtimeSeconds, st.CtimeNanoseconds),
                _ => new StatTime(st.MtimeSeconds, st.MtimeNanoseconds),
            };
            long size = st.IsRegularFile || st.IsSymbolicLink ? Math.Max(0, st.Size) : 0;
            bool keyed = wantKey && (_hashAll || (!st.IsDirectory && st.LinkCount > 1));
            node = new Node(path, st.IsDirectory, new Sum(size, 1, time), keyed ? $"{st.Device}:{st.Inode}" : null,
                _plan.OneFileSystem ? st.Device.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            return true;
        }

        try
        {
            info ??= Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            string? target = info.LinkTarget;
            if (!info.Exists && target is null) { why = "No such file or directory"; return false; }
            if (follow && target is not null)
            {
                if (FindStat.TryResolveLink(info) is not { } resolved) return false;
                info = resolved;
                target = null;
            }
            bool isDirectory = info is DirectoryInfo && target is null;
            long size = target is not null ? RawBytes.GetByteCount(target) : info is FileInfo f ? f.Length : 0;
            var time = _plan.Time switch
            {
                null => default(StatTime?),
                TimeKind.Access => StatTime.FromUtc(info.LastAccessTimeUtc),
                TimeKind.Change => StatTime.FromUtc(FindStat.ChangeTimeOf(info).ToUniversalTime()),
                _ => StatTime.FromUtc(info.LastWriteTimeUtc),
            };
            string? key = !wantKey ? null
                : (isDirectory ? null : FileIdentity.MultiLinkKey(info.FullName))
                  ?? (_hashAll ? Path.TrimEndingDirectorySeparator(info.FullName).ToUpperInvariant() : null);
            // Only a directory can be another volume's: a file lives where its directory does.
            string? device = _plan.OneFileSystem && isDirectory ? FileIdentity.TryGetDeviceId(info.FullName) : null;
            node = new Node(info.FullName, isDirectory, new Sum(size, 1, time), key, device);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = FileSystemHelpers.ReadErrorMessage(ex);
            return false;
        }
    }

    // ───────────── output ─────────────

    private void Write(Sum sum, string path, int depth, bool isTotal = false)
    {
        long value = _plan.Inodes ? sum.Inodes : sum.Bytes;
        if (!isTotal && (_plan.Threshold < 0 ? value > -_plan.Threshold : value < _plan.Threshold)) return;

        string text = _block.Format(value);
        DateTimeOffset? time = null;
        if (_timeFormat is not null)
        {
            var t = sum.Time ?? default;
            time = TimeZoneInfo.ConvertTime(
                DateTimeOffset.FromUnixTimeSeconds(t.Seconds).AddTicks(t.Nanoseconds / 100), BashTimeZone.Current());
            text += "\t" + InvokeBashDateCommand.ConvertDateFormat(time.Value, _timeFormat);
        }
        text += "\t" + path;

        var obj = new PSObject();
        obj.TypeNames.Insert(0, "PsBash.DuEntry");
        obj.Properties.Add(new PSNoteProperty("Size",
            _block.HumanBase != 0 && !_plan.Inodes ? GnuBlockSize.Kibi.Count(value) : _block.Count(value)));
        obj.Properties.Add(new PSNoteProperty("SizeBytes", sum.Bytes));
        obj.Properties.Add(new PSNoteProperty("SizeHuman", FormatBashSize(sum.Bytes)));
        obj.Properties.Add(new PSNoteProperty("Path", path));
        obj.Properties.Add(new PSNoteProperty("Depth", depth));
        obj.Properties.Add(new PSNoteProperty("IsTotal", isTotal));
        if (_plan.Inodes) obj.Properties.Add(new PSNoteProperty("Inodes", sum.Inodes));
        if (time is not null) obj.Properties.Add(new PSNoteProperty("Time", time.Value.DateTime));
        obj.Properties.Add(new PSNoteProperty("BashText", _plan.NulTerminate ? text + "\0" : text));
        if (_plan.NulTerminate) obj.Properties.Add(new PSNoteProperty(StdoutRecord.ExactBytesProperty, true));
        WriteObject(obj);
    }

    /// <summary>
    /// A size scaled on its own (<c>-h</c>): under
    /// 1024 → bare byte count; otherwise scale by 1024 through
    /// <c>K M G T P</c>, returning <c>"{N}{unit}"</c> when scaled >= 10 (using
    /// <see cref="Math.Ceiling(double)"/>) or <c>"{N.N}{unit}"</c> otherwise.
    /// <paramref name="scale"/> 1000 is GNU's <c>--si</c>, whose first unit is a lower-case <c>k</c>.
    /// </summary>
    internal static string FormatBashSize(long bytes, int scale = 1024)
    {
        if (bytes < scale)
        {
            return bytes.ToString();
        }

        var units = new[] { scale == 1000 ? 'k' : 'K', 'M', 'G', 'T', 'P' };
        double value = bytes;
        int unitIdx = -1;
        while (value >= scale && unitIdx < units.Length - 1)
        {
            value /= scale;
            unitIdx++;
        }

        if (value >= 10)
        {
            double rounded = Math.Ceiling(value);
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0}{1}", rounded, units[unitIdx]);
        }
        double r1 = Math.Ceiling(value * 10) / 10.0;
        return string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0:F1}{1}", r1, units[unitIdx]);
    }
}
