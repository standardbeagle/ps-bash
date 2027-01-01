using System.Globalization;
using System.Management.Automation;
using static PsBash.Cmdlets.LsEntry;

namespace PsBash.Cmdlets;

internal enum LsFormat { OnePerLine, Long, Vertical, Across, Commas }

/// <summary>Which timestamp <c>-l</c> shows and <c>-t</c> sorts by (<c>-u</c>, <c>-c</c>, <c>--time=WORD</c>).</summary>
internal enum LsTimeType { Modify, Access, Change, Birth }

internal enum LsSort { Name, Time, Size, Extension, None }

/// <summary>The mark after a name: none, <c>/</c> on directories (<c>-p</c>), or GNU's set (<c>-F</c>).</summary>
internal enum LsIndicator { None, Slash, Classify }

/// <summary>What the options of one <c>ls</c> say about its listing, resolved ("last option wins" already applied).</summary>
internal sealed class LsOptions
{
    public LsFormat Format = LsFormat.OnePerLine;
    public LsSort Sort = LsSort.Name;
    public LsTimeType TimeType = LsTimeType.Modify;
    public LsTimeStyle TimeStyle = LsTimeStyle.Locale;
    public LsIndicator Indicator = LsIndicator.None;
    public bool Reverse, GroupDirectoriesFirst, Recursive, NoIndex, Color;
    /// <summary><c>-a</c>: also "." and "..". It implies <see cref="ShowHidden"/>, which <c>-A</c> sets alone.</summary>
    public bool ShowAll, ShowHidden;
    public bool HumanSizes, NumericIds, ShowInode, ShowBlocks;
    public bool ShowOwner = true, ShowGroup = true;
    /// <summary>The width of a row and of a tab; read only where <see cref="Columnar"/>.</summary>
    public long LineLength = 80;
    public int TabSize = 8;
    /// <summary><c>-I</c> / <c>--ignore</c> / <c>-B</c>: hide entries in every listing mode.</summary>
    public readonly List<string> IgnorePatterns = new();
    /// <summary><c>--hide</c>: only when neither <c>-a</c> nor <c>-A</c> is in effect.</summary>
    public readonly List<string> HidePatterns = new();

    public bool Columnar => Format is LsFormat.Vertical or LsFormat.Across or LsFormat.Commas;
}

/// <summary>
/// The output of one <c>ls</c>, in GNU's layout: the non-directory operands (and <c>-d</c> operands) first as one
/// block, then every directory operand as its own section. A section gets a "dir:" header when more than one operand
/// was given or <c>-R</c> is on, sections are separated by a blank line, and <c>-l</c> / <c>-s</c> sections start
/// with a "total N" line. The cmdlet resolves operands into it, then calls <see cref="Write"/>.
/// </summary>
internal sealed class LsListing
{
    private readonly PSCmdlet _cmdlet;
    private readonly LsOptions _options;
    private readonly bool _headers;
    private readonly List<PSObject> _entries = new();
    private readonly List<(string Path, string Display, DateTime Mtime)> _directories = new();
    private readonly IComparer<string> _nameOrder = BashLocale.NameOrder();
    private bool _anyBlockWritten;

    public LsListing(PSCmdlet cmdlet, LsOptions options, int operandCount)
    {
        _cmdlet = cmdlet;
        _options = options;
        _headers = options.Recursive || operandCount > 1;
    }

    /// <summary>A directory could not be opened; the message is written.</summary>
    public bool HadError { get; private set; }

    public void AddEntry(PSObject entry) => _entries.Add(entry);

    public void AddDirectory(string path, string display) => _directories.Add((path, display, DirectoryTime(path)));

    /// <summary>The time a directory OPERAND is ordered by (-t among several operands) follows -u / -c / --time too.</summary>
    private DateTime DirectoryTime(string path) => _options.TimeType switch
    {
        LsTimeType.Access => Directory.GetLastAccessTime(path),
        LsTimeType.Birth => Directory.GetCreationTime(path),
        LsTimeType.Change => SafeChangeTime(path),
        _ => Directory.GetLastWriteTime(path),
    };

