using PsBash.Core;
using Xunit;

namespace PsBash.Core.Tests.Transpiler;

/// <summary>
/// Unit tests for the shared <see cref="WindowsPath"/> mapper. Pure string logic,
/// platform-independent (the rules are about path SHAPE, not the running OS), so
/// these run everywhere. Covers every variant the emitter and runtime feed it.
/// </summary>
public class WindowsPathTests
{
    // --- TryMapTmpRoot: the runtime twin of the emitter's literal /tmp/ rewrite ---

    [Theory]
    [InlineData("/tmp", "C:\\T")]
    [InlineData("/tmp/", "C:\\T")]
    [InlineData("/tmp/f", "C:\\T\\f")]
    [InlineData("/tmp/a/b.txt", "C:\\T\\a\\b.txt")]
    [InlineData("/tmp\\a", "C:\\T\\a")]
    [InlineData("/tmp//a", "C:\\T\\a")]
    public void TryMapTmpRoot_MapsTheTmpSegment(string input, string expected)
    {
        Assert.True(WindowsPath.TryMapTmpRoot(input, "C:\\T\\", out var result));
        Assert.Equal(expected, result);
    }

    // --- TryUnmapTmpRoot: a temp-dir value as bash spells it, for [[ == ]] text compares ---

    [Theory]
    [InlineData("C:\\T", "/tmp")]
    [InlineData("C:\\T\\", "/tmp/")]
    [InlineData("c:\\t\\a\\b.txt", "/tmp/a/b.txt")]
    [InlineData("C:\\T/x", "/tmp/x")]          // the emitter's literal /tmp/x rewrite
    [InlineData("C:/T", "/tmp")]               // $PWD in its forward-slash shell form
    [InlineData("c:/t/a/b", "/tmp/a/b")]
    public void TryUnmapTmpRoot_SpellsTempDirAsTmp(string input, string expected)
    {
        Assert.True(WindowsPath.TryUnmapTmpRoot(input, "C:\\T\\", out var result));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("C:\\Tx\\a")]     // a sibling that shares the prefix
    [InlineData("C:/Tx/a")]
    [InlineData("C:\\a\\T")]
    [InlineData("/tmp/x")]
    [InlineData("")]
    public void TryUnmapTmpRoot_LeavesOtherValuesAlone(string input)
    {
        Assert.False(WindowsPath.TryUnmapTmpRoot(input, "C:\\T", out var result));
        Assert.Equal(input, result);
    }

    [Theory]
    [InlineData("/tmpx")]         // not the /tmp segment
    [InlineData("/tmp.d/x")]
    [InlineData("/var/tmp/x")]
    [InlineData("./tmp/x")]
    [InlineData("tmp/x")]
    [InlineData("C:\\tmp\\x")]    // native, typed explicitly — never rewritten
    [InlineData("")]
    public void TryMapTmpRoot_LeavesOtherPathsAlone(string input)
    {
        Assert.False(WindowsPath.TryMapTmpRoot(input, "C:\\T", out var result));
        Assert.Equal(input, result);
    }

    // --- TryMapUnixDrivePath: the narrow /c/ /mnt/c/ transform ---

