using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Core.Tests;

/// <summary>
/// PowerShell's provider-path resolution is called in ONE place, <c>PsBash.Cmdlets/ProviderPaths.cs</c>. Off Windows
/// the FileSystem provider folds every <c>\</c> to <c>/</c>, but there a <c>\</c> is an ordinary file-name character
/// (docs/specs/paths.md): a cmdlet that called <c>GetUnresolvedProviderPathFromPSPath</c> itself resolved a file named
/// <c>back\nslash</c> as <c>back/nslash</c>, so <c>cat</c>, <c>stat</c>, <c>ls</c>, <c>rm</c>, <c>cp</c>, <c>mv</c>,
/// <c>touch</c>, <c>test -e</c> and <c>&lt; file</c> all failed on it. A file operand resolves through
/// <c>FileSystemHelpers.ProviderPath</c>; the module through <c>BashRuntime.UnresolvedProviderPath</c>.
/// The behaviour is pinned by <c>BackslashFileNameTests</c> (Cmdlets.Tests) and the oracle
/// <c>RuntimeCommandParityDifferentialTests.BackslashInAFileName_*</c>.
/// Oracle note (qa-rubric Directive 1): a repo-structure invariant with no bash equivalent.
/// </summary>
public class ProviderPathChokePointGuardTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repo root (the dir with CLAUDE.md) not found.");
    }

    // The PathIntrinsics / PSCmdlet resolvers that run a path through the provider's separator normalisation.
    private static readonly Regex ProviderResolve = new(
        @"\b(?:GetUnresolvedProviderPathFromPSPath|GetResolvedProviderPathFromPSPath|GetResolvedPSPathFromPSPath)\s*\(",
        RegexOptions.Compiled);

    private const string ChokePoint = "ProviderPaths.cs";

    private static readonly string[] ProductDirs =
        ["PsBash.Cmdlets", "PsBash.Transpiler", "PsBash.Host", "PsBash.Core", "PsBash.Shell", "PsBash.Module"];

    [Fact]
    public void ProductCode_ResolvesProviderPathsOnlyThroughTheChokePoint()
    {
        var offenders = new List<string>();
        foreach (var project in ProductDirs)
        {
            var dir = Path.Combine(RepoRoot(), "src", project);
            foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                    || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
                if (Path.GetExtension(file) is not (".cs" or ".psm1" or ".ps1")) continue;
                if (Path.GetFileName(file) == ChokePoint) continue;

                var lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    var t = lines[i].TrimStart();
                    if (t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("#", StringComparison.Ordinal)) continue;
                    if (ProviderResolve.IsMatch(lines[i]))
                        offenders.Add($"{project}/{Path.GetFileName(file)}:{i + 1}: {t}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "Resolve a file operand with FileSystemHelpers.ProviderPath (a wildcard: ProviderPaths.Resolved; psm1: " +
            "[PsBash.Cmdlets.BashRuntime]::UnresolvedProviderPath), never PowerShell's provider-path API directly: off " +
            "Windows it turns a file name's '\\' into '/'. Offenders:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void TheChokePoint_StillExists()
        => Assert.True(File.Exists(Path.Combine(RepoRoot(), "src", "PsBash.Cmdlets", ChokePoint)),
            $"{ChokePoint} moved; update ProviderPathChokePointGuardTests.ChokePoint.");

    [Fact]
    public void TheGuard_CatchesEachSpelling()
    {
        Assert.Matches(ProviderResolve, "resolved = cmdlet.SessionState.Path.GetUnresolvedProviderPathFromPSPath(p);");
        Assert.Matches(ProviderResolve, "var r = GetUnresolvedProviderPathFromPSPath(value);");
        Assert.Matches(ProviderResolve, "foreach (var m in SessionState.Path.GetResolvedProviderPathFromPSPath(p, out _))");
        Assert.Matches(ProviderResolve, "$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($p)");
        Assert.DoesNotMatch(ProviderResolve, "/// <c>GetUnresolvedProviderPathFromPSPath</c> folds `..`");
    }
}
