using PsBash.Host.Runtime;
using PsBash.Testing;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// A runspace that opens for a later command, beside one that runs, prints nothing into that command's output
/// (<see cref="ExitTrackingHostUI.BeginOpening"/>). REGRESSION: a script that set TMPDIR to a folder that is not there got
/// "The specified drive root ... does not exist" on its output, now and then, from the spare that opened meanwhile.
///
/// Oracle note (qa-rubric Directive 1): bash has no such message; it prints nothing for a missing TMPDIR.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class RunspaceOpeningOutputTests
{
    [Fact]
    public async Task ARunspaceOpening_WithAMissingTemporaryFolder_PrintsNothingIntoTheRunningCommand()
    {
        await using (await SdkRunspaceNow()) { } // a host has opened one before its first command
        var missing = Path.Combine(Path.GetTempPath(), "psb-missing-" + Guid.NewGuid().ToString("N")[..8]);
        using var env = ProcessEnv.Preserve("TMPDIR", "TMP", "TEMP")
            .Change("TMPDIR", missing).Change("TMP", missing).Change("TEMP", missing);
        var commandsOutput = new StringWriter();
        var prior = Console.Error;
        Console.SetError(commandsOutput); // as SdkWorker does while a command runs
        try
        {
            await using (await SdkRunspaceNow()) { }
        }
        finally { Console.SetError(prior); }
        Assert.Equal("", commandsOutput.ToString());
    }

    private static Task<SdkRunspace> SdkRunspaceNow() => Task.Run(static () => SdkRunspace.Create()).WaitAsync(HangGuard.Limit);
}
