using System.Diagnostics;
using System.Linq;
using System.Management.Automation;
using System.Text.RegularExpressions;
using PsBash.Cmdlets.Args;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet for <c>rg</c>: an internal ripgrep-14.1-flavoured search engine (see <see cref="RgSearcher"/> for
/// the search + print side, <see cref="RgWalker"/> for the directory walk, <see cref="RgTypes"/> /
/// <see cref="RgColors"/> / <see cref="RgInput"/> / <see cref="PcreToDotNet"/> for the pieces), with an opt-in
/// passthrough to the real ripgrep binary.
///
/// <para><b>Native passthrough</b>, enabled by setting <c>PSBASH_RG_NATIVE</c> to a truthy value (and a real
/// <c>rg</c> on PATH, and no pipeline input): the argv is forwarded to the binary VERBATIM and in order, before any
/// validation here, and its stdout is emitted line by line. It is no longer needed to reach any ripgrep flag — the
/// internal engine implements them (the options it still refuses are listed in <see cref="RgValidButUnsupported"/>) — it
/// remains the way to get ripgrep's own gitignore handling, PCRE2 engine and the rest of its filtering exactly.</para>
///
/// <para>Option parsing is the shared ORDERED parser (<see cref="ArgParser"/>, ripgrep 14.1 rules: no long option
/// abbreviation, attached short values, options after operands; see <see cref="Plan"/>). The transpiler single-quotes
/// every flag (<c>PsEmitter.OrderedArgCommands</c>), so the whole argv reaches <see cref="Arguments"/> verbatim and in
/// order. Typed directly at PowerShell the binder still intercepts colliding bare flags, so the decoys
/// <see cref="I"/> <see cref="V"/> <see cref="C"/> <see cref="W"/> <see cref="O"/> <see cref="A"/> <see cref="B"/>
/// <see cref="E"/> remain and are re-injected as ordinary tokens before parsing.</para>
///
/// Output: file-mode lines are typed <c>PsBash.RgMatch</c> PSObjects (<c>FileName</c>, <c>LineNumber</c>, <c>Line</c>,
/// <c>BashText</c>); a plain unprefixed pipeline match passes the original object through (rg is a filter there);
/// everything else is a text record. Exit status is ripgrep's: 0 a line matched, 1 none, 2 an error.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashRg")]
[OutputType("PsBash.RgMatch")]
[OutputType(typeof(string))]
public sealed class InvokeBashRgCommand : BashCmdlet
{
    // StopProcessing ends a native rg run, which has no time limit (a search of a large tree is user work).
    private readonly CancellationTokenSource _stop = new();

    protected override void StopProcessing() => _stop.Cancel();

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    /// <summary>Bash <c>-i</c> (ignore case). Prefix-collides with <c>-InformationAction</c>.</summary>
    [Parameter] public SwitchParameter I { get; set; }

    /// <summary>Bash <c>-v</c> (invert match). Prefix-collides with <c>-Verbose</c>.</summary>
    [Parameter] public SwitchParameter V { get; set; }

    /// <summary>Bash <c>-c</c> (count-only). Prefix-collides with <c>-Confirm</c>.</summary>
    [Parameter] public SwitchParameter C { get; set; }

    /// <summary>Bash <c>-w</c> (word-regexp). Prefix-collides with <c>-WarningAction</c>.</summary>
    [Parameter] public SwitchParameter W { get; set; }

    /// <summary>Bash <c>-o</c> (only matching). Prefix-collides with <c>-OutBuffer</c> / <c>-OutVariable</c>.</summary>
    [Parameter] public SwitchParameter O { get; set; }

    /// <summary>
    /// Bash <c>-A N</c> (after-context). The bare token <c>-A</c> prefix-matches
    /// the cmdlet's own <see cref="Arguments"/> parameter — same hazard
    /// <c>ls</c> / <c>grep</c> hit. Declared as <c>int?</c>.
    /// </summary>
    [Parameter] public int? A { get; set; }

    /// <summary>
    /// Bash <c>-B N</c> (before-context). Same hazard as <see cref="A"/>.
    /// </summary>
    [Parameter] public int? B { get; set; }

    /// <summary>
    /// Bash <c>-e PATTERN</c>. The bare token prefix-collides with <c>-ErrorAction</c> /
    /// <c>-ErrorVariable</c>; declared value-bearing so ONE direct <c>Invoke-BashRg -e x</c> binds
    /// here (a REPEATED bare <c>-e</c> typed at PowerShell still hits the binder — quote the flags, or
    /// use the transpiler, which single-quotes them).
    /// </summary>
    [Parameter] public string[]? E { get; set; }

    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    private readonly List<PSObject> _pipeline = new();

    // Records become LINES first: a piece without its newline (`printf a`) waits for the rest (LineAssembler).
    private readonly LineAssembler _lines = new();

    protected override void ProcessRecord()
    {
        if (_lines.Feed(InputObject) is { } record) { InputObject = record; ProcessInputRecord(); }
    }

    private void ProcessInputRecord()
    {
        if (InputObject != null)
        {
            _pipeline.Add(InputObject);
        }
    }

    private const string OptIgnoreCase = "ignore-case", OptSmartCase = "smart-case",
        OptCaseSensitive = "case-sensitive", OptWord = "word", OptLine = "line", OptCount = "count",
        OptFilesWith = "files-with", OptLineNumber = "line-number", OptNoLineNumber = "no-line-number",
        OptOnly = "only", OptInvert = "invert", OptFixed = "fixed", OptUnrestricted = "unrestricted",
        OptHidden = "hidden", OptNoIgnore = "no-ignore", OptGlob = "glob", OptAfter = "after",
        OptBefore = "before", OptContext = "context", OptRegexp = "regexp", OptColor = "color",
        OptHeading = "heading", OptNoHeading = "no-heading", OptNoop = "noop",
        OptType = "type", OptTypeNot = "type-not", OptTypeAdd = "type-add", OptTypeClear = "type-clear",
        OptTypeList = "type-list", OptSearchZip = "search-zip", OptMultiline = "multiline",
        OptDotAll = "multiline-dotall", OptPcre2 = "pcre2", OptNoPcre2 = "no-pcre2", OptReplace = "replace",
        OptFile = "file", OptMaxCount = "max-count", OptMaxDepth = "max-depth", OptFollow = "follow",
        OptNull = "null", OptEncoding = "encoding", OptText = "text", OptPretty = "pretty",
        OptByteOffset = "byte-offset", OptQuiet = "quiet", OptWithFilename = "with-filename",
        OptNoFilename = "no-filename", OptFiles = "files", OptStats = "stats", OptVimgrep = "vimgrep",
        OptJson = "json", OptSort = "sort", OptSortr = "sortr", OptPassthru = "passthru", OptColumn = "column",
        OptTrim = "trim", OptIglob = "iglob", OptFilesWithout = "files-without", OptCountMatches = "count-matches",
        OptColors = "colors";

    /// <summary>
    /// ripgrep options the internal engine does not run (refused, exit 2, instead of being silently dropped). With
    /// <c>PSBASH_RG_NATIVE</c> and a real <c>rg</c> on PATH the native binary receives the argv verbatim and runs
    /// them all.
    /// </summary>
    private static readonly string[] RgValidButUnsupported =
    {
        "--debug", "--trace", "--pre", "--pre-glob", "--binary", "--max-filesize", "--ignore-file",
        "--no-ignore-dot", "--no-ignore-global", "--no-ignore-parent", "--no-ignore-files", "--null-data",
        "--no-ignore-exclude", "--no-ignore-messages", "--no-require-git", "--one-file-system", "--crlf",
        "--engine", "--auto-hybrid-regex", "--hostname-bin", "--hyperlink-format", "--field-match-separator",
        "--field-context-separator", "--context-separator", "--no-context-separator", "--path-separator",
        "--regex-size-limit", "--dfa-size-limit", "--no-unicode", "--unicode", "--sort-files",
        "--include-zero", "--max-columns", "--max-columns-preview", "-M", "--no-encoding",
        "--ignore-file-case-insensitive", "--no-ignore-file-case-insensitive",
    };

    /// <summary>
    /// rg's option surface (ripgrep 14.1; lexopt-style: NO long-option abbreviation, attached short
    /// values <c>-A2 -g*.rs -epat</c>, counted <c>-uu</c>, options after operands). Usage errors exit 2.
    /// <c>--color WHEN</c> takes a REQUIRED value (<c>--color never</c> / <c>--color=never</c>);
    /// <c>--no-heading --no-messages --no-config --mmap --no-mmap -j --line-buffered --block-buffered</c> are accepted no-ops.
    /// </summary>
    private static readonly OptSpecSet RgSpec = new(
        new[]
        {
            new OptSpec(OptIgnoreCase, 'i', "ignore-case"),
            new OptSpec(OptSmartCase, 'S', "smart-case"),
            new OptSpec(OptCaseSensitive, 's', "case-sensitive"),
            new OptSpec(OptWord, 'w', "word-regexp"),
            new OptSpec(OptLine, 'x', "line-regexp"),
            new OptSpec(OptCount, 'c', "count"),
            new OptSpec(OptCountMatches, '\0', "count-matches"),
            new OptSpec(OptFilesWith, 'l', "files-with-matches"),
            new OptSpec(OptFilesWithout, '\0', "files-without-match"),
            new OptSpec(OptLineNumber, 'n', "line-number"),
            new OptSpec(OptNoLineNumber, 'N', "no-line-number"),
            new OptSpec(OptOnly, 'o', "only-matching"),
            new OptSpec(OptInvert, 'v', "invert-match"),
            new OptSpec(OptFixed, 'F', "fixed-strings"),
            new OptSpec(OptUnrestricted, 'u', "unrestricted"),
            new OptSpec(OptHidden, '.', "hidden"),
            new OptSpec(OptNoIgnore, '\0', "no-ignore"),
            new OptSpec(OptNoIgnore, '\0', "no-ignore-vcs"),
            new OptSpec(OptGlob, 'g', "glob", OptKind.Value),
            new OptSpec(OptIglob, '\0', "iglob", OptKind.Value),
            new OptSpec(OptAfter, 'A', "after-context", OptKind.Value),
            new OptSpec(OptBefore, 'B', "before-context", OptKind.Value),
            new OptSpec(OptContext, 'C', "context", OptKind.Value),
            new OptSpec(OptRegexp, 'e', "regexp", OptKind.Value),
            new OptSpec(OptFile, 'f', "file", OptKind.Value),
            new OptSpec(OptColor, '\0', "color", OptKind.Value),
            new OptSpec(OptColors, '\0', "colors", OptKind.Value),
            new OptSpec(OptHeading, '\0', "heading"),
            new OptSpec(OptNoHeading, '\0', "no-heading"),
            new OptSpec(OptType, 't', "type", OptKind.Value),
            new OptSpec(OptTypeNot, 'T', "type-not", OptKind.Value),
            new OptSpec(OptTypeAdd, '\0', "type-add", OptKind.Value),
            new OptSpec(OptTypeClear, '\0', "type-clear", OptKind.Value),
            new OptSpec(OptTypeList, '\0', "type-list"),
            new OptSpec("threads", 'j', "threads", OptKind.Value),
            new OptSpec(OptSearchZip, 'z', "search-zip"),
            new OptSpec(OptMultiline, 'U', "multiline"),
            new OptSpec(OptDotAll, '\0', "multiline-dotall"),
            new OptSpec(OptPcre2, 'P', "pcre2"),
            new OptSpec(OptNoPcre2, '\0', "no-pcre2"),
            new OptSpec(OptReplace, 'r', "replace", OptKind.Value),
            new OptSpec(OptMaxCount, 'm', "max-count", OptKind.Value),
            new OptSpec(OptMaxDepth, 'd', "max-depth", OptKind.Value),
            new OptSpec(OptMaxDepth, '\0', "maxdepth", OptKind.Value),
            new OptSpec(OptFollow, 'L', "follow"),
            OptSpecSet.NoIndex,
            new OptSpec(OptNull, '0', "null"),
            new OptSpec(OptEncoding, 'E', "encoding", OptKind.Value),
            new OptSpec(OptText, 'a', "text"),
            new OptSpec(OptPretty, 'p', "pretty"),
            new OptSpec(OptByteOffset, 'b', "byte-offset"),
            new OptSpec(OptQuiet, 'q', "quiet"),
            new OptSpec(OptWithFilename, 'H', "with-filename"),
            new OptSpec(OptNoFilename, 'I', "no-filename"),
            new OptSpec(OptFiles, '\0', "files"),
            new OptSpec(OptStats, '\0', "stats"),
            new OptSpec(OptVimgrep, '\0', "vimgrep"),
            new OptSpec(OptJson, '\0', "json"),
            new OptSpec(OptSort, '\0', "sort", OptKind.Value),
            new OptSpec(OptSortr, '\0', "sortr", OptKind.Value),
            new OptSpec(OptPassthru, '\0', "passthru"),
            new OptSpec(OptPassthru, '\0', "passthrough"),
            new OptSpec(OptColumn, '\0', "column"),
            new OptSpec(OptTrim, '\0', "trim"),
            new OptSpec(OptNoop, '\0', "no-messages"),
            new OptSpec(OptNoop, '\0', "no-config"),
            new OptSpec(OptNoop, '\0', "mmap"),
            new OptSpec(OptNoop, '\0', "no-mmap"),
            new OptSpec("line-buffered", '\0', "line-buffered"),
            new OptSpec("block-buffered", '\0', "block-buffered"),
            new OptSpec(OptSpecSet.HelpId, 'h', "help"),
            new OptSpec(OptSpecSet.VersionId, 'V', "version"),
        },
        RgValidButUnsupported,
        allowAbbrev: false,
        usageExitCode: 2);

    /// <summary>Pure argv scan (unit-test seam).</summary>
    internal static ParsedArgs ScanArgs(string[] args) => ArgParser.Parse(args, RgSpec);

    private static readonly string[] ColorWhenWords = { "never", "auto", "always", "ansi" };
    private static readonly string[] SortWords = { "none", "path", "modified", "accessed", "created" };

    internal sealed class RgArgs
    {
        public ParsedArgs Parsed = null!;
        public string? Error;
        public int ErrorExit = 2;

        public bool WordRegexp, LineRegexp, CountOnly, FilesOnly, OnlyMatching, Invert, Fixed;

        /// <summary>Last of -n / -N: true / false, or null = unset (ripgrep then decides from the terminal).</summary>
        public bool? LineNumberMode;

        /// <summary>Last of --heading / --no-heading, or null = unset (the terminal decides).</summary>
        public bool? HeadingMode;

        /// <summary>False only for an explicit -N (the scan-test view of the flag).</summary>
        public bool LineNumbers => LineNumberMode != false;

        /// <summary>Last of -i / -s / -S wins (ripgrep): 'i', 's', 'S', or '\0' = default (sensitive).</summary>
        public char CaseMode;

        /// <summary>-u count: 1 = no ignore rules, 2 = also hidden (3 = also binary, not distinguished).</summary>
        public int Unrestricted;

        public bool Hidden, NoIgnore;

        /// <summary><c>--no-index</c>: check each file itself, not the directory listing.</summary>
        public bool NoIndex;
        public int After, Before;
        public List<string> Globs = new(), Patterns = new(), Operands = new(), IGlobs = new();

        // ---- the batch-8 options ----
        public List<string> PatternFiles = new(), ColorSpecs = new();
        public string? Replace;
        public int MaxCount = int.MaxValue;
        public int MaxDepth = -1;
        public bool Quiet, Null, Column, Vimgrep, Json, Stats, Passthru, Trim, Follow, Text, SearchZip, Pcre, Multiline, DotAll;
        public bool ByteOffset, FilesList, FilesWithout, CountMatches, TypeList;
        public bool? WithFilename;
        public string? SortKey;
        public bool SortReverse;
        public string? ColorWhen;
        public string? EncodingLabel;
        public RgTypes.TypeSet Types = new();

        public bool Declined =>
            Parsed.HasError || Error is not null
            || Parsed.Has(OptSpecSet.HelpId) || Parsed.Has(OptSpecSet.VersionId);
    }

    private static bool TryParseUnsigned(string s, out int n)
    {
        n = 0;
        if (s.Length == 0) return false;
        foreach (char c in s) if (c < '0' || c > '9') return false;
        n = BashRuntime.ParseCountClamped(s);
        return true;
    }

    /// <summary>
    /// Scan + interpret. <c>-e PATTERN</c> (repeatable, OR) replaces the first-operand pattern; the last of
    /// <c>-i -s -S</c> wins; <c>-A/-B</c> beat <c>-C</c> in any order; <c>-uu</c> also includes hidden files;
    /// a non-numeric context length / <c>-m</c> / <c>--max-depth</c>, an unknown <c>--color</c> WHEN, <c>--sort</c> key,
    /// <c>--colors</c> spec, <c>-E</c> label or file type is a usage error (exit 2). <c>--column</c>/<c>--vimgrep</c>/<c>-p</c>
    /// turn line numbers on at their position (a later <c>-N</c> wins, as in ripgrep).
    /// </summary>
    internal static RgArgs Plan(string[] args)
    {
        var r = new RgArgs { Parsed = ScanArgs(args) };
        r.Operands = r.Parsed.Operands();
        if (r.Parsed.HasError) return r;
        if (r.Parsed.Has(OptSpecSet.HelpId) || r.Parsed.Has(OptSpecSet.VersionId)) return r;

        var selections = new List<(bool Negate, string Name)>();
        var colorSpecs = r.ColorSpecs;
        int after = -1, before = -1, both = -1;
        foreach (var tok in r.Parsed.Tokens)
        {
            if (tok.Kind != ArgTokKind.Option) continue;
            string? v = tok.Value;
            switch (tok.OptId)
            {
                case OptIgnoreCase: r.CaseMode = 'i'; break;
                case OptSmartCase: r.CaseMode = 'S'; break;
                case OptCaseSensitive: r.CaseMode = 's'; break;
                case OptWord: r.WordRegexp = true; break;
                case OptLine: r.LineRegexp = true; break;
                case OptCount: r.CountOnly = true; break;
                case OptCountMatches: r.CountMatches = true; break;
                case OptFilesWith: r.FilesOnly = true; break;
                case OptFilesWithout: r.FilesWithout = true; break;
                case OptLineNumber: r.LineNumberMode = true; break;
                case OptNoLineNumber: r.LineNumberMode = false; break;
                case OptHeading: r.HeadingMode = true; break;
                case OptNoHeading: r.HeadingMode = false; break;
                case OptOnly: r.OnlyMatching = true; break;
                case OptInvert: r.Invert = true; break;
                case OptFixed: r.Fixed = true; break;
                case OptUnrestricted: r.Unrestricted++; break;
                case OptHidden: r.Hidden = true; break;
                case OptNoIgnore: r.NoIgnore = true; break;
                case OptGlob: r.Globs.Add(v!); break;
                case OptIglob: r.IGlobs.Add(v!); break;
                case OptRegexp: r.Patterns.Add(v!); break;
                case OptFile: r.PatternFiles.Add(v!); break;
                case OptColors: colorSpecs.Add(v!); break;
                case OptType: selections.Add((false, v!)); break;
                case OptTypeNot: selections.Add((true, v!)); break;
                case OptTypeAdd:
                    if (r.Types.Add(v!) is { } addErr) { r.Error = $"rg: error parsing flag --type-add: {addErr}"; return r; }
                    break;
                case OptTypeClear: r.Types.Clear(v!); break;
                case OptTypeList: r.TypeList = true; break;
                case OptSearchZip: r.SearchZip = true; break;
                case OptMultiline: r.Multiline = true; break;
                case OptDotAll: r.DotAll = true; r.Multiline = true; break;
                case OptPcre2: r.Pcre = true; break;
                case OptNoPcre2: r.Pcre = false; break;
                case OptReplace: r.Replace = v; break;
                case OptFollow: r.Follow = true; break;
                case OptSpecSet.NoIndexName: r.NoIndex = true; break;
                case OptNull: r.Null = true; break;
                case OptText: r.Text = true; break;
                case OptByteOffset: r.ByteOffset = true; break;
                case OptQuiet: r.Quiet = true; break;
                case OptWithFilename: r.WithFilename = true; break;
                case OptNoFilename: r.WithFilename = false; break;
                case OptFiles: r.FilesList = true; break;
                case OptStats: r.Stats = true; break;
                case OptJson: r.Json = true; break;
                case OptTrim: r.Trim = true; break;
                case OptPassthru: r.Passthru = true; break;
                case OptColumn: r.Column = true; r.LineNumberMode = true; break;
                case OptVimgrep: r.Vimgrep = true; r.Column = true; r.LineNumberMode = true; break;
                case OptPretty: r.ColorWhen = "always"; r.HeadingMode = true; r.LineNumberMode = true; break;
                case OptEncoding:
                    if (!RgInput.TryResolveEncoding(v!, out _, out _, out var encErr))
                    {
                        r.Error = $"rg: error parsing flag -E: {encErr}";
                        return r;
                    }
                    r.EncodingLabel = v;
                    break;
                case OptSort or OptSortr:
                    if (Array.IndexOf(SortWords, v) < 0)
                    {
                        r.Error = $"rg: error parsing flag --{tok.OptId}: choice '{v}' is unrecognized";
                        return r;
                    }
                    r.SortKey = v;
                    r.SortReverse = tok.OptId == OptSortr;
                    break;
                case OptMaxCount:
                    if (!TryParseUnsigned(v!, out int mc))
                    {
                        r.Error = "rg: error parsing flag -m: value is not a valid number: invalid digit found in string";
                        return r;
                    }
                    r.MaxCount = mc;
                    break;
                case OptMaxDepth:
                    if (!TryParseUnsigned(v!, out int md))
                    {
                        r.Error = "rg: error parsing flag --max-depth: value is not a valid number: invalid digit found in string";
                        return r;
                    }
                    r.MaxDepth = md;
                    break;
                case OptColor:
                    if (Array.IndexOf(ColorWhenWords, v) < 0)
                    {
                        r.Error = $"rg: error parsing flag --color: choice '{v}' is unrecognized";
                        return r;
                    }
                    r.ColorWhen = v;
                    break;
                case OptAfter: case OptBefore: case OptContext:
                {
                    if (!TryParseContext(v!, out int n))
                    {
                        r.Error = $"rg: error parsing flag {(tok.OptId == OptAfter ? "-A" : tok.OptId == OptBefore ? "-B" : "-C")}: value is not a valid number: invalid digit found in string";
                        return r;
                    }
                    if (tok.OptId == OptAfter) after = n;
                    else if (tok.OptId == OptBefore) before = n;
                    else both = n;
                    break;
                }
            }
        }

        // Types: definitions first (above), then selections, so `-t foo --type-add foo:*.x` and `--type-clear` order never matters.
        foreach (var (negate, name) in selections)
        {
            bool ok = negate ? r.Types.Negate(name) : r.Types.Select(name);
            if (!ok) { r.Error = $"rg: unrecognized file type: {name}"; return r; }
        }
        var probe = new RgColors();
        if (probe.Apply(colorSpecs) is { } colorErr)
        {
            r.Error = $"rg: error parsing flag --colors: {colorErr}";
            return r;
        }

        if (r.Unrestricted >= 1) r.NoIgnore = true;
        if (r.Unrestricted >= 2) r.Hidden = true;
        r.After = after >= 0 ? after : Math.Max(both, 0);
        r.Before = before >= 0 ? before : Math.Max(both, 0);
        return r;
    }

    private static bool TryParseContext(string s, out int n)
    {
        n = 0;
        if (s.Length == 0) return false;
        foreach (char c in s)
            if (c < '0' || c > '9') return false;
        n = BashRuntime.ParseCountClamped(s);
        return true;
    }

    protected override void EndProcessing()
    {
        if (_lines.Flush() is { } last) { InputObject = last; ProcessInputRecord(); }
        FileSystemHelpers.SetLastExitCode(this, 0);

        // Direct PowerShell calls: a bare -i/-v/-c/-w/-o/-A/-B/-e binds a declared decoy parameter (or a
        // common parameter) instead of reaching Arguments; re-inject them as the ordinary tokens they
        // stand for. Transpiled bash never gets here: the emitter single-quotes every flag
        // (OrderedArgCommands), so the whole argv arrives verbatim and in order.
        // Each decoy takes both cases (-C N is not -c, -E ENC not -e): BashRuntime.TypedArguments.
        var args = BashRuntime.TypedArguments(this, Arguments);

        // Native passthrough is opt-in (PSBASH_RG_NATIVE) and only applies with no pipeline input. The
        // binary gets the argv VERBATIM, before any validation here: it understands every ripgrep flag.
        if (_pipeline.Count == 0 && !MyInvocation.ExpectingInput && NativeRgPassthroughEnabled() && TryRunNativeRg(args))
        {
            return;
        }

        var plan = Plan(args);
        if (FileSystemHelpers.TryWriteParseError(this, "rg", plan.Parsed)) return;
        if (plan.Parsed.Has(OptSpecSet.VersionId))
        {
            FileSystemHelpers.TryHandleVersion(this, "rg", new[] { "--version" });
            return;
        }
        if (plan.Parsed.Has(OptSpecSet.HelpId))
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "rg"))
            {
                WriteObject(line);
            }
            return;
        }
        if (plan.Error is { } planError)
        {
            FileSystemHelpers.WriteBashError(this, planError);
            FileSystemHelpers.SetLastExitCode(this, plan.ErrorExit);
            return;
        }

        if (plan.TypeList)
        {
            foreach (var l in plan.Types.ListLines()) WriteObject(BashRuntime.NewBashObject(l));
            return;
        }

        new RgRun(this, plan, _pipeline).Run();
    }

    private bool TryRunNativeRg(string[] nativeArgs)
    {
        string? nativeSource = null;
        try
        {
            var probe = InvokeCommand.InvokeScript(
                "Get-Command rg -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1");
            if (probe.Count > 0 && probe[0] != null)
            {
                nativeSource = probe[0].Properties["Source"]?.Value as string;
            }
        }
        catch
        {
            // Probe failed; treat as no native rg.
        }

        if (string.IsNullOrEmpty(nativeSource))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = nativeSource!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            SessionDirectory.StartIn(psi, SessionState);
            // The argv, verbatim and in order (decoy-bound switches of a DIRECT PowerShell call were
            // re-injected in front by EndProcessing; transpiled bash never has any).
            foreach (var arg in nativeArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            // Bounded spawn + concurrent stdout/stderr drain + kill-tree on timeout
            // (BashRuntime.RunChildProcess). Native rg here never reads stdin (only reached when
            // _pipeline.Count == 0), so the helper's closed stdin is safe.
            var spawn = BashRuntime.RunChildProcess(psi, BashRuntime.NoTimeLimit, null, _stop.Token);

            // Emit one object per stdout line — ReadLine semantics: split on \n with
            // no spurious trailing empty line.
            var outText = spawn.Stdout.Replace("\r\n", "\n");
            if (outText.EndsWith('\n'))
                outText = outText.Substring(0, outText.Length - 1);
            if (outText.Length > 0)
            {
                foreach (var ln in outText.Split('\n'))
                    WriteObject(BashRuntime.NewBashObject(ln));
            }
            FileSystemHelpers.SetLastExitCode(this, spawn.ExitCode);
            return true;
        }
        catch
        {
            // Native invocation failed; fall through to internal engine.
            return false;
        }
    }

    private static bool NativeRgPassthroughEnabled() => BashRuntime.IsHostConfigTruthy("PSBASH_RG_NATIVE");
}
