using System.Formats.Tar;
using System.IO.Compression;
using System.Management.Automation;
using System.Text;
using PsBash.Cmdlets.Args;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashTar</c> function
/// (REFACTOR-2 follow-on). Reproduces GNU/BSD <c>tar</c> across the
/// oracle's three modes byte-for-byte: <c>-c</c> create, <c>-x</c>
/// extract, and <c>-t</c> list, with optional <c>-z</c> gzip-compression
/// filter (also auto-detected from a <c>.tar.gz</c> / <c>.tgz</c> suffix on
/// extract/list per oracle), <c>-v</c> verbose name-per-line emission,
/// <c>-f FILE</c> archive path, <c>--directory=DIR</c> chdir-before-op,
/// and <c>--exclude=PATTERN</c> wildcard exclusion (per psm1 oracle: a
/// substring-match against the full path of each candidate entry).
///
/// Archive engine: <see cref="TarFile"/> is not used — the oracle drove the
/// lower-level <see cref="TarReader"/> / <see cref="TarWriter"/> pair to
/// keep streaming + exclude filtering exact, so we keep the same surface
/// here.
///
/// Flag binding (case-collision table):
/// <list type="bullet">
/// <item><c>-c</c> (create) prefix-collides with <c>-Confirm</c>: declared
/// as <see cref="SwitchParameter"/> literally named <c>C</c>. Because
/// PowerShell parameter binding is case-insensitive, <c>-C</c> (the bash
/// change-dir flag) also case-folds to this switch — it is therefore NOT
/// possible to express bash's bare <c>-C DIR</c> form on the cmdlet
/// binder. The long form <c>--directory=DIR</c> (and the separate
/// <c>--directory DIR</c>) ARE supported via the manual <c>Arguments</c>
/// scan. See the "Known gap" comment block below.</item>
/// <item><c>-v</c> (verbose) prefix-collides with <c>-Verbose</c>:
/// declared as <see cref="SwitchParameter"/> <c>V</c>.</item>
/// <item><c>-f FILE</c> (archive) is value-bearing; no PowerShell
/// common-parameter prefix collision but declared as <c>string? F</c>
/// for clean binder routing and to support the standard separated form
/// (<c>-f FILE</c>). The joined form (<c>-fFILE</c>) and bundled form
/// (e.g. <c>-cvf FILE</c>) are recovered from <see cref="Arguments"/> by
/// the manual scan, exactly matching the oracle's per-char dispatch.</item>
/// <item><c>-x</c>, <c>-t</c>, <c>-z</c> have no PowerShell common-parameter
/// prefix collision and stay in <see cref="Arguments"/>.</item>
/// </list>
///
/// <para><b>Known gap (-C DIR case collision):</b> Because the PowerShell
/// cmdlet binder is case-insensitive, the bash <c>-C DIR</c> change-directory
/// flag cannot be routed as a separate cmdlet parameter without colliding
/// with the <c>-c</c> create switch. Callers must use <c>--directory=DIR</c>
/// (or <c>--directory DIR</c>) instead. The psm1 oracle distinguished via
/// case-sensitive <c>-ceq</c> comparison, which the binder cannot
/// reproduce. This is the one residual flag-shape gap introduced by the
/// migration; the long form provides full coverage of the underlying
/// behavior.</para>
///
/// AOT safety: no <see cref="ScriptBlock"/> construction; <c>--help</c>
/// delegates to psm1 <c>Show-BashHelp</c> via parameter-bound
/// <see cref="CommandInvocationIntrinsics.InvokeScript(string, object[])"/>.
/// File-read / -write failures route through
/// <see cref="FileSystemHelpers.WriteBashError"/>.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashTar")]
[OutputType(typeof(string))]
public sealed class InvokeBashTarCommand : BashCmdlet
{
    private const string OptCreate = "create", OptExtract = "extract", OptList = "list", OptVerbose = "verbose",
        OptGzip = "gzip", OptKeep = "keep", OptAuto = "auto", OptStdout = "stdout", OptFile = "file",
        OptDirectory = "directory", OptExclude = "exclude", OptStrip = "strip", OptNoOp = "noop",
        OptFilesFrom = "files-from", OptExcludeFrom = "exclude-from", OptWildcards = "wildcards", OptNoWildcards = "no-wildcards";

