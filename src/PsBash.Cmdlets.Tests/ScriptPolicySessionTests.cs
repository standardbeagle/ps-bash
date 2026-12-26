using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// ps-bash follows a limited PowerShell session (Constrained Language Mode, as under a script policy): it does not run there,
/// and says why.
/// Oracle note (qa-rubric Directive 1): PowerShell-only, no bash equivalent; hand-written asserts.
/// </summary>
public sealed class ScriptPolicySessionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("psbash-policy-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Marker => Path.Combine(_folder, "ran.txt");

    private static (string[] Output, string Errors) Run(PowerShell pwsh, string script)
    {
        pwsh.Commands.Clear();
        pwsh.Streams.ClearStreams();
        string thrown = "";
        string[] output = [];
        try { output = [.. pwsh.AddScript(script).Invoke().Select(static o => o?.ToString() ?? "")]; }
        catch (RuntimeException ex) { thrown = ex.Message; }
        return (output, string.Join(" | ", pwsh.Streams.Error.Select(static e => e.ToString()).Append(thrown)));
    }

    private static void Limit(PowerShell pwsh)
    {
        pwsh.Runspace.SessionStateProxy.LanguageMode = PSLanguageMode.ConstrainedLanguage;
        Assert.Equal(["ConstrainedLanguage"], Run(pwsh, "[string]$ExecutionContext.SessionState.LanguageMode").Output);
    }

    [Theory]
    [InlineData("Invoke-BashTouch 'MARKER'")]
    [InlineData("'x' | Invoke-BashTee 'MARKER'")]
    [InlineData("Invoke-BashBash -c \"echo x > 'MARKER'\"")]
    public void ACommand_IsRefused_AndRunsNothing(string script)
    {
        using var pwsh = PwshTestFixture.Create();
        using var runspace = pwsh.Runspace;
        Limit(pwsh);

        var (_, errors) = Run(pwsh, script.Replace("MARKER", Marker.Replace("'", "''")));

        Assert.Contains("this PowerShell session is limited (ConstrainedLanguage)", errors);
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData("Continue")]
    [InlineData("SilentlyContinue")]
    [InlineData("Ignore")]
    public void TheModule_DoesNotLoad_AndSaysWhy(string errorAction)
    {
        var state = InitialSessionState.CreateDefault2();
        if (OperatingSystem.IsWindows()) state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var runspace = RunspaceFactory.CreateRunspace(state);
        runspace.Open();
        using var pwsh = PowerShell.Create();
        pwsh.Runspace = runspace;
        runspace.SessionStateProxy.SetVariable("ErrorActionPreference", errorAction);
        Limit(pwsh);

        var (_, errors) = Run(pwsh, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PsBash.psm1")));

        if (errorAction == "Continue") Assert.Contains("PsBash: this PowerShell session is limited", errors);
        Assert.Null(runspace.SessionStateProxy.InvokeCommand.GetCommand("Emit-BashLine", CommandTypes.Function));
    }
}
