using System.Management.Automation;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>A navigation intent common to every list TUI (Show-Styled, gtui, avtui).</summary>
internal enum TuiNav
{
    None,
    Up,
    Down,
    PageUp,
    PageDown,
    Home,
    End,
}

/// <summary>
/// The terminal-free logic shared by the list TUIs (<c>Show-Styled</c>, <c>gtui</c>, <c>avtui</c>): which row has
/// the focus after the list is re-fetched, which rows fit on the screen, how a row's text is made to fit one screen
/// line, and when a TUI may take the terminal at all. Pure functions (apart from <see cref="WhyNotInteractive"/>,
/// which reads the console's redirection state), so every rule here is unit-tested without a terminal.
/// </summary>
internal static class TuiList
{
    /// <summary>
    /// The index of the row whose identity is <paramref name="key"/>, so the focus stays on the same file when a
    /// re-fetch inserts, removes or re-sorts rows. A row that is gone falls back to <paramref name="fallback"/>,
    /// clamped to the new list. -1 only for an empty list.
    /// </summary>
    public static int Refocus(IReadOnlyList<string?> keys, string? key, int fallback)
    {
        if (keys.Count == 0)
        {
            return -1;
        }

        if (key is not null)
        {
            for (var i = 0; i < keys.Count; i++)
            {
                if (string.Equals(keys[i], key, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        return Math.Clamp(fallback, 0, keys.Count - 1);
    }

    /// <summary>Map a key to a navigation intent: arrows, j/k, PageUp/PageDown, Home/End.</summary>
    public static TuiNav NavOf(ConsoleKey key, char ch) => (key, ch) switch
    {
        (ConsoleKey.DownArrow, _) or (_, 'j') => TuiNav.Down,
        (ConsoleKey.UpArrow, _) or (_, 'k') => TuiNav.Up,
        (ConsoleKey.PageDown, _) => TuiNav.PageDown,
        (ConsoleKey.PageUp, _) => TuiNav.PageUp,
        (ConsoleKey.Home, _) => TuiNav.Home,
        (ConsoleKey.End, _) => TuiNav.End,
        _ => TuiNav.None,
    };

    /// <summary>The focus after a navigation intent, clamped to the list (<paramref name="page"/> rows per page).</summary>
    public static int Move(int focus, int count, TuiNav nav, int page)
    {
        if (count <= 0)
        {
            return 0;
        }

        page = Math.Max(1, page);
        var next = nav switch
        {
            TuiNav.Up => focus - 1,
            TuiNav.Down => focus + 1,
            TuiNav.PageUp => focus - page,
            TuiNav.PageDown => focus + page,
            TuiNav.Home => 0,
            TuiNav.End => count - 1,
            _ => focus,
        };
        return Math.Clamp(next, 0, count - 1);
    }

    /// <summary>
    /// The first row to draw so the focused row is on screen. <paramref name="height"/> gives each row's line count
    /// (1, plus its detail lines when expanded); <paramref name="available"/> is the number of screen lines for rows.
    /// The view moves only as far as it must (no jump when the focus is already visible), and it never leaves empty
    /// lines at the bottom while rows above the top could fill them (after a collapse or a taller terminal).
    /// </summary>
    public static int ScrollTop(int count, int focus, int top, Func<int, int> height, int available)
    {
        if (count <= 0)
        {
            return 0;
        }

        available = Math.Max(1, available);
        focus = Math.Clamp(focus, 0, count - 1);
        top = Math.Clamp(top, 0, count - 1);

        if (focus < top)
        {
            top = focus;
        }
        else
        {
            // The lowest top that still shows the focus row: walk up from it until the lines run out (O(screen), so
            // End on a 10k-row list costs the same as one step). A focus row taller than the screen is its own top.
            var used = 0;
            var t = focus;
            while (t >= 0)
            {
                used += Math.Max(1, height(t));
                if (used > available)
                {
                    break;
                }

                t--;
            }

            top = Math.Max(top, Math.Min(focus, t + 1));
        }

        // Fill from above when the rows from the top to the end leave room.
        while (top > 0 && TailFits(top - 1, count, height, available))
        {
            top--;
        }

        return top;
    }

    /// <summary>Do rows <paramref name="from"/>..end fit in <paramref name="available"/> lines? Stops counting early.</summary>
    private static bool TailFits(int from, int count, Func<int, int> height, int available)
    {
        var sum = 0;
        for (var i = from; i < count; i++)
        {
            sum += Math.Max(1, height(i));
            if (sum > available)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The last row (inclusive) that fits from <paramref name="top"/>; at least <paramref name="top"/> itself.</summary>
    public static int LastVisible(int count, int top, Func<int, int> height, int available)
    {
        if (count <= 0)
        {
            return -1;
        }

        var used = 0;
        var last = top;
        for (var i = top; i < count; i++)
        {
            used += Math.Max(1, height(i));
            if (used > available && i > top)
            {
                break;
            }

            last = i;
        }

        return last;
    }

    /// <summary>
    /// The position indicator: <c>[12/50]</c> when every row fits, <c>[12/50 rows 3-25]</c> when the list scrolls.
    /// ASCII only, so a console whose output code page is not UTF-8 still shows it intact.
    /// </summary>
    public static string Position(int focus, int count, int first, int last)
    {
        if (count <= 0)
        {
            return "[0/0]";
        }

        var head = $"[{focus + 1}/{count}";
        return first > 0 || last < count - 1 ? $"{head} rows {first + 1}-{last + 1}]" : head + "]";
    }

    /// <summary>
    /// One screen line of text: control characters (a file named <c>new\nline.txt</c>) are shown escaped instead of
    /// breaking the row in two, and text wider than <paramref name="width"/> terminal cells is cut with <c>…</c>, so a
    /// row never wraps and the viewport arithmetic stays exact.
    /// </summary>
    public static string Fit(string? text, int width)
    {
        var escaped = EscapeControls(text ?? string.Empty);
        if (width <= 0)
        {
            return string.Empty;
        }

        if (TextWidth.Of(escaped) <= width)
        {
            return escaped;
        }

        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in escaped.EnumerateRunes())
        {
            var w = TextWidth.Of(rune.ToString());
            if (used + w > width - 1)
            {
                break;
            }

            sb.Append(rune.ToString());
            used += w;
        }

        return sb.Append('…').ToString();
    }

    /// <summary>Show C0 controls and DEL as C-style escapes (<c>\n</c>, <c>\t</c>, <c>\x1b</c>).</summary>
    public static string EscapeControls(string text)
    {
        var clean = true;
        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7F)
            {
                clean = false;
                break;
            }
        }

        if (clean)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            sb.Append(c switch
            {
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when c < 0x20 || c == 0x7F => $"\\x{(int)c:x2}",
                _ => c.ToString(),
            });
        }

        return sb.ToString();
    }

    /// <summary>
    /// Why a full-screen TUI must NOT take the terminal for this command, or null when it may. The rule, the same for
    /// every TUI: keys come from the terminal and the screen is the terminal, so the command's stdin must be the
    /// terminal (no <c>&lt; file</c> / <c>&lt; /dev/null</c> / here-string scope, no data piped in unless the TUI
    /// is a viewer of that data) and its stdout must be the terminal (the last stage of its pipeline, not feeding
    /// <c>| cat</c>, a <c>$(…)</c> capture or a <c>&gt; file</c> redirect, all of which add a stage after it).
    /// </summary>
    public static string? WhyNotInteractive(PSCmdlet cmdlet, bool viewsPipelineInput)
    {
        var inv = cmdlet.MyInvocation;
        return WhyNotInteractive(
            stdinRedirected: Console.IsInputRedirected,
            stdinScope: SharedStdin.Get(cmdlet.SessionState) is not null,
            pipedInput: !viewsPipelineInput && inv.ExpectingInput,
            stdoutRedirected: Console.IsOutputRedirected,
            pipelinePosition: inv.PipelinePosition,
            pipelineLength: inv.PipelineLength,
            enclosingStageFeedsAnother: EnclosingStageFeedsAnother());
    }

    /// <summary>
    /// Is the command inside a script block whose own output feeds another stage? The emitter wraps a body that may
    /// change shell state in <c>&amp; { … }</c>, so in <c>x=$(cd /; gtui)</c> or <c>{ gtui; } &gt; f</c> the TUI is
    /// the last stage of the INNER pipeline while the block itself is piped into <c>ConvertTo-BashCapture</c> /
    /// <c>Invoke-BashRedirect</c>. Each script frame's invocation says where that block sits in its caller's pipeline.
    /// </summary>
    internal static bool EnclosingStageFeedsAnother()
    {
        // `gtui | cat` when PIPESTATUS is read: each stage is a script block run by Invoke-BashPipeStage.
        if (InvokeBashPipeStageCommand.RunningStageFeedsAnother)
        {
            return true;
        }

        try
        {
            var frames = System.Management.Automation.Runspaces.Runspace.DefaultRunspace?.Debugger?.GetCallStack();
            if (frames is null)
            {
                return false;
            }

            var positions = new List<(int Position, int Length)>();
            foreach (var frame in frames)
            {
                positions.Add(frame.InvocationInfo is { } at ? (at.PipelinePosition, at.PipelineLength) : (0, 0));
            }

            return AnyFrameFeedsAnother(positions);
        }
        catch (Exception ex) when (ex is PSInvalidOperationException or InvalidOperationException or NotSupportedException)
        {
            // no call stack to read: decide on this command's own position
        }

        return false;
    }

    /// <summary>
    /// The frame rule behind <see cref="EnclosingStageFeedsAnother"/>, innermost frame first. The outermost frame is the
    /// line the host was given, and a host pipes that line into its own output (pwsh's ConsoleHost runs
    /// <c>&lt;line&gt; | Out-Default</c>, so <c>1..50 | Show-Styled</c> typed at a pwsh prompt sits at 1 of 2): it never
    /// counts. A capture or redirect the script itself wrote is always a frame inside it.
    /// </summary>
    internal static bool AnyFrameFeedsAnother(IReadOnlyList<(int Position, int Length)> innermostFirst)
    {
        for (var i = 0; i < innermostFirst.Count - 1; i++)
        {
            var (position, length) = innermostFirst[i];
            if (length > 0 && position < length)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The decision behind <see cref="WhyNotInteractive(PSCmdlet, bool)"/>, on plain facts (unit-tested).</summary>
    public static string? WhyNotInteractive(
        bool stdinRedirected, bool stdinScope, bool pipedInput, bool stdoutRedirected, int pipelinePosition, int pipelineLength,
        bool enclosingStageFeedsAnother = false)
    {
        if (stdinRedirected || stdinScope || pipedInput)
        {
            return "stdin is not a terminal";
        }

        if (stdoutRedirected || pipelinePosition < pipelineLength || enclosingStageFeedsAnother)
        {
            return "stdout is not a terminal";
        }

        return null;
    }
}
