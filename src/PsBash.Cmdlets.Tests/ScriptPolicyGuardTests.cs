using System.Management.Automation.Runspaces;
using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>ScriptPolicy</c> decides whether ps-bash runs under the computer's script policy, and every runspace is created there.
/// Oracle note (qa-rubric Directive 1): a repo-structure invariant with no bash equivalent, so a source check.
/// </summary>
public class ScriptPolicyGuardTests
{
    private static readonly Regex Opens = new(
        @"\bRunspaceFactory\b|\bRunspacePool\b|\bPowerShellProcessInstance\b"
        + @"|\bPowerShell\s*\.\s*Create\s*\(\s*(?!\)|RunspaceMode\.CurrentRunspace\b)"
        + @"|\bLanguageMode\s*=[^=>]",
        RegexOptions.CultureInvariant);

    private static bool OpensARunspace(string source) =>
        Opens.IsMatch(Regex.Replace(source, @"//[^\n]*", ""));

    [Fact]
    public void OnlyScriptPolicy_CreatesARunspace()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ps-bash.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var separator = Path.DirectorySeparatorChar;
        int scanned = 0;
        var offenders = new List<string>();
        foreach (var project in Directory.EnumerateDirectories(Path.Combine(root!.FullName, "src")))
        {
            var name = Path.GetFileName(project);
            if (name.EndsWith(".Tests", StringComparison.Ordinal) || name is "PsBash.Testing" or "PsBash.Spec") continue;
            foreach (var file in Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(project, file);
                if (rel.StartsWith("bin" + separator, StringComparison.Ordinal) || rel.StartsWith("obj" + separator, StringComparison.Ordinal)
                    || Path.GetFileName(file) == "ScriptPolicy.cs") continue;
                scanned++;
                if (OpensARunspace(File.ReadAllText(file))) offenders.Add(name + "/" + rel);
            }
        }
        Assert.True(scanned > 100, $"scanned {scanned} files; the scan no longer sees the sources");
        Assert.True(offenders.Count == 0, "Create the runspace with ScriptPolicy.CreateRunspace:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void ACmdletThatOverridesBeginProcessing_CallsTheBase()
    {
        // The session check is there (BashCmdlet); an override without the call runs in a limited session.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ps-bash.sln"))) root = root.Parent;
        var overrides = Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", "PsBash.Cmdlets"), "*.cs", SearchOption.TopDirectoryOnly)
            .Where(static f => Path.GetFileName(f) != "BashCmdlet.cs")
            .SelectMany(static f => Regex.Matches(File.ReadAllText(f), @"override void BeginProcessing\(\)\s*(\{\s*)?(base\.BeginProcessing\(\);)?")
                .Select(m => (File: Path.GetFileName(f), CallsBase: m.Groups[2].Success)))
            .ToList();
        Assert.True(overrides.Count >= 10, $"found {overrides.Count} overrides; the scan no longer sees them");
        Assert.Empty(overrides.Where(static o => !o.CallsBase).Select(static o => o.File));
    }

    [Theory]
    [InlineData("var r = RunspaceFactory.CreateRunspace(iss);", true)]
    [InlineData("using var p = PowerShell.Create(iss);", true)]
    [InlineData("iss.LanguageMode = PSLanguageMode.FullLanguage;", true)]
    [InlineData("var r = ScriptPolicy.CreateRunspace(iss);", false)]
    [InlineData("using var p = PowerShell.Create();", false)]
    [InlineData("using var p = PowerShell.Create(RunspaceMode.CurrentRunspace);", false)]
    [InlineData("if (s.LanguageMode == PSLanguageMode.FullLanguage) return;", false)]
    [InlineData("/// <c>RunspaceFactory</c>", false)]
    public void TheScan_SeesARunspaceCreatedElsewhere(string code, bool opens) => Assert.Equal(opens, OpensARunspace(code));

    private static T With<T>(Func<ScriptPolicyMode> policy, Func<T> run)
    {
        ScriptPolicy.AskForTests.Value = policy;
        try { return run(); }
        finally { ScriptPolicy.AskForTests.Value = null; }
    }

    [Fact]
    public void AnEnforcedPolicy_IsRefused_OthersAreNot()
    {
        Assert.Contains("this computer's script policy", With(() => ScriptPolicyMode.Enforce, () => ScriptPolicy.Refusal()));
        Assert.Null(With(() => ScriptPolicyMode.Audit, () => ScriptPolicy.Refusal()));
        Assert.Null(With(() => ScriptPolicyMode.None, () => ScriptPolicy.Refusal()));
    }

    [Fact]
    public void NoAnswer_CountsAsEnforced_AndNamesOnlyTheKindOfFailure()
    {
        var failed = With<string?>(() => throw new DllNotFoundException("some path"), () => ScriptPolicy.Refusal());
        Assert.Contains("DllNotFoundException", failed);
        Assert.DoesNotContain("some path", failed);
        Assert.Contains("unknown answer 7", With(() => (ScriptPolicyMode)7, () => ScriptPolicy.Refusal()));
    }

    [Fact]
    public void ARunspace_IsNotCreatedUnderAnEnforcedPolicy() =>
        With(() => ScriptPolicyMode.Enforce, () => Assert.Throws<ScriptPolicyException>(
            () => ScriptPolicy.CreateRunspace(InitialSessionState.CreateDefault2())));
}
