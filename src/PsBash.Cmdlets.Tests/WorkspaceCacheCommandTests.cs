using System.Management.Automation;
using System.Text;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Command-level cache coherence: a write by one command is visible to the next read command in the same host,
/// even though the read path is served from the workspace cache.
/// </summary>
public sealed class WorkspaceCacheCommandTests : IClassFixture<SharedPwshFixture>, IDisposable
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _dir;

    public WorkspaceCacheCommandTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), "psb-cache-cmd-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static string Esc(string path) => path.Replace("'", "''");

    /// <summary>Text records the command emits: each object's BashText (or ToString) plus a newline unless exact.</summary>
    private string RunText(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var res = pwsh.AddScript($"Push-Location '{Esc(_dir)}'; try {{ {script} }} finally {{ Pop-Location }}").Invoke();
        pwsh.Commands.Clear();
        var errors = pwsh.Streams.Error.ToArray();
        pwsh.Streams.ClearStreams();
        Assert.True(errors.Length == 0, "unexpected error: " + string.Join("; ", errors.Select(e => e.ToString())));
        var sb = new StringBuilder();
        foreach (var o in res)
        {
            sb.Append(o?.Properties["BashText"]?.Value?.ToString() ?? o?.ToString() ?? "");
            if (o?.Properties["NoTrailingNewline"]?.Value is not true) sb.Append('\n');
        }
        return sb.ToString();
    }

    [Fact]
    public void RedirectWrite_IsVisibleToNextCatAndWc()
    {
        var f = Esc(Path.Combine(_dir, "f.txt"));
        var first = RunText($"Invoke-BashEcho one | Invoke-BashRedirect -Path '{f}'; Invoke-BashCat '{f}'");
        Assert.Contains("one", first);

        var second = RunText($"Invoke-BashEcho two-longer | Invoke-BashRedirect -Path '{f}'; Invoke-BashCat '{f}'");
        Assert.Contains("two-longer", second);
        Assert.DoesNotContain("one", second);
    }

    [Fact]
    public void CpAndRm_AreVisibleToReads()
    {
        var a = Esc(Path.Combine(_dir, "a.txt"));
        var b = Esc(Path.Combine(_dir, "b.txt"));
        var copied = RunText($"Invoke-BashEcho alpha | Invoke-BashRedirect -Path '{a}'; Invoke-BashCp '{a}' '{b}'; Invoke-BashCat '{b}'");
        Assert.Contains("alpha", copied);

        var removed = RunText($"Invoke-BashRm '{b}'; Invoke-BashLs '{Esc(_dir)}'");
        Assert.DoesNotContain("b.txt", removed);
    }
}