    public void Write()
    {
        if (_entries.Count > 0)
        {
            EmitBlock(null, Sort(_entries), withTotal: false);
        }

        IEnumerable<(string Path, string Display, DateTime Mtime)> orderedDirs;
        if (_options.Sort == LsSort.None)
        {
            orderedDirs = _options.Reverse ? Enumerable.Reverse(_directories) : _directories;
        }
        else if (_options.Sort == LsSort.Extension)
        {
            orderedDirs = _directories.OrderBy(t => ExtensionOf(t.Display), _nameOrder)
                .ThenBy(t => t.Display, _nameOrder);
            if (_options.Reverse) orderedDirs = orderedDirs.Reverse();
        }
        else if (_options.Sort == LsSort.Size)
        {
            orderedDirs = _directories.OrderBy(t => t.Display, _nameOrder);
            if (_options.Reverse) orderedDirs = orderedDirs.Reverse();
        }
        else if (_options.Sort == LsSort.Time)
        {
            orderedDirs = _directories.OrderByDescending(t => t.Mtime)
                .ThenBy(t => t.Display, _nameOrder);
            if (_options.Reverse) orderedDirs = orderedDirs.Reverse();
        }
        else
        {
            var byName = _directories.OrderBy(t => t.Display, _nameOrder);
            orderedDirs = _options.Reverse ? byName.Reverse() : byName;
        }

        foreach (var d in orderedDirs)
        {
            ListDirectory(d.Path, d.Display);
        }
    }

    /// <summary>The entry property with the time <c>-l</c> shows and <c>-t</c> sorts by.</summary>
    private string TimeProperty => _options.TimeType switch
    {
        LsTimeType.Access => "AccessTime",
        LsTimeType.Change => "ChangeTime",
        LsTimeType.Birth => "BirthTime",
        _ => "LastModified",
    };

    // Windows: each directory's change times in one listing, not an open per entry.
    private readonly WindowsDirCache? _dirListings = OperatingSystem.IsWindows() ? new WindowsDirCache() : null;

    /// <summary>The change time is not part of .NET's FileSystemInfo: read it (stat) only when it is displayed or sorted on.</summary>
    private void PrepareTimes(List<PSObject> entries)
    {
        if (_options.TimeType != LsTimeType.Change) return;
        foreach (var e in entries)
        {
            if (e.Properties["ChangeTime"] is not null) continue;
            var full = GetString(e, "FullPath");
            if (full.Length == 0) continue;
            DateTime ctime;
            if (_dirListings?.Lookup(full) is { ChangeTime: var listed } && listed != default)
                ctime = listed.ToLocalTime();
            else
            {
                FileSystemInfo fsi = GetBool(e, "IsDirectory") ? new DirectoryInfo(StatPath(e)) : new FileInfo(full);
                try { ctime = FindStat.Read(fsi, fsi, following: false).Ctime; }
                catch { ctime = GetDate(e, "LastModified"); }
            }
            e.Properties.Add(new PSNoteProperty("ChangeTime", ctime));
        }
    }

    /// <summary>
    /// The listing order: case-insensitive by name with directories and files interleaved unless an option says
    /// otherwise; <c>-S</c> by size, <c>-t</c> by time (ties by name); <c>-r</c> reverses.
    /// </summary>
    private List<PSObject> Sort(List<PSObject> entries)
    {
        PrepareTimes(entries);
        IEnumerable<PSObject> sorted;
        if (_options.Sort == LsSort.None)
        {
            // -U / --sort=none: directory order, as enumerated.
            sorted = _options.Reverse ? Enumerable.Reverse(entries) : entries;
        }
        else if (_options.Sort == LsSort.Size)
        {
            sorted = entries.OrderByDescending(e => GetLong(e, "SizeBytes"))
                .ThenBy(e => GetDisplayName(e), _nameOrder);
            if (_options.Reverse) sorted = sorted.Reverse();
        }
        else if (_options.Sort == LsSort.Time)
        {
            sorted = entries.OrderByDescending(e => GetDate(e, TimeProperty))
                .ThenBy(e => GetDisplayName(e), _nameOrder);
            if (_options.Reverse) sorted = sorted.Reverse();
        }
        else if (_options.Sort == LsSort.Extension)
        {
            // -X / --sort=extension: by the text from the last '.' ("" when none), then by name.
            sorted = entries.OrderBy(e => ExtensionOf(GetDisplayName(e)), _nameOrder)
                .ThenBy(e => GetDisplayName(e), _nameOrder);
            if (_options.Reverse) sorted = sorted.Reverse();
        }
        else
        {
            var byName = entries.OrderBy(e => GetDisplayName(e), _nameOrder);
            sorted = _options.Reverse ? byName.Reverse() : byName;
        }

        // --group-directories-first: stable re-order so directories precede files
        // (LINQ OrderBy is stable, preserving the within-group sort above).
        if (_options.GroupDirectoriesFirst)
        {
            sorted = sorted.OrderByDescending(e => GetBool(e, "IsDirectory"));
        }
        return sorted.ToList();
    }

