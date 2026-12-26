using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PsBash.Core.Platform;

namespace PsBash.Shell.Pty;

/// <summary>
/// PTY-5: launcher-side terminal-signal forwarding. The follow-on PTY-3
/// explicitly deferred.
///
/// <para>The launcher holds the user's real tty, so terminal signals arrive at the <i>launcher</i>, never at the host.
/// In raw mode a typed Ctrl-C or Ctrl-Z is a byte and goes through the pump; what arrives as a signal is a window resize,
/// and a <c>SIGINT</c> / <c>SIGTSTP</c> somebody sends (<c>kill</c>) or the tty raises once raw mode was left. This type
/// installs launcher-side handlers for the lifetime of the raw-mode host child and re-delivers:</para>
///
/// <list type="bullet">
///   <item><description><b>POSIX</b> <c>SIGINT</c> / <c>SIGTSTP</c> →
///     the host's process group, through <see cref="PtySpawner.SignalGroup"/>,
///     which sends nothing once the host was waited for.</description></item>
///   <item><description><b>POSIX</b> <c>SIGWINCH</c> → read the launcher tty's
///     window size via <c>ioctl(TIOCGWINSZ)</c> and push it onto the PTY
///     master via <see cref="IPty.Resize"/> (which issues
///     <c>ioctl(TIOCSWINSZ)</c>). The kernel then sends <c>SIGWINCH</c> to the
///     host through the slave so TUI apps repaint.</description></item>
///   <item><description><b>Windows</b> Ctrl-C: ConPTY auto-translates the
///     console Ctrl-C into a <c>CTRL_C_EVENT</c> delivered to the attached
///     host, which surfaces as <c>Console.CancelKeyPress</c> there — the
///     launcher does <i>not</i> re-inject it. The launcher only installs a
///     console-control handler that <b>suppresses</b> its own default
///     terminate-on-Ctrl-C so the launcher process survives long enough to
///     keep pumping bytes. For resize, a lightweight poll watches
///     <c>Console.WindowWidth/Height</c> and calls <see cref="IPty.Resize"/>
///     (ConPTY's <c>ResizePseudoConsole</c>). See the Ctrl-C vs Ctrl-Break
///     matrix in <c>docs/specs/pty.md</c>.</description></item>
/// </list>
///
/// <para><b>Lifecycle:</b> like <see cref="TerminalMode"/>, this is a
/// save-set-restore <see cref="IDisposable"/> scope. The launcher enters it
/// inside the same <c>using</c> region as the raw-mode scope and disposes it
/// in the outer <c>finally</c> so a crashed pump still removes the handlers
/// and the user's parent shell regains normal Ctrl-C behaviour. An inactive
/// scope (non-tty launcher stdin) installs nothing and disposes as a no-op.</para>
///
/// <para><b>AOT:</b> the launcher publishes with <c>PublishAot=true</c>. POSIX signals come through
/// <see cref="PosixSignalRegistration"/>: no runtime codegen, no reflection, and the handlers are ordinary code on a
/// thread-pool thread, so they may take a lock.</para>
/// </summary>
internal sealed class SignalForwarder : IDisposable, IAsyncDisposable
{
    private readonly List<IDisposable> _registrations = new();
    private readonly Action _detach;
    private readonly Func<ValueTask> _detachAsync;
    private int _disposed;

    /// <summary>
    /// Count of <c>SIGINT</c> signals forwarded to the host process group.
    /// Read by the launcher's prompt renderer to know the host was
    /// interrupted (see <c>HostProtocol.SignalDeliveredPrefix</c>).
    /// </summary>
    public int SigintDeliveredCount => Volatile.Read(ref _sigintCount);
    private int _sigintCount;

    /// <summary>
    /// Count of <c>SIGTSTP</c> (Ctrl-Z) signals forwarded to the host process
    /// group. POSIX only; always 0 on Windows.
    /// </summary>
    public int SigtstpDeliveredCount => Volatile.Read(ref _sigtstpCount);
    private int _sigtstpCount;

    /// <summary>
    /// Count of <c>SIGWINCH</c> resize events propagated to the PTY master.
    /// </summary>
    public int WinchForwardedCount => Volatile.Read(ref _winchCount);
    private int _winchCount;
    private readonly object _resizing = new();

    /// <summary>Whether this scope installed any handlers.</summary>
    public bool IsActive { get; }

