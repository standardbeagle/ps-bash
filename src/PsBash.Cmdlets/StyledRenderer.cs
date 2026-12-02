using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>Table, list, or decide from the input (several objects → table, one → list).</summary>
internal enum StyledLayout
{
    Auto,
    Table,
    List,
}

/// <summary>What <see cref="StyledRenderer"/> renders and how.</summary>
internal sealed class StyledRenderOptions
{
    /// <summary>The user's sheet as CSS text, or null to pick the sheet from the kind of object.</summary>
    public string? UserCss { get; init; }

    /// <summary>The user's sheet as typed (a name, a path, inline CSS), for messages.</summary>
    public string? UserCssLabel { get; init; }

    /// <summary>Explicit columns; null or empty to choose them from the objects.</summary>
    public string[]? Property { get; init; }

    public string ClassProperty { get; init; } = "class";

    public StyledLayout Layout { get; init; } = StyledLayout.Auto;

    /// <summary>The width a table must fit, in cells; null for no limit (output that is not a terminal).</summary>
    public int? Width { get; init; }

    public bool Color { get; init; }

    public StyledColorDepth Depth { get; init; } = StyledColorDepth.Standard16;

    /// <summary>Resolves a built-in / user sheet name to CSS text (<see cref="StyledStyles.Resolve"/>).</summary>
    public Func<string, string> ResolveSheet { get; init; } = StyledStyles.Resolve;
}

/// <summary>
/// Format-Styled's engine (and Show-Styled's when there is no terminal to be interactive in): records in, styled text
/// LINES out, streaming.
/// <para>
/// The first <see cref="SampleSize"/> records decide the view — which records are rows, the columns, their widths, the
/// numeric columns, the sheet — and are then written; every later record is written as it arrives, so memory stays
/// bounded and the first lines appear before the input ends. One output record per line (never one string holding the
/// whole table), LF only: a later stage (<c>| grep</c>, <c>| head</c>, <c>Select-String</c>) sees lines, and Windows
/// output carries no CR.
/// </para>
/// <para>What a record is:</para>
/// <list type="bullet">
/// <item>A scalar (string, number, date…) or a ps-bash TEXT record (one with <c>BashText</c> and no richer view —
/// <c>seq</c>, <c>grep</c>, <c>printf</c>, a program's output) is a LINE: written as its text, in its place, styled by
/// its kind and classes. <c>ls -l</c>'s <c>total N</c> stays above the table.</item>
/// <item>A dictionary is one row per key (<c>Name</c>, <c>Value</c>), as Format-Table shows it.</item>
/// <item>Anything else is an ENTRY. Entries of one curated kind get its curated view (files: tag+name, size+meter,
/// modified; <c>ps</c>: PID/User/%CPU/MemMB/Command; <c>du</c>: size+path). Otherwise the columns are
/// <c>-Property</c>, else the kind's <c>DefaultDisplayPropertySet</c>, else the UNION of the sampled entries'
/// properties in first-seen order (a missing one is a blank cell) — never the first row's alone.</item>
/// </list>
/// <para>
/// A table fits <see cref="StyledRenderOptions.Width"/>: columns shrink (widest first) and truncate with <c>…</c>;
/// those that cannot keep a readable width are dropped from the right, as Format-Table drops them. A header is never
/// wrapped. With no width (not a terminal) nothing is cut. Every data string is sanitized
/// (<see cref="StyledColor.Sanitize"/>).
/// </para>
/// </summary>
internal sealed class StyledRenderer
{
    /// <summary>How many records decide the view (columns, widths, numeric alignment).</summary>
    internal const int SampleSize = 256;

    private const string Gap = "  ";

    private readonly StyledRenderOptions _o;
    private readonly Action<string> _emit;
    private readonly Action<string>? _warn;
    private readonly List<Item> _sample = new();
    private readonly StringBuilder _sb = new();
    private readonly Dictionary<string, (string Kind, string[] Hierarchy)> _kinds = new(StringComparer.Ordinal);
    private Plan? _plan;
    private StyledSheet? _sheet;

