using PsBash.Core;
using PsBash.Host.Runtime;
using PsBash.Testing;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// A shell without any folder for temporary files: what uses <c>/tmp</c>, <c>mktemp</c> or <c>&lt;( )</c> fails with a message
/// and never works on a file in the root of the drive.
/// <para>Hand-written expectations (qa-rubric Directive 1): bash has no such state. The folder is taken away from the running
/// shell (<see cref="ShellTmp.Adopt"/>), because an account that has one always finds it. A script that writes names a folder
/// that is not there, so it leaves no file wherever <c>/tmp</c> were to go.</para>
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class NoTempFolderTests : IAsyncLifetime
{
    private readonly HostWorkerFixture _fixture = new();
    private readonly ProcessEnv _env = ProcessEnv.PreserveAll();
    private readonly string _startFolder = Environment.CurrentDirectory;
    private readonly (string? Tmp, string? Scratch) _before = (ShellTmp.TryDir(), ShellTmp.TryScratch());

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public async Task DisposeAsync()
    {
        ShellTmp.Adopt(_before.Tmp, _before.Scratch);
        await _fixture.DisposeAsync();
        _env.Dispose();
        Environment.CurrentDirectory = _startFolder;
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(string script)
    {
        var worker = _fixture.CreateWorker();
        var lines = new List<string>();
        var errors = new List<string>();
        // Without an environment block the shell keeps what it has: its first command fixes /tmp, the next does not.
        await worker.ExecuteWithOutputAsync("$null", lines.Add, errors.Add, default, null);
        ShellTmp.Adopt(null, null);
        var exit = await worker.ExecuteWithOutputAsync(
            PsBash.Core.Transpiler.BashTranspiler.Transpile(script)!, lines.Add, errors.Add, default, null);
        return (exit, string.Concat(lines).Trim(), string.Concat(errors)); // the pieces carry their newlines
    }

    [Theory]
    [InlineData("cat /tmp/psb-none; echo went")]
    [InlineData("cat /tmp/psb-none || echo went")]
    [InlineData("cat < /tmp/psb-none || echo went")]
    [InlineData("echo hi > /tmp/psb-none/x && echo went")]
    [InlineData("cat /tmp/psb-none | wc -l")]
    [InlineData("x=$(cat /tmp/psb-none); echo \"went $x\"")]
    [InlineData("[ -e /tmp/psb-none ] || echo went")]
    [InlineData("for f in /tmp/*; do echo \"went $f\"; done")]
    [InlineData("f() { cat /tmp/psb-none; echo went; }; f")]
    [InlineData("eval 'cat /tmp/psb-none; echo went'")]
    public async Task AWordThatBeginsWithTmp_EndsTheShellWithAMessage(string script)
    {
        var (exit, text, err) = await RunAsync(script);

        Assert.Equal("", text);
        Assert.Contains("/tmp: " + TempFolder.NoneMessage, err);
        Assert.NotEqual(0, exit);
    }

    // These map the word while they run, so the command fails and the shell goes on.
    [SkippableTheory]
    [InlineData("cd /tmp; echo \"status $?\"")]
    [InlineData("cd /tmp/psb-none; echo \"status $?\"")]
    [InlineData("cd .; cd /tmp/psb-none; echo \"status $?\"")] // the cd before it worked
    [InlineData("[[ -d /tmp ]]; echo \"status $?\"")]
    [InlineData("d=/tmp; cat $d/psb-none; echo \"status $?\"")]
    [InlineData("d=/tmp; cat < $d/psb-none; echo \"status $?\"")]
    [InlineData("d=/tmp; echo hi > $d/psb-none/x; echo \"status $?\"")]
    [InlineData("d=/tmp; cd $d; echo \"status $?\"")]
    [InlineData("d=/tmp; [ -e $d/psb-none ]; echo \"status $?\"")]
    [InlineData("d=/tmp; grep -f $d/psb-none x; echo \"status $?\"")]
    [InlineData("d=/tmp; echo hi | tee $d/psb-none/x > /dev/null; echo \"status $?\"")]
    public async Task ACommandThatFindsNoTmp_FailsWithStatus1(string script)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only: elsewhere /tmp in a value is a folder of the system");
        var (_, text, err) = await RunAsync(script);

        Assert.Equal("status 1", text);
        Assert.Contains(TempFolder.NoneMessage, err);
    }

    [Theory]
    [InlineData("mktemp && echo went")]
    [InlineData("mktemp -d && echo went")]
    [InlineData("cat <(echo hi) && echo went")]
    [InlineData("echo hi > >(cat) && echo went")]
    public async Task AScratchFile_IsNotMadeAnywhereElse(string script)
    {
        _env.Change("TMPDIR", null); // mktemp asks it first
        var before = ScratchFilesHere();
        var (exit, text, err) = await RunAsync(script);

        Assert.Equal("", text);
        Assert.Contains(TempFolder.NoneMessage, err);
        Assert.NotEqual(0, exit);
        Assert.Equal(before, ScratchFilesHere());
    }

    private static string[] ScratchFilesHere()
        => [.. Directory.EnumerateFiles(Environment.CurrentDirectory, "psub-*").Order()];

    [SkippableTheory]
    [InlineData("d=/tmp; cat $d/psb-none && echo went")]
    [InlineData("d=/tmp; cat < $d/psb-none && echo went")]
    [InlineData("d=/tmp; echo hi > $d/psb-none/x && echo went")]
    [InlineData("d=/tmp; cd $d && echo went")]
    [InlineData("d=/tmp; echo hi | tee $d/psb-none/x > /dev/null && echo went")]
    public async Task TmpFromAVariable_FailsToo(string script)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only: elsewhere /tmp in a value is a folder of the system");
        var (exit, text, err) = await RunAsync(script);

        Assert.Equal("", text);
        Assert.Contains(TempFolder.NoneMessage, err);
        Assert.NotEqual(0, exit);
    }
}
