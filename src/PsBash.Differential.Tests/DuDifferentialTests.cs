using Xunit;
using static PsBash.Differential.Tests.Oracle.FsStateOracle;

namespace PsBash.Differential.Tests;

/// <summary>
/// Every <c>du</c> option against GNU coreutils 9.4, under <c>--apparent-size</c> / <c>-b</c> (the sizes ps-bash reports).
/// Lines are sorted: GNU prints a directory's entries in readdir order. LC_ALL=C: GNU quotes with ‘’ in a UTF-8 locale,
/// ps-bash always with ''. Times are set in UTC: <c>touch -d</c> does not read <c>TZ</c>.
/// REGRESSION: half the options were refused (exit 2, so <c>du -BM d 2>/dev/null</c> printed nothing), and without any of
/// them a symlink operand was followed, <c>du d d/sub</c> counted files twice, <c>-l</c> and <c>-x</c> did nothing,
/// <c>--exclude</c> saw names only, and a directory that could not be read was skipped in silence.
/// </summary>
public class DuDifferentialTests
{
    private const string Setup =
        "export TZ=UTC0 LC_ALL=C; mkdir -p d/sub/deep d/empty o; printf '%3000s' x > d/a; printf '%5000s' x > d/sub/b.o; printf '%10s' x > d/sub/deep/c; "
        + "printf abc > o/x; "
        + "touch -d '2020-01-02 03:04:05Z' d/a o/x d/sub/deep/c; touch -d '2021-05-06 07:08:09Z' d/sub/b.o; "
        + "touch -d '2019-01-01 00:00:00Z' d/sub/deep d/empty; touch -d '2019-01-01 00:00:00Z' d/sub; touch -d '2019-01-01 00:00:00Z' d o";

    private const string Links = "; ln -s ../o d/lnk; ln -s nowhere d/broken; ln -s d dl; ln -s .. d/sub/up; ln -s nowhere bl";

    private static Task Each(string setup, params string[] argv) => EqualAsync(setup,
        "s() { LC_ALL=C sort -k2; }; "
        + string.Concat(argv.Select(a => $"echo '# '; du {a} 2>err | s; du {a} >/dev/null 2>&1; echo rc=$?; cat err; ")) + "rm -f err");

    [SkippableFact] public Task BlockSize() => Each(Setup,
        "--apparent-size -BM d", "--apparent-size -B 1K d", "--apparent-size --block-size=KB d", "--apparent-size --block-size MiB d",
        "--apparent-size -B1 d", "--apparent-size --si d", "--apparent-size -Bhuman d", "--apparent-size -BM -k d",
        "--apparent-size -B0x10 d", "-B0 d", "-Bx d", "--block-size=5q d", "-BY d");

    [SkippableFact] public Task BlockSize_FromTheEnvironment() => EqualAsync(Setup,
        "DU_BLOCK_SIZE=1 du --apparent-size d/a; BLOCK_SIZE=1 du --apparent-size d/a; BLOCKSIZE=1 du --apparent-size d/a; "
        + "DU_BLOCK_SIZE=x du --apparent-size d/a; POSIXLY_CORRECT=1 du --apparent-size d/a; DU_BLOCK_SIZE=1 du --apparent-size -k d/a");

    // du counts a file once, under the name readdir gives it first, so a listing may not depend on which one that is:
    // both names are in one folder here, and across folders only the total is asked for.
    [SkippableFact] public Task HardLinks_AcrossFolders() => Each(Setup + "; ln d/a d/sub/hard",
        "-bs d", "-bsl d", "-bs d/a d/sub/hard", "-bsl d/a d/sub/hard");

    [SkippableFact] public Task HardLinks_AndRepeatedOperands() => Each(Setup + "; ln d/a d/hard",
        "-b d", "-bl d", "-b d d", "-b d d/sub", "-bl d d/sub", "-b d/sub d", "-b d/a d/a", "-bc d o", "-bS d", "--inodes d");

