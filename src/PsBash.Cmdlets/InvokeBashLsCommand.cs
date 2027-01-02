using System.Globalization;
using System.Management.Automation;
using PsBash.Cmdlets.Args;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashLs</c> function
/// (REFACTOR-2 Phase 1d — the final leaf of REFACTOR-2 Phase 1). Lists
/// directory contents / file entries, matching the bash <c>ls</c> command, and
/// emits typed <c>PsBash.LsEntry</c> PSObjects whose <c>BashText</c> is the
/// display line (the <c>PsBash.LsEntry</c> ps1xml view renders <c>BashText</c>).
///
/// Behavioral parity oracle: the original psm1 <c>Invoke-BashLs</c> and its
/// helper web (<c>Get-LsEntryFromFsi</c>, <c>ConvertTo-PermissionString</c>,
/// <c>Format-BashSize</c>, <c>Format-BashDate</c>, <c>Format-LsLine</c>,
/// <c>Test-IsExecutable</c>). Those pure helpers are reimplemented here in C#.
///
/// Three-tier strategy, reproduced exactly from the psm1 oracle:
/// <list type="number">
/// <item><b>Tier 1 — custom providers.</b> The psm1 keeps a module-scoped
/// <c>$script:BashLsProviders</c> registry of user scriptblocks. A binary
/// cmdlet cannot reach <c>$script:</c>-scoped psm1 state, so Tier 1 (and
/// Tier 3) are delegated to the thin psm1 shim <c>Get-BashLsProviderEntries</c>
/// via a string-bodied <see cref="CommandInvocationIntrinsics.InvokeScript(string,object[])"/>
/// call — no ScriptBlock construction (AOT-safe). The shim returns raw
/// unsorted/unformatted <c>PsBash.LsEntry</c> objects; this cmdlet owns the
/// uniform sort + format pass for every tier.</item>
/// <item><b>Tier 2 — real filesystem.</b> The hot path: <see cref="System.IO"/>
/// streaming (no <c>Get-ChildItem</c>, no <c>Get-Acl</c>), fully reimplemented
/// in C# here. <c>-R</c> recurses depth first, one "dir:" section per directory (symlinks not followed).</item>
/// <item><b>Tier 3 — PS provider fallback.</b> Registry:, Cert:, custom
/// PSDrives — also delegated to the <c>Get-BashLsProviderEntries</c> shim,
/// which calls <c>Get-Item</c> / <c>Get-ChildItem</c> and
/// <c>Get-LsEntryFromPsItem</c>.</item>
/// </list>
///
/// Options are parsed by the shared ordered parser (<see cref="LsSpec"/>; see
/// <c>runtime-functions.md</c> "Shared argument parser"): ls is on
/// <c>PsEmitter.OrderedArgCommands</c>, so every dash word reaches <see cref="Arguments"/>
/// verbatim. Last-wins conflicts (<c>-tS</c> vs <c>-St</c>, <c>-pF</c>, <c>--color</c> forms) are
/// resolved by walking the tokens in order. A DIRECT PowerShell call still hits the binder, so the
/// colliding <c>-a</c>/<c>-A</c>, <c>-d</c>, <c>-p</c>, <c>-i</c> keep decoy switches
/// (<see cref="A"/>, <see cref="D"/>, <see cref="P"/>, <see cref="I"/>) that are re-injected.
////// The <c>--help</c> path delegates to the psm1 <c>Show-BashHelp</c>; a
/// not-found / unreadable target delegates to the psm1 <c>Write-BashError</c>
/// (<c>-ExitCode 2</c>, matching the oracle) — both via string-bodied
/// <c>InvokeCommand.InvokeScript</c>.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashLs")]
[OutputType(typeof(PSObject))]
public sealed class InvokeBashLsCommand : BashCmdlet
{
    /// <summary>
    /// The bash <c>-a</c> / <c>-A</c> (show hidden) switch — declared
    /// explicitly because the bare tokens <c>-a</c> and <c>-A</c> prefix-match
    /// this cmdlet's own <c>-Arguments</c> parameter and would otherwise bind
    /// the next operand as the argument array. PowerShell parameter names are
    /// case-insensitive, so a single switch binds both <c>-a</c> and <c>-A</c>;
    /// that is behaviorally complete here because <see cref="System.IO"/>
    /// directory enumeration never yields <c>.</c> / <c>..</c>, so the psm1
    /// oracle's <c>-A</c>-excludes-dot-dirs distinction is a filesystem-path
    /// no-op. See the class remarks.
    /// </summary>
    [Parameter]
    public SwitchParameter A { get; set; }