    [Theory]
    [InlineData("/c/Users/andyb", "C:\\Users\\andyb")]
    [InlineData("/c/Users/andyb/foo.log", "C:\\Users\\andyb\\foo.log")]
    [InlineData("/d/data/file.txt", "D:\\data\\file.txt")]
    [InlineData("/C/Users", "C:\\Users")]          // uppercase drive letter
    [InlineData("/c", "C:\\")]                       // bare MSYS drive root
    [InlineData("/c/", "C:\\")]                      // drive root with trailing slash
    [InlineData("/mnt/c/Users/andyb", "C:\\Users\\andyb")]
    [InlineData("/mnt/d/data", "D:\\data")]
    [InlineData("/mnt/c", "C:\\")]                   // bare WSL drive root
    [InlineData("/mnt/c/", "C:\\")]
    public void TryMapUnixDrivePath_MapsUnixDriveForms(string input, string expected)
    {
        Assert.True(WindowsPath.TryMapUnixDrivePath(input, out var result));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("/usr/bin")]          // bare POSIX path — NOT a drive path
    [InlineData("/etc/hosts")]
    [InlineData("/cc/x")]             // two-letter first segment, not a drive
    [InlineData("/mnt/cc/x")]         // two-letter WSL segment, not a drive
    [InlineData("/mnt/foo")]          // /mnt/<word> where word isn't a single drive letter
    [InlineData("foo/bar")]           // relative
    [InlineData("./foo")]
    [InlineData("C:\\Users")]         // already native
    [InlineData("c:/users")]          // native, forward slashes
    [InlineData("//server/share")]    // UNC
    [InlineData("\\\\server\\share")] // UNC backslash
    [InlineData("/")]                 // root only
    [InlineData("")]
    [InlineData(null)]
    public void TryMapUnixDrivePath_LeavesNonUnixDrivePathsAlone(string? input)
    {
        Assert.False(WindowsPath.TryMapUnixDrivePath(input, out var result));
        Assert.Equal(input ?? string.Empty, result);
    }

    // --- Normalize: full canonicalization for known file paths ---

    [Theory]
    [InlineData("/c/Users/x", "C:\\Users\\x")]        // unix drive
    [InlineData("/mnt/c/Users/x", "C:\\Users\\x")]    // wsl
    [InlineData("c:/users/x", "C:\\users\\x")]        // native lowercase + fwd slashes
    [InlineData("C:/Users/x", "C:\\Users\\x")]        // native fwd slashes
    [InlineData("C:\\Users\\x", "C:\\Users\\x")]      // already canonical
    [InlineData("d:\\data", "D:\\data")]              // lowercase drive
    [InlineData("c:foo", "C:foo")]                     // drive-relative preserved (no sep added)
    [InlineData("c:/", "C:\\")]
    public void Normalize_CanonicalizesAllDriveForms(string input, string expected)
        => Assert.Equal(expected, WindowsPath.Normalize(input));

    [Theory]
    [InlineData("/usr/bin")]          // POSIX path untouched
    [InlineData("/etc/hosts")]
    [InlineData("foo/bar")]           // relative untouched (separators preserved)
    [InlineData("foo\\bar")]
    [InlineData("//server/share")]    // UNC untouched
    [InlineData("")]
    public void Normalize_LeavesNonDrivePathsAlone(string input)
        => Assert.Equal(input, WindowsPath.Normalize(input));

    [Fact]
    public void Normalize_NullReturnsEmpty()
        => Assert.Equal(string.Empty, WindowsPath.Normalize(null));

    // --- IsFullOrBelowTmp: one folder, whatever drive and folder are current ---

    [Theory]
    [InlineData(@"C:\Users\u")]
    [InlineData("C:/Users/u")]
    [InlineData(@"C:\")]
    [InlineData("/c/Users/u")]
    [InlineData("/c")]
    [InlineData("/mnt/c/Users/u")]
    [InlineData(@"\\server\share\u")]
    [InlineData("//server/share/u")]
    [InlineData("/tmp")]
    [InlineData("/tmp/u")]
    [InlineData(@"/tmp\u")]
    [InlineData("/tmp/a/../u")]
    public void IsFullOrBelowTmp_True(string path) => Assert.True(WindowsPath.IsFullOrBelowTmp(path));

    [Theory]
    [InlineData("/tmp/..")]
    [InlineData("/tmp/../u")]
    [InlineData(@"/tmp\..\u")]
    [InlineData("/tmp/./../u")]
    [InlineData("/tmp//../u")]
    [InlineData("/tmp/a/../../u")]
    [InlineData("/tmp/../tmp/u")] // the folder beside the temporary one
    [InlineData("/tmpx")]
    [InlineData("/home/u")]
    [InlineData("/")]
    [InlineData(@"\u")]
    [InlineData(@"\")]
    [InlineData("C:u")]
    [InlineData("C:")]
    [InlineData("u")]
    [InlineData("./u")]
    [InlineData("")]
    [InlineData(null)]
    public void IsFullOrBelowTmp_False(string? path) => Assert.False(WindowsPath.IsFullOrBelowTmp(path));
}