    private static string ExtensionOf(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot < 0 ? string.Empty : name.Substring(dot);
    }

    private const string Reset = "[0m";
    private const string Bold = "[1m";
    private const string Blue = "[34m";
    private const string Cyan = "[36m";
    private const string Green = "[32m";

    private string Coloured(PSObject entry, string name)
    {
        if (!_options.Color) return name;
        if (GetBool(entry, "IsSymlink")) return $"{Cyan}{name}{Reset}";
        if (GetBool(entry, "IsDirectory")) return $"{Blue}{Bold}{name}{Reset}";
        return IsExecutable(entry) ? $"{Green}{name}{Reset}" : name;
    }

    /// <summary>One block of already-sorted entries: optional header, optional "total N", the entries.</summary>
    private void EmitBlock(string? header, List<PSObject> sorted, bool withTotal)
    {
        bool longMode = _options.Format == LsFormat.Long;
        if (_anyBlockWritten) _cmdlet.WriteObject(BashRuntime.TextRecord(string.Empty, false));
        _anyBlockWritten = true;
        if (header is not null) _cmdlet.WriteObject(BashRuntime.TextRecord(header + ":", false));

        var blocks = _options.ShowBlocks || (withTotal && longMode)
            ? sorted.Select(BlocksK).ToList()
            : null;
        if (withTotal && (longMode || _options.ShowBlocks) && blocks is not null)
        {
            long sumK = 0;
            foreach (var b in blocks) sumK += b;
            string totalText = _options.HumanSizes
                ? FormatBashSize(sumK * 1024)
                : sumK.ToString(CultureInfo.InvariantCulture);
            _cmdlet.WriteObject(BashRuntime.TextRecord("total " + totalText, false));
        }

        // `-l` columns are aligned to the widest entry of THIS block (LsLongFormat), so they are laid
        // out once for the whole block before the per-entry prefix/indicator work below.
        string[]? longLines = null;
        if (longMode)
        {
            var rows = new List<LsLongRow>(sorted.Count);
            var now = DateTime.Now;
            foreach (var e in sorted) rows.Add(LongRow(e, _options.HumanSizes, _options.NumericIds, TimeProperty, _options.TimeStyle, now));
            longLines = LsLongFormat.Align(rows, _options.ShowOwner, _options.ShowGroup);
        }

        string[]? inodes = _options.ShowInode ? sorted.Select(InodeText).ToArray() : null;
        string[]? blockText = _options.ShowBlocks && blocks is not null
            ? blocks.Select(b => _options.HumanSizes
                ? FormatBashSize(b * 1024)
                : b.ToString(CultureInfo.InvariantCulture)).ToArray()
            : null;
        int inodeWidth = inodes is null ? 0 : inodes.Max(s => s.Length);
        int blockWidth = blockText is null ? 0 : blockText.Max(s => s.Length);

        var cells = _options.Columnar ? new List<LsCell>(sorted.Count) : null;

        for (int idx = 0; idx < sorted.Count; idx++)
        {
            var entry = sorted[idx];
            bool isDir = GetBool(entry, "IsDirectory");
            bool isSymlink = GetBool(entry, "IsSymlink");

            string indicator = string.Empty;
            if (isSymlink)
            {
                // `ls -F` marks the link; `ls -lF` shows its target and marks that. -p marks neither.
                if (_options.Indicator == LsIndicator.Classify) indicator = longMode ? TargetIndicator(entry) : "@";
            }
            else if (_options.Indicator == LsIndicator.Classify)
            {
                if (isDir)
                {
                    indicator = "/";
                }
                else if (IsExecutable(entry))
                {
                    indicator = "*";
                }
            }
            else if (_options.Indicator == LsIndicator.Slash)
            {
                if (isDir)
                {
                    indicator = "/";
                }
            }

            string prefix = string.Empty;
            // -m prints the inode / block columns unpadded (GNU: width 0 under with_commas).
            int padInode = _options.Format == LsFormat.Commas ? 0 : inodeWidth;
            int padBlock = _options.Format == LsFormat.Commas ? 0 : blockWidth;
            if (inodes is not null) prefix += inodes[idx].PadLeft(padInode) + " ";
            if (blockText is not null) prefix += blockText[idx].PadLeft(padBlock) + " ";

            if (_options.Columnar)
            {
                string rawName = GetDisplayName(entry);
                string shown = Coloured(entry, rawName);
                cells!.Add(new LsCell(prefix + shown + indicator,
                    TextWidth.Of(prefix) + TextWidth.Of(rawName) + indicator.Length));
                continue;
            }

            string bashText;
            if (longMode)
            {
                bashText = prefix + longLines![idx] + indicator + "\n";
            }
            else
            {
                bashText = $"{prefix}{Coloured(entry, GetDisplayName(entry))}{indicator}\n";
            }

            // Match the psm1 Set-BashDisplayProperty normalization (strip one
            // trailing \n) and write the typed object through.
            var prop = entry.Properties["BashText"];
            if (prop != null)
            {
                prop.Value = BashRuntime.NormalizeBashText(bashText);
            }
            else
            {
                entry.Properties.Add(new PSNoteProperty(
                    "BashText", BashRuntime.NormalizeBashText(bashText)));
            }
            _cmdlet.WriteObject(entry);
        }

        if (cells is not null)
        {
            // Multi-column rows hold several entries each, so they are plain text records (the LsEntry
            // objects of the one-per-line and -l views cannot carry a shared line).
            var rowsText = _options.Format == LsFormat.Commas
                ? LsColumns.RenderCommas(cells, _options.LineLength)
                : LsColumns.Render(cells, _options.LineLength, _options.Format == LsFormat.Across, _options.TabSize);
            foreach (var row in rowsText) _cmdlet.WriteObject(BashRuntime.TextRecord(row, false));
        }
    }

