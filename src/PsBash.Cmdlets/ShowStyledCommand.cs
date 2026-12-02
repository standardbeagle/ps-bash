using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Interactive counterpart to <see cref="FormatStyledCommand"/>: renders a pipeline of objects as a
/// full-screen, navigable list where each row expands to a detail block, driven by the same Strata
/// stylesheets (<c>fs</c> / <c>procsvc</c> / <c>object</c> / <c>error</c>) through Strata's Spectre
/// projection and a single-key loop (see <see cref="StyledInteractiveSession"/>).
/// </summary>
/// <remarks>
/// <para><b>Not a terminal</b> (stdout piped, captured or redirected — <c>| cat</c>, <c>$(…)</c>, <c>&gt; f</c> — or
/// stdin not the terminal, or no console at all: tests, CI, <c>ps-bash -c</c>): the viewer does not open and the
/// objects pass through unchanged, as <c>less</c> passes text through when its output is not a terminal. Data is never
/// swallowed (<see cref="TuiList.WhyNotInteractive(PSCmdlet, bool)"/>). <b>A terminal</b>: the navigable viewer runs
/// in process and gives the terminal back on q / Esc / Ctrl+C, an error or a pipeline stop.</para>
/// </remarks>
[Cmdlet(VerbsCommon.Show, "Styled")]
[OutputType(typeof(PSObject))]
public sealed class ShowStyledCommand : BashCmdlet
{
    private readonly CancellationTokenSource _stop = new();

    /// <summary>The stylesheet name (<c>fs</c>, <c>procsvc</c>, <c>object</c>, <c>error</c>, …), inline CSS, or a .pcss/.css path. Omitted → auto-picked from the first row's kind.</summary>
    [Parameter(Position = 0)]
    [Alias("Style", "Stylesheet")]
    public string? Css { get; set; }

    /// <summary>The objects to display.</summary>
    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    /// <summary>Properties shown in the collapsed summary line, in order. Omitted → Name / ToString.</summary>
    [Parameter]
    public string[]? Property { get; set; }

    /// <summary>Property supplying class labels (space-separated). Default <c>class</c>.</summary>
    [Parameter]
    public string ClassProperty { get; set; } = "class";

    private readonly List<PSObject> _rows = new();

    /// <inheritdoc/>
    protected override void ProcessRecord()
    {
        if (InputObject is not null)
        {
            _rows.Add(InputObject);
        }
    }

    protected override void StopProcessing() => _stop.Cancel();

    /// <inheritdoc/>
    protected override void EndProcessing()
    {
        if (_rows.Count == 0)
        {
            return;
        }

        if (TuiList.WhyNotInteractive(this, viewsPipelineInput: true) is not null)
        {
            // Not a terminal: pass the objects through, so `Show-Styled | cat` and `$(… | Show-Styled)` keep the data.
            foreach (var row in _rows)
            {
                WriteObject(row);
            }

            return;
        }

        // A sheet path resolves against the CURRENT LOCATION (`Show-Styled ..\x.pcss`), not the process directory: read
        // it here and hand the viewer the CSS text.
        string styleName;
        try
        {
            styleName = string.IsNullOrEmpty(Css)
                ? StyledStyles.AutoStyleForKind(StyledInteractiveSession.KindOf(_rows[0]))
                : StylesheetText(SessionState.Path, Css!);
        }
        catch (StyledSheetException ex)
        {
            FileSystemHelpers.WriteBashError(this, $"Show-Styled: {ex.Message}");
            return;
        }

        // The viewer parses its sheet itself; a bad one is an error here, before the screen is taken (Strata would
        // otherwise drop the bad declaration without a word).
        var problems = StyledSheet.Check(StyledSheet.Label(string.IsNullOrEmpty(Css) ? styleName : Css),
            StyledInteractiveSession.ResolveCss(styleName));
        if (problems.Count > 0)
        {
            FileSystemHelpers.WriteBashError(this, $"Show-Styled: {string.Join("\n", problems)}");
            return;
        }

        StyledInteractiveSession.RunInteractive(_rows, styleName, ClassProperty,
            SummaryProperties(_rows, StyledRenderer.SplitProperties(Property)), _stop.Token);
    }

    /// <summary>
    /// The stylesheet argument for the viewer: inline CSS and sheet names unchanged; a path (resolved against
    /// <paramref name="path"/>'s current location) read to its CSS text. A path-looking value that does not exist is
    /// an error rather than a sheet name.
    /// </summary>
    internal static string StylesheetText(PathIntrinsics path, string value)
    {
        if (value.Contains('{') || value.Contains('\n'))
        {
            return value;
        }

        string? resolved = null;
        try
        {
            resolved = ProviderPaths.Unresolved(path, BashRuntime.MapPath(value));
        }
        catch (Exception ex) when (ex is System.Management.Automation.DriveNotFoundException or ProviderNotFoundException or ItemNotFoundException
                                       or NotSupportedException or ArgumentException or PSInvalidOperationException)
        {
            // Not a provider path: a sheet name.
        }

        if (resolved is not null && File.Exists(resolved))
        {
            return BashFileSystem.ReadAllTextRaw(resolved);
        }

        if (value.Contains('/') || value.Contains('\\')
            || value.EndsWith(".pcss", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
        {
            throw new StyledSheetException($"{value}: No such file or directory");
        }

        return value;
    }

    /// <summary>
    /// The columns of the viewer's one-line summary: <paramref name="property"/> when given; else, for rows with no
    /// <c>Name</c> (git status/log rows, ping replies), the first row's <c>DefaultDisplayPropertySet</c>; else null (the
    /// viewer shows <c>Name</c>). Without this, a row with no <c>Name</c> was a blank line.
    /// </summary>
    internal static string[]? SummaryProperties(IReadOnlyList<PSObject> rows, string[]? property)
    {
        if (property is { Length: > 0 })
        {
            return property;
        }

        if (rows.Count == 0 || rows[0].Properties["Name"] is not null)
        {
            return null;
        }

        var names = StyledRenderer.DefaultDisplayProperties(rows[0])
                    ?? rows[0].Properties.Where(p => p.IsGettable && p.Name is not "class" and not "BashText")
                        .Select(p => p.Name).Take(4).ToArray();
        return names.Length > 0 ? names : null;
    }

    protected override void DisposeResources() => _stop.Dispose();
}
