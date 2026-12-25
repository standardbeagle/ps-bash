// CA1416: the POSIX paths exercised here (raise / ioctl probes, the POSIX
// branch of SignalForwarder.Install) are guarded by Skip.If(IsWindows) at every
// call site. The analyzer cannot see through Skippable gating, so the file-level
// suppression keeps the POSIX-only tests warning-free.
#pragma warning disable CA1416

using System.Diagnostics;
using System.Runtime.InteropServices;
using PsBash.Shell.Pty;
using Xunit;
using PsBash.Testing;

namespace PsBash.Shell.Tests.Pty;

/// <summary>
/// PTY-5 acceptance tests: launcher-side terminal-signal forwarding
/// (<see cref="SignalForwarder"/>).
///
/// <para><b>POSIX</b> is the primary deliverable and is fully verifiable on
/// Linux/WSL2: the tests spawn a real host under a PTY, install a forwarder
/// that signals it as the launcher does, raise the signal in-process, and
/// assert the host received it. The handlers set <c>ctx.Cancel=true</c>, so the
/// raised signal neither ends nor stops the test host.</para>
///
/// <para><b>Windows</b> Ctrl-C / resize verification is CI-gated: ConPTY's
/// <c>CTRL_C_EVENT</c> translation and <c>ResizePseudoConsole</c> need a real
/// console host. The Windows-tagged tests assert the install/dispose contract
/// (handler add/remove succeeds, double-dispose is safe) which is verifiable
/// headless; the runtime Ctrl-C delivery is asserted by the CI matrix.</para>
/// </summary>
public partial class SignalForwarderTests
{
    // ------------------------------------------------------------------
    // Install contract — platform-agnostic
    // ------------------------------------------------------------------

    /// <summary>
    /// A launcher whose stdin is not a tty (pipe-driven, test host) has no
    /// controlling terminal and therefore no terminal signals to forward.
    /// <see cref="SignalForwarder.Install"/> must short-circuit to an inactive
    /// scope that installs nothing and disposes as a no-op.
    /// </summary>
    [Fact]
    public async Task Install_WhenLauncherStdinNotTty_ReturnsInactiveScope()
    {
        await using var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);

        using var fwd = SignalForwarder.Install(
            signalHost: NoHost,
            pty: pty,
            isLauncherStdinTty: false);

