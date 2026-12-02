using System.Management.Automation;
using Spectre.Console;
using Spectre.Console.Rendering;
using Strata;
using Strata.Core;
using Strata.Css;
using Strata.Interaction;
using Strata.Properties.Styling;
using Strata.Render.Spectre;

namespace PsBash.Cmdlets;

/// <summary>
/// The full-screen list TUIs: <c>Show-Styled</c>'s viewer, <c>gtui</c> and <c>avtui</c>. Each is a navigable list
/// rendered by Strata's Spectre projection and driven by single keys (<see cref="TuiTerminal"/>): a key moves the
/// focused row's pseudo-state (<c>:focused</c> / <c>:expanded</c>), re-runs the Strata cascade over the rows on
/// screen, and repaints the frame.
/// </summary>
/// <remarks>
/// <para>This deliberately uses the Spectre projection rather than Strata's Terminal.Gui projection:
/// Terminal.Gui v2 (prealpha) drives the tty through its own input loop / native termios calls and
/// leaves the host's stdin unusable after it exits, breaking the REPL. A <see cref="Console.ReadKey(bool)"/>
/// loop over the Spectre frame shares the exact terminal path the line editor uses, so it exits
/// cleanly. The AOT-clean Spectre engine is also what <c>Format-Styled</c> already ships.</para>
/// <para><b>Viewport.</b> Only the rows that fit on the screen are built, cascaded and rendered (a 10,000-row list
/// costs what a 30-row one does); the view scrolls to keep the focused row visible, and the footer shows the focus
/// position and, when the list scrolls, which rows are on screen (<see cref="TuiList.Position"/>). Every row is cut to
/// one screen line (<see cref="TuiList.Fit"/>), and the focused row carries a <c>&gt;</c> marker as well as its
/// <c>:focused</c> colours, so the focus stays visible under <c>NO_COLOR</c>.</para>
/// <para><b>Tree shape</b> (per frame): <c>Surface → (Row | Detail)*</c> for the visible rows. Rows are leaves
/// carrying the summary text; an expanded row's <c>Detail</c> container (one <c>DetailLine</c> leaf per property) is
/// stacked as the row's following sibling.</para>
/// <para><b>Terminal.</b> The callers decide first whether a TUI may open at all (<see cref="TuiList.WhyNotInteractive(PSCmdlet, bool)"/>).
/// <see cref="TuiTerminal"/> then owns the screen and gives it back on every exit path (q, Esc, Ctrl+C, an
/// exception, a pipeline stop); a resize redraws at once.</para>
/// </remarks>
public static class StyledInteractiveSession
{
    /// <summary>Run the <c>Show-Styled</c> viewer over <paramref name="rows"/> until the user quits (q / Esc / Ctrl+C).</summary>
    public static int RunInteractive(IReadOnlyList<PSObject> rows, string? style, string classProperty, string[]? property,
        CancellationToken stop = default)
    {
        if (rows.Count == 0)
        {
            return 0;
        }

        var styleName = string.IsNullOrEmpty(style) ? StyledStyles.AutoStyleForKind(KindOf(rows[0])) : style!;
        var view = new ListView(ResolveCss(styleName), r => Summary(r, property), key: null, classProperty, property);
        view.SetRows(rows.ToList());

        using var term = TuiTerminal.Enter(stop);
        while (true)
        {
            Draw(term, view, (width, pos) => new[] { TuiList.Fit($"{pos}  j/k move · PgUp/PgDn · Enter expand · q quit", width) });
            var (kind, key) = term.Next();
            if (kind == TuiInputKind.Quit)
            {
                return 0;
            }

            if (kind != TuiInputKind.Key)
            {
                continue;
            }

            if (key.Key is ConsoleKey.Q or ConsoleKey.Escape)
            {
                return 0;
            }

            if (key.Key is ConsoleKey.Enter or ConsoleKey.Spacebar)
            {
                view.ToggleExpand();
            }
            else
            {
                view.Navigate(TuiList.NavOf(key.Key, key.KeyChar), RowsHeight(term, 1));
            }
        }
    }

