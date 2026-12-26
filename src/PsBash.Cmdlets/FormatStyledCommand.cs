using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Styles a pipeline of objects with a CSS stylesheet (the Strata cascade) and writes them as text lines: a table, a
/// property list, or — for text records — the lines themselves. The engine is <see cref="StyledRenderer"/>; this cmdlet
/// reads the parameters, picks the sheet, decides colour and width, and reports errors.
/// </summary>
/// <remarks>
/// <para>Selectors match a row by its kind chain (each type name with the namespace stripped: <c>Process</c>,
/// <c>Component</c>, <c>Object</c>) and by the class labels in its <c>-ClassProperty</c> property (a string of
/// space-separated names, or a sequence). Cells also carry structural classes: <c>header</c>, <c>cell</c>,
/// <c>primary</c> (the first column), <c>num</c> (a numeric column), <c>property-name</c> / <c>property-value</c>.</para>
/// <para>Output is one string per line. Colour follows the terminal: on when the output is a terminal, off into a
/// pipe or a file, with <c>NO_COLOR</c>, <c>FORCE_COLOR</c>, <c>TERM=dumb</c> and <c>-Color</c> as overrides
/// (<see cref="StyledColor.Enabled"/>). Every data string is sanitized: control characters print as <c>?</c>.</para>
/// <example><code>Get-Process | Format-Styled procs.pcss -Property Name,CPU</code></example>
/// </remarks>
[Cmdlet(VerbsCommon.Format, "Styled")]
[OutputType(typeof(string))]
public sealed class FormatStyledCommand : BashCmdlet
{
    /// <summary>
    /// The stylesheet: inline CSS (any value containing <c>{</c> or a newline), a path to a <c>.pcss</c>/<c>.css</c> file
    /// (relative to the current location), or the name of a built-in / user stylesheet (<c>ls</c>, <c>ps</c>, <c>git</c>,
    /// …). Omitted → the sheet for the kind of object (<see cref="StyledStyles.AutoStyleForKind"/>), else <c>default</c>.
    /// </summary>
    [Parameter(Position = 0)]
    [Alias("Style", "Stylesheet")]
    public string? Css { get; set; }

    /// <summary>The objects to style.</summary>
    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    /// <summary>The columns, in order. A bash word <c>Name,CPU</c> is split on commas. Omitted → the kind's curated view,
    /// its <c>DefaultDisplayPropertySet</c>, or the union of the objects' properties.</summary>
    [Parameter]
    public string[]? Property { get; set; }

    /// <summary>The property whose value supplies class labels. Default <c>class</c>.</summary>
    [Parameter]
    public string ClassProperty { get; set; } = "class";

    /// <summary>A property list per object (Format-List style).</summary>
    [Parameter]
    public SwitchParameter List { get; set; }

    /// <summary>A table, even for one object (Format-Table style).</summary>
    [Parameter]
    public SwitchParameter Table { get; set; }

    /// <summary><c>auto</c> (default: colour when the output is a terminal), <c>always</c> or <c>never</c>.</summary>
    [Parameter]
    [ValidateSet("auto", "always", "never", IgnoreCase = true)]
    public string? Color { get; set; }

    /// <summary>The width a table must fit. Default: the terminal's width; with no terminal, <c>$COLUMNS</c> when set,
    /// else no limit (nothing is cut).</summary>
    [Parameter]
    [ValidateRange(10, 100000)]
    public int Width { get; set; }

    private StyledRenderer? _renderer;
    private bool _failed;

    /// <inheritdoc/>
    protected override void BeginProcessing()
    {
        base.BeginProcessing();
        try
        {
            _renderer = CreateRenderer(this, Css, Property, ClassProperty,
                List.IsPresent ? StyledLayout.List : Table.IsPresent ? StyledLayout.Table : StyledLayout.Auto,
                Color, MyInvocation.BoundParameters.ContainsKey(nameof(Width)) ? Width : null, WriteObject,
                problem => FileSystemHelpers.WriteStderr(this, $"Format-Styled: warning: {problem}"));
        }
        catch (StyledSheetException ex)
        {
            Fail(ex.Message);
        }
    }

    /// <inheritdoc/>
    protected override void ProcessRecord()
    {
        if (_failed || _renderer is null)
        {
            return;
        }

        try
        {
            _renderer.Add(InputObject);
        }
        catch (StyledSheetException ex)
        {
            Fail(ex.Message);
        }
    }