    /// <summary>GNU tar 1.35 long options in argp table order (concatenated per-letter `--X` ambiguity lists
    /// from the oracle, so any abbreviation's candidate list is in GNU order). Every name here that is not
    /// implemented is a valid-but-unsupported option (exit 2): modes <c>-A -d -r -u --delete --test-label</c>,
    /// the bzip2/xz/lzma/lzip/lzop/zstd/compress filters (no managed .NET codec; gzip is the only one
    /// <c>System.IO.Compression</c> ships), <c>-h --dereference</c>, <c>-T -X --files-from --exclude-from</c>,
    /// incremental/multi-volume/sparse/xattr/ownership/transform/checkpoint families, and so on.</summary>
    private static readonly string[] TarLongNamesInGnuOrder =
    {
        "append", "atime-preserve", "acls", "auto-compress", "absolute-names", "after-date", "add-file", "anchored",
        "blocking-factor", "bzip2", "backup", "block-number",
        "create", "compare", "catenate", "concatenate", "check-device", "clamp-mtime", "compress", "checkpoint",
        "checkpoint-action", "check-links", "confirmation",
        "diff", "delete", "delay-directory-restore", "dereference", "directory",
        "extract", "exclude", "exclude-from", "exclude-caches", "exclude-caches-under", "exclude-caches-all",
        "exclude-tag", "exclude-ignore", "exclude-ignore-recursive", "exclude-tag-under", "exclude-tag-all",
        "exclude-vcs", "exclude-vcs-ignores", "exclude-backups",
        "file", "force-local", "format", "full-time", "files-from",
        "get", "group", "group-map", "gzip", "gunzip",
        "hole-detection", "hard-dereference", "help",
        "incremental", "ignore-failed-read", "ignore-command-error", "info-script", "ignore-zeros", "index-file",
        "interactive", "ignore-case",
        "keep-old-files", "keep-newer-files", "keep-directory-symlink",
        "list", "listed-incremental", "level", "label", "lzip", "lzma", "lzop",
        "mtime", "mode", "multi-volume",
        "no-seek", "no-check-device", "no-overwrite-dir", "no-ignore-command-error", "no-same-owner",
        "numeric-owner", "no-same-permissions", "no-delay-directory-restore", "no-xattrs", "no-selinux", "no-acls",
        "new-volume-script", "no-auto-compress", "newer", "newer-mtime", "no-quote-chars", "null", "no-null",
        "no-unquote", "no-verbatim-files-from", "no-recursion", "no-anchored", "no-ignore-case", "no-wildcards",
        "no-wildcards-match-slash",
        "occurrence", "overwrite", "overwrite-dir", "one-top-level", "owner", "owner-map", "old-archive",
        "one-file-system",
        "preserve-permissions", "preserve-order", "portability", "posix", "pax-option", "program-name",
        "quoting-style", "quote-chars",
        "remove-files", "recursive-unlink", "rmt-command", "rsh-command", "record-size", "read-full-records",
        "restrict", "recursion",
        "sparse", "sparse-version", "seek", "skip-old-files", "same-owner", "same-permissions", "same-order", "sort",
        "selinux", "starting-file", "suffix", "strip-components", "show-defaults", "show-snapshot-field-ranges",
        "show-omitted-dirs", "show-transformed-names", "show-stored-names",
        "test-label", "to-stdout", "to-command", "touch", "tape-length", "transform", "totals",
        "update", "unlink-first", "use-compress-program", "ungzip", "uncompress", "utc", "unquote", "usage",
        "verify", "volno-file", "verbose", "verbatim-files-from", "version",
        "warning", "wildcards", "wildcards-match-slash",
        "xattrs", "xattrs-include", "xattrs-exclude", "xz", "xform",
        "zstd",
    };