    [SkippableFact] public Task SymbolicLinks() => Each(Setup + Links,
        "-b dl", "-b dl/", "-bD dl", "-bH dl", "-bL o", "-bLl o", "-bLP d/lnk", "-bL d/lnk", "-b bl", "-bL bl", "-bD bl");

    [SkippableFact] public Task FollowingLinks_CountsEachFileOnce_AndEndsAtACycle() => Each(Setup + Links,
        "-bL d/sub", "-bLl d/sub");

    [SkippableFact] public Task SeparateDirs_Threshold_Depth() => Each(Setup,
        "-bS d", "-abS d", "-ab -t 3000 d", "-ab -t -3000 d", "-ab --threshold=3K d", "-b -t -0 d", "-b -t x d", "-b -t 1B d",
        "-b -t 1Y d", "-b -d 0x1 d", "-b -d -1 d", "-b -s -d0 d", "-s -d 1 d", "-d x d", "-as d");

    [SkippableFact] public Task Inodes() => Each(Setup,
        "--inodes d", "-a --inodes d", "--inodes -S d", "--inodes -h d", "--inodes -BM d", "--inodes -BKB d", "--inodes -t 3 d",
        "--inodes -b d", "--inodes -c d o");

    [SkippableFact] public Task Null_EndsLinesWithNul() => EqualAsync(Setup,
        "du -b0 d/a o | tr '\\0' '@'; echo; du -b --null d/a | od -An -c");

    [SkippableFact] public Task Time() => Each(Setup,
        "-b --time d", "-ab --time d", "-bc --time d o", "-b --time --time-style=full-iso d/a", "-b --time --time-style=iso d/a",
        "-b --time --time-style=+%s d/a", "-b --time=atime --time-style=+x d/a", "-b --time=mtime d", "-b --time= d",
        "-b --time --time-style=bad d/a", "-b --time-style=bad d/a");

    [SkippableFact] public Task Time_StyleFromTheEnvironment() => EqualAsync(Setup,
        "for s in posix-full-iso locale +%Y iso bad; do TIME_STYLE=$s du -b --time d/a; echo rc=$?; done");

    [SkippableFact] public Task Exclude() => Each(Setup,
        "-ab --exclude='*.o' d", "-ab --exclude='d/s*' d", "-ab --exclude='s*b' d", "-ab --exclude='[!s]*' d/sub", "-b --exclude=d d",
        "-ab --exclude=sub/deep d", "-ab --exclude=/d d", "-ab --exclude='\\a' d", "-ab --exclude='?' d");

    [SkippableFact] public Task ExcludeFrom() => EqualAsync(Setup,
        "printf '*.o\\n\\n  \\nempty \\n' > ex; du -ab -X ex d | LC_ALL=C sort -k2; printf 'sub\\n' | du -b -X - d | LC_ALL=C sort -k2; printf 'sub\\n' | du -bX - d | LC_ALL=C sort -k2; "
        + "du -b -X nofile d; echo rc=$?");

    [SkippableFact] public Task Files0From() => EqualAsync(Setup,
        "printf 'd/a\\0\\0o\\0' > l; du -b --files0-from=l; echo rc=$?; du -b --files0-from=l d; echo rc=$?; "
        + "du -b --files0-from=nofile; echo rc=$?; printf 'o\\0-\\0' | du -b --files0-from=-; echo rc=$?; "
        + ": | du -bc --files0-from=-; echo rc=$?; { du -bc --files0-from=-; } < l; echo rc=$?");

    [SkippableFact] public Task Operands() => Each(Setup,
        "-b ''", "-b '' o", "-b nofile o", "-bc d/a nofile", "-b d/", "-b d//", "-b ./d/", "-b d/a/", "-bx d");

    [SkippableFact]
    public Task UnreadableDirectory_IsReported()
    {
        Skip.If(OperatingSystem.IsWindows(), "chmod 0 does not stop a Windows owner");
        return EqualAsync(Setup + "; mkdir no; chmod 0 no", "du -b no; echo rc=$?; chmod 755 no", compareStderr: true);
    }
}
