using Strata;
using Strata.Core;
using Strata.Core.Properties;
using Strata.Css;
using Strata.Properties.Styling;

namespace PsBash.Cmdlets;

/// <summary>A stylesheet that does not parse or does not apply: the message names the sheet and the problem.</summary>
internal sealed class StyledSheetException : Exception
{
    public StyledSheetException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// One parsed stylesheet and the styles it gives, through the Strata cascade (CSS semantics: specificity, source
/// order, inheritance, <c>!important</c>, type hierarchy).
/// <para>
/// A styled table's cells are styled by WHAT they are, never by where they are: a data cell by its row's kind chain and
/// class labels plus the structural classes (<c>header</c>, <c>cell</c>, <c>primary</c>, <c>num</c>,
/// <c>property-name</c>, <c>property-value</c>). Two cells with the same kind chain and classes always look alike, so
/// the cascade runs once per DISTINCT signature over a two-node tree (<c>StrataRoot → cell</c>) and the result is
/// memoized: a 100k-row table cascades a handful of nodes, not 100k × columns. Selectors that depend on a cell's
/// siblings or position (<c>:first-child</c>, <c>+</c>, <c>~</c>) or on a row's property values (<c>[CPU &gt; 50]</c>)
/// therefore never match a cell; project a <c>class</c> property instead (styled-output guide).
/// </para>
/// </summary>
internal sealed class StyledSheet
{
    private readonly IPropertyRegistry _registry;
    private readonly IStylesheet _sheet;
    private readonly Cascade _cascade;
    private readonly Dictionary<(string Kind, string Classes, string? Id), StyledCellStyle> _memo = new();

    private StyledSheet(IPropertyRegistry registry, IStylesheet sheet, bool usesIds)
    {
        _registry = registry;
        _sheet = sheet;
        _cascade = new Cascade(registry);
        UsesIds = usesIds;
    }

    /// <summary>True when a selector names an <c>#id</c>: only then does a cell's id (its row's <c>Id</c>, else
    /// <c>Name</c>) take part in matching — and in the memo key, which then grows with the distinct ids.</summary>
    public bool UsesIds { get; }

