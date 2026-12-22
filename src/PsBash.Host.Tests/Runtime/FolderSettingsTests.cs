using PsBash.Core.Platform;
using PsBash.Host.Runtime;
using PsBash.Host.Server;
using PsBash.Host.Shell;
using PsBash.Testing;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// The folders a host works in when a caller's variable is missing, empty or not a usable path: never the caller
/// before's, never the root, never a place under whatever folder happens to be current.
/// <para>Hand-written expectations (qa-rubric Directive 1): these are the shared host's own rules, bash has no host.</para>
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class FolderSettingsTests : IAsyncLifetime
{
    private static readonly string HomeName = OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME";
    private static readonly string TempName = OperatingSystem.IsWindows() ? "TEMP" : "TMPDIR";

    private readonly HostWorkerFixture _fixture = new();
    private readonly ProcessEnv _env = ProcessEnv.PreserveAll();
    private readonly string _startFolder = Environment.CurrentDirectory;
    private readonly string _dir = Directory.CreateTempSubdirectory("psb-folders-").FullName;

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public async Task DisposeAsync()
    {
        AccountNames.HomeFolderForTests = null;
        await _fixture.DisposeAsync();
        _env.Dispose();
        Environment.CurrentDirectory = _startFolder;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;

    private static IReadOnlyList<KeyValuePair<string, string>> Block(params (string Name, string? Value)[] changes)
    {
        var map = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            map[(string)e.Key] = e.Value as string ?? "";
        foreach (var (name, value) in changes)
            if (value is null) map.Remove(name); else map[name] = value;
        return map.ToList();
    }

    private static async Task<(int Exit, string Out, string Err)> RunAsync(
        SdkWorker worker, string script, IReadOnlyList<KeyValuePair<string, string>> block)
    {
        var lines = new List<string>();
        var errors = new List<string>();
        var exit = await worker.ExecuteWithOutputAsync(
            PsBash.Core.Transpiler.BashTranspiler.Transpile(script)!, lines.Add, errors.Add, default, block);
        return (exit, string.Concat(lines), string.Concat(errors)); // the pieces carry their newlines; how many there are depends on timing
    }

    [Fact]
    public async Task AfterACommand_TheHostDoesNotStandInTheCallersTempFolder()
    {
        PsBash.Core.HostTempPath.Capture(); // as the host does when it starts (Program.cs); a worker made here has no such start
        var worker = _fixture.CreateWorker();
        var theirs = Folder("callers-temp");

        var (exit, _, err) = await RunAsync(worker, "echo hi", Block((TempName, theirs), ("TMP", theirs)));

        Assert.True(exit == 0, err);
        Assert.NotEqual(Path.TrimEndingDirectorySeparator(theirs), Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory),
            StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithNoHomeAndAnUnknownAccount_HomeIsEmpty_NotTheCallerBefores()
    {
        var worker = _fixture.CreateWorker();
        AccountNames.HomeFolderForTests = () => null;
        var before = await RunAsync(worker, "echo \"[$HOME]\"", Block((HomeName, Folder("first-caller"))));
        Assert.Contains("first-caller", before.Out);

        var (exit, text, err) = await RunAsync(worker, "echo \"[$HOME]\"", Block((HomeName, null)));

        Assert.True(exit == 0, err);
        Assert.Equal("[]", text.Trim());
    }

    // Each script only prints or looks. `~` has no answer here, so the command that uses it must fail: not name a file in the
    // root, and not one in the home of whoever used this host before.
    [Theory]
    [InlineData("echo ~/x")]
    [InlineData("echo ~")]
    [InlineData("p=~/x; echo \"$p\"")]
    [InlineData("echo a ~/x b")]
    [InlineData("for f in ~/x; do echo \"$f\"; done")]
    [InlineData("a=(~/x); echo \"${a[0]}\"")]
    [InlineData("cat < ~/x")]
    [InlineData("cat <<< ~/x")]
    [InlineData("cd ~/x && echo went")]
    [InlineData("cd ~ && echo went")]
    [InlineData("[ -e ~/x ] || echo no")]
    [InlineData("[[ ~/x == /x ]] && echo root")]
    [InlineData("echo ~/*")]
    [InlineData("echo $(echo ~/x)")]
    [InlineData("eval 'echo ~/x'")]
    [InlineData("f() { echo ~/x; }; f")]
    public async Task WithNoHomeAndAnUnknownAccount_ATildeIsAnError(string script)
    {
        var worker = _fixture.CreateWorker();
        AccountNames.HomeFolderForTests = () => null;
        await RunAsync(worker, "echo hi", Block((HomeName, Folder("first-caller"))));

        var (_, text, err) = await RunAsync(worker, script, Block((HomeName, null)));

        Assert.DoesNotContain("first-caller", text);
        Assert.Equal("", text.Trim());
        Assert.Contains("home folder", err);
    }

    [Fact]
    public async Task WithNoHomeAndAnUnknownAccount_AHomeTheScriptSets_IsUsed()
    {
        var worker = _fixture.CreateWorker();
        AccountNames.HomeFolderForTests = () => null;
        var home = PsBash.Core.BashPath.ToShell(Folder("own"));

        var (exit, text, err) = await RunAsync(worker, $"HOME='{home}'; echo ~/x; cd ~ && echo went", Block((HomeName, null)));

        Assert.True(exit == 0, err);
        Assert.Equal($"{home}/x\nwent", text.Replace("\r", "").Trim());
    }

    [Fact]
    public async Task ARelativeProfileFolder_IsNotTheHome()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere HOME is bash's own variable: a relative one is used as it is
        var worker = _fixture.CreateWorker();
        AccountNames.HomeFolderForTests = () => @"C:\Users\someone";

        var (exit, text, err) = await RunAsync(worker, "echo ~/x", Block((HomeName, "here")));

        Assert.True(exit == 0, err);
        Assert.Equal("C:/Users/someone/x", text.Trim());
    }

    [Theory]
    [InlineData("host.log")]
    [InlineData("")]
    public void TheHostLogsPath_IsAbsolute(string setting)
    {
        _env.Change("PSBASH_HOST_LOG", setting);
        var before = HostLog.PathOverride;
        HostLog.PathOverride = null;
        try { Assert.True(Path.IsPathFullyQualified(HostLog.FilePath), HostLog.FilePath); }
        finally { HostLog.PathOverride = before; }
    }

    [Fact]
    public void SettingsPathsMustBeAbsolute()
    {
        var settings = Path.Combine(Folder("work"), "here", ".psbash");
        Directory.CreateDirectory(settings);
        File.WriteAllText(Path.Combine(settings, "ai-providers.json"),
            """{"defaultProvider":"other","providers":[{"name":"other","executable":"other"}]}""");
        Environment.CurrentDirectory = Path.Combine(_dir, "work");
        _env.Change("PSBASH_AI_CONFIG", null).Change("PSBASH_HOME", "here");

        Assert.NotEqual("other", CommandAssistConfig.Load().DefaultProvider);
    }
}