    /// <param name="warn">Told each of the sheet's problems, once, before the first row is emitted; the sheet renders
    /// without the dropped parts.</param>
    public StyledRenderer(StyledRenderOptions options, Action<string> emit, Action<string>? warn = null)
    {
        _o = options;
        _emit = emit;
        _warn = warn;
    }

    /// <summary>True once any record has been taken (the input was not empty).</summary>
    public bool SawInput { get; private set; }

    /// <summary>The sheet name chosen from the kind of object (null when the user gave one), once decided.</summary>
    public string? AutoSheet { get; private set; }

    public void Add(PSObject? record)
    {
        if (record is null)
        {
            return;
        }

        SawInput = true;
        foreach (var item in Classify(record))
        {
            if (_plan is null)
            {
                _sample.Add(item);
                if (_sample.Count >= SampleSize)
                {
                    Decide(final: false);
                }
            }
            else
            {
                Write(item);
            }
        }
    }

    public void Complete()
    {
        if (_plan is null)
        {
            if (_sample.Count == 0)
            {
                return;
            }

            Decide(final: true);
        }
    }

    // ── records ──────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>One input record, classified: a text LINE or an ENTRY (a row object) with its view key.</summary>
    private readonly record struct Item(PSObject Row, bool IsLine, string ViewKey);

    private static readonly HashSet<string> CuratedKinds = new(StringComparer.Ordinal)
    {
        "LsEntry", "StatEntry", "FindEntry", "DuEntry", "PsEntry",
    };

    private IEnumerable<Item> Classify(PSObject record)
    {
        var baseObject = record.BaseObject;
        if (baseObject is IDictionary dict && baseObject is not PSCustomObject)
        {
            foreach (DictionaryEntry e in dict)
            {
                var row = new PSObject();
                row.TypeNames.Insert(0, "PsBash.DictionaryEntry");
                row.Properties.Add(new PSNoteProperty("Name", e.Key));
                row.Properties.Add(new PSNoteProperty("Value", e.Value));
                yield return new Item(row, IsLine: false, "grid:DictionaryEntry");
            }

            yield break;
        }

        bool hasBashText = record.Properties["BashText"] is not null;
        if (!hasBashText && IsScalar(baseObject))
        {
            yield return new Item(record, IsLine: true, "line");
            yield break;
        }

        var kind = KindOf(record).Kind;
        if (baseObject is FileSystemInfo || kind is "LsEntry" or "StatEntry" or "FindEntry")
        {
            yield return new Item(record, IsLine: false, "fs");
            yield break;
        }

        if (kind == "DuEntry") { yield return new Item(record, false, "du"); yield break; }
        if (kind == "PsEntry") { yield return new Item(record, false, "ps"); yield break; }

        // A ps-bash text record (and a typed text-line kind with no view of its own: grep, cat, seq…) is its line.
        if (hasBashText && StyledStyles.AutoStyleForKind(kind) == "object" && DefaultDisplayProperties(record) is null)
        {
            yield return new Item(record, IsLine: true, "line");
            yield break;
        }

        yield return new Item(record, IsLine: false, "grid:" + kind);
    }

    private static bool IsScalar(object? o) => o is null or string or char or bool or Enum or DateTime or DateTimeOffset
        or TimeSpan or Guid or decimal or Uri or System.Numerics.BigInteger || (o?.GetType().IsPrimitive ?? true);

    /// <summary>The object's kind (its first type name, namespace and generic arguments stripped) and its kind chain
    /// (every type name, the same way), cached by the first type name.</summary>
    private (string Kind, string[] Hierarchy) KindOf(PSObject row)
    {
        var names = row.TypeNames;
        var first = names.Count > 0 ? names[0] : row.BaseObject?.GetType().FullName ?? "Object";
        if (_kinds.TryGetValue(first, out var cached))
        {
            return cached;
        }

        var hierarchy = new List<string>(names.Count);
        foreach (var n in names.Count > 0 ? (IEnumerable<string>)names : new[] { first })
        {
            var bare = BareTypeName(n);
            if (bare.Length > 0 && !hierarchy.Contains(bare)) hierarchy.Add(bare);
        }

        if (hierarchy.Count == 0) hierarchy.Add("Object");
        var result = (hierarchy[0], hierarchy.ToArray());
        _kinds[first] = result;
        return result;
    }

