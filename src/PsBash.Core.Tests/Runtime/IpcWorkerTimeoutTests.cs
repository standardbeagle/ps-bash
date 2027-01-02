using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;
using PsBash.Testing;
using Xunit;

namespace PsBash.Core.Tests.Runtime;

/// <summary>
/// Unit tests for <see cref="IpcWorker.ParseCallTimeout"/>, the pure parser
/// behind the per-call inactivity timeout, and for what a timed-out call does to the shared host
/// (<see cref="HostConnector.RetireIfUnresponsiveAsync"/>).
///
/// Core behavior change (Dart p05w8q0rwG8L): the DEFAULT (env var unset) is
/// now <b>unbounded</b>, matching core bash, which applies no idle timeout to
/// <c>-c</c>/non-interactive runs. ps-bash previously aborted a quiet command
/// after 120s with no host output, killing legitimate long, silent commands
/// (`dotnet test`, `dotnet build`, large downloads). The interactive REPL is
/// PTY-bound and never reaches IpcWorker, so this default only governs the
/// non-interactive modes the bug is about.
/// </summary>
public class IpcWorkerTimeoutTests
{
    [Theory]
    [InlineData(null)]   // env var unset — the default
    [InlineData("")]     // blank
    [InlineData("   ")]  // whitespace only
    public void ParseCallTimeout_Unset_IsUnbounded(string? raw)
    {
        // Unbounded is represented as TimeSpan.Zero (SendRequestAsync treats
        // `<= TimeSpan.Zero` as "no idle timeout").
        Assert.Equal(TimeSpan.Zero, IpcWorker.ParseCallTimeout(raw));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("none")]
    [InlineData("off")]
    [InlineData("infinite")]
    [InlineData("never")]
    [InlineData("NONE")]   // case-insensitive
    [InlineData("-5")]     // any non-positive integer
    public void ParseCallTimeout_DisableValues_AreUnbounded(string raw)
    {
        Assert.Equal(TimeSpan.Zero, IpcWorker.ParseCallTimeout(raw));
    }