    private static readonly string[] TarImplementedLongNames =
    {
        "create", "extract", "get", "list", "verbose", "gzip", "gunzip", "ungzip", "keep-old-files", "auto-compress",
        "to-stdout", "touch", "preserve-permissions", "same-permissions", "overwrite", "wildcards", "no-wildcards",
        "no-same-owner", "same-owner", "no-same-permissions", "file", "directory", "exclude", "strip-components",
        "files-from", "exclude-from", "help", "version",
    };

    private static string[] BuildTarValidButUnsupported()
    {
        var implemented = new HashSet<string>(TarImplementedLongNames, StringComparer.Ordinal);
        var list = new List<string>();
        foreach (char c in "AdruGgnSUWsFLMbBiHVIjJZhKNPlRw") list.Add("-" + c);
        foreach (var name in TarLongNamesInGnuOrder)
            if (!implemented.Contains(name)) list.Add("--" + name);
        return list.ToArray();
    }

    /// <summary>GNU tar options ps-bash refuses (exit 2): see <see cref="TarLongNamesInGnuOrder"/>.</summary>
    private static readonly string[] TarValidButUnsupported = BuildTarValidButUnsupported();

    /// <summary>
    /// tar's option surface. Implemented: modes <c>-c -x -t</c>; <c>-f FILE</c>, <c>-C DIR</c> (position
    /// matters on create), <c>-v -z -k -a -O</c>, <c>--exclude=PAT</c>, <c>--strip-components=N</c>, and on extract
    /// <c>-m/--touch</c> (do not restore the member's modification time) and <c>-p/--preserve-permissions
    /// --same-permissions</c> (off Windows, its mode bits not masked by the umask; <see cref="RestoreMetadata"/>). Accepted no-ops that match the
    /// existing behaviour: <c>--overwrite --wildcards --no-wildcards --no-same-owner --same-owner --no-same-permissions</c>.
    /// Usage errors exit 64 (EX_USAGE, GNU tar); semantic errors (no/two modes, empty archive) exit 2.
    /// </summary>
    private static readonly OptSpecSet TarSpec = new(
        new[]
        {
            new OptSpec(OptCreate, 'c', "create"),
            new OptSpec(OptExtract, 'x', "extract"),
            new OptSpec(OptExtract, '\0', "get"),
            new OptSpec(OptList, 't', "list"),
            new OptSpec(OptVerbose, 'v', "verbose"),
            new OptSpec(OptGzip, 'z', "gzip"),
            new OptSpec(OptGzip, '\0', "gunzip"),
            new OptSpec(OptGzip, '\0', "ungzip"),
            new OptSpec(OptKeep, 'k', "keep-old-files"),
            new OptSpec(OptAuto, 'a', "auto-compress"),
            new OptSpec(OptStdout, 'O', "to-stdout"),
            new OptSpec(OptFile, 'f', "file", OptKind.Value),
            new OptSpec(OptDirectory, 'C', "directory", OptKind.Value),
            new OptSpec(OptExclude, '\0', "exclude", OptKind.Value),
            new OptSpec(OptStrip, '\0', "strip-components", OptKind.Value),
            new OptSpec(OptFilesFrom, 'T', "files-from", OptKind.Value),
            new OptSpec(OptExcludeFrom, 'X', "exclude-from", OptKind.Value),
            new OptSpec(OptWildcards, '\0', "wildcards"),
            new OptSpec(OptNoWildcards, '\0', "no-wildcards"),
            // Accepted no-ops. Each GNU option keeps its OWN id (never a shared catch-all): ids that
            // share a long name set count as ONE option for abbreviation, but GNU tar reports
            // --no-same / --no-sa as ambiguous (--no-same-owner vs --no-same-permissions).
            new OptSpec(OptNoOp + ":touch", 'm', "touch"),
            new OptSpec(OptNoOp + ":preserve-permissions", 'p', "preserve-permissions"),
            new OptSpec(OptNoOp + ":preserve-permissions", '\0', "same-permissions"), // GNU alias of -p
            new OptSpec(OptNoOp + ":overwrite", '\0', "overwrite"),
            new OptSpec(OptNoOp + ":no-same-owner", '\0', "no-same-owner"),
            new OptSpec(OptNoOp + ":same-owner", '\0', "same-owner"),
            new OptSpec(OptNoOp + ":no-same-permissions", '\0', "no-same-permissions"),
        },
        TarValidButUnsupported,
        allowAbbrev: true,
        gnuInfoOptions: true,
        usageExitCode: 64,
        longOptionOrder: TarLongNamesInGnuOrder);

