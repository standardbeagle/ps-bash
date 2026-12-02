using System.Text;

namespace PsBash.Cmdlets;

/// <summary>What <see cref="TuiTerminal.Next"/> returned.</summary>
internal enum TuiInputKind
{
    /// <summary>A key to act on.</summary>
    Key,

    /// <summary>The terminal changed size: redraw.</summary>
    Resize,

    /// <summary>Leave the TUI: Ctrl+C, a pipeline stop, or a SIGINT the host delivered.</summary>
    Quit,
}

/// <summary>
/// The terminal a full-screen TUI borrows (<c>Show-Styled</c>, <c>gtui</c>, <c>avtui</c>): alternate screen,
/// hidden cursor, Ctrl+C read as a key. <see cref="Dispose"/> gives every one of those back, exactly once, on every
/// exit path: a normal quit, an exception, a pipeline stop, a SIGINT the process receives (handled as "quit" while
/// the TUI is up, so the <c>finally</c> runs instead of the process dying in the alternate screen), and process exit
/// (SIGTERM / SIGHUP).
/// </summary>
internal sealed class TuiTerminal : IDisposable
{
    private const string EnterSequence = "\x1b[?1049h\x1b[?25l\x1b[H\x1b[2J";

    /// <summary>Clear the alternate screen, leave it, show the cursor.</summary>
    internal const string RestoreSequence = "\x1b[2J\x1b[H\x1b[?1049l\x1b[?25h";

    private readonly CancellationToken _stop;
    private readonly bool _hadTreatCtrlC;
    private readonly Encoding? _previousEncoding;
    private readonly ConsoleCancelEventHandler _onCancelKey;
    private readonly EventHandler _onProcessExit;
    private int _restored;
    private volatile bool _interrupted;
    private int _lastWidth;
    private int _lastHeight;

    private TuiTerminal(CancellationToken stop)
    {
        _stop = stop;
        _onCancelKey = (_, e) =>
        {
            // A SIGINT reached this process while the TUI owns the screen: quit the TUI (the loop sees it within one
            // poll) and keep the process alive so the terminal is restored.
            e.Cancel = true;
            _interrupted = true;
        };
        _onProcessExit = (_, _) => Restore();

        // Read Ctrl+C as a key (it quits), so the terminal never sends SIGINT for it while the TUI is up.
        try
        {
            _hadTreatCtrlC = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
        }
        catch
        {
            // not a console that supports it (redirected / unsupported host): Ctrl+C then arrives as CancelKeyPress
        }

        // A Windows console whose output code page is not UTF-8 best-fits non-ASCII text (row names) to '?'.
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (Console.OutputEncoding.CodePage != 65001)
                {
                    _previousEncoding = Console.OutputEncoding;
                    Console.OutputEncoding = Encoding.UTF8; // the console writer drops the preamble
                }
            }
            catch
            {
                _previousEncoding = null;
            }
        }

        Console.CancelKeyPress += _onCancelKey;
        AppDomain.CurrentDomain.ProcessExit += _onProcessExit;
        Console.Write(EnterSequence);
        (_lastWidth, _lastHeight) = Size();
    }

    /// <summary>Take the terminal. Dispose (a <c>using</c>) gives it back.</summary>
    public static TuiTerminal Enter(CancellationToken stop) => new(stop);

    /// <summary>A SIGINT arrived or the pipeline is stopping: the TUI must quit.</summary>
    public bool QuitRequested => _interrupted || _stop.IsCancellationRequested;

    /// <summary>The window width in cells (80 when unknown).</summary>
    public int Width => Size().Width;

    /// <summary>The window height in lines (24 when unknown).</summary>
    public int Height => Size().Height;

    /// <summary>Draw a whole frame: each line overwrites the old one in place (no full clear, so no flicker).</summary>
    public void Draw(IReadOnlyList<string> lines)
    {
        var sb = new StringBuilder("\x1b[H");
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                sb.Append("\r\n");
            }

            sb.Append(lines[i]).Append("\x1b[0m\x1b[K");
        }

        sb.Append("\x1b[J");
        Console.Write(sb.ToString());
    }

    /// <summary>
    /// Wait for the next thing the TUI must handle: a key, a resize (polled every 25 ms, so the frame follows the
    /// window without waiting for a key), or a reason to quit.
    /// </summary>
    public (TuiInputKind Kind, ConsoleKeyInfo Key) Next()
    {
        while (true)
        {
            if (_interrupted || _stop.IsCancellationRequested)
            {
                return (TuiInputKind.Quit, default);
            }

            bool available;
            try
            {
                available = Console.KeyAvailable;
            }
            catch (InvalidOperationException)
            {
                return (TuiInputKind.Quit, default); // stdin stopped being a console
            }

            if (available)
            {
                var key = Console.ReadKey(intercept: true);
                if (IsCtrlC(key))
                {
                    return (TuiInputKind.Quit, key);
                }

                return (TuiInputKind.Key, key);
            }

            var (w, h) = Size();
            if (w != _lastWidth || h != _lastHeight)
            {
                _lastWidth = w;
                _lastHeight = h;
                return (TuiInputKind.Resize, default);
            }

            Thread.Sleep(25);
        }
    }

    /// <summary>Ctrl+C read as a key: the key itself, or the ETX byte a raw terminal delivers.</summary>
    internal static bool IsCtrlC(ConsoleKeyInfo key)
        => key.KeyChar == '\x03' || (key.Key == ConsoleKey.C && (key.Modifiers & ConsoleModifiers.Control) != 0);

    public void Dispose()
    {
        Restore();
        Console.CancelKeyPress -= _onCancelKey;
        AppDomain.CurrentDomain.ProcessExit -= _onProcessExit;
    }

    private void Restore()
    {
        if (Interlocked.Exchange(ref _restored, 1) != 0)
        {
            return;
        }

        try { Console.Write(RestoreSequence); } catch { /* the terminal is gone */ }
        try { Console.CursorVisible = true; } catch { /* unsupported host */ }
        try { Console.TreatControlCAsInput = _hadTreatCtrlC; } catch { /* unsupported host */ }
        if (_previousEncoding is not null)
        {
            try { Console.OutputEncoding = _previousEncoding; } catch { /* unsupported host */ }
        }
    }

    private static (int Width, int Height) Size()
    {
        int w, h;
        try
        {
            w = Console.WindowWidth;
            h = Console.WindowHeight;
        }
        catch
        {
            return (80, 24);
        }

        return (w > 0 ? w : 80, h > 0 ? h : 24);
    }
}