    /// <summary>
    /// The bash <c>-d</c> (list directories themselves) switch — declared
    /// explicitly because the bare token <c>-d</c> prefix-collides with the
    /// <c>-Debug</c> common parameter. An exact parameter-name match beats a
    /// common-parameter prefix match.
    /// </summary>
    [Parameter]
    public SwitchParameter D { get; set; }

    /// <summary>
    /// The bash <c>-p</c> (append <c>/</c> to directories) switch — declared
    /// explicitly because the bare token <c>-p</c> prefix-collides with the
    /// <c>-ProgressAction</c> / <c>-PipelineVariable</c> common parameters.
    /// </summary>
    [Parameter]
    public SwitchParameter P { get; set; }

    /// <summary>
    /// The bash <c>-i</c> (inode) switch — a bare <c>-i</c> prefix-collides with
    /// <c>-InformationAction</c> / <c>-InformationVariable</c> and crashes the binder. Re-injected as <c>-i</c>.
    /// </summary>
    [Parameter]
    public SwitchParameter I { get; set; }

    /// <summary>
    /// The bash <c>-w COLS</c> (line width) value option — a bare <c>-w</c> is ambiguous between the
    /// <c>-WarningAction</c> / <c>-WarningVariable</c> common parameters and crashes the binder. Re-injected as <c>-w COLS</c>.
    /// </summary>
    [Parameter]
    public string? W { get; set; }