    /// <summary><c>System.Collections.Generic.List`1[[System.Int32, …]]</c> → <c>List</c>; <c>PsBash.LsEntry</c> → <c>LsEntry</c>.</summary>
    internal static string BareTypeName(string name)
    {
        var cut = name.IndexOfAny(new[] { '`', '[' });
        if (cut >= 0) name = name[..cut];
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }

    /// <summary>The row's class labels, space-separated: a string, or a sequence of them (<c>@('busy','x')</c>).</summary>
    private string ClassesOf(PSObject row)
    {
        object? value;
        try { value = row.Properties[_o.ClassProperty]?.Value; }
        catch { return string.Empty; }

        value = value is PSObject p ? p.BaseObject : value;
        switch (value)
        {
            case null: return string.Empty;
            case string s: return s;
            case IEnumerable seq:
                var parts = new List<string>();
                foreach (var x in seq) { if (x?.ToString() is { Length: > 0 } t) parts.Add(t); }
                return string.Join(" ", parts);
            default: return value.ToString() ?? string.Empty;
        }
    }

    // ── deciding the view ────────────────────────────────────────────────────────────────────────────────────────

    private abstract class Plan;

    private sealed class LinePlan : Plan;

    private sealed class ListPlan : Plan
    {
        public bool Wrote;
    }

    private sealed class TablePlan : Plan
    {
        public required string[] Columns;
        public required int[] Widths;
        public required bool[] Numeric;
        public required int Shown;                 // columns kept after fitting the width
        public required Func<PSObject, PSObject>? Project;
        public required string? ViewKey;           // a curated view takes only its own entries; null = any entry
        public bool HeaderWritten;
    }

    private void Decide(bool final)
    {
        var entries = _sample.Where(i => !i.IsLine).ToList();
        var userProps = SplitProperties(_o.Property);
        var keys = entries.Select(e => e.ViewKey).Distinct().ToList();

        string? sheetName = null;
        if (entries.Count == 0)
        {
            _plan = new LinePlan();
            sheetName = AutoFor(_sample.Select(i => KindOf(i.Row).Kind));
        }
        else if (_o.Layout == StyledLayout.List
                 || (_o.Layout == StyledLayout.Auto && final && entries.Count == 1 && keys[0].StartsWith("grid:", StringComparison.Ordinal)))
        {
            _plan = new ListPlan();
            sheetName = AutoFor(entries.Select(e => KindOf(e.Row).Kind));
        }
        else if (userProps is null && keys.Count == 1 && keys[0] is "fs" or "ps" or "du")
        {
            var key = keys[0];
            Func<PSObject, PSObject> project;
            string[] columns;
            switch (key)
            {
                case "fs":
                    long max = 0;
                    foreach (var e in entries) max = Math.Max(max, FsSize(e.Row));
                    project = r => r.BaseObject is FileSystemInfo fsi
                        ? FormatStyledCommand.BuildFsRow(fsi, max)
                        : KindOf(r).Kind == "FindEntry" ? FormatStyledCommand.ProjectFindEntry(r, max) : FormatStyledCommand.ProjectFsLike(r, max);
                    columns = new[] { "Name", "Size", "Modified" };
                    sheetName = "fs";
                    break;
                case "ps":
                    project = FormatStyledCommand.ProjectPsEntry;
                    columns = new[] { "PID", "User", "%CPU", "MemMB", "Command" };
                    sheetName = "ps";
                    break;
                default:
                    project = FormatStyledCommand.ProjectDuEntry;
                    columns = new[] { "Size", "Path" };
                    sheetName = "object";
                    break;
            }

            _plan = BuildTable(columns, project, key, entries);
        }
        else
        {
            var columns = userProps ?? ChooseColumns(entries);
            if (columns.Length == 0)
            {
                _plan = new LinePlan();
                sheetName = AutoFor(_sample.Select(i => KindOf(i.Row).Kind));
                // Objects with nothing to show as a column (a bare object) print as their text.
                for (int i = 0; i < _sample.Count; i++) _sample[i] = _sample[i] with { IsLine = true };
            }
            else
            {
                _plan = BuildTable(columns, null, null, entries);
                sheetName = AutoFor(entries.Select(e => KindOf(e.Row).Kind));
            }
        }

        LoadSheet(sheetName);
        foreach (var item in _sample) Write(item);
        _sample.Clear();
    }