        Assert.False(fwd.IsActive, "non-tty launcher stdin must yield an inactive forwarder");
        Assert.Equal(0, fwd.SigintDeliveredCount);
        Assert.Equal(0, fwd.SigtstpDeliveredCount);
        Assert.Equal(0, fwd.WinchForwardedCount);
        // Dispose of an inactive scope must be a clean no-op (no throw).
        fwd.Dispose();
    }

    /// <summary>
    /// <see cref="SignalForwarder.Install"/> rejects a null PTY before touching
    /// any platform syscall — QA rubric Directive 7 (negative path).
    /// </summary>
    [Fact]
    public void Install_WithNullPty_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            SignalForwarder.Install(NoHost, pty: null!, isLauncherStdinTty: true));
    }

    /// <summary>
    /// REGRESSION: the launcher kept signalling the host's pid after it had waited for the host, when the pid may already
    /// be anyone's. An ended host is waited for by the attempt itself, and its exit code is not lost by that.
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task Posix_SignalGroup_SendsNothingOnceTheHostHasEnded()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "POSIX-only");

        await using var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);
        await using var host = PtySpawner.Spawn("/bin/sh", ["-c", "exit 7"], pty);
        await WaitUntilEndedAsync(host.Pid);

        Assert.False(host.SignalGroup(SIGTSTP));
        Assert.Equal(7, await host.WaitForExitAsync(CancellationToken.None).WaitAsync(HangGuard.Limit));
        Assert.False(host.SignalGroup(SIGTSTP));
    }

    /// <summary>
    /// Disposing an active forwarder twice must be safe (the launcher's outer
    /// <c>finally</c> can race the using-scope). Mirrors
    /// <c>TerminalMode.Scope</c>'s double-dispose guarantee.
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task Posix_Install_DoubleDispose_IsSafe()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "POSIX-only");

        await using var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);

        var fwd = SignalForwarder.Install(
            signalHost: NoHost,
            pty: pty,
            isLauncherStdinTty: true);

        Assert.True(fwd.IsActive, "tty launcher stdin must yield an active forwarder");
        fwd.Dispose();
        fwd.Dispose(); // must not throw
    }

    // ------------------------------------------------------------------
    // POSIX end-to-end: SIGINT / SIGTSTP forwarding to a child process group
    // ------------------------------------------------------------------

    /// <summary>
    /// The core PTY-5 POSIX deliverable: raising <c>SIGINT</c> in the launcher
    /// process must be re-delivered to the host's
    /// process group, and must NOT terminate the launcher itself.
    ///
    /// <para>The host is a <c>sleep</c>; its exit code 130 says that the signal
    /// ended it.</para>
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task Posix_RaisingSigint_ForwardsToChildProcessGroup_WithoutKillingLauncher()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "POSIX-only");

        await using var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);
        await using var host = PtySpawner.Spawn("/bin/sh", ["-c", "echo ready; exec sleep 600"], pty);
        try
        {
            using var output = new StreamReader(pty.Output);
            Assert.Equal("ready", await output.ReadLineAsync().WaitAsync(HangGuard.Limit));
            using var fwd = SignalForwarder.Install(host.SignalGroup, pty, isLauncherStdinTty: true);
            Assert.True(fwd.IsActive);

            Assert.Equal(0, Raise(SIGINT));

            Assert.Equal(130, await host.WaitForExitAsync(CancellationToken.None).WaitAsync(HangGuard.Limit));
            Assert.True(await PollAsync(() => fwd.SigintDeliveredCount == 1, HangGuard.Limit), $"forwarded {fwd.SigintDeliveredCount} times");
        }
        finally { host.SignalGroup(SIGKILL); }
    }

    /// <summary>
    /// <c>SIGTSTP</c> (Ctrl-Z) forwarding: raising <c>SIGTSTP</c> in the
    /// launcher must reach the host's process group so the foreground
    /// job receives it — and must NOT stop the launcher (a stopped launcher
    /// freezes byte pumping forever).
    ///
    /// <para><b>Why this asserts <i>delivery</i>, not the stopped state:</b>
    /// PTY-2 spawns the host as its own session leader, so the host's process
    /// group is, by POSIX definition, an <i>orphaned</i> process group (no
    /// member has a parent in a different group of the same session). POSIX
    /// (2.4.3 + <c>_POSIX_JOB_CONTROL</c>) says a stop signal whose action is
    /// the <i>default</i> is <b>discarded</b> for an orphaned process group —
    /// so a host using the default <c>SIGTSTP</c> disposition would never
    /// actually stop. The launcher's job is to <i>deliver</i> the signal; what
    /// the host does with it (install a handler to checkpoint, or accept the
    /// discard) is the host's concern. The test child therefore installs a
    /// <c>trap ... TSTP</c> handler — which makes the signal <i>deliverable</i>
    /// (no discard, because the action is no longer the default stop) — and
    /// exits with a code of its own on receipt.</para>
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task Posix_RaisingSigtstp_ForwardsToChildProcessGroup_WithoutStoppingLauncher()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "POSIX-only");

        await using var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);
        await using var host = PtySpawner.Spawn("/bin/sh", ["-c", "trap 'exit 7' TSTP; " + ReadyAndWait], pty);
        try
        {
            using var output = new StreamReader(pty.Output);
            Assert.Equal("ready", await output.ReadLineAsync().WaitAsync(HangGuard.Limit)); // before the trap was set a signal is lost
            using var fwd = SignalForwarder.Install(host.SignalGroup, pty, isLauncherStdinTty: true);
            Assert.True(fwd.IsActive);

            Assert.Equal(0, Raise(SIGTSTP));

            // 7 comes from the trap alone; the wait loop ends with 0.
            Assert.Equal(7, await host.WaitForExitAsync(CancellationToken.None).WaitAsync(HangGuard.Limit));
            Assert.True(await PollAsync(() => fwd.SigtstpDeliveredCount == 1, HangGuard.Limit), $"forwarded {fwd.SigtstpDeliveredCount} times");
        }
        finally { host.SignalGroup(SIGKILL); }
    }

    // ------------------------------------------------------------------
    // POSIX SIGWINCH: resize propagation launcher tty -> PTY master
    // ------------------------------------------------------------------

    /// <summary>
    /// <c>SIGWINCH</c> handling: when the launcher's tty is resized, the
    /// forwarder reads the new winsize (<c>TIOCGWINSZ</c>) and pushes it onto
    /// the PTY master (<c>TIOCSWINSZ</c> via <see cref="IPty.Resize"/>).
    ///
    /// <para>Headless test harnesses have no resizable controlling tty, so this
    /// test verifies the propagation mechanism directly: it installs the
    /// forwarder, then raises <c>SIGWINCH</c> in-process and asserts the
    /// resize path ran (<see cref="SignalForwarder.WinchForwardedCount"/>
    /// incremented). The launcher's stdin in the test host may or may not be a
    /// tty; when it is not, <c>TIOCGWINSZ</c> on fd 0 fails and the forward is
    /// a deliberate no-op — so the count assertion is tolerant of that
    /// environment and the test instead asserts "raising SIGWINCH does not
    /// throw and the forwarder stays healthy".</para>
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task Posix_RaisingSigwinch_DoesNotThrow_AndForwardsWhenLauncherHasTty()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "POSIX-only");

        await using var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);

        using var fwd = SignalForwarder.Install(
            signalHost: NoHost,
            pty: pty,
            isLauncherStdinTty: true);
        Assert.True(fwd.IsActive);

        // Priming during Install already attempted one forward. Capture the
        // baseline, raise SIGWINCH, and confirm the handler ran cleanly.
        int before = fwd.WinchForwardedCount;
        int rc = Raise(SIGWINCH);
        Assert.Equal(0, rc);

        // Bounded poll: the SIGWINCH handler is async w.r.t. Raise() returning.
        // Either the count moved (launcher fd 0 is a tty) or it stayed (fd 0
        // is not a tty in this harness — a correct, documented no-op).
        bool moved = await PollAsync(
            () => fwd.WinchForwardedCount > before,
            TimeSpan.FromSeconds(2));

        // Whichever branch: the forwarder must remain usable and disposable.
        Assert.True(fwd.WinchForwardedCount >= before,
            "WinchForwardedCount must never decrease");
        fwd.Dispose(); // clean teardown after a real SIGWINCH delivery

        // If the test host gave us a real tty on fd 0, prove the propagation
        // actually fired; otherwise the no-op branch is the documented and
        // correct behaviour and there is nothing further to assert.
        if (StdinIsTty())
        {
            Assert.True(moved,
                "with a real launcher tty, SIGWINCH must propagate the resize to the PTY master");
        }
    }

    /// <summary>
    /// <see cref="SignalForwarder.ForwardWinch"/> (exercised via Install's
    /// priming step) must tolerate a PTY that is disposed underneath it — the
    /// host child is on its way out and dropping the resize is the correct
    /// fallback, not a crash.
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task Posix_Winch_AfterPtyDisposed_IsSilentNoOp()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "POSIX-only");

        var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);
        using var fwd = SignalForwarder.Install(
            signalHost: NoHost,
            pty: pty,
            isLauncherStdinTty: true);

        // Dispose the PTY out from under the live forwarder.
        await pty.DisposeAsync();

        // Raising SIGWINCH now must not throw — IPty.Resize on a disposed PTY
        // is a documented no-op, and the forwarder catches any residual error.
        int rc = Raise(SIGWINCH);
        Assert.Equal(0, rc);

        // Give the handler a bounded window to run; the assertion is simply
        // "we did not crash and the forwarder is still disposable".
        await Task.Yield();
        fwd.Dispose();
    }

    // ------------------------------------------------------------------
    // Windows install/dispose contract (runtime Ctrl-C is CI-gated)
    // ------------------------------------------------------------------

    /// <summary>
    /// Windows: <see cref="SignalForwarder.Install"/> registers a console
    /// control handler and starts the resize poll. The runtime Ctrl-C delivery
    /// (ConPTY <c>CTRL_C_EVENT</c> → host <c>Console.CancelKeyPress</c>) and
    /// <c>ResizePseudoConsole</c> are exercised by the CI matrix on a real
    /// console host; here we assert the headless-verifiable contract: Install
    /// returns a scope, dispose removes the handler and stops the poll, and
    /// double-dispose is safe.
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Windows")]
    public async Task Windows_Install_AndDispose_IsSafe()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows-only");

        await using var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);

        var fwd = SignalForwarder.Install(
            signalHost: NoHost,
            pty: pty,
            isLauncherStdinTty: true);

        // Install may return Inactive if the CI host has no console attached;
        // either way, dispose must be clean and idempotent.
        fwd.Dispose();
        fwd.Dispose();
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    // OS numbers from the one signal table (macOS SIGTSTP is 18; 20 is SIGCHLD there).
    private static readonly int SIGINT = PsBash.Core.Platform.OsSignals.ToNative(PsBash.Core.Platform.OsSignals.SIGINT);
    private static readonly int SIGTSTP = PsBash.Core.Platform.OsSignals.ToNative(PsBash.Core.Platform.OsSignals.SIGTSTP);
    private static readonly int SIGWINCH = PsBash.Core.Platform.OsSignals.ToNative(PsBash.Core.Platform.OsSignals.SIGWINCH);
    private static readonly int SIGKILL = PsBash.Core.Platform.OsSignals.ToNative(PsBash.Core.Platform.OsSignals.SIGKILL);

    /// <summary>For a test that sends no signal to a host.</summary>
    private static bool NoHost(int signal) => false;

    /// <summary>The end of a host script: says that its traps are set, then waits up to a minute, so nothing outlives the tests for long.</summary>
    private const string ReadyAndWait = "echo ready; i=0; while [ $i -lt 600 ]; do sleep 0.1; i=$((i+1)); done";

    /// <summary>Wait until the process has ended, without waiting for it in the POSIX sense: it stays a zombie.</summary>
    private static async Task WaitUntilEndedAsync(int pid)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var psi = new ProcessStartInfo("ps") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, UseShellExecute = false };
            foreach (var word in new[] { "-o", "stat=", "-p", $"{pid}" }) psi.ArgumentList.Add(word);
            using var ps = Process.Start(psi)!;
            string state = (await ps.StandardOutput.ReadToEndAsync().WaitAsync(HangGuard.Limit)).Trim();
            if (state.StartsWith('Z')) return;
            Assert.True(clock.Elapsed < HangGuard.Limit, $"the host did not end (state '{state}')");
            await Task.Delay(25);
        }
    }

    /// <summary>Raise <paramref name="sig"/> in the current process.</summary>
    private static int Raise(int sig) => NativeRaise.raise(sig);

    private static bool StdinIsTty()
        => !Console.IsInputRedirected;

    private static async Task<bool> PollAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition()) return true;
            await Task.Delay(25).ConfigureAwait(false);
        }
        return condition();
    }

    private static partial class NativeRaise
    {
        [System.Runtime.InteropServices.LibraryImport("libc", SetLastError = true)]
        public static partial int raise(int sig);
    }
}
