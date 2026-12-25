using PsBash.Host.Runtime;
using PsBash.Host.Shell;
using Xunit;

namespace PsBash.Host.Tests.Shell;

/// <summary>
/// The prompt starts a program with bare arguments itself, and finds the file of <c>source</c>, both from its own copy of the
/// session's folder. The copy follows the session, also into a folder that is gone (here: one that never was, so that nothing
/// is removed): the prompt then starts nothing itself, and the session's own rule answers.
/// REGRESSION: the copy stayed at the folder before, and a program run after a lost <c>cd</c> worked there.
/// Oracle: bash 5.2 in a removed folder: a relative name fails.
/// </summary>
[Collection("SdkHost")]
public sealed class InteractiveSessionFolderTests : IAsyncLifetime
{
    private readonly HostWorkerFixture _fixture = new();
    private readonly string _real = Directory.CreateTempSubdirectory("psbash-prompt-").FullName;
    private string Never => Path.Combine(_real, "never");
    private SdkWorker _worker = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        File.WriteAllText(Path.Combine(_real, "zz-here.sh"), "exit 7\n");
        _worker = _fixture.CreateWorker();
        await Go($"Set-Location -LiteralPath '{_real}'");
    }

    public async Task DisposeAsync()
    {
        await Go($"Set-Location -LiteralPath '{Path.GetTempPath()}'");
        await _fixture.DisposeAsync();
        File.Delete(Path.Combine(_real, "zz-here.sh"));
        Directory.Delete(_real);
    }

    private async Task Go(string pwsh)
    {
        await _worker.ExecuteAsync(pwsh);
        await InteractiveShell.SyncWorkerStateAsync(_worker);
    }

    private Task Lose() => Go($"[PsBash.Cmdlets.BashRuntime]::StayIn($ExecutionContext.SessionState, '{Never}')");

    /// <summary>The file <c>source zz-here.sh</c> means at the prompt.</summary>
    private static string Sourced()
    {
        Assert.True(InteractiveShell.TryGetInteractiveSourceTarget("source zz-here.sh", out var file));
        return file;
    }

    [SkippableFact]
    public async Task AProgram_IsLeftToTheSession_WhereItsFolderIsGone()
    {
        Skip.If(OperatingSystem.IsWindows(), "no /bin/sh on Windows");
        Assert.True(InteractiveShell.TryRunDirect("/bin/sh zz-here.sh", out int status));
        Assert.Equal(7, status);

        await Lose();
        Assert.False(InteractiveShell.TryRunDirect("/bin/sh zz-here.sh", out _));
    }

    [Fact]
    public async Task Source_MeansTheSessionsFolder_WhereItIsGone()
    {
        Assert.Equal(Path.Combine(_real, "zz-here.sh"), Sourced());

        await Lose();
        Assert.Equal(Path.Combine(Never, "zz-here.sh"), Sourced());
    }

    /// <summary>A PowerShell drive is a name for a folder; the prompt needs the folder.</summary>
    [Fact]
    public async Task OnAPowerShellDrive_TheFolderIsTheRealOne()
    {
        await Go($"Set-Location -LiteralPath '{Path.GetTempPath()}'");
        await Go($"$null = New-PSDrive -Name zzpsb -PSProvider FileSystem -Root '{_real}' -Scope Global; Set-Location zzpsb:");
        Assert.Equal(Path.Combine(_real, "zz-here.sh"), Sourced());
    }

    /// <summary>A name may end in a blank, and one without it be there too.</summary>
    [SkippableFact]
    public async Task AFolderWhoseNameEndsInABlank_IsNotTheOneWithout()
    {
        Skip.If(OperatingSystem.IsWindows(), "a name cannot end in a blank on Windows");
        await Go($"[PsBash.Cmdlets.BashRuntime]::StayIn($ExecutionContext.SessionState, '{_real} ')");
        Assert.Equal(Path.Combine(_real + " ", "zz-here.sh"), Sourced());
    }
}
