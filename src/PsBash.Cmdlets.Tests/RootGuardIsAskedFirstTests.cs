using PsBash.Cmdlets;
using PsBash.Core.Platform;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// rm and <c>chmod -R --preserve-root</c> ask the guard before they touch anything. WHAT the guard refuses is proven with
/// strings (<see cref="RmRootPolicyTests"/>); here a private temp folder stands in for the root or the home folder
/// (<c>TestRoot</c> / <c>TestHome</c>, which only add a protected folder), and everything in it must survive. Never aim
/// these at a real root. Runs alone (the collection), because the two settings are the process's.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public class RootGuardIsAskedFirstTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _own = Directory.CreateTempSubdirectory("psb-guard-").FullName;
    private readonly string _standIn, _marker;

    public RootGuardIsAskedFirstTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _standIn = Path.Combine(_own, "stand-in");
        _marker = Path.Combine(_standIn, "d", "marker");
        Directory.CreateDirectory(Path.GetDirectoryName(_marker)!);
        File.WriteAllText(_marker, "survive");
    }

    public void Dispose()
    {
        RmRootPolicyResolver.TestRoot = RmRootPolicyResolver.TestHome = null;
        AccountNames.HomeFolderForTests = null;
        try { Directory.Delete(_own, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>
    /// Runs <paramref name="command"/> on the stand-in, by its full path: no cd, no pattern. First makes sure the path is
    /// inside the folder this test just made, and is a plain folder.
    /// </summary>
    private CmdResult Run(string command)
    {
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        Assert.StartsWith(Path.Combine(temp, "psb-guard-"), _own);
        Assert.StartsWith(_own + Path.DirectorySeparatorChar, _standIn);
        Assert.Equal(Path.GetFullPath(_standIn), _standIn);
        Assert.DoesNotContain('\'', _standIn);
        Assert.False(new DirectoryInfo(_standIn).Attributes.HasFlag(FileAttributes.ReparsePoint));
        return CmdResult.Run(_fixture.AcquireFresh(), $"{command} '{_standIn}'");
    }

    private void AssertUntouched()
    {
        Assert.Equal("survive", File.ReadAllText(_marker));
        Assert.Equal(new[] { Path.GetDirectoryName(_marker)!, _marker },
            Directory.EnumerateFileSystemEntries(_standIn, "*", SearchOption.AllDirectories).OrderBy(p => p.Length));
    }

    [Theory]
    [InlineData("'-r'", "dangerous to operate recursively")]
    [InlineData("'-rf'", "dangerous to operate recursively")]
    [InlineData("'-r' '--preserve-root=all'", "dangerous to operate recursively")]
    [InlineData("'-rv'", "dangerous to operate recursively")]
    [InlineData("'-r' '--no-preserve-root'", "protected path")]
    [InlineData("'-rf' '--no-preserve-root'", "protected path")]
    [InlineData("'-d'", "protected path")]
    [InlineData("'-f'", "protected path")]
    public void Rm_OnTheRoot_AsksBeforeItDeletesAnything(string options, string refusal)
    {
        RmRootPolicyResolver.TestRoot = _standIn;
        Run($"Invoke-BashRm {options}").AssertFailed(1, refusal);
        AssertUntouched();
    }

    [Theory]
    [InlineData("'-rf'")]
    [InlineData("'-rf' '--no-preserve-root'")]
    public void Rm_OnTheHomeFolder_AsksBeforeItDeletesAnything(string options)
    {
        RmRootPolicyResolver.TestHome = _standIn;
        Run($"Invoke-BashRm {options}").AssertFailed(1, "protected path");
        AssertUntouched();
    }

    /// <summary>rm looks the account's home folder up itself; here it is given the stand-in as the answer.</summary>
    [Theory]
    [InlineData("'-f'")]
    [InlineData("'-rf'")]
    public void Rm_OnTheAccountsHomeFolder_AsksBeforeItDeletesAnything(string options)
    {
        AccountNames.HomeFolderForTests = () => _standIn;
        Run($"Invoke-BashRm {options}").AssertFailed(1, "protected path");
        AssertUntouched();
    }

    /// <summary>The same command does delete the folder when nothing protects it: the tests above are not green by accident.</summary>
    [Fact]
    public void Rm_WhenItIsNoRoot_RemovesTheFolder()
    {
        Run("Invoke-BashRm '-rf'").AssertSuccess();
        Assert.False(Directory.Exists(_standIn));
        Assert.True(Directory.Exists(_own));
    }

    [Fact]
    public void Chmod_RecursivePreserveRoot_AsksBeforeItChangesAnything()
    {
        bool ReadOnly() => new FileInfo(_marker).IsReadOnly;
        RmRootPolicyResolver.TestRoot = _standIn;
        Run("Invoke-BashChmod '-R' '--preserve-root' 'a-w'").AssertFailed(1, "chmod: it is dangerous to operate recursively on");
        Assert.False(ReadOnly());
        RmRootPolicyResolver.TestRoot = null;
        Run("Invoke-BashChmod '-R' '--preserve-root' 'a-w'").AssertSuccess();
        Assert.True(ReadOnly());
        Run("Invoke-BashChmod '-R' 'u+w'").AssertSuccess(); // so that the clean-up can delete it
    }

    /// <summary>mv asks before it copies or renames anything, and does move the folder when it is no root.</summary>
    [Fact]
    public void Mv_OfTheRoot_AsksBeforeItTouchesAnything()
    {
        var dest = Path.Combine(_own, "dest");
        Directory.CreateDirectory(dest);
        Assert.DoesNotContain('\'', dest);
        RmRootPolicyResolver.TestRoot = _standIn;
        Run($"Invoke-BashMv '-t' '{dest}'").AssertFailed(1, "it is the root of a file system");
        AssertUntouched();
        Assert.Empty(Directory.EnumerateFileSystemEntries(dest));
        RmRootPolicyResolver.TestRoot = null;
        Run($"Invoke-BashMv '-t' '{dest}'").AssertSuccess();
        Assert.True(File.Exists(Path.Combine(dest, "stand-in", "d", "marker")));
    }

    /// <summary>The settings add a protected folder and never replace one. Asked in words; nothing is started.</summary>
    [Fact]
    public void Settings_LeaveTheRealRootAndHomeProtected()
    {
        RmRootPolicyResolver.TestRoot = RmRootPolicyResolver.TestHome = _standIn;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool windows = OperatingSystem.IsWindows();
        var root = Path.GetPathRoot(_own)!;
        foreach (var policy in Enum.GetValues<RmRootPolicy>())
        {
            Assert.NotNull(RmRootPolicyResolver.Refusal(root, root, [home], true, policy, windows));
            Assert.NotNull(RmRootPolicyResolver.Refusal(home, home, [home], true, policy, windows));
        }
    }

    [Fact]
    public void Settings_AreUnsetInNormalUse()
    {
        Assert.Null(RmRootPolicyResolver.TestRoot);
        Assert.Null(RmRootPolicyResolver.TestHome);
    }
}
