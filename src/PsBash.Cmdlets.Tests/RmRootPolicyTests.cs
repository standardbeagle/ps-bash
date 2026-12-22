using PsBash.Cmdlets;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// rm <c>--preserve-root[=all]</c>, <c>--no-preserve-root</c>, <c>--one-file-system</c>. Wording, exit
/// statuses and option resolution were checked against GNU coreutils 9.4 (<c>wsl bash</c>).
/// NEVER run a command here on the real root, a drive root or the home folder, not even to see it refused: the day the
/// guard is broken, such a test deletes the machine it runs on. The guard's decision is tested with strings.
/// </summary>
public class RmRootPolicyTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly string _tmp;
    private readonly SharedPwshFixture _fixture;

    public RmRootPolicyTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _tmp = Path.Combine(Path.GetTempPath(), $"psb-rmr-{Guid.NewGuid():N}".Substring(0, 22));
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { /* best-effort */ }
    }

    private CmdResult InTmp(string body) => CmdResult.Run(_fixture.AcquireFresh(),
        $"Push-Location '{_tmp}'; try {{ {body} }} finally {{ Pop-Location }}");

    private void File1(string rel)
    {
        var p = Path.Combine(_tmp, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "x\n");
    }

    private bool Exists(string rel) => File.Exists(Path.Combine(_tmp, rel)) || Directory.Exists(Path.Combine(_tmp, rel));

    // ───────────── option resolution (pure) ─────────────

    [Theory]
    [InlineData("root")]
    [InlineData("root", "--preserve-root")]
    [InlineData("all", "--preserve-root=all")]
    [InlineData("none", "--no-preserve-root")]
    [InlineData("root", "--no-preserve-root", "--preserve-root")]   // last wins
    [InlineData("none", "--preserve-root=all", "--no-preserve-root")]
    [InlineData("all", "--no-preserve-root", "--preserve-root=all")]
    [InlineData("root", "--preserve-root=all", "--preserve-root")]
    [InlineData("root", "--preserve")]                              // unique prefix of --preserve-root
    public void Resolve_LastOptionWins(string expected, params string[] argv)
    {
        var p = InvokeBashRmCommand.ScanArgs(argv.Append("a").ToArray());
        Assert.True(RmRootPolicyResolver.TryResolve(p, out var policy, out var error), error);
        Assert.Equal(expected, policy.ToString().ToLowerInvariant());
    }

    [Theory]
    [InlineData("rm: you may not abbreviate the --no-preserve-root option", "--no")]
    [InlineData("rm: you may not abbreviate the --no-preserve-root option", "--no-p")]
    [InlineData("rm: you may not abbreviate the --no-preserve-root option", "--no-preserve")]
    [InlineData("rm: unrecognized --preserve-root argument: 'x'", "--preserve-root=x")]
    [InlineData("rm: unrecognized --preserve-root argument: 'al'", "--preserve-root=al")]
    [InlineData("rm: unrecognized --preserve-root argument: ''", "--preserve-root=")]
    public void Resolve_ErrorsMatchGnu(string expected, string arg)
    {
        var p = InvokeBashRmCommand.ScanArgs(new[] { arg, "a" });
        Assert.Null(p.Error);
        Assert.False(RmRootPolicyResolver.TryResolve(p, out _, out var error));
        Assert.Equal(expected, error);
    }

    [Theory]
    [InlineData("/", "rm: it is dangerous to operate recursively on '/'\nrm: use --no-preserve-root to override this failsafe")]
    [InlineData("//", "rm: it is dangerous to operate recursively on '//' (same as '/')\nrm: use --no-preserve-root to override this failsafe")]
    [InlineData("///", "rm: it is dangerous to operate recursively on '/'\nrm: use --no-preserve-root to override this failsafe")]
    [InlineData("C:\\", "rm: it is dangerous to operate recursively on 'C:\\' (same as '/')\nrm: use --no-preserve-root to override this failsafe")]
    public void DangerousMessage_MatchesGnu(string display, string expected)
    {
        Assert.Equal(expected, RmRootPolicyResolver.DangerousMessage(display));
    }

    [Theory]
    [InlineData(".", true)]
    [InlineData("..", true)]
    [InlineData("d/.", true)]
    [InlineData("d/..", true)]
    [InlineData("d/./", true)]
    [InlineData("/.", true)]
    [InlineData("a", false)]
    [InlineData(".hidden", false)]
    [InlineData("..x", false)]
    [InlineData("d/.x", false)]
    public void IsDotOrDotDot_LooksAtTheLastComponent(string typed, bool expected)
    {
        foreach (var windows in new[] { false, true })
            Assert.Equal(expected, RmRootPolicyResolver.IsDotOrDotDot(typed, windows));
    }

    // A path whose full form cannot be told is never let through; a file that does not exist has one.
    [Fact]
    public void TryFullPath_SaysWhenItCannotTell()
    {
        Assert.False(RmRootPolicyResolver.TryFullPath("a\0b", out _, out var reason));
        Assert.StartsWith("its full path cannot be told", reason);
        Assert.True(RmRootPolicyResolver.TryFullPath("no-such-file", out var full, out _));
        Assert.Equal(Path.GetFullPath("no-such-file"), full);
        Assert.True(RmRootPolicyResolver.TryFullPath("", out var empty, out _));
        Assert.Equal("", empty);
    }

    // Windows only. `rm -rf C:` removed the current folder and `rm -rf C:..` its parent.
    [Theory]
    [InlineData("C:", true)]
    [InlineData("c:.", true)]
    [InlineData("C:..", true)]
    [InlineData(@"C:.\", true)]
    [InlineData("C:../", true)]
    [InlineData(@"C:..\..", true)]
    [InlineData(@"C:foo\..", true)]
    [InlineData("...", true)]
    [InlineData(@"d\. .", true)]
    [InlineData(@"d\.", true)]
    [InlineData("C:foo", false)]
    [InlineData("C:.x", false)]
    [InlineData(@"C:\a", false)]
    public void IsDotOrDotDot_WindowsSpellings(string typed, bool expected)
    {
        Assert.Equal(expected, RmRootPolicyResolver.IsDotOrDotDot(typed, windows: true));
    }

    // Every spelling of a root that Windows accepts, as typed and with a full path that says nothing.
    [Theory]
    [InlineData(@"\")]
    [InlineData(@"\\")]
    [InlineData(@"\.")]
    [InlineData(@"\..\")]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData("/.")]
    [InlineData(@"C:\")]
    [InlineData("C:/")]
    [InlineData(@"C:\.")]
    [InlineData(@"C:\...")]
    [InlineData(@"c:\x\..")]
    [InlineData(@"c:\x\y/../..\")]
    [InlineData("/c")]
    [InlineData("/c/")]
    [InlineData("/C/x/..")]
    [InlineData("/mnt/c")]
    [InlineData("/mnt/c/.")]
    [InlineData(@"\\?\C:\")]
    [InlineData(@"\\?\C:")]
    [InlineData("//?/C:/")]
    [InlineData(@"\\.\c:\")]
    [InlineData(@"\??\C:\")]
    [InlineData(@"\\?\")]
    [InlineData(@"\\?\Volume{0b1c2d3e-0000-0000-0000-100000000000}\")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume3\")]
    [InlineData(@"\\?\GLOBALROOT\Device\Harddisk0\Partition1\")]
    [InlineData(@"\\.\HarddiskVolume3\")]
    [InlineData(@"\\srv")]
    [InlineData(@"\\localhost\C$")]
    [InlineData(@"\\localhost\C$\x\..")]
    [InlineData(@"\\?\UNC\srv\share\")]
    public void IsRootOperand_KnowsEveryWindowsSpelling(string typed)
    {
        Assert.True(RmRootPolicyResolver.IsRootOperand(typed, @"C:\some\folder", windows: true));
        Assert.True(RmRootPolicyResolver.IsRootOperand("x", typed, windows: true));
        Assert.NotNull(RmRootPolicyResolver.Refusal(typed, @"C:\some\folder", null, recursive: true, RmRootPolicy.None, windows: true));
        Assert.NotNull(RmRootPolicyResolver.MoveRefusal(typed, @"C:\some\folder", windows: true));
    }

    [Theory]
    [InlineData(@"\foo")]
    [InlineData("foo")]
    [InlineData("C:foo")]
    [InlineData(@"C:\foo\")]
    [InlineData("/c/foo")]
    [InlineData("/cd")]
    [InlineData("/mnt/cd")]
    [InlineData("/mnt")]
    [InlineData("/tmp/x")]
    [InlineData(@"\\?\C:\foo")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume3\foo")]
    [InlineData(@"\\?\GLOBALROOT\Device\Harddisk0\Partition1\foo")]
    [InlineData(@"\\srv\share\foo")]
    [InlineData(@"C:\foo\..\bar")]
    [InlineData("")]
    public void AnOrdinaryWindowsOperand_IsNoRoot(string typed)
    {
        Assert.False(RmRootPolicyResolver.IsRootOperand(typed, @"C:\some\folder", windows: true));
        Assert.Null(RmRootPolicyResolver.Refusal(typed, @"C:\some\folder", null, recursive: true, RmRootPolicy.Root, windows: true));
        Assert.Null(RmRootPolicyResolver.MoveRefusal(typed, @"C:\some\folder", windows: true));
    }

    // Off Windows these are names of files.
    [Theory]
    [InlineData("C:")]
    [InlineData(@"C:\")]
    [InlineData(@"\")]
    [InlineData("/c")]
    [InlineData("/mnt/c")]
    public void AWindowsSpelling_IsAnOrdinaryNameElsewhere(string typed)
    {
        Assert.False(RmRootPolicyResolver.IsRootOperand(typed, "/some/folder", windows: false));
        Assert.Null(RmRootPolicyResolver.MoveRefusal(typed, "/some/folder", windows: false));
    }

    [Theory]
    [InlineData("C:")]
    [InlineData("C:.")]
    [InlineData("C:..")]
    public void MoveRefusal_ADrivesCurrentFolder(string typed)
        => Assert.StartsWith($"mv: cannot move '{typed}'", RmRootPolicyResolver.MoveRefusal(typed, @"C:\some\folder", windows: true));

    [Theory]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData("/usr/..")]
    public void MoveRefusal_TheRoot(string typed)
        => Assert.Equal($"mv: cannot move '{typed}': it is the root of a file system", RmRootPolicyResolver.MoveRefusal(typed, "/", windows: false));

    [Theory]
    [InlineData("/", true)]
    [InlineData("//", true)]
    [InlineData("/////", true)]
    [InlineData("/a", false)]
    [InlineData("/.", false)]   // decided by its full path (below), not by its text
    [InlineData("", false)]
    public void IsAllSlashes_DecidesFromTheText(string typed, bool expected)
        => Assert.Equal(expected, RmRootPolicyResolver.IsAllSlashes(typed));

    // The operand reaches the decision as a full path, so every spelling of the root is already the root.
    public static TheoryData<string, bool> RootSpellings()
    {
        var d = new TheoryData<string, bool>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { @"C:\", "C:/", @"C:\.", @"C:\..", @"C:\Windows\..", "C:/../..", @"c:\", @"\\srv\share", @"\\srv\share\" }) d.Add(root, true);
            foreach (var other in new[] { @"C:\a", @"C:\Windows", @"\\srv\share\d" }) d.Add(other, false);
        }
        else
        {
            foreach (var root in new[] { "/", "//", "/.", "/./", "/..", "/../..", "/usr/..", "/a/b/../.." }) d.Add(root, true);
            foreach (var other in new[] { "/a", "/usr", "/.x", "/..x", "/usr/../a" }) d.Add(other, false);
        }
        return d;
    }

    [Theory]
    [MemberData(nameof(RootSpellings))]
    public void IsRootOperand_KnowsEverySpellingOfARoot_OnThisSystem(string typed, bool expected)
        => Assert.Equal(expected, RmRootPolicyResolver.IsRootOperand(typed, Path.GetFullPath(typed), OperatingSystem.IsWindows()));

    // Text only, so Windows' roots are decided on every system.
    [Theory]
    [InlineData(true, @"C:\", true)]
    [InlineData(true, "C:/", true)]
    [InlineData(true, @"c:\\", true)]
    [InlineData(true, "C:", true)]
    [InlineData(true, @"\", true)]
    [InlineData(true, @"\\srv\share", true)]
    [InlineData(true, @"\\srv\share\", true)]
    [InlineData(true, @"\\", true)]
    [InlineData(true, @"\\?\GLOBALROOT\Device\HarddiskVolume3\", true)]
    [InlineData(true, @"\\?\GLOBALROOT\Device\HarddiskVolume3\a", false)]
    [InlineData(true, "C:a", false)]
    [InlineData(true, @"\\?\C:\", true)]
    [InlineData(true, @"\\?\UNC\srv\share", true)]
    [InlineData(true, @"C:\a", false)]
    [InlineData(true, @"C:\a\", false)]
    [InlineData(true, @"\a", false)]
    [InlineData(true, @"\\srv\share\d", false)]
    [InlineData(true, @"\\?\C:\a", false)]
    [InlineData(true, "", false)]
    [InlineData(false, "/", true)]
    [InlineData(false, "//", true)]
    [InlineData(false, "/a", false)]
    [InlineData(false, "/a/", false)]
    [InlineData(false, @"C:\", false)]
    [InlineData(false, "", false)]
    public void IsRootOperand_DecidesFromTheText(bool windows, string full, bool expected)
        => Assert.Equal(expected, RmRootPolicyResolver.IsRootOperand("x", full, windows));

    [Theory]
    [InlineData("/", "/", false)]
    [InlineData("/usr/..", "/", false)]
    [InlineData("//", "/", false)]
    [InlineData("C:/", @"C:\", true)]
    [InlineData(@"\\srv\share", @"\\srv\share", true)]
    public void Refusal_TheRoot_IsRefusedWhateverTheOptions(string typed, string full, bool windows)
    {
        foreach (var policy in Enum.GetValues<RmRootPolicy>())
        foreach (var recursive in new[] { true, false })
        {
            var said = RmRootPolicyResolver.Refusal(typed, full, null, recursive, policy, windows);
            Assert.Equal(recursive && policy != RmRootPolicy.None
                ? RmRootPolicyResolver.DangerousMessage(typed)
                : $"rm: refusing to remove '{typed}': protected path", said);
        }
    }

    [Theory]
    [InlineData("~", "/home/me", "/home/me", false)]
    [InlineData("me/", "/home/me/", "/home/me", false)]
    [InlineData("me", @"C:\Users\Me", @"C:\Users\me", true)]
    [InlineData("me", "C:/Users/me", @"C:/Users/me\", true)]
    public void Refusal_TheHomeFolder_IsRefusedWhateverTheOptions(string typed, string full, string home, bool windows)
    {
        foreach (var policy in Enum.GetValues<RmRootPolicy>())
        foreach (var recursive in new[] { true, false })
            Assert.Equal($"rm: refusing to remove '{typed}': protected path",
                RmRootPolicyResolver.Refusal(typed, full, home, recursive, policy, windows));
    }

    [Theory]
    [InlineData("/home/me/d", "/home/me", false)]
    [InlineData("/home/meagain", "/home/me", false)]
    [InlineData("/home/me", "", false)]           // no home folder known: nothing is it, and "" is not the root
    [InlineData(@"C:\Users\me\d", @"C:\Users\me", true)]
    public void Refusal_AnythingElse_IsLeftToRm(string full, string home, bool windows)
        => Assert.Null(RmRootPolicyResolver.Refusal("x", full, home, true, RmRootPolicy.Root, windows));

    // ───────────── cmdlet behaviour ─────────────

    [Fact]
    public void NoPreserveRoot_RemovesAnOrdinaryTreeAsBefore()
    {
        File1("d/e/f");
        InTmp("Invoke-BashRm '-r' '--no-preserve-root' d").AssertSuccess();
        Assert.False(Exists("d"));
    }

    [Fact]
    public void AbbreviatedNoPreserveRoot_IsRefused()
    {
        File1("d/f");
        InTmp("Invoke-BashRm '-r' '--no-pre' d").AssertFailed(1, "rm: you may not abbreviate the --no-preserve-root option");
        Assert.True(Exists("d/f"));
    }

    [Fact]
    public void BadPreserveRootArgument_IsRefusedAndRemovesNothing()
    {
        File1("d/f");
        InTmp("Invoke-BashRm '-r' '--preserve-root=bogus' d").AssertFailed(1, "rm: unrecognized --preserve-root argument: 'bogus'");
        Assert.True(Exists("d/f"));
    }

    [Fact]
    public void DotAndDotDot_AreNeverRemoved()
    {
        File1("d/f");
        File1("d/e/g");
        // Always inside a folder of this test's own: `cd d; rm -r ..` is its parent's when the cd fails.
        InTmp("Invoke-BashRm '-rf' d/.").AssertFailed(1, "rm: refusing to remove '.' or '..' directory: skipping 'd/.'");
        InTmp("Invoke-BashRm '-r' d/e/..").AssertFailed(1, "rm: refusing to remove '.' or '..' directory: skipping 'd/e/..'");
        Assert.True(Exists("d/f"));
    }

    [Fact]
    public void OneFileSystem_OnASingleDevice_RemovesEverything()
    {
        File1("d/a/f");
        File1("d/b/g");
        InTmp("Invoke-BashRm '-r' '--one-file-system' d").AssertSuccess();
        Assert.False(Exists("d"));
    }

    [Fact]
    public void OneFileSystem_WithoutRecursion_IsANoOp()
    {
        File1("f");
        InTmp("Invoke-BashRm '--one-file-system' f").AssertSuccess();
        Assert.False(Exists("f"));
    }

    // ───────────── --one-file-system skip logic (device ids injected) ─────────────

    [Fact]
    public void Remover_OneFileSystem_SkipsADirectoryOnAnotherDevice_AndKeepsItsParents()
    {
        File1("d/a/f");
        File1("d/mnt/inner/g");
        File1("d/z");
        var errors = new List<string>();
        var root = Path.Combine(_tmp, "d");
        var mnt = Path.Combine(_tmp, "d", "mnt");

        // The mount point and everything below it report device "2".
        string? DeviceOf(string p) => p.StartsWith(mnt, StringComparison.OrdinalIgnoreCase) ? "2" : "1";
        var remover = new RmRemover(recursive: true, dirOnly: false, promptEach: false, verbose: false,
            confirm: _ => true, say: _ => { }, error: errors.Add, oneFileSystem: true, deviceOf: DeviceOf);

        Assert.False(remover.Remove(root, "d"));
        Assert.Equal(new[] { "rm: skipping 'd/mnt', since it's on a different device" }, errors);
        Assert.False(Exists("d/a"));
        Assert.False(Exists("d/z"));
        Assert.True(Exists("d/mnt/inner/g"));   // the other device's tree is untouched
        Assert.True(Exists("d"));               // and so is the path leading to it
    }

    [Fact]
    public void Remover_WithoutOneFileSystem_IgnoresDeviceIds()
    {
        File1("d/mnt/g");
        var root = Path.Combine(_tmp, "d");
        string? DeviceOf(string p) => p.Contains("mnt") ? "2" : "1";
        var remover = new RmRemover(true, false, false, false, _ => true, _ => { }, _ => { },
            oneFileSystem: false, deviceOf: DeviceOf);
        Assert.True(remover.Remove(root, "d"));
        Assert.False(Exists("d"));
    }

    [Fact]
    public void Remover_UnknownDevice_NeverSkips()
    {
        File1("d/mnt/g");
        var remover = new RmRemover(true, false, false, false, _ => true, _ => { }, _ => { },
            oneFileSystem: true, deviceOf: _ => null);
        Assert.True(remover.Remove(Path.Combine(_tmp, "d"), "d"));
        Assert.False(Exists("d"));
    }

    [Fact]
    public void DeviceMessage_MatchesGnu()
    {
        Assert.Equal("rm: skipping '/dev/shm', since it's on a different device\nrm: and --preserve-root=all is in effect",
            RmRootPolicyResolver.DifferentDeviceMessage("/dev/shm"));
    }
}