    private SignalForwarder(bool active, Action detach, Func<ValueTask>? detachAsync = null)
    {
        IsActive = active;
        _detach = detach;
        _detachAsync = detachAsync ?? (() =>
        {
            detach();
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>
    /// Inactive scope: installs nothing, disposes as a no-op. Returned when
    /// the launcher's stdin is not a tty (driven by a pipe / test harness) so
    /// there are no terminal signals to forward.
    /// </summary>
    public static SignalForwarder Inactive { get; } = new(active: false, detach: static () => { });

    /// <summary>
    /// Install launcher-side signal forwarding for the lifetime of a raw-mode
    /// host child.
    /// </summary>
    /// <param name="signalHost">
    /// Sends a signal (the OS's number) to the host's process group and says whether it did:
    /// <see cref="PtySpawner.SignalGroup"/>. POSIX only.
    /// </param>
    /// <param name="pty">
    /// The PTY whose master receives resize updates on <c>SIGWINCH</c>.
    /// </param>
    /// <param name="isLauncherStdinTty">
    /// Whether the launcher's own stdin is a real terminal. When
    /// <c>false</c> (pipe-driven launcher, test host) an <see cref="Inactive"/>
    /// scope is returned — there is no controlling tty to receive signals.
    /// </param>
    public static SignalForwarder Install(Func<int, bool> signalHost, IPty pty, bool isLauncherStdinTty)
    {
        ArgumentNullException.ThrowIfNull(signalHost);
        ArgumentNullException.ThrowIfNull(pty);

        if (!isLauncherStdinTty)
            return Inactive;

        if (OperatingSystem.IsWindows())
            return InstallWindows(pty);

        return InstallPosix(signalHost, pty);
    }

    // ------------------------------------------------------------------
    // POSIX
    // ------------------------------------------------------------------

    [UnsupportedOSPlatform("windows")]
    private static SignalForwarder InstallPosix(Func<int, bool> signalHost, IPty pty)
    {
        var self = new SignalForwarder(active: true, detach: static () => { });

        // Cancel: the signal's own action is not taken here. The launcher must neither end nor stop; stopped, it would no
        // longer pump the host's output.
        self._registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            if (signalHost(OsSignals.ToNative(OsSignals.SIGINT))) Interlocked.Increment(ref self._sigintCount);
        }));
        self._registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGTSTP, ctx =>
        {
            ctx.Cancel = true;
            if (signalHost(OsSignals.ToNative(OsSignals.SIGTSTP))) Interlocked.Increment(ref self._sigtstpCount);
        }));
        self._registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ => self.ForwardWinch(pty)));

        // Prime the PTY with the launcher's current window size: a resize that
        // happened between PTY allocation and handler install would otherwise
        // be missed until the next SIGWINCH.
        self.ForwardWinch(pty);

        return self;
    }

    /// <summary>
    /// Read the launcher tty's current window size (<c>TIOCGWINSZ</c> on
    /// stdin) and push it onto the PTY master (<c>TIOCSWINSZ</c> via
    /// <see cref="IPty.Resize"/>). Best-effort: a non-tty stdin or a closed
    /// PTY yields a silent no-op.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private void ForwardWinch(IPty pty)
    {
        // Two handlers may run at once: read and set are one step, or the older size could be set last.
        lock (_resizing)
        {
            if (!PsBash.Core.Platform.TerminalIoctl.TryGetWindowSize(0, out ushort cols, out ushort rows, out _))
                return;
            if (cols is 0 or > (ushort)short.MaxValue || rows is 0 or > (ushort)short.MaxValue) return;

            try
            {
                pty.Resize((short)cols, (short)rows);
                Interlocked.Increment(ref _winchCount);
            }
            catch
            {
                // PTY disposed mid-resize, or master fd closed. The host child is
                // on its way out; dropping the resize is the correct fallback.
            }
        }
    }

    // ------------------------------------------------------------------
    // Windows
    // ------------------------------------------------------------------

    [SupportedOSPlatform("windows")]
    private static SignalForwarder InstallWindows(IPty pty)
    {
        // Ctrl-C: ConPTY already routes the console CTRL_C_EVENT to the
        // attached host (Console.CancelKeyPress fires there). The launcher
        // must only stop ITS OWN default behaviour of terminating on Ctrl-C,
        // otherwise the launcher dies and byte pumping stops. We install a
        // console control handler that returns TRUE for CTRL_C_EVENT and
        // CTRL_BREAK_EVENT (handled = "don't run the default terminator") and
        // FALSE for CTRL_CLOSE/LOGOFF/SHUTDOWN (let the system tear us down).
        //
        // Ctrl-C vs Ctrl-Break matrix (see docs/specs/pty.md):
        //   CTRL_C_EVENT      → ConPTY delivers to host; launcher suppresses
        //                       its own terminate. Host cancels the pipeline.
        //   CTRL_BREAK_EVENT  → also crosses the ConPTY boundary cleanly; some
        //                       console hosts only deliver Ctrl-Break, so we
        //                       suppress the launcher default for it too.
        //   CTRL_CLOSE_EVENT  → window closing; do NOT suppress — the launcher
        //                       and host should both exit.
        var handler = new WindowsNative.HandlerRoutine(ctrlType =>
        {
            return ctrlType is WindowsNative.CTRL_C_EVENT or WindowsNative.CTRL_BREAK_EVENT;
        });

        if (!WindowsNative.SetConsoleCtrlHandler(handler, add: true))
        {
            // No console (redirected) — nothing to forward. Inactive scope.
            return Inactive;
        }

        // Resize: Windows has no SIGWINCH. Poll Console.WindowWidth/Height on a
        // background loop and push deltas onto the ConPTY via IPty.Resize
        // (ResizePseudoConsole). The poll is cancelled on dispose.
        var cts = new CancellationTokenSource();
        SignalForwarder? self = null;

        var pollTask = Task.Run(async () =>
        {
            short lastCols = 0, lastRows = 0;
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        int w = Console.WindowWidth;
                        int h = Console.WindowHeight;
                        if (w > 0 && w <= short.MaxValue && h > 0 && h <= short.MaxValue)
                        {
                            short cols = (short)w, rows = (short)h;
                            if (cols != lastCols || rows != lastRows)
                            {
                                lastCols = cols;
                                lastRows = rows;
                                pty.Resize(cols, rows);
                                if (self is not null)
                                    Interlocked.Increment(ref self._winchCount);
                            }
                        }
                    }
                    catch
                    {
                        // No console / PTY disposed — stop polling.
                        break;
                    }

                    // 150 ms cadence: resize is a low-frequency, human-driven
                    // event; this is responsive without busy-spinning.
                    await Task.Delay(150, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { /* disposed */ }
        });

        void Detach()
        {
            WindowsNative.SetConsoleCtrlHandler(handler, add: false);
            cts.Cancel();
            _ = pollTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            // Keep the delegate rooted until detach so the GC cannot collect
            // it while the OS still holds the native function pointer.
            GC.KeepAlive(handler);
        }

        async ValueTask DetachAsync()
        {
            WindowsNative.SetConsoleCtrlHandler(handler, add: false);
            cts.Cancel();
            try { await pollTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch { /* best-effort */ }
            cts.Dispose();
            GC.KeepAlive(handler);
        }

        self = new SignalForwarder(active: true, Detach, DetachAsync);
        return self;
    }

    // ------------------------------------------------------------------
    // Dispose
    // ------------------------------------------------------------------

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _detach(); }
        catch { /* best-effort: a launcher tearing down must not throw here */ }
        DisposeRegistrations();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _detachAsync().ConfigureAwait(false); }
        catch { /* best-effort: a launcher tearing down must not throw here */ }
        DisposeRegistrations();
    }

    private void DisposeRegistrations()
    {
        foreach (var r in _registrations)
        {
            try { r.Dispose(); } catch { /* best-effort */ }
        }
        _registrations.Clear();
    }

    // ------------------------------------------------------------------
    // Windows kernel32
    // ------------------------------------------------------------------

    [SupportedOSPlatform("windows")]
    private static class WindowsNative
    {
        public const uint CTRL_C_EVENT = 0;
        public const uint CTRL_BREAK_EVENT = 1;
        public const uint CTRL_CLOSE_EVENT = 2;

        // The handler is marshalled as a native function pointer. [DllImport]
        // (not [LibraryImport]) is used here because the source generator does
        // not marshal delegate parameters; classic [DllImport] delegate
        // marshalling is AOT-safe (the delegate type is statically known, no
        // runtime codegen) and the ILC compiler handles the reverse P/Invoke
        // stub at publish time.
        [return: MarshalAs(UnmanagedType.Bool)]
        public delegate bool HandlerRoutine(uint dwCtrlType);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetConsoleCtrlHandler(
            HandlerRoutine handlerRoutine,
            [MarshalAs(UnmanagedType.Bool)] bool add);
    }
}