    /// <summary>
    /// The bash <c>-o</c> (long listing without the group) switch — a bare <c>-o</c> is ambiguous between
    /// <c>-OutVariable</c> and <c>-OutBuffer</c>. Re-injected as <c>-o</c>.
    /// </summary>
    [Parameter]
    public SwitchParameter O { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    // ---- option table (GNU coreutils 9.4 ls; oracle-checked) --------------------------------

    private const string OptAll = "all", OptAlmostAll = "almost-all", OptLong = "long", OptHuman = "human",
        OptRecursive = "recursive", OptSortSize = "sort-size", OptSortTime = "sort-time", OptReverse = "reverse",
        OptOnePerLine = "one", OptSlash = "slash", OptDirectory = "directory", OptClassifyShort = "classify-short",
        OptClassify = "classify", OptColor = "color", OptInode = "inode", OptBlocks = "blocks",
        OptGroupDirsFirst = "group-dirs-first", OptSort = "sort",
        OptVertical = "vertical", OptAcross = "across", OptCommas = "commas", OptFormat = "format",
        OptWidth = "width", OptTabsize = "tabsize", OptIgnore = "ignore", OptHide = "hide",
        OptIgnoreBackups = "ignore-backups", OptNumeric = "numeric", OptNoOwner = "no-owner",
        OptNoGroupLong = "no-group-long", OptNoGroup = "no-group", OptUnsorted = "unsorted",
        OptExtension = "extension", OptAtime = "atime", OptCtime = "ctime", OptTime = "time",
        OptFullTime = "full-time", OptTimeStyle = "time-style";

    /// <summary>
    /// GNU options ps-bash refuses (exit 2): each changes the OUTPUT (quoting, symlink following, block
    /// size units, ...) in a way this cmdlet does not reproduce, so accepting and ignoring them would be a
    /// silent wrong answer. A <c>string[]</c> field so the collision guard sees them.
    /// </summary>
    private static readonly string[] LsUnsupported =
    {
        "-b", "-f", "-k", "-q", "-v",
        "-D", "-H", "-L", "-N", "-Q", "-Z",
        "--author", "--escape", "--block-size", "--dired", "--file-type",
        "--si", "--dereference-command-line",
        "--dereference-command-line-symlink-to-dir", "--hyperlink", "--indicator-style",
        "--kibibytes", "--dereference", "--literal",
        "--hide-control-chars", "--show-control-chars", "--quote-name", "--quoting-style",
        "--context", "--zero",
    };

    /// <summary>GNU's long_options[] order (what an ambiguous abbreviation lists), read from the oracle.</summary>
    private static readonly string[] LsLongOptionOrder =
    {
        "all", "almost-all", "author", "escape", "block-size", "ignore-backups", "classify", "color", "context",
        "directory", "dired", "dereference-command-line", "dereference-command-line-symlink-to-dir", "dereference",
        "full-time", "file-type", "format", "group-directories-first", "human-readable", "hide-control-chars",
        "hide", "hyperlink", "help", "inode", "ignore", "indicator-style", "kibibytes",
        "literal", "numeric-uid-gid", "no-group", "quote-name", "quoting-style", "reverse", "recursive",
        "size", "si", "show-control-chars", "sort", "tabsize", "time", "time-style", "width", "zero", "version",
    };

    private static readonly OptSpecSet LsSpec = new(
        new[]
        {
            new OptSpec(OptAll, 'a', "all"),
            new OptSpec(OptAlmostAll, 'A', "almost-all"),
            new OptSpec(OptLong, 'l', null),
            new OptSpec(OptHuman, 'h', "human-readable"),
            new OptSpec(OptRecursive, 'R', "recursive"),
            new OptSpec(OptSortSize, 'S', null),
            new OptSpec(OptSortTime, 't', null),
            new OptSpec(OptReverse, 'r', "reverse"),
            new OptSpec(OptOnePerLine, '1', null),
            new OptSpec(OptSlash, 'p', null),
            new OptSpec(OptDirectory, 'd', "directory"),
            new OptSpec(OptClassifyShort, 'F', null),
            new OptSpec(OptClassify, '\0', "classify", OptKind.OptionalValue),
            new OptSpec(OptColor, '\0', "color", OptKind.OptionalValue),
            new OptSpec(OptInode, 'i', "inode"),
            new OptSpec(OptBlocks, 's', "size"),
            new OptSpec(OptGroupDirsFirst, '\0', "group-directories-first"),
            new OptSpec(OptSort, '\0', "sort", OptKind.Value),
            new OptSpec(OptVertical, 'C', null),
            new OptSpec(OptAcross, 'x', null),
            new OptSpec(OptCommas, 'm', null),
            new OptSpec(OptFormat, '\0', "format", OptKind.Value),
            new OptSpec(OptWidth, 'w', "width", OptKind.Value),
            new OptSpec(OptTabsize, 'T', "tabsize", OptKind.Value),
            new OptSpec(OptIgnore, 'I', "ignore", OptKind.Value),
            new OptSpec(OptHide, '\0', "hide", OptKind.Value),
            new OptSpec(OptIgnoreBackups, 'B', "ignore-backups"),
            new OptSpec(OptNumeric, 'n', "numeric-uid-gid"),
            new OptSpec(OptNoOwner, 'g', null),
            new OptSpec(OptNoGroupLong, 'o', null),
            new OptSpec(OptNoGroup, 'G', "no-group"),
            new OptSpec(OptUnsorted, 'U', null),
            new OptSpec(OptExtension, 'X', null),
            new OptSpec(OptAtime, 'u', null),
            new OptSpec(OptCtime, 'c', null),
            new OptSpec(OptTime, '\0', "time", OptKind.Value),
            new OptSpec(OptFullTime, '\0', "full-time"),
            new OptSpec(OptTimeStyle, '\0', "time-style", OptKind.Value),
            OptSpecSet.NoIndex,
        },
        LsUnsupported,
        allowAbbrev: true,
        gnuInfoOptions: true,
        usageExitCode: 2,
        longOptionOrder: LsLongOptionOrder);

    /// <summary>Pure argv scan (unit-test seam): options, operands and the first error.</summary>
    internal static ParsedArgs ScanArgs(string[] args) => ArgParser.Parse(args, LsSpec);

    private const string WhenValidBlock =
        "  - 'always', 'yes', 'force'\n  - 'never', 'no', 'none'\n  - 'auto', 'tty', 'if-tty'";

    private static readonly (string, int)[] WhenTable =
    {
        ("always", 1), ("yes", 1), ("force", 1), ("never", 0), ("no", 0), ("none", 0),
        ("auto", 2), ("tty", 2), ("if-tty", 2),
    };

    private const string FormatValidBlock =
        "  - 'verbose', 'long'\n  - 'commas'\n  - 'horizontal', 'across'\n  - 'vertical'\n  - 'single-column'";

    private static readonly (string, LsFormat)[] FormatTable =
    {
        ("verbose", LsFormat.Long), ("long", LsFormat.Long), ("commas", LsFormat.Commas),
        ("horizontal", LsFormat.Across), ("across", LsFormat.Across), ("vertical", LsFormat.Vertical),
        ("single-column", LsFormat.OnePerLine),
    };

    private const string TimeWordValidBlock =
        "  - 'atime', 'access', 'use'\n  - 'ctime', 'status'\n  - 'mtime', 'modification'\n  - 'birth', 'creation'";

    private static readonly (string, LsTimeType)[] TimeWordTable =
    {
        ("atime", LsTimeType.Access), ("access", LsTimeType.Access), ("use", LsTimeType.Access),
        ("ctime", LsTimeType.Change), ("status", LsTimeType.Change),
        ("mtime", LsTimeType.Modify), ("modification", LsTimeType.Modify),
        ("birth", LsTimeType.Birth), ("creation", LsTimeType.Birth),
    };

    private const string TimeStyleValidBlock =
        "  - [posix-]full-iso\n  - [posix-]long-iso\n  - [posix-]iso\n  - [posix-]locale\n"
        + "  - +FORMAT (e.g., +%H:%M) for a 'date'-style format";

    // The posix- spellings only differ from the plain ones when the locale is POSIX/C (oracle: identical output under
    // C.UTF-8); ps-bash never runs in that locale, so each is the same style as its plain spelling.
    private static readonly (string, int)[] TimeStyleTable =
    {
        ("full-iso", 1), ("long-iso", 2), ("iso", 3), ("locale", 0),
        ("posix-full-iso", 1), ("posix-long-iso", 2), ("posix-iso", 3), ("posix-locale", 0),
    };

    private static bool TryResolveTimeStyle(string arg, out LsTimeStyle style, out string? error, out int exit)
    {
        style = LsTimeStyle.Locale;
        error = null;
        exit = 2;   // GNU: a bad --time-style (or TIME_STYLE) word is exit 2, unlike --format/--time/--sort (1)
        if (arg.StartsWith('+'))
        {
            // A strftime FORMAT (and its "old\nrecent" pair) is not reproduced: refuse rather than guess.
            error = $"ls: option '--time-style={arg}' is recognized but not supported by ps-bash";
            exit = ArgError.UnsupportedExitCode;
            return false;
        }
        if (!GnuArgMatch.TryMatch("ls", "time-style", arg, TimeStyleTable, TimeStyleValidBlock, out int v, out error,
                subject: "time style"))
        {
            return false;
        }
        style = v switch { 1 => LsTimeStyle.FullIso, 2 => LsTimeStyle.LongIso, 3 => LsTimeStyle.Iso, _ => LsTimeStyle.Locale };
        return true;
    }

    /// <summary>A GNU <c>-w</c>/<c>-T</c> operand: plain decimal digits (0 allowed), nothing else.</summary>
    private static bool TryParseCount(string? text, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text) if (c is < '0' or > '9') return false;
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            value = long.MaxValue;    // beyond long: GNU saturates to "no practical limit"
        return true;
    }

