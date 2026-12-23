using PsBash.Core;
using Xunit;

namespace PsBash.Core.Tests.Runtime;

/// <summary>
/// Which folder an environment names for temporary files (<see cref="TempFolder"/>): a whole path that is not a root, or the
/// next candidate. The folders are never touched here, so every case runs on every system.
/// Oracle note (qa-rubric Directive 1): the rule is ps-bash's own on Windows; the runs beside Git Bash are in
/// docs/specs/paths.md.
/// </summary>
public class TempFolderTests
{
    private const string Local = @"C:\Users\u\AppData\Local";

    private static string? OnWindows(string env, string there = "", string? account = null, bool writable = true)
    {
        var values = env.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var folders = there.Split(';');
        return TempFolder.FindOnWindows(values.GetValueOrDefault, f => folders.Contains(f, StringComparer.OrdinalIgnoreCase),
            which => which == Environment.SpecialFolder.Windows ? @"C:\WINDOWS" : account ?? "", _ => writable);
    }

    [Theory]
    [InlineData(@"D:\t", @"D:\t")]
    [InlineData(@"D:\t\", @"D:\t")]
    [InlineData("D:/t/u", @"D:\t\u")]
    [InlineData("/d/t", @"D:\t")] // how bash spells it
    [InlineData(@"\\server\share\t", @"\\server\share\t")]
    [InlineData(@"\\?\D:\t", @"\\?\D:\t")]
    [InlineData(@"D:\a\..\t", @"D:\a\..\t")]
    // No whole path:
    [InlineData("", null)]
    [InlineData("t", null)]
    [InlineData(@"t\u", null)]
    [InlineData(@"\t", null)]
    [InlineData("D:", null)]
    [InlineData("D:t", null)]
    // A root:
    [InlineData(@"D:\", null)]
    [InlineData("D:/", null)]
    [InlineData("/d/", null)]
    [InlineData(@"D:\.", null)]
    [InlineData(@"D:\t\..", null)]
    [InlineData(@"D:\t\..\..", null)]
    [InlineData(@"D:\ .", null)]
    [InlineData(@"\\server\share", null)]
    [InlineData(@"\\server\share\", null)]
    [InlineData(@"\\?\D:\", null)]
    [InlineData(@"\\?\UNC\server\share\", null)]
    public void AWindowsFolder_IsAWholePathAndNoRoot(string value, string? expected)
        => Assert.Equal(expected, TempFolder.WindowsFolder(value));

    [Theory]
    [InlineData(@"TEMP=D:\one;TMP=D:\two", @"D:\one")] // TEMP first
    [InlineData(@"TMP=D:\two", @"D:\two")]
    [InlineData(@"TEMP=;TMP=D:\two", @"D:\two")] // empty is absent
    [InlineData(@"TEMP=C:\;TMP=D:\two", @"D:\two")]
    [InlineData(@"TEMP=here;TMP=D:\two", @"D:\two")]
    [InlineData(@"TEMP=;TMP=;LOCALAPPDATA=C:\Users\u\AppData\Local", Local + @"\Temp")]
    [InlineData(@"LOCALAPPDATA=;USERPROFILE=C:\Users\u", Local + @"\Temp")]
    [InlineData(@"LOCALAPPDATA=AppData;USERPROFILE=C:\Users\u", Local + @"\Temp")]
    [InlineData(@"LOCALAPPDATA=D:\gone;USERPROFILE=C:\Users\u", Local + @"\Temp")]
    public void Windows_TakesTheFirstThatCounts(string env, string expected)
        => Assert.Equal(expected, OnWindows(env, there: Local + @"\Temp"));

    [Fact]
    public void Windows_WithoutAnyVariable_AsksTheAccount_ThenTheSystem()
    {
        const string system = @"C:\WINDOWS\Temp";
        Assert.Equal(Local + @"\Temp", OnWindows("", there: Local + @"\Temp;" + system, account: Local));
        Assert.Equal(system, OnWindows("", there: system, account: Local));
        Assert.Null(OnWindows("", there: system, account: Local, writable: false));
        Assert.Null(OnWindows("", there: "", account: Local));
    }

    // What the system makes of the folder that was found (Path.GetFullPath, played here): its answer counts by the same rule.
    [Theory]
    [InlineData(@"C:\Users\RUNNER~1\Temp", @"C:\Users\runneradmin\Temp", @"C:\Users\runneradmin\Temp")]
    [InlineData(@"D:\a\..\t", @"D:\t", @"D:\t")]
    [InlineData(@"D:\t", @"D:\t\", @"D:\t")]
    [InlineData(@"D:\t\.. ", @"D:\", null)] // the root after all
    [InlineData(@"\\server\share\t\.. ", @"\\server\share\", null)]
    [InlineData(@"D:\nul", @"\\.\nul", null)] // a device
    [InlineData(@"D:\t", "", null)]
    public void Windows_TheFolderIsSpelledAsTheSystemDoes(string found, string full, string? expected)
        => Assert.Equal(expected, TempFolder.Whole(found, path => path == found ? full : throw new InvalidOperationException(path)));

    [Theory]
    [InlineData(typeof(PathTooLongException))]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(System.Security.SecurityException))]
    public void Windows_AFolderTheSystemCannotSpell_IsNone(Type error)
        => Assert.Null(TempFolder.Whole(@"D:\t", _ => throw (Exception)Activator.CreateInstance(error)!));

    [Fact]
    public void Windows_NoFolder_IsNotAskedFor()
        => Assert.Null(TempFolder.Whole(null, _ => throw new InvalidOperationException()));

    [Theory]
    [InlineData(null, "/tmp")]
    [InlineData("", "/tmp")]
    [InlineData("/var/folders/x/T/", "/var/folders/x/T")]
    [InlineData("/", "/tmp")]
    [InlineData("//", "/tmp")]
    [InlineData("/a/..", "/tmp")]
    [InlineData("here", "/tmp")]
    [InlineData("./t", "/tmp")]
    public void Elsewhere_ItIsTmpdir_ElseTmp(string? tmpdir, string expected)
        => Assert.Equal(expected, TempFolder.FindOnUnix(name => name == "TMPDIR" ? tmpdir : null));
}

/// <summary>/tmp of the command that runs now (<see cref="ShellTmp"/>): one value for the whole process, so the class runs alone.</summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class ShellTmpTests : IDisposable
{
    private readonly (string? Tmp, string? Scratch) _before = (ShellTmp.TryDir(), ShellTmp.TryScratch());

    public void Dispose() => ShellTmp.Adopt(_before.Tmp, _before.Scratch);

    private static readonly string Variable = OperatingSystem.IsWindows() ? "TEMP" : "TMPDIR";
    private static readonly string One = OperatingSystem.IsWindows() ? @"D:\one" : "/one";

    [Fact]
    public void ItStaysWhereTheCommandStarted_UntilTheNextOneStarts()
    {
        var value = One;
        ShellTmp.Fix(name => name == Variable ? value : null);
        value = OperatingSystem.IsWindows() ? @"D:\two" : "/two";
        Assert.Equal(One, ShellTmp.Scratch());
        Assert.Equal(OperatingSystem.IsWindows() ? One : "/tmp", ShellTmp.Dir());
        ShellTmp.Fix(name => name == Variable ? value : null);
        Assert.Equal(value, ShellTmp.Scratch());
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void WithoutAFolder_ItIsAnError_NeverAnEmptyText(string? none)
    {
        ShellTmp.Adopt(none, none);
        Assert.Null(ShellTmp.TryDir());
        Assert.Null(ShellTmp.TryScratch());
        Assert.Equal("/tmp: " + TempFolder.NoneMessage, Assert.Throws<NoTempFolderException>(ShellTmp.Dir).Message);
        Assert.Throws<NoTempFolderException>(ShellTmp.Scratch);
    }

    [Fact]
    public void NothingFixedIt_ItsFirstUseDoes()
    {
        AppContext.SetData(ShellTmp.TmpKey, null);
        AppContext.SetData(ShellTmp.ScratchKey, null);
        Assert.Equal(OperatingSystem.IsWindows() ? TempFolder.Find() : "/tmp", ShellTmp.TryDir());
        Assert.Equal(TempFolder.Find(), ShellTmp.TryScratch());
    }
}
