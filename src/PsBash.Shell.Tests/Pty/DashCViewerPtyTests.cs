using System.Runtime.InteropServices;
using PsBash.Core.Runtime;
using Xunit;

namespace PsBash.Shell.Tests.Pty;

/// <summary>
/// <c>ps-bash -c CMD</c> on a real terminal, where CMD opens a full-screen viewer: the viewer runs (bash runs any program
/// of <c>bash -c</c> on the terminal it was given). REGRESSION: the command ran in the daemon, whose stdio is pipes,
/// and the viewer refused "needs an interactive terminal" (DEMOS.md R12). <see cref="TerminalCommandProtocol"/>.
/// </summary>
[Collection("PtyHarness")]
public class DashCViewerPtyTests
{
    private static readonly TimeSpan Timeout = PsBash.Testing.HangGuard.Limit; // a hang guard only

    private const string ViewerFooter = @"j/k move[^\n]*q quit";

    [SkippableFact]
    [Trait("Platform", "Posix")]
    public async Task DashC_ShowStyledOnATerminal_RunsTheViewer_AndExitsWithItsStatus()
    {
        Skip.If(RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            "POSIX-only — the ConPTY path is verified by the Windows ConPTY driver");
        var psBash = PtyHarness.FindPsBashBinary();
        Skip.If(psBash is null, "ps-bash launcher binary not found — build src/PsBash.Shell first");

        // Ready on the viewer, on its refusal, on a build without Strata (Show-Styled not found), or on the command's end.
        await using var harness = await PtyHarness.StartAsync(psBash!,
            arguments: new[] { "-c", "seq 1 3 | Show-Styled; echo after_viewer" },
            readyPattern: ViewerFooter + "|interactive terminal|not found|not included|after_viewer", startTimeout: Timeout);
        var screen = harness.ReadOutput();
        Skip.If(screen.Contains("not found") || screen.Contains("not included"),
            "Strata is not built in (UseStrata=false): Show-Styled is compiled out.");

        Assert.DoesNotContain("interactive terminal", screen);
        Assert.Matches(ViewerFooter, screen);
        await harness.WriteKeysAsync("q");
        await harness.WaitForRegexAsync(@"after_viewer", Timeout);
        Assert.Equal(0, await harness.WaitForExitAsync(Timeout));
    }

    [Theory]
    [InlineData("gtui", true)]
    [InlineData("cd repo && gtui", true)]
    [InlineData("seq 3 | Show-Styled", true)]
    [InlineData("if true; then avtui .; fi", true)]
    [InlineData("ls | browse", true)]
    [InlineData("echo gtui", false)]
    [InlineData("echo 'x' | grep gtui", false)]
    [InlineData("gtuix", false)]
    [InlineData("ls -la", false)]
    public void MayRunViewer_FindsAViewerAtACommandPosition(string bash, bool expected)
    {
        Assert.Equal(expected, TerminalCommandProtocol.MayRunViewer(bash));
    }
}