    /// <summary>Pure argv scan (unit-test seam); applies the old-style first-word rule first.</summary>
    internal static ParsedArgs ScanArgs(string[] args) => ArgParser.Parse(NormalizeOldStyle(args), TarSpec);

    /// <summary>
    /// GNU tar's old-style option word: a FIRST argument that does not start with a dash is a bundle of
    /// option letters without the dash (<c>tar czf a.tgz dir</c>, <c>tar xvf a.tar</c>); the options that take a
    /// value (<c>b C f F g H I K L N T V X</c>) consume the FOLLOWING arguments in order
    /// (<c>tar cf a.tar -C d x</c>). Rewritten to ordinary dashed options; idempotent.
    /// </summary>
    internal static string[] NormalizeOldStyle(string[] args)
    {
        if (args.Length == 0 || args[0].Length == 0 || args[0][0] == '-') return args;
        var result = new List<string>(args.Length + 4);
        int next = 1;
        foreach (char ch in args[0])
        {
            result.Add("-" + ch);
            if ("bCfFgHIKLNTVX".IndexOf(ch) >= 0 && next < args.Length) result.Add(args[next++]);
        }
        for (; next < args.Length; next++) result.Add(args[next]);
        return result.ToArray();
    }

    internal sealed class TarArgs
    {
        public ParsedArgs Parsed = null!;
        public string? Mode;                // OptCreate / OptExtract / OptList
        public bool Verbose, Gzip, Keep, AutoCompress, ToStdout;
        public string? ArchiveFile;
        /// <summary>Accumulated -C/--directory (extract/list destination).</summary>
        public string? ChangeDir;
        public List<string> Excludes = new();
        /// <summary>-X / --exclude-from files, read (one pattern per line) when the command runs.</summary>
        public List<string> ExcludeFiles = new();
        public int StripComponents;
        /// <summary>True when --wildcards or --no-wildcards appeared (silences GNU's pattern-characters warning).</summary>
        public bool WildcardsExplicit;
        /// <summary>One operand or -T list file, with the -C directory and the --wildcards state in effect where it appeared
        /// (create: -C is positional; list/extract: --wildcards applies to the names AFTER it).</summary>
        public sealed record TarItem(string? Dir, string Path, bool IsList, bool Wildcards);
        public List<TarItem> Items = new();
        /// <summary>The plain operands only (the -T list files are in <see cref="Items"/>).</summary>
        public List<(string? Dir, string Path)> Sources => Items.Where(i => !i.IsList).Select(i => (i.Dir, i.Path)).ToList();
        public List<string> Operands = new();
        public string? Error;
        public int ErrorExit = 2;
    }

