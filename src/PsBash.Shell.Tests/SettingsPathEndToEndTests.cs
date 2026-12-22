using Xunit;

namespace PsBash.Shell.Tests;

/// <summary>
/// A setting that names a file or folder means the same one for the launcher, its host and every shell they start, wherever
/// the script has gone by then. Through the real launcher; hand-written expectations (bash has none of these settings).
/// </summary>
[Trait("Category", "Spawn")]
public sealed class SettingsPathEndToEndTests : IDisposable
{
    private readonly SharedTestHost _host = new();
    private readonly string _root = Directory.CreateTempSubdirectory("psb-settings-").FullName;

    public void Dispose()
    {
        _host.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }

    [SkippableFact]
    public async Task ARelativeSetting_NamesOneFile_AlsoForAShellStartedInAnotherFolder()
    {
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        var sub = Directory.CreateDirectory(Path.Combine(_root, "sub")).FullName;

        var (exit, stdout, stderr) = await _host.RunAsync("cd sub; bash -c 'echo nested'",
            new Dictionary<string, string?> { ["PSBASH_TRACE"] = "trace.txt", ["PSBASH_NESTED"] = "process" }, cwd: _root);

        Assert.True(exit == 0, stdout + stderr);
        Assert.Equal("nested", stdout.Trim());
        Assert.Equal([], Directory.GetFileSystemEntries(sub));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_root, "trace.txt")).Length);
    }

    // `~` in a line the interactive shell reads itself is the session's HOME, as it is in every other command.
    [SkippableFact]
    public async Task SourceWithATilde_ReadsFromTheHomeTheSessionHas()
    {
        var binary = InteractiveShellHarness.FindPsBashBinary();
        Skip.If(binary is null, "ps-bash binary not built");
        File.WriteAllText(Path.Combine(_root, "settings.sh"), "echo from-the-new-home\n");

        await using var shell = await InteractiveShellHarness.StartAsync(binary!);
        // The file of that name in the home the shell started with is the one it used to read. (Where the old code asked the
        // account and not the environment, on Windows, the test cannot put one there.)
        File.WriteAllText(Path.Combine(shell.TempHome, "settings.sh"), "echo from-the-old-home\n");
        await shell.SendLineAsync($"HOME='{_root.Replace('\\', '/')}'");
        await shell.WaitForPromptAsync();
        shell.ReadSinceLastPrompt();
        await shell.SendLineAsync("source ~/settings.sh");
        await shell.WaitForPromptAsync();

        var said = shell.ReadSinceLastPrompt();
        Assert.Contains("from-the-new-home", said);
        Assert.DoesNotContain("from-the-old-home", said);
    }
}
