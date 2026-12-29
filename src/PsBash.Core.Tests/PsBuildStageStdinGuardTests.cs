using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PsBash.Testing;
using Xunit;

namespace PsBash.Core.Tests;

/// <summary>
/// Keeps the stage-stdin model honest (docs/specs/emitter-strategy.md "Stage stdin"): a pipe stage's records are
/// <c>$input</c> of the stage's own script block only, and every wrapper nested inside sees an empty one. Five bugs of one
/// family came from emitted text that named <c>$input</c> somewhere a wrapper could already have hidden it. The emitted
/// text may name it only through the <c>PsBuild</c> stage-stdin primitives (<c>StdinScope</c>, <c>ForwardStageInput</c>,
/// <c>DrainStageInput</c>, <c>FunctionStdinScope</c>), so the transpiler's other sources must not contain the token.
/// Oracle note (qa-rubric Directive 1): a repo-structure invariant with no bash equivalent.
/// </summary>
public class PsBuildStageStdinGuardTests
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

    [Fact]
    public void Transpiler_NamesThePipeStageInputOnlyInPsBuild()
    {
        var offenders = new List<string>();
        var dir = Path.Combine(RepoRoot(), "src", "PsBash.Transpiler");
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
            var name = Path.GetFileName(file);
            if (EmitterSources.IsPsBuild(file)) continue;

            // PsEmitter.cs is Latin-1; the token is ASCII either way.
            var lines = File.ReadAllLines(file, Encoding.Latin1);
            for (int i = 0; i < lines.Length; i++)
            {
                var t = lines[i].TrimStart();
                if (t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("*", StringComparison.Ordinal)) continue;
                // A trailing comment may describe the model; only the code before it counts.
                int comment = t.IndexOf(" // ", StringComparison.Ordinal);
                var code = comment < 0 ? t : t.Substring(0, comment);
                if (code.Contains("$input", StringComparison.Ordinal))
                    offenders.Add($"{name}:{i + 1}: {t}");
            }
        }

        Assert.True(offenders.Count == 0,
            "A pipe stage's `$input` must be handed on through PsBuild (StdinScope / ForwardStageInput / DrainStageInput): " +
            "anywhere else a wrapper may already hide it. Offenders:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// "Does this code read stdin?" is asked in ONE place, the emitter's stdin probe (PsEmitter.StdinProbe.cs): it answers
    /// "no" only for code PROVEN to read nothing. Three sites used to answer it by looking for a reader in emitted text,
    /// each with its own marker list (a read loop's body, a function body, the launcher's forwarding), so a reader the text
    /// does not show -- behind a function call, a sourced file, a background job, a program -- read nothing. A new site
    /// that scans emitted text for a reader fails here.
    /// </summary>
    [Fact]
    public void Transpiler_AsksWhetherCodeReadsStdinOnlyThroughTheProbe()
    {
        string[] markers =
        {
            "ReadsSharedStdin(",
            "Contains(\"__BashStdIn\"", "Contains(LauncherStdinVariable",
            "Contains(\"Invoke-BashRead\"", "Contains(\"Invoke-BashMapfile\"",
            "Contains(\"Enter-BashNativeStdin\"", "Contains(\"Resolve-BashCommand -Fed\"",
        };
        var offenders = new List<string>();
        var dir = Path.Combine(RepoRoot(), "src", "PsBash.Transpiler");
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
            var name = Path.GetFileName(file);
            if (EmitterSources.IsPsBuild(file) || name == "PsEmitter.StdinProbe.cs") continue;

            var lines = File.ReadAllLines(file, Encoding.Latin1);
            for (int i = 0; i < lines.Length; i++)
            {
                var t = lines[i].TrimStart();
                if (t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("*", StringComparison.Ordinal)) continue;
                foreach (var marker in markers)
                    if (t.Contains(marker, StringComparison.Ordinal))
                        offenders.Add($"{name}:{i + 1}: {t}");
            }
        }

        Assert.True(offenders.Count == 0,
            "Whether emitted code reads stdin must be asked through PsEmitter.ProbeStdinScope (a text scan cannot see a " +
            "reader behind a function, a sourced file, a job or a program). Offenders:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void PsBuild_NamesThePipeStageInputThroughOneConstant()
    {
        var offenders = new List<string>();
        foreach (var file in EmitterSources.PsBuildFiles(RepoRoot()))
        {
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                var t = lines[i].TrimStart();
                if (t.StartsWith("//", StringComparison.Ordinal)) continue;
                if (t.Contains("$input", StringComparison.Ordinal) && !t.StartsWith("public const string StageInput", StringComparison.Ordinal))
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {t}");
            }
        }
        Assert.True(offenders.Count == 0, "PsBuild must spell `$input` only as StageInput. Offenders:\n  " + string.Join("\n  ", offenders));
    }
}
