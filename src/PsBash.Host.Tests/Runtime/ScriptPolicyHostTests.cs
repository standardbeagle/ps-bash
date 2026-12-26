using PsBash.Cmdlets;
using PsBash.Core.Runtime.Ipc;
using PsBash.Host.Runtime;
using PsBash.Host.Server;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// Under an enforced script policy the host opens no runspace, and answers a command with the reason and status 126.
/// Oracle note (Directive 1): host-internal, no bash equivalent; hand-written asserts.
/// </summary>
[Collection("SdkHost")]
public sealed class ScriptPolicyHostTests : IDisposable
{
    public void Dispose() => ScriptPolicy.AskForTests.Value = null;

    [Fact]
    public void NoRunspaceIsOpened()
    {
        ScriptPolicy.AskForTests.Value = static () => ScriptPolicyMode.Enforce;
        Assert.Throws<ScriptPolicyException>(static () => SdkRunspace.Create());
        Assert.False(EnginePrimer.Prime());
    }

    [Fact]
    public async Task ACommand_IsAnsweredWithTheReason()
    {
        ScriptPolicy.AskForTests.Value = static () => ScriptPolicyMode.Enforce;
        var (exitCode, frames) = await AnswerAsync(new Mode.Command("Invoke-BashEcho 'unused'"));

        Assert.Equal(126, exitCode);
        var frame = Assert.Single(frames);
        Assert.Equal(StreamTag.Stderr, frame.Tag);
        Assert.StartsWith("ps-bash: this computer's script policy limits PowerShell.", frame.Line);
    }

    /// <summary>A launcher sends its command only to a healthy host, so without this it would wait and never see the reason.</summary>
    [Fact]
    public async Task TheHost_IsHealthy()
    {
        ScriptPolicy.AskForTests.Value = static () => ScriptPolicyMode.Enforce;
        var (exitCode, frames) = await AnswerAsync(new Mode.Health());

        Assert.Equal((0, HostProtocol.HealthPayload), (exitCode, Assert.Single(frames).Line));
    }

    private static async Task<(int ExitCode, List<(string Line, StreamTag Tag)> Frames)> AnswerAsync(Mode request)
    {
        await using var pool = new WorkerPool<SdkWorker>(warmTarget: 0, max: 1, SdkWorker.Create);
        await using var stream = new MemoryStream();
        await HostProtocol.WriteRequestAsync(stream, request, CancellationToken.None);
        stream.Position = 0;
        await new Connection(stream, pool).HandleAsync(CancellationToken.None);
        stream.Position = 0;
        _ = await HostProtocol.ReadRequestAsync(stream, CancellationToken.None); // the answer follows it
        var frames = new List<(string Line, StreamTag Tag)>();
        var exitCode = await HostProtocol.ReadResponseAsync(stream, (line, tag) => frames.Add((line, tag)), CancellationToken.None);
        return (exitCode, frames);
    }
}