    /// <summary>One directory section, then (with <c>-R</c>) each subdirectory in listing order, depth first.</summary>
    private void ListDirectory(string path, string display)
    {
        var entries = new List<PSObject>();
        try
        {
            var dirInfo = new DirectoryInfo(path);
            if (_options.ShowAll)
            {
                // -I applies to "." and ".." too (GNU runs every readdir name through file_ignored).
                if (!_options.IgnorePatterns.Exists(p => LsGlob.Match(p, ".")))
                    entries.Add(DotEntry(dirInfo, "."));
                if (!_options.IgnorePatterns.Exists(p => LsGlob.Match(p, "..")))
                    entries.Add(DotEntry(ParentOf(dirInfo), ".."));
            }
            foreach (var fsi in dirInfo.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                if (!_options.ShowHidden && _options.HidePatterns.Exists(p => LsGlob.Match(p, fsi.Name))) continue;
                if (_options.IgnorePatterns.Exists(p => LsGlob.Match(p, fsi.Name))) continue;
                if (!_options.ShowHidden)
                {
                    if (fsi.Name.Length > 0 && fsi.Name[0] == '.')
                    {
                        continue;
                    }
                    if (OperatingSystem.IsWindows()
                        && (fsi.Attributes & FileAttributes.Hidden) != 0)
                    {
                        continue;
                    }
                }
                if (_options.NoIndex) FileSystemHelpers.AskFile(fsi);
                entries.Add(BuildEntryFromFsi(fsi));
            }
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            FileSystemHelpers.WriteBashError(_cmdlet, $"ls: cannot open directory '{display}': {ex.Message}");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);   // now, not at the end: a reader that stops ls skips the end
            HadError = true;
            return;
        }

        var sorted = Sort(entries);
        EmitBlock(_headers ? display : null, sorted, withTotal: true);