    /// <summary>
    /// Scan + validate. Fixes over the old hand scan: usage errors exit 64 (they were 1/2) and unknown
    /// long options / a dangling -f were silently ignored or operands, abbreviations (<c>--dir</c>,
    /// <c>--strip=1</c>) work, two modes (<c>-cx</c>) and no mode are GNU's exit-2 errors, a bad
    /// <c>--strip-components</c> is "Invalid number of elements" (was 0), <c>-C</c> works on create and is
    /// positional (<c>tar cf a.tar -C d f</c>), old-style words (<c>tar czf ...</c>) parse.
    /// </summary>
    internal static TarArgs Plan(string[] args)
    {
        var p = new TarArgs { Parsed = ScanArgs(args) };
        p.Operands = p.Parsed.Operands();
        if (p.Parsed.HasError) return p;
        if (p.Parsed.Has(OptSpecSet.HelpId) || p.Parsed.Has(OptSpecSet.VersionId)) return p;

        var modes = new List<string>();
        string? dir = null;
        bool wildcards = false;
        foreach (var tok in p.Parsed.Tokens)
        {
            if (tok.Kind == ArgTokKind.Operand) { p.Items.Add(new TarArgs.TarItem(dir, tok.Raw, false, wildcards)); continue; }
            if (tok.Kind != ArgTokKind.Option) continue;
            switch (tok.OptId)
            {
                case OptCreate or OptExtract or OptList:
                    if (!modes.Contains(tok.OptId!)) modes.Add(tok.OptId!);
                    break;
                case OptVerbose: p.Verbose = true; break;
                case OptGzip: p.Gzip = true; break;
                case OptKeep: p.Keep = true; break;
                case OptAuto: p.AutoCompress = true; break;
                case OptStdout: p.ToStdout = true; break;
                case OptFile: p.ArchiveFile = tok.Value; break;
                case OptExclude: p.Excludes.Add(tok.Value!); break;
                case OptExcludeFrom: p.ExcludeFiles.Add(tok.Value!); break;
                case OptFilesFrom: p.Items.Add(new TarArgs.TarItem(dir, tok.Value!, true, wildcards)); break;
                case OptWildcards: wildcards = true; p.WildcardsExplicit = true; break;
                case OptNoWildcards: wildcards = false; p.WildcardsExplicit = true; break;
                case OptDirectory:
                    dir = dir is null || Path.IsPathRooted(tok.Value!) ? tok.Value : Path.Combine(dir, tok.Value!);
                    break;
                case OptStrip:
                    {
                        string v = tok.Value!;
                        bool digits = v.Length > 0;
                        foreach (char ch in v) if (ch < '0' || ch > '9') { digits = false; break; }
                        if (!digits) { p.Error = $"tar: {v}: Invalid number of elements"; return p; }
                        p.StripComponents = int.TryParse(v, out int n) ? n : int.MaxValue;
                        break;
                    }
            }
        }
        p.ChangeDir = dir;

        if (modes.Count > 1)
        {
            p.Error = "tar: You may not specify more than one '-Acdtrux', '--delete' or  '--test-label' option";
            return p;
        }
        if (modes.Count == 0)
        {
            p.Error = "tar: You must specify one of the '-Acdtrux', '--delete' or '--test-label' options";
            return p;
        }
        p.Mode = modes[0];
        return p;
    }
    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    /// <summary>Decoy for <c>-c</c> (create): the bare token prefix-collides with <c>-Confirm</c>, and the
    /// case-insensitive binder also routes <c>-C</c> (change-dir) here in DIRECT calls. <see cref="ArgsWithDecoys"/>
    /// tells them apart; the transpiler single-quotes every flag so it never binds.</summary>
    [Parameter]
    public SwitchParameter C { get; set; }

    /// <summary>The bash <c>-v</c> (verbose) switch — explicit because the
    /// bare token <c>-v</c> prefix-collides with <c>-Verbose</c>.</summary>
    [Parameter]
    public SwitchParameter V { get; set; }

    /// <summary>The bash <c>-f FILE</c> archive path. No common-parameter
    /// prefix collision but declared for clean separated-form binding;
    /// joined / bundled forms are recovered from <see cref="Arguments"/>.</summary>
    [Parameter]
    public string? F { get; set; }

    /// <summary>
    /// Re-injects decoy-bound flags before the scan, where and as they were typed (<see cref="BashRuntime.TypedArguments"/>):
    /// the <c>C</c> switch is <c>-c</c> or <c>-C</c> (then its DIR is the next word, `Invoke-BashTar -xf a.tar -C out`),
    /// <c>V</c> is <c>-v</c> or <c>-V</c>, <c>F</c> is <c>-f FILE</c> or <c>-F</c>.
    /// </summary>
    private string[] ArgsWithDecoys()
    {
        // A bound decoy means the original first argument was a dashed option the binder consumed, so what is
        // left in Arguments is NOT an old-style word (`Invoke-BashTar -c -f a.tar src` leaves `src` first).
        if (!V.IsPresent && F is null && !C.IsPresent) return NormalizeOldStyle(Arguments ?? Array.Empty<string>());
        return BashRuntime.TypedArguments(this, Arguments);
    }