    /// <summary>
    /// <c>gtui</c>: navigate changed files, <c>s</c> stage / <c>u</c> unstage / Space toggle (re-fetching status after
    /// each, the focus staying on the same file), Enter expands a row's detail, <c>r</c> refreshes, q quits. Staging
    /// semantics: <see cref="GitTuiModel"/>.
    /// </summary>
    public static int RunGitStatus(string? workingDir, CancellationToken stop = default)
    {
        var view = new ListView(ResolveCss("git"), r => r.Properties["BashText"]?.Value?.ToString() ?? string.Empty,
            GitTuiModel.KeyOf, "class", property: null);
        var fetched = GitTuiModel.FetchStatus(workingDir);
        view.SetRows(fetched.Rows);
        string? status = fetched.Error is null ? null : "✘ " + fetched.Error;

        string[] Footer(int width, string pos) => new[]
        {
            TuiList.Fit(view.Rows.Count switch
            {
                0 when fetched.Error is not null => status!,
                <= 1 when fetched.Error is null => $"{pos}  (clean working tree)" + (status is null ? string.Empty : "  " + status),
                _ => status is null ? pos : $"{pos}  {status}",
            }, width),
            TuiList.Fit("j/k move · s stage · u unstage · Space toggle · Enter detail · r refresh · q quit", width),
        };

        using var term = TuiTerminal.Enter(stop);
        while (true)
        {
            Draw(term, view, Footer);
            var (kind, key) = term.Next();
            if (kind == TuiInputKind.Quit)
            {
                return 0;
            }

            if (kind != TuiInputKind.Key)
            {
                continue;
            }

            var nav = TuiList.NavOf(key.Key, key.KeyChar);
            if (nav != TuiNav.None)
            {
                view.Navigate(nav, RowsHeight(term, 2));
                continue;
            }

            switch (GitTuiModel.Decide(key.Key, key.KeyChar))
            {
                case GitTuiModel.GitTuiAction.Quit:
                    return 0;
                case GitTuiModel.GitTuiAction.ToggleExpand:
                    view.ToggleExpand();
                    break;
                case GitTuiModel.GitTuiAction.Stage or GitTuiModel.GitTuiAction.Unstage or GitTuiModel.GitTuiAction.ToggleStage
                    when view.Current is { } row:
                {
                    var (ok, message) = GitTuiModel.Apply(
                        workingDir, GitTuiModel.Decide(key.Key, key.KeyChar), row, GitTuiModel.IsUnborn(view.Rows));
                    fetched = GitTuiModel.FetchStatus(workingDir);
                    view.SetRows(fetched.Rows);
                    status = fetched.Error is not null ? "✘ " + fetched.Error : (ok ? "✔ " : "✘ ") + message;
                    break;
                }
                case GitTuiModel.GitTuiAction.Refresh:
                    fetched = GitTuiModel.FetchStatus(workingDir);
                    view.SetRows(fetched.Rows);
                    status = fetched.Error is null ? null : "✘ " + fetched.Error;
                    break;
            }
        }
    }

