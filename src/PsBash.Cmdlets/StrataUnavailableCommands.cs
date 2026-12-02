using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Stand-ins for the Strata-gated TUI cmdlets (<c>gtui</c>, <c>avtui</c>) in a build without Strata (see
/// <c>src/Strata.props</c>; compiled only when <c>UseStrata</c> is not true). The psm1 aliases are unconditional, so
/// without these the name resolved (<c>type -t gtui</c> = file) and then failed with PowerShell's
/// "Invoke-BashGitTui: command not found". Like <c>psav</c> without ffmpeg, the command now says what is missing:
/// <c>gtui: not included in this build (needs Strata; see docs)</c> on stderr, exit 127.
/// </summary>
internal static class StrataUnavailable
{
    internal const string DocsUrl = "https://dev.standardbeagle.com/ps-bash/guides/interactive-tui/";

    internal static string Message(string name) => $"{name}: not included in this build (needs Strata; see {DocsUrl})";

    internal static void Report(PSCmdlet cmdlet, string name)
    {
        FileSystemHelpers.WriteBashError(cmdlet, Message(name));
        FileSystemHelpers.SetLastExitCode(cmdlet, 127);
    }
}

/// <summary><c>gtui</c> in a build without Strata: reports that it is not included (exit 127).</summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashGitTui")]
public sealed class InvokeBashGitTuiCommand : BashCmdlet
{
    [Parameter(Position = 0, ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    protected override void EndProcessing() => StrataUnavailable.Report(this, "gtui");
}

/// <summary><c>avtui</c> in a build without Strata: reports that it is not included (exit 127).</summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashFfmpegTui")]
public sealed class InvokeBashFfmpegTuiCommand : BashCmdlet
{
    [Parameter(Position = 0, ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    protected override void EndProcessing() => StrataUnavailable.Report(this, "avtui");
}