    /// <summary>The archive's bytes when it is stdin (<c>-f -</c>, or no <c>-f</c> at all): the pipeline records, read in <see cref="EndProcessing"/>.</summary>
    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    private readonly List<PSObject> _stdin = new();
    protected override void ProcessRecord()
    {
        if (InputObject != null) _stdin.Add(InputObject);
    }

    protected override void EndProcessing()
    {
        var args = ArgsWithDecoys();

        FileSystemHelpers.SetLastExitCode(this, 0);
        var plan = Plan(args);
        if (FileSystemHelpers.TryWriteParseError(this, "tar", plan.Parsed)) return;
        if (FileSystemHelpers.TryHandleInfoOptions(this, "tar", plan.Parsed)) return;
        if (plan.Error is { } planError)
        {
            FileSystemHelpers.WriteBashError(this, planError);
            FileSystemHelpers.SetLastExitCode(this, plan.ErrorExit);
            return;
        }

        // No -f: GNU's default archive is the TAPE environment variable, else stdin/stdout (`-`).
        string? archiveFile = plan.ArchiveFile;
        if (string.IsNullOrEmpty(archiveFile)) archiveFile = BashVariableStore.GetExported("TAPE");
        bool stdio = string.IsNullOrEmpty(archiveFile) || archiveFile == "-";
        string? changeDir = plan.ChangeDir;
        bool gzipFilter = plan.Gzip;

        if (!stdio) archiveFile = FileSystemHelpers.ProviderPath(this, archiveFile!);
        if (!string.IsNullOrEmpty(changeDir))
        {
            string typedDir = changeDir;
            changeDir = FileSystemHelpers.ProviderPath(this, changeDir);
            // GNU chdirs to -C DIR and never creates it: `tar -xf a.tar -C out` with no `out` is
            // `tar: out: Cannot open: No such file or directory` + the not-recoverable line, exit 2.
            if (plan.Mode != OptCreate && TarArchive.ChangeDirFails(this, typedDir, changeDir)) return;
        }

        // -a/--auto-compress: pick the filter from the archive extension. Only
        // gzip is available; a .bz2/.xz/.zst extension is the same .NET-codec gap.
        if (plan.AutoCompress && !stdio)
        {
            if (archiveFile!.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                || archiveFile.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            {
                gzipFilter = true;
            }
            else if (archiveFile.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase)
                     || archiveFile.EndsWith(".xz", StringComparison.OrdinalIgnoreCase)
                     || archiveFile.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                     || archiveFile.EndsWith(".Z", StringComparison.Ordinal))
            {
                FileSystemHelpers.WriteBashError(this,
                    "tar: auto-compress: this archive's compression format is recognized but not supported by ps-bash");
                FileSystemHelpers.SetLastExitCode(this, 2);
                return;
            }
        }

        // --exclude patterns plus the lines of every -X file.
        var excludePatterns = new List<string>(plan.Excludes);
        foreach (var excludeFile in plan.ExcludeFiles)
        {
            if (!TryReadListFile(excludeFile, forExclude: true, out var lines)) return;
            foreach (var line in lines) if (line.Length > 0) excludePatterns.Add(line);
        }

        // Member names (list/extract) / sources (create): the operands and the lines of every -T file, in order.
        var names = new List<(string Text, bool Wildcard)>();
        var sources = new List<(string? Dir, string Path)>();
        foreach (var item in plan.Items)
        {
            if (!item.IsList)
            {
                names.Add((item.Path, item.Wildcards));
                sources.Add((item.Dir, item.Path));
                continue;
            }
            if (!TryReadListFile(item.Path, forExclude: false, out var lines)) return;
            for (int n = 0; n < lines.Length; n++)
            {
                if (lines[n].Length == 0) continue;
                if (lines[n][0] == '-')
                {
                    // GNU reads option lines (`-C dir`) from a file list; ps-bash refuses them rather than guess.
                    FileSystemHelpers.WriteBashError(this,
                        $"tar: {item.Path}:{n + 1}: option lines in a file list are not supported by ps-bash");
                    FileSystemHelpers.SetLastExitCode(this, 2);
                    return;
                }
                names.Add((lines[n], item.Wildcards));
                sources.Add((item.Dir, lines[n]));
            }
        }

        if (plan.Mode != OptCreate && !plan.WildcardsExplicit && names.Any(n => TarGlob.HasWildcard(n.Text)))
        {
            FileSystemHelpers.WriteStderr(this, "tar: Pattern matching characters used in file names");
            FileSystemHelpers.WriteStderr(this, "tar: Use --wildcards to enable pattern matching, or --no-wildcards to suppress this warning");
        }

        var filter = new TarMemberFilter(names, excludePatterns);
        if (plan.Mode == OptCreate)
        {
            new TarCreate(this).Write(stdio ? null : archiveFile, sources, gzipFilter, plan.Verbose, filter);
            return;
        }
        var archive = new TarArchive(this, archiveFile, stdio, gzipFilter, _stdin);
        if (plan.Mode != OptExtract)
        {
            archive.ReadMembers(filter, copyData: false, ListMember);
            return;
        }
        var extract = new TarExtract(this, !string.IsNullOrEmpty(changeDir) ? changeDir : SessionDirectory.StartOf(SessionState))
        {
            Verbose = plan.Verbose,
            StripComponents = plan.StripComponents,
            ToStdout = plan.ToStdout,
            KeepOldFiles = plan.Keep,
            Touch = plan.Parsed.Has(OptNoOp + ":touch"),
            SamePermissions = plan.Parsed.Has(OptNoOp + ":preserve-permissions"),
        };
        archive.ReadMembers(filter, copyData: true, extract.Member);
    }