    /// <summary>
    /// <c>avtui</c>: the media files under <paramref name="target"/> as a navigable list, with single-key capture —
    /// <c>s</c> a still from the middle of the focused clip, <c>g</c> a demo GIF, <c>c</c> a browser-safe MP4 (each
    /// to a free name, never over an existing file), Enter expands a row's full probe detail, <c>r</c> rescans,
    /// <c>q</c> quits. Probing and captures run off the input thread with a live progress line; Esc / q / Ctrl+C
    /// cancels a running capture. After a capture the list is re-probed and the focus stays on the same file.
    /// </summary>
    public static int RunMediaGallery(string target, string? workingDir, CancellationToken stop = default)
    {
        var view = new ListView(ResolveCss("av"), r => r.Properties["BashText"]?.Value?.ToString() ?? string.Empty,
            r => r.Properties["Path"]?.Value?.ToString(), "class", property: null);
        var artifacts = new List<string>();
        string status;

        string[] Footer(int width, string pos) => new[]
        {
            TuiList.Fit(view.Rows.Count == 0 ? status : $"{pos} {status}", width),
            TuiList.Fit("j/k move · Enter detail · s shot · g gif · c clip · r rescan · q quit", width),
        };

        using var term = TuiTerminal.Enter(stop);

        // Probe on a worker so the first frame (and a progress count) is on screen at once.
        bool Rescan()
        {
            var done = 0;
            var total = 0;
            var scan = RunBusy(term, view, Footer, s => status = s,
                () => $"probing {Volatile.Read(ref done)}/{Volatile.Read(ref total)}… (Esc cancels)",
                token => Media.AvGallery.FetchMedia(target, workingDir, artifacts,
                    (d, t) => { Volatile.Write(ref done, d); Volatile.Write(ref total, t); }, token));
            if (scan is null)
            {
                return false; // quit while probing
            }

            view.SetRows(scan.Rows);
            status = scan.Error is not null ? "✘ " + scan.Error : $"{scan.Rows.Count} media file(s) in {target}";
            return true;
        }

        status = "probing…";
        if (!Rescan())
        {
            return 0;
        }

        while (true)
        {
            Draw(term, view, Footer);
            var (kind, key) = term.Next();
            if (kind == TuiInputKind.Quit)
            {
                return 0;
            }

            if (kind != TuiInputKind.Key)
            {
                continue;
            }

            var nav = TuiList.NavOf(key.Key, key.KeyChar);
            if (nav != TuiNav.None)
            {
                view.Navigate(nav, RowsHeight(term, 2));
                continue;
            }

            var action = Media.AvGallery.Decide(key.Key, key.KeyChar);
            switch (action)
            {
                case Media.AvGallery.AvTuiAction.Quit:
                    return 0;
                case Media.AvGallery.AvTuiAction.ToggleExpand:
                    view.ToggleExpand();
                    break;
                case Media.AvGallery.AvTuiAction.Screenshot:
                case Media.AvGallery.AvTuiAction.Gif:
                case Media.AvGallery.AvTuiAction.Clip:
                {
                    if (view.Current is not { } row)
                    {
                        break;
                    }

                    var name = row.Properties["Name"]?.Value?.ToString() ?? string.Empty;
                    var verb = action switch
                    {
                        Media.AvGallery.AvTuiAction.Screenshot => "screenshot",
                        Media.AvGallery.AvTuiAction.Gif => "gif",
                        _ => "clip",
                    };
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    var outcome = RunBusy(term, view, Footer, s => status = s,
                        () => $"{verb} of {name}… {started.Elapsed.TotalSeconds:0.0}s (Esc cancels)",
                        token => Media.AvGallery.Act(action, row, workingDir, token));
                    if (outcome is not { } done)
                    {
                        return 0; // Ctrl+C / pipeline stop while it ran (the encode was cancelled)
                    }

                    if (done.OutputPath is not null)
                    {
                        artifacts.Add(done.OutputPath); // listed even when the gallery was opened on one file
                    }

                    var message = (done.Ok ? "✔ " : "✘ ") + done.Message;
                    if (!Rescan())
                    {
                        return 0;
                    }

                    status = message;
                    break;
                }
                case Media.AvGallery.AvTuiAction.Refresh:
                    if (!Rescan())
                    {
                        return 0;
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Run <paramref name="work"/> off the input thread, redrawing a progress line (from <paramref name="progress"/>)
    /// every 100 ms. Esc or q cancels the work (its token) and waits for it to stop; Ctrl+C / a pipeline stop cancels
    /// it and returns null (the caller quits).
    /// </summary>
    private static T? RunBusy<T>(TuiTerminal term, ListView view, Func<int, string, string[]> footer, Action<string> setStatus,
        Func<string> progress, Func<CancellationToken, T> work)
        where T : class
    {
        using var cts = new CancellationTokenSource();
        var task = Task.Run(() => work(cts.Token));
        var quit = false;
        while (!task.IsCompleted)
        {
            if (term.QuitRequested && !quit)
            {
                quit = true;
                cts.Cancel();
            }

            setStatus(progress());
            Draw(term, view, footer);
            if (Console.KeyAvailable)
            {
                var key = Console.ReadKey(intercept: true);
                if (TuiTerminal.IsCtrlC(key))
                {
                    quit = true;
                    cts.Cancel();
                }
                else if (key.Key is ConsoleKey.Escape or ConsoleKey.Q)
                {
                    cts.Cancel();
                }
            }

            task.Wait(100);
        }

        var result = task.GetAwaiter().GetResult();
        return quit ? default : result;
    }

    /// <summary>Screen lines left for rows once <paramref name="footerLines"/> footer lines are reserved.</summary>
    private static int RowsHeight(TuiTerminal term, int footerLines) => Math.Max(1, term.Height - footerLines);

    /// <summary>Draw one frame: the visible rows, padded so the footer sits on the bottom lines.</summary>
    private static void Draw(TuiTerminal term, ListView view, Func<int, string, string[]> footer)
    {
        var width = term.Width;
        var probe = footer(width, string.Empty);
        var rowsHeight = Math.Max(1, term.Height - probe.Length);
        var lines = view.Render(width, rowsHeight);
        while (lines.Count < rowsHeight)
        {
            lines.Add(string.Empty);
        }

        lines.AddRange(footer(width, view.Position));
        term.Draw(lines);
    }

    /// <summary>
    /// The list behind a TUI: its rows, the focused row (kept by identity across a re-fetch), the expanded rows, and
    /// the scroll position. Renders only the visible window.
    /// </summary>
    internal sealed class ListView
    {
        private readonly IStylesheet _stylesheet;
        private readonly Cascade _cascade;
        private readonly SpectreProjection _projection = new() { TextSelector = NodeText };
        private readonly Func<PSObject, string> _label;
        private readonly Func<PSObject, string?>? _key;
        private readonly string _classProperty;
        private readonly string[]? _property;
        private readonly HashSet<object> _expanded;
        private readonly Dictionary<PSObject, StyledNode> _nodes = new(ReferenceEqualityComparer.Instance);
        private int _first;
        private int _last = -1;

        public ListView(string css, Func<PSObject, string> label, Func<PSObject, string?>? key, string classProperty, string[]? property)
        {
            var registry = StylingProperties.CreateRegistry();
            LayoutProperties.RegisterAll(registry);
            InteractionProperties.RegisterAll(registry);
            // The viewer checked the sheet already (StyledSheet.Check); a recovered sheet still renders.
            _stylesheet = new CssStylesheetParser(new CssSelectorLanguage(), registry).Parse(css).Stylesheet;
            _cascade = new Cascade(registry);
            _label = label;
            _key = key;
            // Rows without a key are identified by reference: two equal values (`seq` prints 1 twice) are two rows.
            _expanded = key is null ? new HashSet<object>(ReferenceEqualityComparer.Instance) : new HashSet<object>();
            _classProperty = classProperty;
            _property = property;
        }

        public List<PSObject> Rows { get; private set; } = new();

        public int Focus { get; private set; }

        public int Top { get; private set; }

        public PSObject? Current => Rows.Count == 0 ? null : Rows[Focus];

        public string Position => TuiList.Position(Focus, Rows.Count, _first, Math.Max(_first, _last));

        /// <summary>Replace the rows (a re-fetch): the focus and the expanded rows follow their identity.</summary>
        public void SetRows(List<PSObject> rows)
        {
            var focusedKey = Current is { } cur ? IdentityOf(cur) : null;
            var old = Focus;
            Rows = rows;
            _nodes.Clear();
            if (_key is not null)
            {
                var keys = rows.Select(r => _key(r)).ToList();
                Focus = Math.Max(0, TuiList.Refocus(keys, focusedKey as string, old));
                var live = keys.Where(k => k is not null).Select(k => (object)k!).ToHashSet();
                _expanded.RemoveWhere(k => !live.Contains(k));
            }
            else
            {
                Focus = rows.Count == 0 ? 0 : Math.Clamp(old, 0, rows.Count - 1);
                _expanded.Clear();
            }
        }

        public void Navigate(TuiNav nav, int page) => Focus = TuiList.Move(Focus, Rows.Count, nav, page);

        public void ToggleExpand()
        {
            if (Current is not { } row || IdentityOf(row) is not { } id)
            {
                return;
            }

            if (!_expanded.Remove(id))
            {
                _expanded.Add(id);
            }
        }

        /// <summary>The visible rows as ANSI lines, at most <paramref name="height"/> of them, none wider than the screen.</summary>
        public List<string> Render(int width, int height)
        {
            if (Rows.Count == 0)
            {
                _first = 0;
                _last = -1;
                return new List<string>();
            }

            Focus = Math.Clamp(Focus, 0, Rows.Count - 1);
            Top = TuiList.ScrollTop(Rows.Count, Focus, Top, Height, height);
            _first = Top;
            _last = TuiList.LastVisible(Rows.Count, Top, Height, height);

            var textWidth = Math.Max(4, width - 1);
            var children = new List<StyledNode>((_last - _first + 1) * 2);
            for (var i = _first; i <= _last; i++)
            {
                var row = Rows[i];
                var node = NodeFor(row);
                var focused = i == Focus;
                node.SetAttribute("Name", TuiList.Fit((focused ? "> " : "  ") + _label(row), textWidth));
                if (focused) { node.AddPseudoState("focused"); } else { node.RemovePseudoState("focused"); }
                var expanded = IdentityOf(row) is { } id && _expanded.Contains(id);
                if (expanded) { node.AddPseudoState("expanded"); } else { node.RemovePseudoState("expanded"); }
                children.Add(node);
                if (expanded)
                {
                    children.Add(BuildDetail(row, _property, _classProperty, textWidth));
                }
            }

            var surface = new StyledNode("Surface");
            surface.SetChildren(children);
            var frame = RenderToAnsi(_projection.Project(surface, _cascade.Compute(surface, _stylesheet)), width);
            var lines = frame.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            return lines.Count > height ? lines.GetRange(0, height) : lines;
        }

        /// <summary>Screen lines a row takes: one, plus one per detail property when it is expanded.</summary>
        private int Height(int index)
        {
            var row = Rows[index];
            return IdentityOf(row) is { } id && _expanded.Contains(id)
                ? 1 + DetailProperties(row, _property, _classProperty).Count()
                : 1;
        }

        // Typed as object on purpose: `_key is null ? row : _key(row)` would convert the string key to a PSObject
        // (PSObject's implicit conversion from string), and a wrapped key never matches the string keys of a re-fetch.
        private object? IdentityOf(PSObject row) => _key is null ? (object)row : _key(row);

        private StyledNode NodeFor(PSObject row)
        {
            if (!_nodes.TryGetValue(row, out var node))
            {
                node = new StyledNode(KindOf(row), id: null, classes: ClassesOf(row, _classProperty)) { Source = row };
                _nodes[row] = node;
            }

            return node;
        }
    }

    /// <summary>Build the collapsed <c>Surface → Row*</c> tree (no Detail) — used by the cmdlet's headless summary.</summary>
    internal static StyledNode BuildSurface(IReadOnlyList<PSObject> rows, string classProperty, string[]? property)
    {
        var surface = new StyledNode("Surface");
        foreach (var row in rows)
        {
            var node = new StyledNode(KindOf(row), id: null, classes: ClassesOf(row, classProperty)) { Source = row };
            node.SetAttribute("Name", Summary(row, property));
            surface.Add(node);
        }

        return surface;
    }

    /// <summary>The <c>Detail</c> container for a row: one <c>DetailLine</c> leaf per shown property.</summary>
    private static StyledNode BuildDetail(PSObject? source, string[]? property, string classProperty, int width)
    {
        var detail = new StyledNode("Detail");
        foreach (var name in DetailProperties(source, property, classProperty))
        {
            var line = new StyledNode("DetailLine", classes: new[] { "key" });
            line.SetAttribute("Name", TuiList.Fit($"    {name}: {CellText(source, name)}", width));
            detail.Add(line);
        }

        return detail;
    }

    /// <summary>Text for a node, by kind: Row summary / DetailLine "key: value"; containers render no text.</summary>
    public static string NodeText(ITreeNode node)
    {
        if (node.Kind is "Surface" or "Detail")
        {
            return string.Empty;
        }

        return node.TryGetAttribute("Name", out var v) ? v?.ToString() ?? string.Empty : string.Empty;
    }

    /// <summary>Render a Spectre renderable to an ANSI frame at <paramref name="width"/> cells (honors NO_COLOR).</summary>
    private static string RenderToAnsi(IRenderable renderable, int width)
    {
        var writer = new StringWriter();
        var noColor = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = noColor ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = noColor ? ColorSystemSupport.NoColors : ColorSystemSupport.Standard,
            Out = new AnsiConsoleOutput(writer),
        });

        console.Profile.Width = Math.Max(1, width);
        console.Write(renderable);
        return writer.ToString().TrimEnd('\r', '\n');
    }

    /// <summary>Resolve a style name / inline CSS / .pcss/.css path to CSS text (plain File.Exists — no PowerShell provider).</summary>
    public static string ResolveCss(string nameOrInline)
    {
        if (nameOrInline.Contains('{') || nameOrInline.Contains('\n'))
        {
            return nameOrInline;
        }

        if (File.Exists(nameOrInline))
        {
            return BashFileSystem.ReadAllTextRaw(nameOrInline);
        }

        return StyledStyles.Resolve(nameOrInline);
    }

    private static string Summary(PSObject row, string[]? property)
    {
        if (property is { Length: > 0 })
        {
            return string.Join("  ", property.Select(p => CellText(row, p)));
        }

        var name = CellText(row, "Name");
        return string.IsNullOrEmpty(name) ? (row.BaseObject?.ToString() ?? row.ToString()) : name;
    }

    private static IEnumerable<string> DetailProperties(PSObject? row, string[]? property, string classProperty)
    {
        if (property is { Length: > 0 })
        {
            return property;
        }

        if (row is null)
        {
            return Array.Empty<string>();
        }

        return row.Properties
            .Where(p => p.IsGettable && !string.Equals(p.Name, classProperty, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name);
    }

    private static string CellText(PSObject? row, string name)
    {
        if (row is null)
        {
            return string.Empty;
        }

        try
        {
            return row.Properties[name]?.Value?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>The Strata Kind of a row: its first type name with the namespace stripped (e.g. System.Diagnostics.Process → Process).</summary>
    public static string KindOf(PSObject row)
    {
        var type = row.TypeNames.Count > 0 ? row.TypeNames[0] : string.Empty;
        var dot = type.LastIndexOf('.');
        return dot >= 0 ? type[(dot + 1)..] : type;
    }

    private static IEnumerable<string> ClassesOf(PSObject row, string classProperty)
    {
        try
        {
            var raw = row.Properties[classProperty]?.Value?.ToString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Array.Empty<string>();
            }

            return raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
