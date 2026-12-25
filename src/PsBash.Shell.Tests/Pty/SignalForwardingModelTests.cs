using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using PsBash.Shell.Pty;
using PsBash.Testing;
using Xunit;

namespace PsBash.Shell.Tests.Pty;

/// <summary>
/// Walks the scenarios of <c>models/races/signal-forwarding.kdl</c> with the real forwarder and spawner, a real host under a
/// PTY and a real SIGTSTP, whose handler is held until the scenario lets it go on. The model holds what must be true of every order of steps; this shows that the code takes them.
/// <c>signal-forwarding.feature</c> is generated (<c>signal-forwarding.gen.sh</c>), so no test needs statewalk. Part of
/// <see cref="SignalForwarderTests"/> because a raised signal reaches every forwarder that is alive.
/// </summary>
public partial class SignalForwarderTests
{
    private static string ModelFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CLAUDE.md"))) return File.ReadAllText(Path.Combine(dir.FullName, "models", "races", name)).Replace("\r", "");
        throw new InvalidOperationException("Repo root (the dir with CLAUDE.md) not found.");
    }

    public static TheoryData<string, string> ForwardingScenarios
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var scenario in ModelFile("signal-forwarding.feature").Split("\nScenario: ").Skip(1))
            {
                var lines = scenario.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                data.Add(lines[0], string.Join(' ', lines.Where(l => l.StartsWith("Do ")).Select(l => l.Split(' ')[1])));
            }
            return data;
        }
    }

    [Fact]
    public void TheForwardingScenariosAndTheirStateDocument_AreOfThisModel()
    {
        string sum = "sha256 " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ModelFile("signal-forwarding.kdl")))).ToLowerInvariant();
        foreach (var generated in new[] { "signal-forwarding.feature", "signal-forwarding.md" })
            Assert.True(ModelFile(generated).Split('\n')[0].Contains(sum), $"{generated} is of another model: run models/races/signal-forwarding.gen.sh");
        var steps = ForwardingScenarios.SelectMany(s => ((string)s[1]).Split(' ')).ToHashSet();
        Assert.Superset(new HashSet<string> { "hook", "raise", "look", "send", "lookAtEnded", "lookAtReaped", "exits", "reap", "unhook" }, steps);
    }

    [SkippableTheory]
    [Trait("Platform", "Posix")]
    [MemberData(nameof(ForwardingScenarios))]
    public async Task Posix_AForwardingScenario(string scenario, string steps)
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "POSIX-only");
        await using var pty = await PtyAllocator.AllocateAsync(cols: 80, rows: 24);
        await using var host = PtySpawner.Spawn("/bin/sh", ["-c", "trap 'echo caught' TSTP; " + ReadyAndWait], pty);
        using var output = new StreamReader(pty.Output);
        SignalForwarder? forwarder = null;
        // Not disposed: a handler still held up when the scenario is over uses them.
        SemaphoreSlim arrived = new(0), goOn = new(0);
        var wasSent = Channel.CreateUnbounded<bool>();
        bool SignalHost(int signal)
        {
            arrived.Release();
            goOn.Wait(HangGuard.Limit);
            bool sent = host.SignalGroup(signal);
            wasSent.Writer.TryWrite(sent);
            return sent;
        }
        async Task<bool> LetGoOn()
        {
            goOn.Release();
            return await wasSent.Reader.ReadAsync().AsTask().WaitAsync(HangGuard.Limit);
        }
        try
        {
            Assert.Equal("ready", await output.ReadLineAsync().WaitAsync(HangGuard.Limit));
            foreach (var step in steps.Split(' '))
            {
                switch (step)
                {
                    case "hook": forwarder = SignalForwarder.Install(SignalHost, pty, isLauncherStdinTty: true); break;
                    case "raise":
                        Assert.Equal(0, Raise(SIGTSTP));
                        Assert.True(await arrived.WaitAsync(HangGuard.Limit), "the signal did not arrive");
                        break;
                    case "look": // one step with `send` in the code: under the lock nothing comes between
                        Assert.True(await LetGoOn(), "a running host must get the signal");
                        Assert.Equal("caught", await output.ReadLineAsync().WaitAsync(HangGuard.Limit));
                        break;
                    case "send": break;
                    case "lookAtEnded" or "lookAtReaped":
                        Assert.False(await LetGoOn(), "sent to a pid that is no longer the host's");
                        break;
                    case "exits":
                        Assert.True(host.SignalGroup(SIGKILL));
                        await WaitUntilEndedAsync(host.Pid);
                        break;
                    case "reap": await host.WaitForExitAsync(CancellationToken.None).WaitAsync(HangGuard.Limit); break;
                    case "unhook": forwarder!.Dispose(); break;
                    default: Assert.Fail($"{scenario}: the model has a step this test does not know: {step}"); break;
                }
            }
            // Whoever waited for the host, the launcher still learns how it ended.
            host.SignalGroup(SIGKILL);
            Assert.Equal(128 + SIGKILL, await host.WaitForExitAsync(CancellationToken.None).WaitAsync(HangGuard.Limit));
        }
        finally
        {
            goOn.Release();
            host.SignalGroup(SIGKILL);
            forwarder?.Dispose();
        }
    }
}