    /// <inheritdoc/>
    protected override void EndProcessing()
    {
        if (_failed || _renderer is null)
        {
            return;
        }

        try
        {
            _renderer.Complete();
            FileSystemHelpers.SetLastExitCode(this, 0);
        }
        catch (StyledSheetException ex)
        {
            Fail(ex.Message);
        }
    }

    private void Fail(string message)
    {
        _failed = true;
        FileSystemHelpers.WriteBashError(this, $"Format-Styled: {message}");
    }

    /// <summary>
    /// A renderer for <paramref name="cmdlet"/>'s output: the user's sheet resolved (a path against the current
    /// location), colour and depth from the terminal and the environment, the width from the terminal or
    /// <c>$COLUMNS</c>. Throws <see cref="StyledSheetException"/> for a sheet that cannot be read; a sheet that reads but
    /// has problems renders without them and tells <paramref name="warn"/> each one.
    /// </summary>
    internal static StyledRenderer CreateRenderer(PSCmdlet cmdlet, string? css, string[]? property, string classProperty,
        StyledLayout layout, string? color, int? width, Action<string> emit, Action<string>? warn = null)
    {
        static string? Env(string name) => BashVariableStore.GetExported(name);
        bool tty = StyledColor.StdoutIsTerminal(cmdlet);
        string? userCss = string.IsNullOrEmpty(css) ? null : ResolveCss(cmdlet, css!);
        var options = new StyledRenderOptions
        {
            UserCss = userCss,
            UserCssLabel = css,
            Property = property,
            ClassProperty = string.IsNullOrEmpty(classProperty) ? "class" : classProperty,
            Layout = layout,
            Width = width ?? DefaultWidth(cmdlet, tty, Env),
            Color = StyledColor.Enabled(color, tty, Env),
            Depth = StyledColor.Depth(Env),
        };
        return new StyledRenderer(options, emit, warn);
    }