    /// <summary>
    /// The line length when no <c>-w</c>: <c>$COLUMNS</c> when it is a number (0 = unlimited), else 80 (output
    /// here is never a terminal, so GNU's ioctl is not consulted). An invalid value is warned about and ignored.
    /// </summary>
    private long EnvLineWidth()
    {
        string? raw = BashVariableStore.GetExported("COLUMNS");
        if (string.IsNullOrEmpty(raw)) return 80;
        if (TryParseCount(raw, out long v)) return v;
        FileSystemHelpers.WriteBashError(this,
            $"ls: ignoring invalid width in environment variable COLUMNS: '{raw}'");
        return 80;
    }

    /// <summary>The tab size when no <c>-T</c>: <c>$TABSIZE</c> when numeric, else 8.</summary>
    private int EnvTabSize()
    {
        string? raw = BashVariableStore.GetExported("TABSIZE");
        if (string.IsNullOrEmpty(raw)) return 8;
        if (TryParseCount(raw, out long v)) return (int)Math.Min(v, int.MaxValue);
        FileSystemHelpers.WriteBashError(this,
            $"ls: ignoring invalid tab size in environment variable TABSIZE: '{raw}'");
        return 8;
    }

    private static readonly (string, int)[] SortTable =
    {
        ("none", 0), ("time", 1), ("size", 2), ("extension", 3), ("version", 4), ("width", 5),
    };

