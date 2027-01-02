using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;
using PsBash.Testing;
using Xunit;

namespace PsBash.Core.Tests.Runtime;

/// <summary>
/// A launcher that reaches a host of another release (another build identity, another protocol) while that host runs
/// someone's command (docs/specs/host-lifecycle-contract.md §Retiring a host never interrupts a command). Scripted
/// hosts speak the real wire protocol. The rules as a model: models/races/host-retire-obsolete.kdl.
/// REGRESSION: the launcher told such a host to shut down and killed it 5 s later, ending the command.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)] // PSBASH_IPC_ENDPOINT
public sealed class IpcWorkerObsoleteRetireTests
{
    /// <summary>UnnamedBuild: the hosts before the payload named its build answer our protocol and an empty <c>build=</c>.</summary>
    private const string OtherBuild = "other-build", OtherProtocol = "other-protocol", UnnamedBuild = "unnamed-build";

    private static string PayloadOf(string release) => release switch
    {
        OtherBuild => $"ps-bash-host protocol={HostProtocol.ProtocolVersion} build=0.0.1+another",
        OtherProtocol => $"ps-bash-host protocol={HostProtocol.ProtocolVersion - 1} build={HostProtocol.BuildIdentity}",
        UnnamedBuild => $"ps-bash-host protocol={HostProtocol.ProtocolVersion} build=",
        _ => throw new ArgumentException(release),
    };

    /// <summary>One command at a time under a lease, as a real host; a shutdown ends the command that runs.</summary>
    private sealed class ScriptedHost(string endpoint, string payload) : IAsyncDisposable
    {
        public const string LongCommand = "someone's long command", DroppedCommand = "dropped once started";