    /// <summary>The family sheet for one uniform kind (<see cref="StyledStyles.AutoStyleForKind"/>), else <c>default</c>.</summary>
    private static string AutoFor(IEnumerable<string> kinds)
    {
        string? only = null;
        foreach (var k in kinds)
        {
            if (only is null) only = k;
            else if (only != k) return "default";
        }

        var auto = only is null ? "object" : StyledStyles.AutoStyleForKind(only);
        return auto == "object" ? "default" : auto;
    }

    private void LoadSheet(string? autoName)
    {
        AutoSheet = _o.UserCss is null ? autoName ?? "default" : null;
        var structural = _plan is ListPlan ? "list" : "table";
        // The structural sheet first, so the user's (or the kind's) rules win a tie.
        var sources = new List<(string, string)> { ($"'{structural}'", _o.ResolveSheet(structural)) };
        if (_o.UserCss is not null) sources.Add((StyledSheet.Label(_o.UserCssLabel), _o.UserCss));
        else sources.Add(($"'{AutoSheet}'", _o.ResolveSheet(AutoSheet!)));
        _sheet = StyledSheet.Parse(sources);
        foreach (var problem in _sheet.Problems) _warn?.Invoke(problem);
    }

    private static long FsSize(PSObject row)
    {
        try
        {
            if (row.BaseObject is FileInfo fi) return fi.Length;
            if (row.BaseObject is DirectoryInfo) return 0;
            if (row.Properties["IsDirectory"]?.Value is true) return 0;
            var v = row.Properties["SizeBytes"]?.Value;
            return v is null ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
        }
        catch { return 0; }
    }

    /// <summary><c>-Property Name,Length</c> from bash is ONE word: split every element on commas.</summary>
    internal static string[]? SplitProperties(string[]? property)
    {
        if (property is not { Length: > 0 }) return null;
        var list = property
            .SelectMany(p => (p ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
        return list.Length == 0 ? null : list;
    }

    /// <summary>The kind's DefaultDisplayPropertySet when every sampled entry is one kind and declares one; else the
    /// union of every sampled entry's (declared, else gettable) properties, first seen first.</summary>
    private string[] ChooseColumns(List<Item> entries)
    {
        var seen = new List<string>();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var names = DefaultDisplayProperties(e.Row)
                        ?? e.Row.Properties.Where(p => p.IsGettable).Select(p => p.Name).ToArray();
            foreach (var n in names)
            {
                if (string.Equals(n, _o.ClassProperty, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n, "BashText", StringComparison.Ordinal)) continue;
                if (set.Add(n)) seen.Add(n);
            }
        }

        return seen.ToArray();
    }

    /// <summary>The object's <c>PSStandardMembers.DefaultDisplayPropertySet</c> column names, or null.</summary>
    internal static string[]? DefaultDisplayProperties(PSObject row)
    {
        try
        {
            if (row.Members["PSStandardMembers"] is PSMemberSet standard
                && standard.Members["DefaultDisplayPropertySet"] is PSPropertySet set
                && set.ReferencedPropertyNames.Count > 0)
            {
                return set.ReferencedPropertyNames.ToArray();
            }
        }
        catch
        {
            // A malformed member set: fall back to the properties.
        }

        return null;
    }

    private TablePlan BuildTable(string[] columns, Func<PSObject, PSObject>? project, string? viewKey, List<Item> entries)
    {
        var widths = columns.Select(c => TextWidth.Of(StyledColor.Sanitize(c))).ToArray();
        var numericSeen = new bool[columns.Length];
        var numeric = Enumerable.Repeat(true, columns.Length).ToArray();
        foreach (var e in entries)
        {
            if (viewKey is not null && e.ViewKey != viewKey) continue;
            var row = project is null ? e.Row : project(e.Row);
            for (int c = 0; c < columns.Length; c++)
            {
                var (text, isNumber) = CellText(row, columns[c]);
                widths[c] = Math.Max(widths[c], TextWidth.Of(text));
                if (text.Length == 0) continue;
                numericSeen[c] = true;
                if (!isNumber) numeric[c] = false;
            }
        }

        for (int c = 0; c < columns.Length; c++) numeric[c] &= numericSeen[c];
        int shown = Fit(columns, widths);
        return new TablePlan
        {
            Columns = columns, Widths = widths, Numeric = numeric, Shown = shown, Project = project, ViewKey = viewKey,
        };
    }

    /// <summary>
    /// Fit the columns into the width: keep each column's natural width when they fit; else drop columns from the right
    /// that cannot get a readable minimum, then cap the widest ones (water-filling) until the row fits. Returns how
    /// many columns are shown; <paramref name="widths"/> is updated in place.
    /// </summary>
    private int Fit(string[] columns, int[] widths)
    {
        int n = columns.Length;
        if (_o.Width is not int budget || budget <= 0) return n;

        int Total(int count, Func<int, int> w)
        {
            int t = 0;
            for (int i = 0; i < count; i++) t += w(i);
            return t + Gap.Length * Math.Max(0, count - 1);
        }

        if (Total(n, i => widths[i]) <= budget) return n;

        // The least a column keeps: its header (up to 8 cells) or its widest value, whichever is narrower; at least 3.
        int MinOf(int i) => Math.Min(widths[i], Math.Max(3, Math.Min(TextWidth.Of(columns[i]), 8)));
        while (n > 1 && Total(n, MinOf) > budget) n--;

        // Water-fill: the largest cap T with sum(min(width, max(T, min))) <= budget.
        int lo = 0, hi = widths.Take(n).Max();
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Total(n, i => Math.Min(widths[i], Math.Max(mid, MinOf(i)))) <= budget) lo = mid;
            else hi = mid - 1;
        }