        if (!_options.Recursive) return;
        foreach (var e in sorted)
        {
            if (!GetBool(e, "IsDirectory") || GetBool(e, "IsSymlink")) continue;
            string name = GetString(e, "Name");
            if (name is "." or "..") continue;
            ListDirectory(GetString(e, "FullPath"), JoinDisplay(display, name));
        }
    }

    /// <summary>GNU builds a child's header as "parent/child" without doubling a trailing slash.</summary>
    internal static string JoinDisplay(string parent, string child) =>
        parent.EndsWith('/') || parent.EndsWith('\\') ? parent + child : parent + "/" + child;

    /// <summary>
    /// The <c>-l</c> columns of one entry as text. The size is the plain byte count (or the <c>-h</c> form);
    /// padding is NOT done here — <see cref="LsLongFormat.Align"/> pads to the widest entry of the block.
    /// On Windows the NTFS hard-link count is read here (only <c>-l</c> pays for the handle open), and with <c>-n</c>
    /// the owner through the same handle.
    /// </summary>
    private static LsLongRow LongRow(PSObject entry, bool humanReadable, bool numericIds, string timeProp,
        LsTimeStyle timeStyle, DateTime now)
    {
        long sizeBytes = GetLong(entry, "SizeBytes");
        string size = humanReadable
            ? FormatBashSize(sizeBytes)
            : sizeBytes.ToString(CultureInfo.InvariantCulture);
        int links = GetInt(entry, "LinkCount");
        string owner = GetString(entry, "Owner"), group = GetString(entry, "Group");
        bool idsRead = false;
        if (OperatingSystem.IsWindows())
        {
            bool isLink = GetBool(entry, "IsSymlink");
            // One handle for what this row shows and no listing carries: the link count, and for -n the owner. A
            // link's own count is not read (as before); its owner is its target's, as GetAccessControl gave it.
            if ((numericIds || !isLink)
                && PsBash.Core.Platform.WindowsFileFacts.TryReadHandleFacts(GetString(entry, "FullPath"),
                    wantOwner: numericIds, followLink: true, out uint ntfsLinks, out var ownerSid, out var groupSid))
            {
                if (!isLink && ntfsLinks > 0)
                {
                    links = (int)ntfsLinks;
                    if (entry.Properties["LinkCount"] is { } lp) lp.Value = links;
                }
                if (numericIds && ownerSid is not null)
                {
                    owner = FindStat.LastSubAuthority(ownerSid).ToString(CultureInfo.InvariantCulture);
                    group = groupSid is null ? "0" : FindStat.LastSubAuthority(groupSid).ToString(CultureInfo.InvariantCulture);
                    idsRead = true;
                }
            }
        }
        if (numericIds && !idsRead) (owner, group) = NumericIds(entry);

        return new LsLongRow(
            GetString(entry, "Permissions"),
            links.ToString(CultureInfo.InvariantCulture),
            owner,
            group,
            size,
            LsLongFormat.Date(GetDate(entry, timeProp), now, timeStyle),
            GetString(entry, "LinkTarget") is { Length: > 0 } linkTarget
                ? GetDisplayName(entry) + " -> " + PsBash.Core.BashPath.ToShell(linkTarget)
                : GetDisplayName(entry));
    }

    /// <summary>
    /// Reimplements the psm1 <c>Format-BashSize</c>: bytes under 1024 print
    /// raw; otherwise scale by 1024 and print 1 decimal under 10, else a
    /// ceiling-rounded integer, with a K/M/G/T/P unit suffix.
    /// </summary>
    private static string FormatBashSize(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes.ToString(CultureInfo.InvariantCulture);
        }

        string[] units = { "K", "M", "G", "T", "P" };
        double value = bytes;
        int unitIdx = -1;
        while (value >= 1024 && unitIdx < units.Length - 1)
        {
            value /= 1024;
            unitIdx++;
        }

        if (value >= 10)
        {
            double rounded = Math.Ceiling(value);
            return string.Format(
                CultureInfo.InvariantCulture, "{0}{1}", rounded, units[unitIdx]);
        }

        double r1 = Math.Ceiling(value * 10) / 10;
        return string.Format(
            CultureInfo.InvariantCulture, "{0:F1}{1}", r1, units[unitIdx]);
    }
}