        private readonly UnixSocketTransport _transport = new(endpoint);
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _loop;
        private int _leaseHeld;
        public string Endpoint => endpoint;
        public readonly ConcurrentQueue<string> Commands = new();
        /// <summary>Connections closed without an answer before the host speaks, as while it is not up yet.</summary>
        public int Unanswered;
        /// <summary>Health requests answered with "starting" before the host is healthy.</summary>
        public int StartingAnswers;
        public volatile bool ShutdownRequested;
        /// <summary>It reads a shutdown request and neither answers it nor shuts down.</summary>
        public bool NeverAnswersShutdown;
        /// <summary>How often it was asked to shut down without answering.</summary>
        public int UnansweredShutdowns;
        /// <summary>The claim ended and the lease is free again.</summary>
        public readonly TaskCompletionSource ClaimEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(endpoint)!);
            await _transport.ListenAsync(_cts.Token);
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    Stream s;
                    try { s = await _transport.AcceptAsync(_cts.Token); } catch { return; }
                    _ = Handle(s);
                }
            });
        }

        /// <summary>Another client's command: returns once it has STARTED, with the task of its exit status and output.</summary>
        public async Task<Task<(int Exit, string Output)>> StartLongCommandAsync()
        {
            var stream = await new UnixSocketTransport(endpoint).ConnectAsync(_cts.Token);
            await HostProtocol.WriteRequestAsync(stream, new Mode.Command(LongCommand), _cts.Token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var output = new List<string>();
            var response = Task.Run(async () =>
            {
                await using (stream)
                {
                    int exit = await HostProtocol.ReadResponseAsync(stream, (l, _) => output.Add(l), () => started.TrySetResult(), _cts.Token);
                    return (exit, string.Concat(output));
                }
            });
            await started.Task.WaitAsync(HangGuard.Limit);
            return response;
        }

        public void FinishLongCommand() => _finish.TrySetResult();

        private async Task Handle(Stream stream)
        {
            await using var closing = stream;
            try
            {
                if (ShutdownRequested || Interlocked.Decrement(ref Unanswered) >= 0) return;
                switch (await HostProtocol.ReadRequestAsync(stream, _cts.Token))
                {
                    case Mode.Command c:
                        Commands.Enqueue(c.Body);
                        if (Interlocked.CompareExchange(ref _leaseHeld, 1, 0) != 0)
                        {
                            await HostProtocol.WriteExitAsync(stream, HostProtocol.ExecBusyExitCode, _cts.Token);
                            return;
                        }
                        try { await RunAsync(c.Body, stream); }
                        finally
                        {
                            Interlocked.Exchange(ref _leaseHeld, 0);
                            if (c.Body == HostRetire.HoldBody) ClaimEnded.TrySetResult();
                        }
                        return;
                    case Mode.Shutdown when NeverAnswersShutdown:
                        Interlocked.Increment(ref UnansweredShutdowns);
                        await Task.Delay(Timeout.Infinite, _cts.Token);
                        return;
                    case Mode.Shutdown:
                        ShutdownRequested = true;
                        _finish.TrySetException(new IOException("the host was shut down"));
                        await HostProtocol.WriteResponseLineAsync(stream, HostProtocol.ShutdownAcceptedPayload, _cts.Token);
                        break;
                    case Mode.Health when Interlocked.Decrement(ref StartingAnswers) >= 0:
                        await HostProtocol.WriteResponseLineAsync(stream, HostProtocol.HealthStartingPayload, _cts.Token);
                        await HostProtocol.WriteExitAsync(stream, HostProtocol.HealthStartingExitCode, _cts.Token);
                        return;
                    default:
                        await HostProtocol.WriteResponseLineAsync(stream, payload, _cts.Token);
                        break;
                }
                await HostProtocol.WriteExitAsync(stream, 0, _cts.Token);
            }
            catch { /* the client went away, or the test ended */ }
        }

        private async Task RunAsync(string body, Stream stream)
        {
            await HostProtocol.WriteStartedAsync(stream, _cts.Token);
            if (body == DroppedCommand) return;
            if (body == HostRetire.HoldBody)
            {
                var buf = new byte[1];
                while (await stream.ReadAsync(buf, _cts.Token) > 0) { }   // runs until its client disconnects
                return;
            }
            if (body == LongCommand) await _finish.Task.WaitAsync(_cts.Token);
            await HostProtocol.WriteResponseLineAsync(stream, "ran-on-" + Path.GetFileName(endpoint), _cts.Token);
            await HostProtocol.WriteExitAsync(stream, 0, _cts.Token);
        }

        /// <summary>A sidecar that names <paramref name="process"/>, or this one, which the kill step leaves alone.</summary>
        public void WriteSidecar(HostProcess? process = null, int protocol = HostProtocol.ProtocolVersion - 1) => new HostMetadata(
            Pid: process?.Pid ?? Environment.ProcessId,
            ExecutablePath: process?.Program ?? Environment.ProcessPath ?? "<unknown>",
            ProtocolVersion: protocol,
            BuildIdentity: "0.0.1+another",
            TransportScheme: "unix",
            Endpoint: endpoint,
            StartedAt: DateTimeOffset.UtcNow,
            Owner: Environment.UserName).Write("unix", endpoint);

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _finish.TrySetCanceled();
            if (_loop is not null) await _loop.WaitAsync(HangGuard.Limit);
            await _transport.DisposeAsync();
            HostMetadata.Remove("unix", endpoint);
            IpcTransportFactory.RetireEndpoint("unix", endpoint);
        }
    }

    private static string NewBase() => Path.Combine(Path.GetTempPath(), "ps-bash", $"obs-{Guid.NewGuid().ToString("N")[..8]}.sock");

    private static string Slot(string baseEndpoint, int slot) => IpcTransportFactory.ResolveSlotEndpoint("unix", baseEndpoint, slot).Endpoint;

    private static string MissingBinary => Path.Combine(Path.GetTempPath(), "ps-bash", "no-such-ps-bash-host");

    private static async Task AssertFinishesUndisturbed(ScriptedHost host, Task<(int Exit, string Output)> longCommand)
    {
        Assert.False(host.ShutdownRequested, "the busy host was told to shut down");
        host.FinishLongCommand();
        var (exit, output) = await longCommand.WaitAsync(HangGuard.Limit);
        Assert.Equal(0, exit);
        Assert.Contains("ran-on-", output);
        Assert.Equal([ScriptedHost.LongCommand, HostRetire.HoldBody], host.Commands);   // the claim, and never our command
    }

    [Theory]
    [InlineData(OtherBuild, false)]
    [InlineData(OtherBuild, true)]
    [InlineData(OtherProtocol, false)]
    [InlineData(OtherProtocol, true)]
    [InlineData(UnnamedBuild, false)]
    [InlineData(UnnamedBuild, true)]
    public async Task BusyHostOfAnotherRelease_FinishesItsCommand_OursRunsOnTheNextSlot(string release, bool withSidecar)
    {
        var baseEndpoint = NewBase();
        await using var old = new ScriptedHost(baseEndpoint, PayloadOf(release));
        await using var next = new ScriptedHost(Slot(baseEndpoint, 1), HostProtocol.HealthPayload);
        await old.StartAsync();
        await next.StartAsync();
        if (withSidecar) old.WriteSidecar();
        var longCommand = await old.StartLongCommandAsync();
        using var env = ProcessEnv.Set(IpcTransportFactory.EndpointEnvVar, "unix:" + baseEndpoint);
        using var cts = new CancellationTokenSource(HangGuard.Limit);

        await using var launcher = await IpcWorker.StartAsync(MissingBinary, lifetime: Lifetime.Daemon, ct: cts.Token);
        var output = await launcher.QueryAsync("our command", cts.Token);

        Assert.Contains("ran-on-" + Path.GetFileName(next.Endpoint), output);
        Assert.Equal(["our command"], next.Commands);
        await AssertFinishesUndisturbed(old, longCommand);
    }

    // The long command keeps the machine so busy that no health probe is answered in time. The sidecar names a live process.
    [Fact]
    public async Task BusyHostOfAnotherRelease_TooSlowForTheHealthProbes_IsAskedBeforeItIsKilled()
    {
        var baseEndpoint = NewBase();
        await using var old = new ScriptedHost(baseEndpoint, PayloadOf(OtherBuild));
        await using var next = new ScriptedHost(Slot(baseEndpoint, 1), HostProtocol.HealthPayload);
        await old.StartAsync();
        await next.StartAsync();
        old.WriteSidecar();
        var longCommand = await old.StartLongCommandAsync();
        old.Unanswered = 3;   // the first probe, and the two under the spawn lock
        using var env = ProcessEnv.Set(IpcTransportFactory.EndpointEnvVar, "unix:" + baseEndpoint);
        using var cts = new CancellationTokenSource(HangGuard.Limit);

        await using var launcher = await IpcWorker.StartAsync(MissingBinary, lifetime: Lifetime.Daemon, ct: cts.Token);

        Assert.Equal(next.Endpoint, launcher.Endpoint);
        await AssertFinishesUndisturbed(old, longCommand);
    }

    [Theory]
    [InlineData(OtherBuild)]
    [InlineData(OtherProtocol)]
    [InlineData(UnnamedBuild)]
    public async Task IdleHostOfAnotherRelease_IsRetired_NeverGetsOurCommand(string release)
    {
        await using var old = new ScriptedHost(NewBase(), PayloadOf(release));
        await old.StartAsync();
        using var env = ProcessEnv.Set(IpcTransportFactory.EndpointEnvVar, "unix:" + old.Endpoint);
        using var cts = new CancellationTokenSource(HangGuard.Limit);

        // The replacement binary does not exist, so the start fails after the old host was retired.
        var ex = await Assert.ThrowsAsync<HostUnavailableException>(
            () => IpcWorker.StartAsync(MissingBinary, lifetime: Lifetime.Daemon, ct: cts.Token));

        Assert.Contains("binary not found", ex.Message);
        Assert.True(old.ShutdownRequested);
        Assert.Equal([HostRetire.HoldBody], old.Commands);
    }

    // A rebuild of the same version answers our payload; only its sidecar tells it from our build.
    // REGRESSION: a host first seen starting was used as soon as it was healthy, without a look at its sidecar.
    [Fact]
    public async Task HostOfAnotherBuild_SeenStarting_IsRetired_NeverGetsOurCommand()
    {
        await using var old = new ScriptedHost(NewBase(), HostProtocol.HealthPayload) { StartingAnswers = 2 };   // the first probe, and one while we wait
        await old.StartAsync();
        old.WriteSidecar(protocol: HostProtocol.ProtocolVersion);
        using var env = ProcessEnv.Set(IpcTransportFactory.EndpointEnvVar, "unix:" + old.Endpoint);
        using var cts = new CancellationTokenSource(HangGuard.Limit);

        var ex = await Record.ExceptionAsync(async () =>
        {
            await using var launcher = await IpcWorker.StartAsync(MissingBinary, lifetime: Lifetime.Daemon, ct: cts.Token);
            await launcher.QueryAsync("our command", cts.Token);
        });

        Assert.Equal([HostRetire.HoldBody], old.Commands);   // the claim, and never our command
        Assert.True(old.StartingAnswers < 0, "the host was never seen healthy after starting");
        Assert.True(old.ShutdownRequested);
        // The replacement binary does not exist, so the start fails after the old host was retired.
        Assert.Contains("binary not found", Assert.IsType<HostUnavailableException>(ex).Message);
    }

    // REGRESSION: the launcher took a shutdown that got no answer for a retired host. It waited 5 s for the listener to go,
    // then killed the process, with the command somebody had started on it meanwhile.
    [Fact]
    public async Task IdleHostOfAnotherRelease_ThatNeverAnswersTheShutdown_KeepsTheCommandStartedSince()
    {
        var baseEndpoint = NewBase();
        await using var old = new ScriptedHost(baseEndpoint, PayloadOf(OtherBuild)) { NeverAnswersShutdown = true };
        await using var next = new ScriptedHost(Slot(baseEndpoint, 1), HostProtocol.HealthPayload);
        await old.StartAsync();
        await next.StartAsync();
        using var hostProcess = new HostProcess();   // what the launcher would kill
        old.WriteSidecar(hostProcess);
        using var env = ProcessEnv.Set(IpcTransportFactory.EndpointEnvVar, "unix:" + baseEndpoint);
        using var cts = new CancellationTokenSource(HangGuard.Limit);

        var starting = IpcWorker.StartAsync(MissingBinary, lifetime: Lifetime.Daemon, ct: cts.Token);
        if (await Task.WhenAny(starting, old.ClaimEnded.Task).WaitAsync(HangGuard.Limit) == starting) await starting;   // its error
        await old.ClaimEnded.Task.WaitAsync(HangGuard.Limit);
        var longCommand = await old.StartLongCommandAsync();
        await using var launcher = await starting;

        Assert.Equal(next.Endpoint, launcher.Endpoint);
        Assert.Equal(1, old.UnansweredShutdowns);
        Assert.False(hostProcess.HasExited, "the host was killed under somebody's command");
        Assert.NotNull(HostMetadata.TryRead("unix", baseEndpoint));
        await using (await new UnixSocketTransport(baseEndpoint).ConnectAsync(cts.Token)) { }   // still at its endpoint
        old.FinishLongCommand();
        Assert.Equal(0, (await longCommand.WaitAsync(HangGuard.Limit)).Exit);
    }

    // Slot 0 runs our build; every other slot, and the overflow slot of our ticket, a busy host of another release.
    [Fact]
    public async Task EverySlotBusyWithAnotherRelease_RunsOnAPrivateHost()
    {
        var baseEndpoint = NewBase();
        await using var ours = new ScriptedHost(baseEndpoint, HostProtocol.HealthPayload);
        await using var privateHost = new ScriptedHost(NewBase(), HostProtocol.HealthPayload);
        await ours.StartAsync();
        await privateHost.StartAsync();
        _ = await ours.StartLongCommandAsync();
        var old = new List<(ScriptedHost Host, Task<(int, string)> Command)>();
        try
        {
            foreach (int slot in Enumerable.Range(1, IpcTransportFactory.MaxExecSlots).Append(IpcTransportFactory.OverflowSlot(0)))
            {
                var host = new ScriptedHost(Slot(baseEndpoint, slot), PayloadOf(OtherBuild));
                await host.StartAsync();
                old.Add((host, await host.StartLongCommandAsync()));
            }
            using var env = ProcessEnv.Set(("PSBASH_EXEC_SPILL_MS", "0"), ("PSBASH_EXEC_OVERFLOW_MAX", "1"));
            using var cts = new CancellationTokenSource(HangGuard.Limit);
            await using var launcher = IpcWorker.ConnectForTest("unix", baseEndpoint, MissingBinary);
            launcher.PrivateHostEndpointForTest = privateHost.Endpoint;

            var output = await launcher.QueryAsync("our command", cts.Token);

            Assert.Contains("ran-on-" + Path.GetFileName(privateHost.Endpoint), output);
            foreach (var (host, command) in old) await AssertFinishesUndisturbed(host, command);
        }
        finally { foreach (var (host, _) in old) await host.DisposeAsync(); }
    }

    // A launcher of another release started a host here and died; that host comes up, and takes a command, while we wait.
    [Fact]
    public async Task HostOfAnotherRelease_ComingUpWhileWeWaitForAPendingSpawn_IsNotTakenForADeadOne()
    {
        var baseEndpoint = NewBase();
        await using var old = new ScriptedHost(baseEndpoint, PayloadOf(OtherBuild));
        await using var next = new ScriptedHost(Slot(baseEndpoint, 1), HostProtocol.HealthPayload);
        await old.StartAsync();
        await next.StartAsync();
        var longCommand = await old.StartLongCommandAsync();
        old.Unanswered = 2;   // the first probe, and the one under the spawn lock
        using (var self = Process.GetCurrentProcess()) PendingHostSpawn.Record(baseEndpoint, self);
        using var env = ProcessEnv.Set(IpcTransportFactory.EndpointEnvVar, "unix:" + baseEndpoint);
        using var cts = new CancellationTokenSource(HangGuard.Limit);
        try
        {
            // The startup window is measured from this process's own start, and past it the recorded process is killed.
            await using var launcher = await IpcWorker.StartAsync(
                MissingBinary, startupTimeout: TimeSpan.FromDays(1), lifetime: Lifetime.Daemon, ct: cts.Token);

            Assert.Equal(next.Endpoint, launcher.Endpoint);
            await AssertFinishesUndisturbed(old, longCommand);
        }
        finally { PendingHostSpawn.Clear(baseEndpoint); }
    }

    // REGRESSION: the launcher that started the host was killed, so its record of the pending spawn stayed. Long after, one
    // missed look was enough to take the host for one that never came up, and it was killed under somebody's command.
    [Fact]
    public async Task BusyHost_WithTheSpawnRecordOfAKilledLauncher_MissingTheHealthLooks_KeepsItsCommand()
    {
        var baseEndpoint = NewBase();
        await using var old = new ScriptedHost(baseEndpoint, PayloadOf(OtherBuild));
        await using var next = new ScriptedHost(Slot(baseEndpoint, 1), HostProtocol.HealthPayload);
        await old.StartAsync();
        await next.StartAsync();
        using var hostProcess = new HostProcess();   // what the launcher would kill
        try
        {
            old.WriteSidecar(hostProcess);
            using (var process = Process.GetProcessById(hostProcess.Pid)) PendingHostSpawn.Record(baseEndpoint, process);
            var startupWindow = TimeSpan.FromMilliseconds(100);
            var windowEnd = new DateTime(PendingHostSpawn.TryRead(baseEndpoint)!.Value.StartTimeUtcTicks, DateTimeKind.Utc) + startupWindow;
            Assert.True(HangGuard.SpinUntil(() => DateTime.UtcNow > windowEnd));
            var longCommand = await old.StartLongCommandAsync();
            old.Unanswered = 3;   // the first look, and the two under the spawn lock
            using var env = ProcessEnv.Set(IpcTransportFactory.EndpointEnvVar, "unix:" + baseEndpoint);
            using var cts = new CancellationTokenSource(HangGuard.Limit);

            await using var launcher = await IpcWorker.StartAsync(
                MissingBinary, startupTimeout: startupWindow, lifetime: Lifetime.Daemon, ct: cts.Token);

            Assert.False(hostProcess.HasExited, "the host was killed under somebody's command");
            Assert.Equal(next.Endpoint, launcher.Endpoint);
            Assert.Null(PendingHostSpawn.TryRead(baseEndpoint));
            await AssertFinishesUndisturbed(old, longCommand);
        }
        finally { PendingHostSpawn.Clear(baseEndpoint); }
    }

    // A host removes its spawn record once it listens, and may still be warming up for long after that.
    [Fact]
    public async Task WaitingForTheLockHoldersHost_WithoutASpawnRecord_WatchesTheHostTheSidecarNames()
    {
        await using var host = new ScriptedHost(NewBase(), HostProtocol.HealthPayload);   // does not listen
        Directory.CreateDirectory(Path.GetDirectoryName(host.Endpoint)!);
        host.WriteSidecar();   // names this process, which uses CPU time
        using var lockHolder = HostSpawnLock.TryAcquire("unix", host.Endpoint, out _);
        Assert.NotNull(lockHolder);
        using var env = ProcessEnv.Set(IpcTransportFactory.EndpointEnvVar, "unix:" + host.Endpoint);
        using var cts = new CancellationTokenSource(HangGuard.Limit);

        var ex = await Assert.ThrowsAsync<HostUnavailableException>(() => IpcWorker.StartAsync(
            MissingBinary, startupTimeout: TimeSpan.FromMilliseconds(200), lifetime: Lifetime.Daemon, ct: cts.Token));

        Assert.Contains("while the host was still starting", ex.Message);
    }

    // Our command's connection broke, and by now a host of another release answers at the endpoint: it is not wedged.
    [Fact]
    public async Task HostOfAnotherRelease_AnsweringAfterOurConnectionBroke_KeepsItsEndpoint()
    {
        await using var old = new ScriptedHost(NewBase(), PayloadOf(OtherBuild));
        await old.StartAsync();
        old.WriteSidecar();
        await using var launcher = IpcWorker.ConnectForTest("unix", old.Endpoint, MissingBinary);

        await Assert.ThrowsAsync<IOException>(() => launcher.ExecuteAsync(ScriptedHost.DroppedCommand));

        Assert.NotNull(HostMetadata.TryRead("unix", old.Endpoint));
        await using var stillThere = await new UnixSocketTransport(old.Endpoint).ConnectAsync();
    }

    [Fact]
    public void TheStateDocument_IsOfThisModel()
    {
        string sum = "sha256 " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ModelFile("host-retire-obsolete.kdl")))).ToLowerInvariant();
        Assert.True(ModelFile("host-retire-obsolete.md").Split('\n')[0].Contains(sum),
            "host-retire-obsolete.md is of another model: run models/races/host-retire-obsolete.gen.sh");
    }

    private static string ModelFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
                return File.ReadAllText(Path.Combine(dir.FullName, "models", "races", name)).Replace("\r", "");
        throw new InvalidOperationException("Repo root (the dir with CLAUDE.md) not found.");
    }
}