    /// <summary>The terminal's width when the output is one; otherwise <c>$COLUMNS</c> when set; otherwise no limit.</summary>
    private static int? DefaultWidth(PSCmdlet cmdlet, bool tty, Func<string, string?> env)
    {
        if (int.TryParse(env("COLUMNS"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var columns) && columns > 0)
        {
            return columns;
        }

        if (!tty)
        {
            return null;
        }

        try
        {
            var w = cmdlet.Host?.UI?.RawUI?.WindowSize.Width ?? 0;
            if (w > 0) return w;
        }
        catch
        {
            // A host without a console (the SDK runspace) throws: fall through.
        }

        try
        {
            return Console.WindowWidth > 0 ? Console.WindowWidth : 80;
        }
        catch
        {
            return 80;
        }
    }

    /// <summary>
    /// The stylesheet argument as CSS text: inline CSS as-is; an existing file (resolved against the CURRENT LOCATION,
    /// not the process directory) read; otherwise a built-in / user sheet by name. A value that looks like a path
    /// (<c>/</c>, <c>\</c>, or a <c>.pcss</c>/<c>.css</c> suffix) and does not exist is "No such file or directory".
    /// </summary>
    internal static string ResolveCss(PSCmdlet cmdlet, string value)
    {
        if (value.Contains('{') || value.Contains('\n'))
        {
            return value;
        }

        string? resolved = null;
        try
        {
            resolved = ProviderPaths.Unresolved(cmdlet.SessionState, BashRuntime.MapPath(value));
        }
        catch (Exception ex) when (ex is System.Management.Automation.DriveNotFoundException or ProviderNotFoundException or ItemNotFoundException
                                       or NotSupportedException or ArgumentException or PSInvalidOperationException)
        {
            // Not a provider path: a sheet name.
        }

        if (resolved is not null && File.Exists(resolved))
        {
            try
            {
                return BashFileSystem.ReadAllTextRaw(resolved);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new StyledSheetException($"{value}: {ex.Message}", ex);
            }
        }

        bool looksLikePath = value.Contains('/') || value.Contains('\\')
                             || value.EndsWith(".pcss", StringComparison.OrdinalIgnoreCase)
                             || value.EndsWith(".css", StringComparison.OrdinalIgnoreCase);
        if (looksLikePath)
        {
            throw new StyledSheetException($"{value}: No such file or directory");
        }

        try
        {
            return StyledStyles.Resolve(value);
        }
        catch (ItemNotFoundException ex)
        {
            throw new StyledSheetException(ex.Message, ex);
        }
    }


    // ── property readers (null / type-mismatch safe) ──────────────────────────────────────────
    private static string PropStr(PSObject row, string name)
    {
        try { return row.Properties[name]?.Value?.ToString() ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static long PropLong(PSObject row, string name)
    {
        try
        {
            var v = row.Properties[name]?.Value;
            return v is null ? 0L : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch { return 0L; }
    }

    private static bool PropBool(PSObject row, string name)
    {
        try { return row.Properties[name]?.Value is bool b && b; }
        catch { return false; }
    }

    private static DateTime PropDate(PSObject row, string name)
    {
        try { return row.Properties[name]?.Value is DateTime d ? d : DateTime.MinValue; }
        catch { return DateTime.MinValue; }
    }

    // ── row projectors (pure; unit-tested) ────────────────────────────────────────────────────

    /// <summary>Build the fs-view row for a live <see cref="FileSystemInfo"/> (Get-ChildItem path).</summary>
    internal static PSObject BuildFsRow(FileSystemInfo info, long max)
    {
        bool isDir = info is DirectoryInfo;
        bool isLink = (info.Attributes & FileAttributes.ReparsePoint) != 0;
        bool hidden = (info.Attributes & FileAttributes.Hidden) != 0;
        long size = 0;
        if (info is FileInfo fi) { try { size = fi.Length; } catch { size = 0; } }
        return BuildFsRow(info.Name, isDir, isLink, size, info.LastWriteTime, hidden, max);
    }

    /// <summary>Project a ps-bash <c>LsEntry</c>/<c>StatEntry</c> PSObject into the fs view via its typed properties.</summary>
    internal static PSObject ProjectFsLike(PSObject row, long max)
        => BuildFsRow(PropStr(row, "Name"), PropBool(row, "IsDirectory"), PropBool(row, "IsSymlink"),
            PropLong(row, "SizeBytes"), PropDate(row, "LastModified"), hidden: false, max);

    /// <summary>Project a ps-bash <c>FindEntry</c> into the fs view keyed on the match <c>Path</c>.</summary>
    internal static PSObject ProjectFindEntry(PSObject row, long max)
        => BuildFsRow(PropStr(row, "Path"), PropBool(row, "IsDirectory"), isLink: false,
            PropLong(row, "SizeBytes"), PropDate(row, "LastModified"), hidden: false, max);

    /// <summary>Project a ps-bash <c>DuEntry</c> into a right-aligned human size + path row (the <c>total</c> line gets a class).</summary>
    internal static PSObject ProjectDuEntry(PSObject row)
    {
        bool isTotal = PropBool(row, "IsTotal");
        var o = new PSObject();
        o.TypeNames.Insert(0, "DuEntry");
        o.Properties.Add(new PSNoteProperty("Size", $"{PropStr(row, "SizeHuman"),8}"));
        o.Properties.Add(new PSNoteProperty("Path", PropStr(row, "Path")));
        o.Properties.Add(new PSNoteProperty("class", isTotal ? "total" : string.Empty));
        return o;
    }

    /// <summary>Project a ps-bash <c>PsEntry</c> into the compact process view; <c>busy</c> class when CPU &gt; 50 so the ps sheet can highlight it.</summary>
    internal static PSObject ProjectPsEntry(PSObject row)
    {
        var cpu = PropStr(row, "CPU");
        bool busy = double.TryParse(cpu, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var c) && c > 50;
        var o = new PSObject();
        // Kind "Process" so the ps stylesheet (which targets `Process`) colours these rows.
        o.TypeNames.Insert(0, "Process");
        o.Properties.Add(new PSNoteProperty("PID", PropStr(row, "PID")));
        o.Properties.Add(new PSNoteProperty("User", PropStr(row, "User")));
        o.Properties.Add(new PSNoteProperty("%CPU", cpu));
        o.Properties.Add(new PSNoteProperty("MemMB", PropStr(row, "MemoryMB")));
        o.Properties.Add(new PSNoteProperty("Command", PropStr(row, "Command")));
        o.Properties.Add(new PSNoteProperty("class", busy ? "busy" : string.Empty));
        return o;
    }

    /// <summary>
    /// Build one fs-view row from primitives: <c>Name</c> (type tag + name, dirs keep a trailing
    /// <c>/</c>), <c>Size</c> (human size + a log-scaled ▃▁ meter — filled thickness keyed to the byte
    /// range, dim baseline for the empty track — or <c>—</c> for a dir), and
    /// <c>Modified</c> (relative time), plus the file-type <c>class</c> the fs sheet colours by.
    /// Shared by the FileSystemInfo, LsEntry/StatEntry, and FindEntry paths.
    /// </summary>
    internal static PSObject BuildFsRow(string name, bool isDir, bool isLink, long sizeBytes, DateTime modified, bool hidden, long max)
    {
        var (tag, cls) = ClassifyFsByExt(isDir, isLink, GetExtension(name));
        // `hidden` is appended LAST so the fs sheet's `.hidden` rule wins over the type colour.
        var classList = hidden ? cls + " hidden" : cls;

        // A fixed-width lowercase type tag (colour conveys the same bucket via the fs sheet) is the
        // terminal-oriented replacement for the old type emoji: meaningful, ASCII, and calm.
        string display = isDir ? $"{tag}  {name}/" : $"{tag}  {name}";
        string sizeCell = isDir ? $"{"—",6}" : $"{HumanSize(sizeBytes),6}  {SizeBar(sizeBytes, max)}";

        var o = new PSObject();
        o.TypeNames.Insert(0, isDir ? "DirectoryInfo" : "FileInfo");
        o.Properties.Add(new PSNoteProperty("Name", display));
        o.Properties.Add(new PSNoteProperty("Size", sizeCell));
        o.Properties.Add(new PSNoteProperty("Modified", HumanTime(modified)));
        o.Properties.Add(new PSNoteProperty("class", classList));
        return o;
    }

    /// <summary>Lowercase extension without the dot, or empty; tolerant of a full path or bare name.</summary>
    private static string GetExtension(string name)
    {
        var ext = Path.GetExtension(name);
        return string.IsNullOrEmpty(ext) ? string.Empty : ext.TrimStart('.').ToLowerInvariant();
    }

    /// <summary>Classify a live <see cref="FileSystemInfo"/> into a (display tag, fs-sheet class) pair.</summary>
    internal static (string Tag, string Class) ClassifyFs(FileSystemInfo info)
        => ClassifyFsByExt(info is DirectoryInfo, (info.Attributes & FileAttributes.ReparsePoint) != 0,
            info.Extension.TrimStart('.').ToLowerInvariant());

    /// <summary>
    /// Classify a filesystem entry into a (display tag, fs-sheet class) pair from primitives.
    /// The tag is a fixed-width lowercase ASCII mnemonic (<c>dir</c> / <c>src</c> / <c>img</c> …) —
    /// a terminal-oriented, colour-reinforced marker in place of a type emoji.
    /// </summary>
    internal static (string Tag, string Class) ClassifyFsByExt(bool isDir, bool isLink, string extension)
    {
        if (isDir)
        {
            return ("dir", "dir");
        }

        if (isLink)
        {
            return ("lnk", "symlink");
        }

        var ext = extension.TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "png" or "jpg" or "jpeg" or "gif" or "bmp" or "svg" or "webp" or "ico" or "tif" or "tiff" or "heic" or "avif"
                => ("img", "image"),
            "mp4" or "mkv" or "mov" or "avi" or "webm" or "wmv" or "flv" or "m4v" or "mpg" or "mpeg"
                => ("vid", "video"),
            "mp3" or "wav" or "flac" or "ogg" or "m4a" or "aac" or "wma" or "opus"
                => ("aud", "audio"),
            "zip" or "tar" or "gz" or "tgz" or "bz2" or "bz" or "xz" or "7z" or "rar" or "zst" or "lz" or "lzma"
                => ("arc", "archive"),
            "exe" or "dll" or "msi" or "com" or "sys" or "so" or "dylib"
                => ("exe", "app"),
            "sh" or "bash" or "zsh" or "ps1" or "psm1" or "cmd" or "bat"
                => ("scr", "script"),
            "cs" or "c" or "cpp" or "cc" or "h" or "hpp" or "js" or "mjs" or "cjs" or "ts" or "tsx" or "jsx"
                or "py" or "rb" or "go" or "rs" or "java" or "kt" or "swift" or "php" or "scala" or "lua"
                or "pl" or "r" or "dart" or "vue" or "svelte"
                => ("src", "code"),
            "pdf" or "doc" or "docx" or "odt" or "rtf" or "ppt" or "pptx" or "xls" or "xlsx" or "ods" or "csv" or "tsv" or "md"
                => ("doc", "doc"),
            "json" or "yaml" or "yml" or "xml" or "toml" or "ini" or "cfg" or "conf" or "sql" or "db" or "sqlite" or "parquet"
                => ("dat", "data"),
            _ => ("txt", "text"),
        };
    }

    /// <summary>
    /// Bucket a byte count into its binary-unit exponent (0=B, 1=K, 2=M, 3=G, 4=T, 5=P, capped at
    /// P) and the value scaled into that unit. The single source of the 1024-power bucketing that
    /// both <see cref="HumanSize"/> and <see cref="SizeExponent"/> consume, so they can never drift.
    /// Cap is keyed to <see cref="FilledByExponent"/> so <see cref="SizeExponent"/> stays a valid
    /// index into it.
    /// </summary>
    private static (int Exp, double Scaled) SizeBucket(long bytes)
    {
        double value = bytes;
        int exp = 0;
        while (value >= 1024 && exp < FilledByExponent.Length - 1)
        {
            value /= 1024;
            exp++;
        }

        return (exp, value);
    }

    /// <summary>Human-readable byte size: <c>0B</c>, <c>820B</c>, <c>1.4K</c>, <c>340M</c>, <c>2.1G</c> (binary units).</summary>
    internal static string HumanSize(long bytes)
    {
        var (exp, value) = SizeBucket(bytes);
        if (exp == 0)
        {
            return bytes + "B";
        }

        string[] units = { "K", "M", "G", "T", "P" };
        var num = value < 10
            ? value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        return num + units[exp - 1];
    }

    /// <summary>
    /// The filled bar glyph per binary-unit exponent (0=B … 5=P): a rising lower-block whose
    /// height (visual "thickness") grows with the size's magnitude, so a GB file's bar reads as
    /// heavier than a KB file's at a glance — the range is legible from the glyph weight alone.
    /// </summary>
    private static readonly char[] FilledByExponent = { '▃', '▄', '▅', '▆', '▇', '█' };

    /// <summary>The empty-track glyph: a thin dim baseline sliver, far lighter than any filled glyph so the filled/empty split reads as high vs low intensity (not the old ▰/▱ near-tie).</summary>
    private const char EmptyGlyph = '▁';

    /// <summary>Binary-unit exponent of a byte count: 0=B, 1=K, 2=M, 3=G, 4=T, 5=P — the same bucketing <see cref="HumanSize"/> uses.</summary>
    internal static int SizeExponent(long bytes) => SizeBucket(bytes).Exp;

    /// <summary>
    /// A fixed-width unicode meter, log-scaled to <paramref name="max"/>. The empty track is a dim
    /// baseline sliver (<c>▁</c>); the filled run uses a rising lower-block whose thickness is keyed
    /// to <paramref name="bytes"/>' magnitude (B/K/M/G/T/P), so both the fill fraction AND the byte
    /// range are visible in one compact, monochrome mark.
    /// </summary>
    internal static string SizeBar(long bytes, long max, int width = 6)
    {
        char fill = FilledByExponent[SizeExponent(Math.Max(bytes, 0))];
        if (bytes <= 0 || max <= 0)
        {
            return new string(EmptyGlyph, width);
        }

        double frac = Math.Log(bytes + 1) / Math.Log(max + 1);
        int filled = Math.Clamp((int)Math.Round(frac * width), 0, width);
        return new string(fill, filled) + new string(EmptyGlyph, width - filled);
    }

    /// <summary>Relative modified time: <c>just now</c>, <c>5m ago</c>, <c>3h ago</c>, <c>2d ago</c>, then <c>MMM d</c> / <c>MMM d yyyy</c>.</summary>
    internal static string HumanTime(DateTime when) => HumanTime(when, DateTime.Now);

    /// <summary><see cref="HumanTime(DateTime)"/> as of <paramref name="now"/> (tests pass a fixed one).</summary>
    internal static string HumanTime(DateTime when, DateTime now)
    {
        var delta = now - when;
        if (delta.TotalSeconds < 0)
        {
            // Future timestamp (clock skew / freshly touched): show the absolute date, no "ago".
            return when.Year == now.Year
                ? when.ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture)
                : when.ToString("MMM d yyyy", System.Globalization.CultureInfo.InvariantCulture);
        }
        if (delta.TotalMinutes < 1)
        {
            return "just now";
        }
        if (delta.TotalMinutes < 60)
        {
            return $"{(int)delta.TotalMinutes}m ago";
        }
        if (delta.TotalHours < 24)
        {
            return $"{(int)delta.TotalHours}h ago";
        }
        if (delta.TotalDays < 7)
        {
            return $"{(int)delta.TotalDays}d ago";
        }
        return when.Year == now.Year
            ? when.ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture)
            : when.ToString("MMM d yyyy", System.Globalization.CultureInfo.InvariantCulture);
    }
}