        for (int i = 0; i < n; i++) widths[i] = Math.Min(widths[i], Math.Max(lo, MinOf(i)));
        // A single column wider than the width is cut to it.
        if (n == 1) widths[0] = Math.Min(widths[0], budget);
        return n;
    }

    // ── writing ──────────────────────────────────────────────────────────────────────────────────────────────────

    private void Write(Item item)
    {
        switch (_plan)
        {
            case TablePlan t when !item.IsLine && (t.ViewKey is null || t.ViewKey == item.ViewKey):
                WriteRow(t, item.Row);
                break;
            case TablePlan or LinePlan when !item.IsLine:
                // An entry the table has no columns for (its kind arrived after the view was decided): its own list
                // block, so nothing is lost.
                WriteList(item.Row, SplitProperties(_o.Property));
                break;
            case ListPlan list when !item.IsLine:
                if (list.Wrote) _emit(string.Empty);
                list.Wrote = true;
                WriteList(item.Row, SplitProperties(_o.Property));
                break;
            default:
                WriteLine(item.Row);
                break;
        }
    }

    private StyledCellStyle StyleOf(PSObject row, string extraClasses)
    {
        var (_, hierarchy) = KindOf(row);
        var classes = ClassesOf(row);
        if (extraClasses.Length > 0) classes = classes.Length == 0 ? extraClasses : classes + " " + extraClasses;
        var first = row.TypeNames.Count > 0 ? row.TypeNames[0] : hierarchy[0];
        string? id = null;
        if (_sheet!.UsesIds)
        {
            try { id = (row.Properties["Id"]?.Value ?? row.Properties["Name"]?.Value)?.ToString(); }
            catch { id = null; }
        }

        return _sheet.StyleFor(first, hierarchy, classes, id);
    }

    private static readonly string[] HeaderKind = { "StrataHeader" };
    private static readonly string[] NameKind = { "StrataName" };

    private void WriteLine(PSObject record)
    {
        var style = _o.Color ? StyleOf(record, string.Empty) : default;
        foreach (var (text, _) in BashRuntime.RecordLines(record))
        {
            var line = StyledColor.Sanitize(text.EndsWith('\r') ? text[..^1] : text, keepNewlines: false);
            _emit(Paint(line, style));
        }
    }

    private string Paint(string text, in StyledCellStyle style)
    {
        if (!_o.Color || style.IsPlain || text.Length == 0) return text;
        return StyledColor.Sgr(style, _o.Depth) + text + StyledColor.Reset;
    }

    private void WriteRow(TablePlan t, PSObject source)
    {
        if (!t.HeaderWritten)
        {
            t.HeaderWritten = true;
            WriteHeader(t);
        }

        var row = t.Project is null ? source : t.Project(source);
        _sb.Clear();
        int lastShown = t.Shown - 1;
        int budgetLeft = _o.Width is int w && w > 0 ? w : int.MaxValue;
        for (int c = 0; c < t.Shown; c++)
        {
            var (text, _) = CellText(row, t.Columns[c]);
            var extra = c == 0 ? (t.Numeric[c] ? "cell primary num" : "cell primary") : (t.Numeric[c] ? "cell num" : "cell");
            var style = StyleOf(row, extra);
            int width = t.Widths[c];
            if (c == lastShown && budgetLeft != int.MaxValue)
            {
                // The last column may use whatever the width leaves; with no width nothing is cut.
                width = Math.Max(width, budgetLeft - CurrentWidth() - (c > 0 ? Gap.Length : 0));
            }

            // With no width (not a terminal) nothing is cut: a later value wider than the sampled column only
            // pushes the rest of its row right.
            AppendCell(text, width, style, isLast: c == lastShown, truncate: budgetLeft != int.MaxValue);
        }

        _emit(TrimEndSpaces(_sb));
    }

    private int _rowWidth;

    private int CurrentWidth() => _rowWidth;

    private void WriteHeader(TablePlan t)
    {
        _sb.Clear();
        _rowWidth = 0;
        for (int c = 0; c < t.Shown; c++)
        {
            var style = _sheet!.StyleFor("StrataHeader", HeaderKind, t.Numeric[c] ? "header num" : "header");
            AppendCell(StyledColor.Sanitize(t.Columns[c]), t.Widths[c], style, isLast: c == t.Shown - 1, truncate: true);
        }

        _emit(TrimEndSpaces(_sb));
        if (!_o.Color)
        {
            // Without colour the header has no underline: a dash rule under each header, as Format-Table draws.
            _sb.Clear();
            _rowWidth = 0;
            for (int c = 0; c < t.Shown; c++)
            {
                int dashes = Math.Min(TextWidth.Of(t.Columns[c]), t.Widths[c]);
                var style = _sheet!.StyleFor("StrataHeader", HeaderKind, t.Numeric[c] ? "header num" : "header");
                AppendCell(new string('-', Math.Max(1, dashes)), t.Widths[c], style with { Underline = false },
                    isLast: c == t.Shown - 1, truncate: true);
            }

            _emit(TrimEndSpaces(_sb));
        }

        _rowWidth = 0;
    }

    /// <summary>Append one cell: the text cut to <paramref name="width"/> (with <c>…</c>) when <paramref name="truncate"/>,
    /// aligned by the style, padded outside the colour so an underline covers the text only.</summary>
    private void AppendCell(string text, int width, in StyledCellStyle style, bool isLast, bool truncate)
    {
        if (_sb.Length > 0 || _rowWidth > 0)
        {
            _sb.Append(Gap);
            _rowWidth += Gap.Length;
        }

        if (truncate) text = Truncate(text, width);
        int tw = TextWidth.Of(text);
        int pad = Math.Max(0, width - tw);
        if (style.AlignRight && pad > 0) _sb.Append(' ', pad);
        _sb.Append(Paint(text, style));
        if (!style.AlignRight && !isLast && pad > 0) _sb.Append(' ', pad);
        _rowWidth += Math.Max(width, tw);
        if (isLast) _rowWidth = 0;
    }

    private static string TrimEndSpaces(StringBuilder sb)
    {
        int end = sb.Length;
        while (end > 0 && sb[end - 1] == ' ') end--;
        return sb.ToString(0, end);
    }

    /// <summary>Cut <paramref name="text"/> to <paramref name="width"/> display cells, ending in <c>…</c> when cut.</summary>
    internal static string Truncate(string text, int width)
    {
        if (width <= 0) return string.Empty;
        if (TextWidth.Of(text) <= width) return text;
        var sb = new StringBuilder();
        int used = 0;
        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var element = (string)e.Current;
            int w = TextWidth.Of(element);
            if (used + w > width - 1) break;
            sb.Append(element);
            used += w;
        }

        return sb.Append('…').ToString();
    }

    /// <summary>A key/value block: the keys in one column, each value beside its key; a long or multi-line value
    /// continues under the value column.</summary>
    private void WriteList(PSObject row, string[]? property)
    {
        var names = property ?? DefaultDisplayProperties(row)
            ?? row.Properties.Where(p => p.IsGettable).Select(p => p.Name).ToArray();
        names = names.Where(n => !string.Equals(n, _o.ClassProperty, StringComparison.OrdinalIgnoreCase)
                                 && (property is not null || !string.Equals(n, "BashText", StringComparison.Ordinal))).ToArray();
        if (names.Length == 0)
        {
            WriteLine(row);
            return;
        }

        int keyWidth = names.Max(n => TextWidth.Of(StyledColor.Sanitize(n)));
        var keyStyle = _sheet!.StyleFor("StrataName", NameKind, "property-name");
        var valueStyle = StyleOf(row, "property-value");
        int valueWidth = _o.Width is int w && w > keyWidth + Gap.Length + 8 ? w - keyWidth - Gap.Length : int.MaxValue;
        foreach (var name in names)
        {
            var key = StyledColor.Sanitize(name);
            var (raw, _) = CellText(row, name, keepNewlines: true);
            bool firstLine = true;
            foreach (var piece in raw.Split('\n'))
            {
                foreach (var chunk in Wrap(piece, valueWidth))
                {
                    _sb.Clear();
                    if (firstLine)
                    {
                        _sb.Append(Paint(key, keyStyle)).Append(' ', keyWidth - TextWidth.Of(key));
                        firstLine = false;
                    }
                    else
                    {
                        _sb.Append(' ', keyWidth);
                    }

                    _sb.Append(Gap).Append(Paint(chunk, valueStyle));
                    _emit(TrimEndSpaces(_sb));
                }
            }
        }
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        if (width == int.MaxValue || TextWidth.Of(text) <= width)
        {
            yield return text;
            yield break;
        }

        var sb = new StringBuilder();
        int used = 0;
        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var element = (string)e.Current;
            int w = TextWidth.Of(element);
            if (used + w > width && sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
                used = 0;
            }

            sb.Append(element);
            used += w;
        }

        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>A property's display text (sanitized) and whether it is a number. A sequence shows as
    /// <c>{a, b, c…}</c>; a failing property (a calculated one that throws) is empty.</summary>
    private static (string Text, bool IsNumber) CellText(PSObject row, string name, bool keepNewlines = false)
    {
        object? value;
        try { value = row.Properties[name]?.Value; }
        catch { return (string.Empty, false); }

        if (value is PSObject p) value = p.BaseObject;
        switch (value)
        {
            case null:
                return (string.Empty, false);
            case string s:
                return (StyledColor.Sanitize(s, keepNewlines), IsNumericText(s));
            case sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal:
                return (((IFormattable)value).ToString(null, CultureInfo.CurrentCulture), true);
            case IEnumerable seq and not IDictionary:
                var parts = new List<string>(4);
                int count = 0;
                foreach (var x in seq)
                {
                    if (++count > 4) break;
                    parts.Add(x?.ToString() ?? string.Empty);
                }

                var joined = "{" + string.Join(", ", parts) + (count > 4 ? ", …}" : "}");
                return (StyledColor.Sanitize(joined, keepNewlines), false);
            default:
                string text;
                try { text = value.ToString() ?? string.Empty; }
                catch { text = string.Empty; }
                return (StyledColor.Sanitize(text, keepNewlines), false);
        }
    }

    private static bool IsNumericText(string s)
        => s.Length > 0 && s.Length < 40
           && double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _);
}