    [Theory]
    [InlineData("600", 600)]
    [InlineData("120", 120)]
    [InlineData("  90 ", 90)]   // trimmed
    public void ParseCallTimeout_PositiveInteger_IsThatManySeconds(string raw, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), IpcWorker.ParseCallTimeout(raw));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("12x")]
    public void ParseCallTimeout_Unparseable_IsUnbounded(string raw)
    {
        // An unparseable value falls back to the default, which is now unbounded.
        Assert.Equal(TimeSpan.Zero, IpcWorker.ParseCallTimeout(raw));
    }

    // GitHub issue #6: runspace init can exceed the old fixed 20s on a slow machine.
    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("garbage", "0")]    // unparseable / non-positive fall through
    [InlineData("-3", "none")]
    public void ParseStartupTimeout_Unset_IsSixtySecondDefault(string? startup, string? timeout)
    {
        Assert.Equal(TimeSpan.FromSeconds(60), IpcWorker.ParseStartupTimeout(startup, timeout));
    }

    [Fact]
    public void ParseStartupTimeout_StartupVar_WinsOverTimeoutVar()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), IpcWorker.ParseStartupTimeout("120", "5"));
    }

    [Fact]
    public void ParseStartupTimeout_TimeoutVar_HonoredForBackwardCompat()
    {
        Assert.Equal(TimeSpan.FromSeconds(45), IpcWorker.ParseStartupTimeout(null, "45"));
    }

    // ── What a timed-out call does to the shared host (docs/specs/host-lifecycle-contract.md §When a host counts as stuck) ──
    // REGRESSION: a host that missed two health looks of 750 ms was killed, with the command it ran for somebody else.

    private enum ToClaim { Silence, Busy, Started }

    /// <summary>A host that gives health requests no answer, recorded as a real child process: what a launcher would kill.</summary>
    private sealed class SilentHost : IAsyncDisposable
    {
        private readonly UnixSocketTransport _transport;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<int, ToClaim> _toClaim;
        private Task? _loop;
        private int _claims;

        public readonly string Endpoint = Path.Combine(Path.GetTempPath(), "ps-bash", $"stuck-{Guid.NewGuid().ToString("N")[..8]}.sock");
        public readonly Process Process;
        public int Claims => Volatile.Read(ref _claims);
        /// <summary>It answers health requests, as another build, once it got a claim.</summary>
        public bool RecoversAfterTheClaim;

        /// <param name="burnsCpu">Whether the recorded process works or sleeps.</param>
        /// <param name="toClaim">Its answer to the n-th claim, from 1.</param>
        private SilentHost(bool burnsCpu, Func<int, ToClaim> toClaim)
        {
            _toClaim = toClaim;
            _transport = new UnixSocketTransport(Endpoint);
            var start = (OperatingSystem.IsWindows(), burnsCpu) switch
            {
                (true, true) => new ProcessStartInfo("cmd.exe", "/d /c for /L %i in (0,0,1) do @rem"),
                (true, false) => new ProcessStartInfo("ping", "-n 3600 127.0.0.1"),
                // Not sh: on macOS that is a program which becomes /bin/bash, and the sidecar would name another one.
                (false, true) => new ProcessStartInfo("bash") { ArgumentList = { "-c", "while :; do :; done" } },
                (false, false) => new ProcessStartInfo("sleep", "3600"),
            };
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            start.StandardOutputEncoding ??= Encoding.UTF8;
            Process = Process.Start(start)!;
        }

        public static async Task<SilentHost> StartAsync(bool burnsCpu, Func<int, ToClaim> toClaim)
        {
            var host = new SilentHost(burnsCpu, toClaim);
            // Windows names no main module for a process that has only just started.
            Assert.True(HangGuard.SpinUntil(() => { host.Process.Refresh(); return host.Process.MainModule is not null; }));
            Directory.CreateDirectory(Path.GetDirectoryName(host.Endpoint)!);
            await host._transport.ListenAsync(host._cts.Token);
            host._loop = Task.Run(async () =>
            {
                while (true)
                {
                    Stream stream;
                    try { stream = await host._transport.AcceptAsync(host._cts.Token); } catch { return; }
                    _ = host.AnswerAsync(stream);
                }
            });
            new HostMetadata(
                host.Process.Id, host.Process.MainModule!.FileName, HostProtocol.ProtocolVersion, "0.0.1+another", "unix",
                host.Endpoint, DateTimeOffset.UtcNow, Environment.UserName).Write("unix", host.Endpoint);
            return host;
        }

        private async Task AnswerAsync(Stream stream)
        {
            await using var closing = stream;
            try
            {
                if (await HostProtocol.ReadRequestAsync(stream, _cts.Token) is not Mode.Command)
                {
                    if (!RecoversAfterTheClaim || Claims == 0) return;
                    await HostProtocol.WriteResponseLineAsync(
                        stream, $"ps-bash-host protocol={HostProtocol.ProtocolVersion} build=0.0.1+another", _cts.Token);
                    await HostProtocol.WriteExitAsync(stream, 0, _cts.Token);
                    return;
                }
                switch (_toClaim(Interlocked.Increment(ref _claims)))
                {
                    case ToClaim.Busy:
                        await HostProtocol.WriteExitAsync(stream, HostProtocol.ExecBusyExitCode, _cts.Token);
                        return;
                    case ToClaim.Started:
                        await HostProtocol.WriteStartedAsync(stream, _cts.Token);
                        break;
                }
                await Task.Delay(Timeout.Infinite, _cts.Token);
            }
            catch { /* the client went away, or the test ended */ }
        }

        public HostConnector Launcher(TimeSpan silenceWindow) => new(
            "unix", Endpoint, Path.Combine(Path.GetTempPath(), "ps-bash", "no-such-ps-bash-host"), TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(50), Lifetime.Daemon, sessionAnchor: null) { SilenceWindow = silenceWindow };

        public void AssertLeftAlone()
        {
            Assert.False(Process.HasExited, "the host was ended, with whatever command it ran");
            Assert.NotNull(HostMetadata.TryRead("unix", Endpoint));
            Assert.True(File.Exists(Endpoint), "its socket was unlinked");
        }

        public void AssertEnded()
        {
            Assert.True(Process.WaitForExit(HangGuard.LimitMs), "the stuck host lives on");
            Assert.Null(HostMetadata.TryRead("unix", Endpoint));
            Assert.False(File.Exists(Endpoint), "its socket is still there");
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { Process.Kill(); } catch (InvalidOperationException) { }
            Process.Dispose();
            if (_loop is not null) await _loop.WaitAsync(HangGuard.Limit);
            await _transport.DisposeAsync();
            HostMetadata.Remove("unix", Endpoint);
            IpcTransportFactory.RetireEndpoint("unix", Endpoint);
        }
    }

    // Long where the host is to answer, or to use CPU time, within it; short where it is to pass in silence.
    private static readonly TimeSpan AmpleWindow = HangGuard.Limit, CpuWindow = TimeSpan.FromSeconds(3), ShortWindow = TimeSpan.FromMilliseconds(300);

    [Theory]
    [InlineData(nameof(ToClaim.Busy))]
    [InlineData(nameof(ToClaim.Started))]
    public async Task TimedOutCall_HostAnswersTheClaim_IsLeftAlone(string answer)
    {
        await using var host = await SilentHost.StartAsync(burnsCpu: false, _ => Enum.Parse<ToClaim>(answer));

        await host.Launcher(AmpleWindow).RetireIfUnresponsiveAsync().WaitAsync(HangGuard.Limit);

        host.AssertLeftAlone();
        Assert.Equal(1, host.Claims);
    }

    [Fact]
    public async Task TimedOutCall_SilentHostThatUsesCpu_IsAskedAgain_AndLeftAloneWhenItAnswers()
    {
        await using var host = await SilentHost.StartAsync(burnsCpu: true, n => n == 1 ? ToClaim.Silence : ToClaim.Busy);

        await host.Launcher(CpuWindow).RetireIfUnresponsiveAsync().WaitAsync(HangGuard.Limit);

        host.AssertLeftAlone();
        Assert.Equal(2, host.Claims);
    }

    [Fact]
    public async Task TimedOutCall_SilentIdleHost_IsEnded()
    {
        await using var host = await SilentHost.StartAsync(burnsCpu: false, _ => ToClaim.Silence);

        await host.Launcher(ShortWindow).RetireIfUnresponsiveAsync().WaitAsync(HangGuard.Limit);

        host.AssertEnded();
    }

    // The same rule where a launcher is about to replace a recorded host that answers neither look.
    [Fact]
    public async Task Replacing_SilentHostThatUsesCpu_GoesToTheNextSlotWhenItIsBusyAfterAll()
    {
        await using var host = await SilentHost.StartAsync(burnsCpu: true, n => n == 1 ? ToClaim.Silence : ToClaim.Busy);

        Assert.False(await host.Launcher(CpuWindow).TryReachHostAsync(CancellationToken.None).WaitAsync(HangGuard.Limit));

        host.AssertLeftAlone();
        Assert.Equal(2, host.Claims);
    }

    [Fact]
    public async Task Replacing_HostThatAnswersAgainAfterTheClaim_GoesToTheNextSlot()
    {
        await using var host = await SilentHost.StartAsync(burnsCpu: false, _ => ToClaim.Silence);
        host.RecoversAfterTheClaim = true;

        Assert.False(await host.Launcher(ShortWindow).TryReachHostAsync(CancellationToken.None).WaitAsync(HangGuard.Limit));

        host.AssertLeftAlone();
    }

    [Fact]
    public async Task Replacing_SilentIdleHost_IsEnded()
    {
        await using var host = await SilentHost.StartAsync(burnsCpu: false, _ => ToClaim.Silence);

        // The replacement binary does not exist, so the start fails after the old host was ended.
        var ex = await Assert.ThrowsAsync<HostUnavailableException>(
            () => host.Launcher(ShortWindow).TryReachHostAsync(CancellationToken.None).WaitAsync(HangGuard.Limit));

        Assert.Contains("binary not found", ex.Message);
        host.AssertEnded();
    }
}