    /// <summary>Does the CSS have an id selector? The selector text only: blocks and comments removed, so a hex colour
    /// (<c>color: #88ccff</c>) is not one.</summary>
    internal static bool HasIdSelector(string css)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", " ", System.Text.RegularExpressions.RegexOptions.Singleline);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\{[^{}]*\}", " ");
        return System.Text.RegularExpressions.Regex.IsMatch(text, @"#[A-Za-z_\\-]");
    }

    /// <summary>The property registry every styled sheet parses against: styling, layout (a sheet may declare
    /// <c>display</c>), and the interaction <c>command:</c> descriptor the viewer sheets carry.</summary>
    public static IPropertyRegistry CreateRegistry()
    {
        var registry = StylingProperties.CreateRegistry();
        LayoutProperties.RegisterAll(registry);
        Strata.Interaction.InteractionProperties.RegisterAll(registry);
        return registry;
    }

    /// <summary>
    /// Parse <paramref name="sources"/> (in cascade order: later wins) into one sheet. Each source is parsed ON ITS OWN,
    /// so a problem names the sheet it is in, with a line and column counted in that sheet, and an unclosed rule in a
    /// user's sheet cannot swallow the built-in one after it (whose comments then showed up in the message).
    /// <para>
    /// Strata recovers from a CSS error (the bad declaration or rule is dropped, the rest applies) and reports it as a
    /// diagnostic; a styled cmdlet's contract is that a bad stylesheet is an ERROR (stderr, status 1), so every problem
    /// becomes one <see cref="StyledSheetException"/>, one line per problem:
    /// <c>stylesheet './x.pcss':2:8: Unknown property 'colr'; …</c>.
    /// </para>
    /// </summary>
    public static StyledSheet Parse(IReadOnlyList<(string Label, string Css)> sources)
    {
        var registry = CreateRegistry();
        var parser = new CssStylesheetParser(new CssSelectorLanguage(), registry);
        var rules = new List<IRule>();
        var problems = new List<string>();
        foreach (var (label, css) in sources)
        {
            var sheet = parser.Parse(css, out var diagnostics);
            problems.AddRange(diagnostics.Select(d => Format(label, d)));
            rules.AddRange(sheet.Rules);
        }

        if (problems.Count > 0)
        {
            throw new StyledSheetException(string.Join("\n", problems));
        }

        // Renumbered so a later source's rules come after every earlier source's (source order breaks a tie).
        return new StyledSheet(registry, new Stylesheet(Stylesheet.OrderRules(rules), version: 1), sources.Any(x => HasIdSelector(x.Css)));
    }

    /// <summary>The problems in one sheet, worded as <see cref="Parse"/> words them (for the interactive viewer, which
    /// parses its sheet itself); empty for a clean sheet.</summary>
    public static IReadOnlyList<string> Check(string label, string css)
    {
        new CssStylesheetParser(new CssSelectorLanguage(), CreateRegistry()).Parse(css, out var diagnostics);
        return diagnostics.Select(d => Format(label, d)).ToList();
    }

    /// <summary>How a problem names the sheet the user gave: a file or sheet name quoted (<c>'./x.pcss'</c>), inline CSS as
    /// <c>(inline)</c> rather than the whole CSS text (whose line numbers the location already counts).</summary>
    public static string Label(string? userValue)
        => userValue is null || userValue.Contains('{') || userValue.Contains('\n') ? "(inline)" : $"'{userValue}'";

    private static string Format(string label, CssDiagnostic d) => $"stylesheet {label}:{d.Line}:{d.Column}: {d.Message}";

    /// <summary>
    /// The style of a node of kind chain <paramref name="hierarchy"/> (most derived first, namespaces stripped) with the
    /// space-separated <paramref name="classes"/>. <paramref name="kindKey"/> identifies the chain (the object's first
    /// type name) for the memo.
    /// </summary>
    public StyledCellStyle StyleFor(string kindKey, IReadOnlyList<string> hierarchy, string classes, string? id = null)
    {
        if (!UsesIds) id = null;
        if (_memo.TryGetValue((kindKey, classes, id), out var hit))
        {
            return hit;
        }

        var root = new Node(new[] { "StrataRoot" }, Array.Empty<string>(), null);
        var node = new Node(hierarchy.Count > 0 ? hierarchy : new[] { "Object" },
            classes.Split(' ', StringSplitOptions.RemoveEmptyEntries), root) { Id = id };
        root.Child = node;

        StyledCellStyle style;
        try
        {
            var result = _cascade.Compute(root, _sheet);
            ColorValue? Color(string property)
            {
                var value = result.GetComputed<ColorValue>(node, property);
                if (value.A == 0) return null;
                // The registry's initial colour is no colour at all: the cell keeps the terminal's foreground.
                return result.GetOrigin(node, property).Kind == OriginKind.Initial ? null : value;
            }

            string Enum(string property) => result.GetComputed<EnumValue>(node, property).Value ?? string.Empty;

            var decoration = Enum(StylingProperties.TextDecoration);
            style = new StyledCellStyle(
                Color(StylingProperties.Color),
                Color(StylingProperties.Background),
                Bold: Enum(StylingProperties.FontWeight).Equals("bold", StringComparison.OrdinalIgnoreCase),
                Italic: Enum(StylingProperties.FontStyle).Equals("italic", StringComparison.OrdinalIgnoreCase),
                Underline: decoration.Equals("underline", StringComparison.OrdinalIgnoreCase),
                Strike: decoration.Equals("strikethrough", StringComparison.OrdinalIgnoreCase)
                        || decoration.Equals("line-through", StringComparison.OrdinalIgnoreCase),
                AlignRight: Enum(StylingProperties.TextAlign).Equals("right", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is not StyledSheetException)
        {
            // A selector the engine accepted at parse time but cannot match (an unregistered pseudo-class, a typed
            // predicate) throws here.
            throw new StyledSheetException($"stylesheet: {ex.Message}", ex);
        }

        _memo[(kindKey, classes, id)] = style;
        return style;
    }

    /// <summary>A bare cascade node: kind chain + classes, no attributes, no pseudo-state.</summary>
    private sealed class Node : ITreeNode, IKindHierarchy
    {
        private static readonly IReadOnlySet<string> NoStates = new HashSet<string>();

        public Node(IReadOnlyList<string> hierarchy, IEnumerable<string> classes, Node? parent)
        {
            KindHierarchy = hierarchy;
            Classes = new HashSet<string>(classes, StringComparer.Ordinal);
            Parent = parent;
        }

        public Node? Child { get; set; }

        public string Kind => KindHierarchy[0];

        public IReadOnlyList<string> KindHierarchy { get; }

        public string? Id { get; init; }

        public IReadOnlySet<string> Classes { get; }

        public IReadOnlySet<string> PseudoStates => NoStates;

        public ITreeNode? Parent { get; }

        public IEnumerable<ITreeNode> Children => Child is null ? Array.Empty<ITreeNode>() : new ITreeNode[] { Child };

        public bool TryGetAttribute(string name, out object? value)
        {
            value = null;
            return false;
        }

        public object? Underlying => null;
    }
}