    private void ListMember(TarEntry entry)
    {
        string name = entry.Name;
        if (entry.EntryType == TarEntryType.Directory)
        {
            name = name.TrimEnd('/') + "/";
        }
        string leaf = Path.GetFileName(name.TrimEnd('/'));
        var obj = new PSObject();
        obj.TypeNames.Insert(0, "PsBash.TarListOutput");
        obj.Properties.Add(new PSNoteProperty("BashText", name));
        obj.Properties.Add(new PSNoteProperty("Name", leaf));
        WriteObject(obj);
    }

    /// <summary>
    /// Reads a <c>-T</c> / <c>-X</c> list file (<c>-</c> = the pipeline). A missing file is GNU's pair of lines and exit 2:
    /// <c>tar: F: Cannot stat: ...</c> for <c>-T</c>, <c>tar: F: No such file or directory</c> for <c>-X</c>, then
    /// <c>tar: Error is not recoverable: exiting now</c>.
    /// </summary>
    private bool TryReadListFile(string file, bool forExclude, out string[] lines)
    {
        lines = Array.Empty<string>();
        string text;
        if (file == "-")
        {
            text = BashRuntime.RecordStreamText(_stdin.Cast<object>());
        }
        else
        {
            var abs = FileSystemHelpers.ProviderPath(this, file);
            if (!File.Exists(abs))
            {
                FileSystemHelpers.WriteBashError(this, forExclude
                    ? $"tar: {file}: No such file or directory"
                    : $"tar: {file}: Cannot stat: No such file or directory");
                FileSystemHelpers.WriteStderr(this, TarArchive.NotRecoverableLine);
                FileSystemHelpers.SetLastExitCode(this, 2);
                return false;
            }
            text = BashFileSystem.ReadAllTextRaw(abs);
        }
        lines = TarMemberFilter.ReadListLines(text);
        return true;
    }
}
