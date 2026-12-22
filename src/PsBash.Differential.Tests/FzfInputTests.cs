using PsBash.Testing;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// <c>fzf</c> picks from the lines a ps-bash command writes, as plain text. Until 2026-12 the only test of this was empty and
/// said that fzf gets a formatted table; it does not. Oracle: bash 5.2.21 with fzf on Ubuntu 24.04, the same scripts in a
/// folder with the files <c>alpha</c> and <c>beta</c>. <c>-f</c> filters without the interactive screen, which is not tested.
/// </summary>
public class FzfInputTests
{
    [SkippableTheory]
    [InlineData("printf 'alpha\\nbeta\\n' | fzf -f bet", "beta")]
    [InlineData("ls | fzf -f bet", "beta")]
    [InlineData("ls -l | fzf -f beta | wc -l | tr -d ' '", "1")]
    [InlineData("x=$(ls | fzf -f bet); echo \"[$x]\"", "[beta]")]
    [InlineData("ls | fzf -f bet | xargs echo got", "got beta")]
    public async Task Fzf_PicksFromPlainLines(string script, string expected)
    {
        Skip.If(!OnPath("fzf"), "fzf not installed");
        var folder = Directory.CreateTempSubdirectory("psb-fzf-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "alpha"), "");
            File.WriteAllText(Path.Combine(folder, "beta"), "");
            var result = await PsBashRunner.Create().WithTimeout(90).RunScriptAsync($"cd '{folder.Replace('\\', '/')}'; {script}");
            Assert.Equal(expected, result.Stdout.ReplaceLineEndings("\n").TrimEnd('\n'));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(d => File.Exists(Path.Combine(d, OperatingSystem.IsWindows() ? program + ".exe" : program)));
}