    protected override void EndProcessing()
    {
        // A decoy-bound flag (direct PowerShell call: `Invoke-BashLs -a`, `-d`, `-p`, `-i`) is
        // re-injected ahead of everything; the transpiler single-quotes every dash word for ls
        // (PsEmitter.OrderedArgCommands) so they arrive in Arguments, in order.
        // Each decoy takes both cases (-A is not -a, -I PATTERN not -i): BashRuntime.TypedArguments.
        var args = BashRuntime.TypedArguments(this, Arguments);

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "ls", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "ls"))
            {
                WriteObject(line);
            }
            return;
        }

        // ONE scan: bundles, last-wins conflicts, abbreviations and GNU's exit statuses (usage
        // error 2, invalid WHEN / --sort word 1). Unknown dash words used to fall through as
        // "operands" and surface as `ls: cannot access '-x'`.
        var parsed = ScanArgs(args);
        if (FileSystemHelpers.TryWriteParseError(this, "ls", parsed)) return;
        if (FileSystemHelpers.TryHandleInfoOptions(this, "ls", parsed)) return;

        // Sort key, indicator and colour are "last option wins" in GNU, so walk the tokens in order.
        var options = new LsOptions();
        bool sortSpecified = false;
        string? timeStyleArg = null;            // --time-style / --full-time
        // Output format is "last option wins" too, except that -1 never cancels -l (GNU ls.c).
        long? lineWidth = null;     // -w / --width (0 = unlimited)
        int? tabSizeOpt = null;     // -T / --tabsize
        foreach (var t in parsed.Tokens)
        {
            if (t.Kind != ArgTokKind.Option) continue;
            switch (t.OptId)
            {
                case OptIgnore: options.IgnorePatterns.Add(t.Value ?? ""); break;
                case OptHide: options.HidePatterns.Add(t.Value ?? ""); break;
                case OptIgnoreBackups: options.IgnorePatterns.Add("*~"); options.IgnorePatterns.Add(".*~"); break;
                case OptLong: options.Format = LsFormat.Long; break;
                case OptOnePerLine: if (options.Format != LsFormat.Long) options.Format = LsFormat.OnePerLine; break;
                case OptVertical: options.Format = LsFormat.Vertical; break;
                case OptAcross: options.Format = LsFormat.Across; break;
                case OptCommas: options.Format = LsFormat.Commas; break;
                case OptFormat:
                    if (!GnuArgMatch.TryMatch("ls", "format", t.Value ?? "", FormatTable, FormatValidBlock,
                            out LsFormat fv, out var ferr))
                    {
                        FileSystemHelpers.WriteBashError(this, ferr!);
                        FileSystemHelpers.SetLastExitCode(this, 1);
                        return;
                    }
                    options.Format = fv;
                    break;
                case OptWidth:
                    if (!TryParseCount(t.Value, out long wv))
                    {
                        WriteBashError($"ls: invalid line width: '{t.Value}'", 2);
                        return;
                    }
                    lineWidth = wv;
                    break;
                case OptTabsize:
                    if (!TryParseCount(t.Value, out long tv))
                    {
                        WriteBashError($"ls: invalid tab size: '{t.Value}'", 2);
                        return;
                    }
                    tabSizeOpt = (int)Math.Min(tv, int.MaxValue);
                    break;
                case OptSortSize: options.Sort = LsSort.Size; sortSpecified = true; break;
                case OptSortTime: options.Sort = LsSort.Time; sortSpecified = true; break;
                case OptUnsorted: options.Sort = LsSort.None; sortSpecified = true; break;
                case OptExtension: options.Sort = LsSort.Extension; sortSpecified = true; break;
                case OptNumeric: options.NumericIds = true; options.Format = LsFormat.Long; break;
                case OptNoOwner: options.ShowOwner = false; options.Format = LsFormat.Long; break;
                case OptNoGroupLong: options.ShowGroup = false; options.Format = LsFormat.Long; break;
                case OptNoGroup: options.ShowGroup = false; break;
                case OptAtime: options.TimeType = LsTimeType.Access; break;
                case OptCtime: options.TimeType = LsTimeType.Change; break;
                case OptTime:
                    if (!GnuArgMatch.TryMatch("ls", "time", t.Value ?? "", TimeWordTable, TimeWordValidBlock,
                            out LsTimeType tt, out var tterr))
                    {
                        FileSystemHelpers.WriteBashError(this, tterr!);
                        FileSystemHelpers.SetLastExitCode(this, 1);
                        return;
                    }
                    options.TimeType = tt;
                    break;
                case OptFullTime: options.Format = LsFormat.Long; timeStyleArg = "full-iso"; break;
                case OptTimeStyle: timeStyleArg = t.Value ?? ""; break;
                case OptSlash: options.Indicator = LsIndicator.Slash; break;
                case OptClassifyShort: options.Indicator = LsIndicator.Classify; break;
                case OptClassify:
                    if (t.Value is null) { options.Indicator = LsIndicator.Classify; break; }
                    if (!GnuArgMatch.TryMatch("ls", "classify", t.Value, WhenTable, WhenValidBlock, out int cw, out var cerr))
                    {
                        FileSystemHelpers.WriteBashError(this, cerr!);
                        FileSystemHelpers.SetLastExitCode(this, 1);
                        return;
                    }
                    options.Indicator = cw == 1 ? LsIndicator.Classify : LsIndicator.None; // auto = "only on a terminal": output here is never one
                    break;
                case OptColor:
                    if (t.Value is null) { options.Color = true; break; }
                    if (!GnuArgMatch.TryMatch("ls", "color", t.Value, WhenTable, WhenValidBlock, out int w, out var werr))
                    {
                        FileSystemHelpers.WriteBashError(this, werr!);
                        FileSystemHelpers.SetLastExitCode(this, 1);
                        return;
                    }
                    options.Color = w == 1;
                    break;
                case OptSort:
                    if (!GnuArgMatch.TryMatch("ls", "sort", t.Value ?? "", SortTable,
                            "  - 'none'\n  - 'time'\n  - 'size'\n  - 'extension'\n  - 'version'\n  - 'width'",
                            out int sw, out var serr))
                    {
                        FileSystemHelpers.WriteBashError(this, serr!);
                        FileSystemHelpers.SetLastExitCode(this, 1);
                        return;
                    }
                    if (sw is 0 or 1 or 2 or 3) { options.Sort = sw == 0 ? LsSort.None : (LsSort)sw; sortSpecified = true; break; }
                    FileSystemHelpers.WriteBashError(this,
                        $"ls: option '--sort={t.Value}' is recognized but not supported by ps-bash");
                    FileSystemHelpers.SetLastExitCode(this, ArgError.UnsupportedExitCode);
                    return;
            }
        }

        bool longMode = options.Format == LsFormat.Long;
        // GNU: -u / -c / --time=atime|ctime|birth without -t / -S / -U / -X / --sort sorts by that time, newest
        // first, unless the listing is long (then the entries stay in name order and only the shown time changes).
        if (!sortSpecified && options.TimeType != LsTimeType.Modify && !longMode) options.Sort = LsSort.Time;
        if (longMode)
        {
            // Only a long listing reads the style: a bogus --time-style is no error without -l (oracle).
            string? styleArg = timeStyleArg ?? BashVariableStore.GetExported("TIME_STYLE");
            if (!string.IsNullOrEmpty(styleArg) && !TryResolveTimeStyle(styleArg, out options.TimeStyle, out var styleErr, out int styleExit))
            {
                FileSystemHelpers.WriteBashError(this, styleErr!);
                FileSystemHelpers.SetLastExitCode(this, styleExit);
                return;
            }
        }
        if (options.Columnar)
        {
            options.LineLength = lineWidth ?? EnvLineWidth();
            options.TabSize = tabSizeOpt ?? EnvTabSize();
        }
        options.ShowAll = parsed.Has(OptAll);
        options.ShowHidden = options.ShowAll || parsed.Has(OptAlmostAll);
        options.HumanSizes = parsed.Has(OptHuman);
        options.Recursive = parsed.Has(OptRecursive);
        options.NoIndex = parsed.Has(OptSpecSet.NoIndexName);
        options.Reverse = parsed.Has(OptReverse);
        options.GroupDirectoriesFirst = parsed.Has(OptGroupDirsFirst);
        options.ShowInode = parsed.Has(OptInode);
        options.ShowBlocks = parsed.Has(OptBlocks);
        bool dirOnly = parsed.Has(OptDirectory);
        // -1 changes nothing in this one-entry-per-line listing.

        var operandList = parsed.Operands();
        var operands = operandList.Count > 0
            ? operandList
            : new List<string> { "." };
        var targets = ResolveGlob(operands);

        var listing = new LsListing(this, options, targets.Count);
        bool hadError = false;

        // GNU follows a link to a directory on the command line only without -l, -d and -F; `link/` is the directory.
        bool listsLinkItself = longMode || dirOnly || options.Indicator == LsIndicator.Classify;

        foreach (var (target, typedOperand) in targets)
        {
            string? resolvedPath = null;
            try
            {
                resolvedPath = Path.GetFullPath(SessionDirectory.FullPath(SessionState, target)); // a glob that matched nothing is still as typed
            }
            catch
            {
                // Not a valid filesystem path — fall through to the provider
                // shim (Tier 1 / Tier 3).
            }

            // The null device: Windows has no /dev/null file, so `ls /dev/null` said "cannot access" — or listed a
            // stray C:\dev\null file where one existed (which made spec results depend on the machine).
            if (OperatingSystem.IsWindows() && FileSystemHelpers.IsNullDevice(target))
            {
                listing.AddEntry(LsEntry.WithOperandDisplayName(LsEntry.NullDeviceEntry(), typedOperand ?? target));
                continue;
            }

            // Tier 2: real filesystem — System.IO streaming.
            bool namesDirectory = NamesDirectory(typedOperand ?? target);
            if (resolvedPath != null && Directory.Exists(resolvedPath) && LsEntry.LeadsToDirectory(resolvedPath))
            {
                if (dirOnly || (listsLinkItself && !namesDirectory && LsEntry.LinkTargetOf(new DirectoryInfo(resolvedPath)) is not null))
                {
                    listing.AddEntry(LsEntry.WithOperandDisplayName(
                        namesDirectory
                            ? LsEntry.BuildEntryFromFsi(LsEntry.Itself(new DirectoryInfo(resolvedPath)), followLink: true)
                            : LsEntry.BuildEntryFromFsi(new DirectoryInfo(resolvedPath)), typedOperand));
                }
                else
                {
                    listing.AddDirectory(resolvedPath, typedOperand ?? RelativeDisplay(resolvedPath));
                }
                continue;
            }

            // A link whose target is gone is still listed, as itself.
            if (resolvedPath != null && !namesDirectory
                && (File.Exists(resolvedPath) || LsEntry.LinkTargetOf(new FileInfo(resolvedPath)) is not null))
            {
                listing.AddEntry(LsEntry.WithOperandDisplayName(LsEntry.BuildEntryFromFsi(new FileInfo(resolvedPath)), typedOperand));
                continue;
            }

            // `file/` and `file/.`: the provider below would find the file.
            if (resolvedPath != null && namesDirectory && File.Exists(Path.TrimEndingDirectorySeparator(resolvedPath)))
            {
                FileSystemHelpers.WriteBashError(this, $"ls: cannot access '{typedOperand ?? target}': Not a directory");
                hadError = true;
                continue;
            }

            // Tier 1 + Tier 3: custom providers and PS-provider fallback. The
            // psm1 shim owns the $script:BashLsProviders registry and the
            // Get-Item / Get-ChildItem path; it returns raw LsEntry objects (or
            // nothing, having already emitted the bash-style "cannot access"
            // error and set $global:LASTEXITCODE = 2).
            // Run the psm1 shim with an inner 2>&1 so any Write-BashError
            // ErrorRecord lands in the script's success stream rather than
            // being buried in the sub-pipeline (invisible to the cmdlet's
            // own callers and 2>&1 redirects).
            var shimResults = InvokeCommand.InvokeScript(
                "param($t,$typed,$hidden,$rec,$d) " +
                "Get-BashLsProviderEntries -Target $t -Typed $typed -ShowHidden:$hidden " +
                "-Recursive:$rec -DirOnly:$d 2>&1",
                target,
                typedOperand ?? target,
                options.ShowHidden,
                options.Recursive,
                dirOnly);

            bool shimFailed = false;
            foreach (var item in shimResults)
            {
                if (item == null)
                {
                    continue;
                }
                // Inner ErrorRecord (from psm1 Write-BashError) — re-emit via
                // the EAP-override-safe WriteBashError so the outer cmdlet's
                // error stream carries it.
                var baseObj = (item is PSObject po2) ? po2.BaseObject : item;
                if (baseObj is ErrorRecord)
                {
                    // Not found anywhere. Name the operand as typed (GNU: `ls: cannot access
                    // 'nosuch'`), through THIS cmdlet's error stream so `2>/dev/null` discards it.
                    FileSystemHelpers.WriteBashError(this,
                        $"ls: cannot access '{typedOperand ?? target}': No such file or directory");
                    shimFailed = true;
                    continue;
                }
                listing.AddEntry(item as PSObject ?? PSObject.AsPSObject(item));
            }

            // An empty provider container is not an error; only a not-found target is.
            if (shimFailed) hadError = true;
        }

        listing.Write();
        if (hadError || listing.HadError)
        {
            FileSystemHelpers.SetLastExitCode(this, 2);
        }
    }

    /// <summary>A directory operand that came out of a glob: show it relative to the working directory.</summary>
    private string RelativeDisplay(string fullPath)
    {
        try
        {
            var rel = Path.GetRelativePath(SessionDirectory.Of(SessionState), fullPath);
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                return BashPath.ToShell(rel);
        }
        catch { /* fall through */ }
        return fullPath;
    }

    /// <summary>The <c>ls -l</c> type letter of a raw st_mode (<paramref name="radix"/> 16 = GNU stat <c>%f</c>, 8 = BSD
    /// <c>%p</c>): c/b/p/s for a character device, block device, fifo or socket; else <paramref name="fallback"/>.</summary>
    internal static char UnixTypeChar(string rawMode, int radix, char fallback)
    {
        int mode;
        try { mode = Convert.ToInt32(rawMode, radix); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException) { return fallback; }
        return UnixTypeChar(mode, fallback);
    }

    /// <summary>The <c>ls -l</c> type letter of a raw st_mode; see <see cref="UnixTypeChar(string, int, char)"/>.</summary>
    internal static char UnixTypeChar(int mode, char fallback)
    {
        return (mode & 0xF000) switch
        {
            0x2000 => 'c',
            0x6000 => 'b',
            0x1000 => 'p',
            0xC000 => 's',
            _ => fallback,
        };
    }

    /// <summary>
    /// True for <c>link/</c>, <c>link/.</c> and <c>.</c>: these mean the directory, also where the path itself is a link
    /// (the session's directory keeps the name it was entered by, so <c>.</c> after <c>cd link</c> resolves to the link).
    /// </summary>
    /// <param name="operand">The operand as typed.</param>
    private static bool NamesDirectory(string operand)
    {
        int slash = OperatingSystem.IsWindows() ? operand.LastIndexOfAny(['/', '\\']) : operand.LastIndexOf('/');
        return operand[(slash + 1)..] is "" or "." or "..";
    }
    /// <summary>
    /// Reimplements the psm1 <c>Resolve-BashGlob</c> slice in C# (see
    /// <see cref="InvokeBashCatCommand"/> for the rationale): <c>*</c>/<c>?</c>
    /// patterns expand against the current location and pass through literally
    /// when nothing matches; literal paths resolve against the shell's
    /// <c>$PWD</c> via the path provider.
    /// </summary>
    private List<(string Target, string? Display)> ResolveGlob(IReadOnlyList<string> paths)
    {
        var result = new List<(string, string?)>();
        foreach (var p in paths)
        {
            if (FileSystemHelpers.IsCmdletGlobOperand(this, p))
            {
                var matched = new List<string>();
                try
                {
                    matched.AddRange(ProviderPaths.Resolved(SessionState, p));
                }
                catch
                {
                    // No matches — literal passthrough.
                }

                if (matched.Count == 0)
                {
                    result.Add((p, null));
                }
                else
                {
                    foreach (var m in matched) result.Add((m, null));
                }
            }
            else
            {
                result.Add((FileSystemHelpers.ProviderPath(this, p), p));
            }
        }
        return result;
    }

    private void WriteBashError(string message, int exitCode)
    {
        FileSystemHelpers.WriteBashError(this, message);
        FileSystemHelpers.SetLastExitCode(this, exitCode);
    }

}
