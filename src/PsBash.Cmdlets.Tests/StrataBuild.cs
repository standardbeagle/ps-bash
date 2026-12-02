namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Whether this build of PsBash.Cmdlets includes the Strata-backed cmdlets (Format-Styled /
/// Show-Styled / the *Tui cmdlets). Strata is on by default (nuget.org, see src/Strata.props); a
/// -p:UseStrata=false build compiles those cmdlets out, and tests that need them SKIP with a reason, not fail.
/// Detected at runtime by type presence, so it can never disagree with what was actually built.
/// </summary>
internal static class StrataBuild
{
    public const string SkipReason =
        "Strata is not built in (UseStrata=false): Show-Styled/Format-Styled/*Tui cmdlets are compiled out.";

    public static bool Enabled { get; } =
        typeof(BashRuntime).Assembly.GetType("PsBash.Cmdlets.ShowStyledCommand") is not null;

    /// <summary>Cmdlet names whose real implementation exists only when Strata is built in (without it a stand-in
    /// reports "not included in this build", exit 127).</summary>
    public static readonly string[] GatedCmdletTargets =
        { "Invoke-BashGitTui", "Invoke-BashFfmpegTui" };
}
