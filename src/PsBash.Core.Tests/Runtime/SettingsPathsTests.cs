using PsBash.Core.Runtime;
using Xunit;

namespace PsBash.Core.Tests.Runtime;

/// <summary>
/// The settings that name a file or a folder become whole paths once, when a process starts (<see cref="SettingsPaths"/>).
/// Oracle note (qa-rubric Directive 1): the settings are ps-bash's own.
/// </summary>
public class SettingsPathsTests
{
    private static readonly string Folder = OperatingSystem.IsWindows() ? @"D:\start" : "/start";

    private static string At(string name) => Path.Combine(Folder, name);

    private static Dictionary<string, string?> After(string name, string value, string? there = null, string? folder = "")
    {
        var env = new Dictionary<string, string?> { [name] = value };
        SettingsPaths.MakeAbsolute(() => folder == "" ? Folder : folder, path => path == there, n => env.GetValueOrDefault(n),
            (n, v) => env[n] = v);
        return env;
    }

    [Theory]
    [InlineData("PSBASH_TRACE")]
    [InlineData("PSBASH_HOST_LOG")]
    [InlineData("PSBASH_AI_CONFIG")]
    public void AFileSetting_IsRelativeToTheFolderOfTheStart(string name)
    {
        Assert.Equal(At("a.log"), After(name, "a.log")[name]);
        Assert.Equal(At("b"), After(name, "x/../b")[name]);
        Assert.Equal(At("c"), After(name, At("c"))[name]);
        Assert.Equal("", After(name, "")[name]); // off
        Assert.Equal("a.log", After(name, "a.log", folder: null)[name]); // the current folder is gone
    }

    [Theory]
    [InlineData("PSBASH_HOST")]
    [InlineData("PSBASH_NESTED_EXE")]
    public void AProgramWithoutAFolder_IsLookedUpInPath_UnlessItIsHere(string name)
    {
        Assert.Equal("host", After(name, "host")[name]);
        Assert.Equal(At("host"), After(name, "host", there: At("host"))[name]);
        Assert.Equal(At("host"), After(name, "./host")[name]);
    }

    [Fact]
    public void TheStyleFolders_AreEachMadeWhole()
    {
        var sep = Path.PathSeparator;
        Assert.Equal(At("a") + sep + At("b"), After("PSBASH_STYLE_PATH", $"a{sep}{At("b")}")["PSBASH_STYLE_PATH"]);
    }

    [Fact]
    public void ASocketsPath_IsMadeWhole_APipesNameIsNone()
    {
        Assert.Equal("unix:" + At("s"), After("PSBASH_IPC_ENDPOINT", "unix:s")["PSBASH_IPC_ENDPOINT"]);
        Assert.Equal("pipe:s", After("PSBASH_IPC_ENDPOINT", "pipe:s")["PSBASH_IPC_ENDPOINT"]);
        Assert.Equal("unix:", After("PSBASH_IPC_ENDPOINT", "unix:")["PSBASH_IPC_ENDPOINT"]);
    }

    /// <summary>Settings paths must be absolute.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("here")]
    [InlineData("./here")]
    public void AHomeThatIsNoWholePath_IsDropped(string value)
        => Assert.Null(After("PSBASH_HOME", value)["PSBASH_HOME"]);

    [Fact]
    public void AWholeHome_IsKept() => Assert.Equal(At("home"), After("PSBASH_HOME", At("home"))["PSBASH_HOME"]);
}
