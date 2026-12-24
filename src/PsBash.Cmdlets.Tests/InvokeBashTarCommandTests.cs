using System.IO.Compression;
using System.Text;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Behavioral-parity tests for the REFACTOR-2 migration of
/// <c>Invoke-BashTar</c> from PsBash.psm1 to the binary cmdlet
/// <see cref="InvokeBashTarCommand"/>.
///
/// Oracle: the psm1 <c>Invoke-BashTar</c> function. Failure-surface axes
/// covered (per Directive 3): missing archive (error path), empty operands
/// (no-files-specified error), unicode filenames in archive, <c>--exclude</c>
/// glob filter, <c>--directory=DIR</c> chdir-before-extract, <c>-z</c>
/// gzipped round-trip, <c>-t</c> list, <c>-v</c> verbose, alias resolution,
/// <c>--help</c>, and a quoting/injection probe per Directive 12.
/// </summary>
public class InvokeBashTarCommandTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _tmpDir;

    public InvokeBashTarCommandTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _tmpDir = Path.Combine(
            Path.GetTempPath(),
            $"psb-tar-{Guid.NewGuid():N}".Substring(0, 22));
        Directory.CreateDirectory(_tmpDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, recursive: true); } catch { /* best-effort */ }
    }

    private string[] RunLines(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript(script).Invoke();
        pwsh.Commands.Clear();
        return result.Select(o =>
        {
            var bashText = o?.Properties["BashText"]?.Value as string;
            return bashText ?? o?.ToString() ?? "";
        }).ToArray();
    }

    private System.Collections.ObjectModel.Collection<System.Management.Automation.PSObject> RunObjects(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript(script).Invoke();
        pwsh.Commands.Clear();
        return result;
    }

    private static string PsQuote(string p) => p.Replace("'", "''");

    /// <summary>A member <c>Temp:x</c> made an empty file <c>Temp</c> with its text in a hidden stream; the others are unpacked.</summary>
    [SkippableFact]
    public void OnWindows_AMemberWithAColon_IsSkippedWithAnError()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a colon in a name opens a stream on Windows only");
        var archive = Path.Combine(_tmpDir, "a.tar");
        var dest = Directory.CreateDirectory(Path.Combine(_tmpDir, "dest")).FullName;
        using (var writer = new System.Formats.Tar.TarWriter(File.Create(archive)))
            foreach (var name in new[] { "Temp:x", "ok.txt" })
                writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)
                    { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(name)) });

        var (_, errors) = RunWithErrors($"Invoke-BashTar -xf '{PsQuote(archive)}' -C '{PsQuote(dest)}'");

        Assert.Contains(errors, e => e.Contains("tar: Temp:x: Cannot open: Invalid argument"));
        Assert.Equal(["ok.txt"], Directory.GetFileSystemEntries(dest).Select(Path.GetFileName));
    }

    private (string[] outLines, string[] errors) RunWithErrors(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        pwsh.AddScript("$ErrorActionPreference='Continue'").Invoke();
        pwsh.Commands.Clear();
        var result = pwsh.AddScript(script).Invoke();
        var errs = pwsh.Streams.Error.Select(e => e.Exception?.Message ?? e.ToString()).ToArray();
        pwsh.Commands.Clear();
        var outLines = result.Select(o =>
            o?.Properties["BashText"]?.Value as string ?? o?.ToString() ?? "").ToArray();
        return (outLines, errs);
    }

    [Fact]
    public void Tar_CreateAndList_RoundTrip_ListsCreatedFile()
    {
        string src = Path.Combine(_tmpDir, "a.txt");
        File.WriteAllText(src, "hello");
        string archive = Path.Combine(_tmpDir, "out.tar");

        RunLines($"Invoke-BashTar -c -f '{PsQuote(archive)}' '{PsQuote(src)}'");
        Assert.True(File.Exists(archive));

        string[] listed = RunLines($"Invoke-BashTar -t -f '{PsQuote(archive)}'");
        Assert.Contains("a.txt", listed);
    }

    [Fact]
    public void Tar_CreateAndExtract_RoundTrip_RestoresFileContents()
    {
        string src = Path.Combine(_tmpDir, "payload.txt");
        File.WriteAllText(src, "round-trip-bytes");
        string archive = Path.Combine(_tmpDir, "rt.tar");
        string extractDir = Path.Combine(_tmpDir, "extracted");
        Directory.CreateDirectory(extractDir);

        RunLines($"Invoke-BashTar -c -f '{PsQuote(archive)}' '{PsQuote(src)}'");
        RunLines($"Invoke-BashTar -x -f '{PsQuote(archive)}' --directory='{PsQuote(extractDir)}'");

        string restored = Path.Combine(extractDir, "payload.txt");
        Assert.True(File.Exists(restored));
        Assert.Equal("round-trip-bytes", File.ReadAllText(restored));
    }

    [Fact]
    public void Tar_GzippedRoundTrip_RestoresFileContents()
    {
        string src = Path.Combine(_tmpDir, "gz.txt");
        File.WriteAllText(src, "gzip-payload");
        string archive = Path.Combine(_tmpDir, "out.tar.gz");
        string extractDir = Path.Combine(_tmpDir, "gzextract");
        Directory.CreateDirectory(extractDir);

        RunLines($"Invoke-BashTar -czf '{PsQuote(archive)}' '{PsQuote(src)}'");
        Assert.True(File.Exists(archive));

        // Sanity: the archive bytes should be gzip-magic (1f 8b)
        byte[] head = File.ReadAllBytes(archive);
        Assert.True(head.Length >= 2);
        Assert.Equal(0x1f, head[0]);
        Assert.Equal((byte)0x8b, head[1]);

        // Extract: .tar.gz suffix auto-detects gzip per oracle
        RunLines($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(extractDir)}'");
        string restored = Path.Combine(extractDir, "gz.txt");
        Assert.True(File.Exists(restored));
        Assert.Equal("gzip-payload", File.ReadAllText(restored));
    }

    [Fact]
    public void Tar_ListMode_EmitsTypedOutput()
    {
        string src = Path.Combine(_tmpDir, "listed.txt");
        File.WriteAllText(src, "x");
        string archive = Path.Combine(_tmpDir, "list.tar");
        RunLines($"Invoke-BashTar -c -f '{PsQuote(archive)}' '{PsQuote(src)}'");

        var objs = RunObjects($"Invoke-BashTar -t -f '{PsQuote(archive)}'");
        Assert.NotEmpty(objs);
        Assert.Contains(objs, o => string.Equals(o.TypeNames[0], "PsBash.TarListOutput", StringComparison.Ordinal));
    }

    [Fact]
    public void Tar_VerboseCreate_EmitsOneNamePerEntry()
    {
        string src = Path.Combine(_tmpDir, "v.txt");
        File.WriteAllText(src, "vbody");
        string archive = Path.Combine(_tmpDir, "v.tar");

        string[] lines = RunLines($"Invoke-BashTar -cvf '{PsQuote(archive)}' '{PsQuote(src)}'");
        Assert.Contains("v.txt", lines);
    }

    [Fact]
    public void Tar_ExcludePattern_OmitsMatchingEntries()
    {
        string dir = Path.Combine(_tmpDir, "tree");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "keep.txt"), "k");
        File.WriteAllText(Path.Combine(dir, "skip.tmp"), "s");
        string archive = Path.Combine(_tmpDir, "ex.tar");

        // --exclude is a glob, not a substring: `*.tmp` excludes skip.tmp.
        // (A bare `.tmp` would NOT, matching GNU tar — see oracle.)
        RunLines($"Invoke-BashTar -c -f '{PsQuote(archive)}' --exclude=*.tmp '{PsQuote(dir)}'");
        string[] listed = RunLines($"Invoke-BashTar -t -f '{PsQuote(archive)}'");

        Assert.Contains(listed, l => l.Contains("keep.txt"));
        Assert.DoesNotContain(listed, l => l.Contains("skip.tmp"));
    }

    [Fact]
    public void Tar_DirectoryChdir_ExtractsToTargetDir()
    {
        string src = Path.Combine(_tmpDir, "chdir.txt");
        File.WriteAllText(src, "chdir-body");
        string archive = Path.Combine(_tmpDir, "chdir.tar");
        string outDir = Path.Combine(_tmpDir, "chdest");
        Directory.CreateDirectory(outDir);

        RunLines($"Invoke-BashTar -cf '{PsQuote(archive)}' '{PsQuote(src)}'");
        RunLines($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(outDir)}'");

        Assert.True(File.Exists(Path.Combine(outDir, "chdir.txt")));
    }

    [Fact]
    public void Tar_MissingArchive_ErrorContinues()
    {
        string missing = Path.Combine(_tmpDir, "does-not-exist.tar");
        // Should not throw; should not produce any output objects.
        var objs = RunObjects($"Invoke-BashTar -t -f '{PsQuote(missing)}'");
        Assert.Empty(objs);
    }

    [Fact]
    public void Tar_TarAlias_ResolvesToCmdlet()
    {
        string src = Path.Combine(_tmpDir, "alias.txt");
        File.WriteAllText(src, "a");
        string archive = Path.Combine(_tmpDir, "alias.tar");

        // Use the bash 'tar' alias instead of the cmdlet name.
        RunLines($"tar -cf '{PsQuote(archive)}' '{PsQuote(src)}'");
        Assert.True(File.Exists(archive));
    }

    [Fact]
    public void Tar_HelpFlag_DelegatesToShowBashHelp()
    {
        // --help should emit help text without throwing. The psm1 Show-BashHelp
        // function exists; we just verify the cmdlet routes through it without
        // crashing.
        var objs = RunObjects("Invoke-BashTar --help");
        // We don't care about the exact content — just that it completed without
        // throwing and produced something or nothing without an error record.
        Assert.NotNull(objs);
    }

    [Fact]
    public void Tar_UnicodeFilename_RoundTrips()
    {
        string src = Path.Combine(_tmpDir, "héllo-🦀.txt");
        File.WriteAllText(src, "unicode-body");
        string archive = Path.Combine(_tmpDir, "u.tar");
        string outDir = Path.Combine(_tmpDir, "uout");
        Directory.CreateDirectory(outDir);

        RunLines($"Invoke-BashTar -cf '{PsQuote(archive)}' '{PsQuote(src)}'");
        RunLines($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(outDir)}'");

        string restored = Path.Combine(outDir, "héllo-🦀.txt");
        Assert.True(File.Exists(restored));
        Assert.Equal("unicode-body", File.ReadAllText(restored));
    }

    [Fact]
    public void Tar_InjectionProbe_FilenameLiteralNotExecuted()
    {
        // Directive 12: a filename containing $(throw 'pwn') must reach the
        // missing-file path as a literal string and NOT be re-parsed as
        // PowerShell. The literal name does not exist on disk so the cmdlet
        // routes the operand through the unresolved-provider-path slice and
        // emits a bash-style "No such file" error via Write-BashError. No
        // exception should escape the test.
        string injection = "$(throw 'pwn').tar";
        var objs = RunObjects($"Invoke-BashTar -t -f '{PsQuote(injection)}'");
        Assert.Empty(objs);
    }

    // ===================== Security: path traversal (tar-slip) =====================

    /// <summary>Write a tar containing a single entry under an attacker-chosen name.</summary>
    private string WriteMaliciousTar(string archiveName, string entryName, string body)
    {
        string archive = Path.Combine(_tmpDir, archiveName);
        using var fs = File.Create(archive);
        using var tw = new System.Formats.Tar.TarWriter(fs);
        var entry = new System.Formats.Tar.PaxTarEntry(
            System.Formats.Tar.TarEntryType.RegularFile, entryName)
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes(body)),
        };
        tw.WriteEntry(entry);
        return archive;
    }

    [Fact]
    public void Tar_Extract_DotDotTraversalEntry_DoesNotEscapeDest()
    {
        // A malicious entry named ../escape.txt must NOT be written into the
        // parent of the extraction dir (classic tar-slip / Zip-Slip).
        string archive = WriteMaliciousTar("evil.tar", "../escape.txt", "pwned");
        string dest = Path.Combine(_tmpDir, "dest");
        Directory.CreateDirectory(dest);

        RunLines($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(dest)}'");

        // The traversal target sits in _tmpDir (parent of dest) — it must not exist.
        Assert.False(File.Exists(Path.Combine(_tmpDir, "escape.txt")),
            "tar extracted a ../ entry outside the destination directory");
    }

    [Fact]
    public void Tar_Extract_AbsolutePathEntry_DoesNotEscapeDest()
    {
        // An absolute/rooted entry name must be rejected, not honored verbatim
        // (which would let Path.Combine discard the destination).
        string rooted = OperatingSystem.IsWindows()
            ? @"C:\Windows\Temp\psb-tarslip-probe.txt"
            : "/tmp/psb-tarslip-probe.txt";
        string archive = WriteMaliciousTar("evilabs.tar", rooted, "pwned");
        string dest = Path.Combine(_tmpDir, "dest2");
        Directory.CreateDirectory(dest);

        RunLines($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(dest)}'");

        Assert.False(File.Exists(rooted),
            "tar extracted an absolute-path entry outside the destination directory");
    }

    // ===================== pre-existing links on disk (B01) =====================

    /// <summary>Directory link: symlink when permitted, else a Windows junction. Null if neither works.</summary>
    private static bool TryCreateDirLink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); if (new DirectoryInfo(link).LinkTarget is not null) return true; }
        catch { /* fall through to junction */ }
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit(PsBash.Testing.HangGuard.LimitMs);
            return p.ExitCode == 0 && Directory.Exists(link);
        }
        catch { return false; }
    }

    [SkippableFact]
    public void Tar_Extract_ThroughExistingDirectoryLink_IsRefusedAndWritesNothingOutside()
    {
        string root = Path.Combine(_tmpDir, "pivot-root");
        string extract = Path.Combine(root, "extract");
        string outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(extract);
        Directory.CreateDirectory(outside);
        Skip.IfNot(TryCreateDirLink(Path.Combine(extract, "pivot"), outside), "cannot create a directory link on this machine");

        string archive = WriteMaliciousTar("pivot.tar", "pivot/marker.txt", "audit-marker");
        int exit = ExitOf($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(extract)}'");

        Assert.False(File.Exists(Path.Combine(outside, "marker.txt")),
            "tar wrote through an existing directory link out of the extraction directory");
        Assert.NotEqual(0, exit);
    }

    [SkippableFact]
    public void Tar_Extract_OverExistingFileLink_DoesNotWriteThroughIt()
    {
        Skip.IfNot(CanCreateSymlinks(), "symlink creation not permitted on this machine");
        string root = Path.Combine(_tmpDir, "filelink-root");
        string extract = Path.Combine(root, "extract");
        Directory.CreateDirectory(extract);
        string victim = Path.Combine(root, "victim.txt");
        File.WriteAllText(victim, "original");
        File.CreateSymbolicLink(Path.Combine(extract, "f.txt"), victim);

        string archive = WriteMaliciousTar("filelink.tar", "f.txt", "overwritten");
        int exit = ExitOf($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(extract)}'");

        Assert.Equal("original", File.ReadAllText(victim));
        Assert.NotEqual(0, exit);
    }

    [Fact]
    public void Tar_Extract_NestedEntryWithoutLinks_StillExtracts()
    {
        string archive = WriteMaliciousTar("nested.tar", "a/b/c.txt", "ok");
        string dest = Path.Combine(_tmpDir, "nested-dest");
        Directory.CreateDirectory(dest);

        int exit = ExitOf($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(dest)}'");

        Assert.Equal(0, exit);
        Assert.Equal("ok", File.ReadAllText(Path.Combine(dest, "a", "b", "c.txt")));
    }

    // ===================== Empty --exclude must match nothing =====================

    [Fact]
    public void Tar_Create_EmptyExcludePattern_DoesNotExcludeEverything()
    {
        // An empty --exclude= pattern must exclude nothing — string.Contains("")
        // is true for every path and would otherwise produce an empty archive.
        string dir = Path.Combine(_tmpDir, "tree");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "keep.txt"), "x");
        string archive = Path.Combine(_tmpDir, "ex.tar");

        RunLines($"Invoke-BashTar -c --exclude= -f '{PsQuote(archive)}' '{PsQuote(dir)}'");

        string[] listed = RunLines($"Invoke-BashTar -t -f '{PsQuote(archive)}'");
        Assert.Contains(listed, e => e.EndsWith("keep.txt"));
    }

    [Fact]
    public void Tar_Create_ExcludeGlob_ExcludesMatchingFilesOnly()
    {
        // --exclude='*.log' is a glob, not a substring — it must drop a.log but
        // keep b.txt. Oracle: tar --exclude='*.log' ... lists b.txt only.
        string dir = Path.Combine(_tmpDir, "g1");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.log"), "x");
        File.WriteAllText(Path.Combine(dir, "b.txt"), "y");
        string archive = Path.Combine(_tmpDir, "g1.tar");

        RunLines($"Invoke-BashTar -c --exclude=*.log -f '{PsQuote(archive)}' '{PsQuote(dir)}'");

        string[] listed = RunLines($"Invoke-BashTar -t -f '{PsQuote(archive)}'");
        Assert.Contains(listed, e => e.EndsWith("b.txt"));
        Assert.DoesNotContain(listed, e => e.EndsWith("a.log"));
    }

    [Fact]
    public void Tar_Create_ExcludeDirName_PrunesWholeSubtree()
    {
        // --exclude=nm matches a path component and prunes the whole nm/ subtree
        // (entry and its children). Oracle: tar --exclude=nm lists only a.txt.
        string dir = Path.Combine(_tmpDir, "g2");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "x");
        string nm = Path.Combine(dir, "nm");
        Directory.CreateDirectory(nm);
        File.WriteAllText(Path.Combine(nm, "c.txt"), "z");
        string archive = Path.Combine(_tmpDir, "g2.tar");

        RunLines($"Invoke-BashTar -c --exclude=nm -f '{PsQuote(archive)}' '{PsQuote(dir)}'");

        string[] listed = RunLines($"Invoke-BashTar -t -f '{PsQuote(archive)}'");
        Assert.Contains(listed, e => e.EndsWith("a.txt"));
        Assert.DoesNotContain(listed, e => e.Contains("nm"));
    }

    [Fact]
    public void Tar_Create_ExcludeIsGlobNotSubstring_KeepsPartialMatch()
    {
        // Negative guard: a bare `.tmp` (no wildcard) is a glob that matches only
        // a component named exactly ".tmp" — it must NOT substring-match
        // "skip.tmp". Oracle: tar --exclude=.tmp keeps skip.tmp. This pins the
        // glob semantics so the old Contains()-substring behavior can't return.
        string dir = Path.Combine(_tmpDir, "g3");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "skip.tmp"), "x");
        string archive = Path.Combine(_tmpDir, "g3.tar");

        RunLines($"Invoke-BashTar -c --exclude=.tmp -f '{PsQuote(archive)}' '{PsQuote(dir)}'");

        string[] listed = RunLines($"Invoke-BashTar -t -f '{PsQuote(archive)}'");
        Assert.Contains(listed, e => e.EndsWith("skip.tmp"));
    }

    // ===================== symlink / hardlink extraction =====================

    private static bool CanCreateSymlinks()
    {
        string d = Path.Combine(Path.GetTempPath(), "psb-slprobe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "t"), "x");
            string l = Path.Combine(d, "l");
            File.CreateSymbolicLink(l, "t");
            return new FileInfo(l).LinkTarget is not null;
        }
        catch { return false; }
        finally { try { Directory.Delete(d, true); } catch { /* best-effort */ } }
    }

    /// <summary>Write a tar with a regular file plus a symlink entry to it.</summary>
    private string WriteSymlinkTar(string archiveName, string linkName, string linkTarget)
    {
        string archive = Path.Combine(_tmpDir, archiveName);
        using var fs = File.Create(archive);
        using var tw = new System.Formats.Tar.TarWriter(fs);
        var file = new System.Formats.Tar.PaxTarEntry(
            System.Formats.Tar.TarEntryType.RegularFile, "target.txt")
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes("link-body")),
        };
        tw.WriteEntry(file);
        var link = new System.Formats.Tar.PaxTarEntry(
            System.Formats.Tar.TarEntryType.SymbolicLink, linkName)
        {
            LinkName = linkTarget,
        };
        tw.WriteEntry(link);
        return archive;
    }

    [SkippableFact]
    public void Tar_Extract_Symlink_RoundTrips()
    {
        Skip.IfNot(CanCreateSymlinks(), "symlink creation not permitted on this machine");

        string archive = WriteSymlinkTar("sl.tar", "link.txt", "target.txt");
        string dest = Path.Combine(_tmpDir, "sldest");
        Directory.CreateDirectory(dest);

        RunLines($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(dest)}'");

        string linkPath = Path.Combine(dest, "link.txt");
        Assert.True(File.Exists(linkPath));
        Assert.Equal("target.txt", new FileInfo(linkPath).LinkTarget);
    }

    [Fact]
    public void Tar_Extract_EscapingSymlink_IsRefused()
    {
        // A symlink whose target climbs out of the destination is the tar-slip
        // pivot — it must be refused, not created.
        string archive = WriteSymlinkTar("evilsl.tar", "link.txt",
            "../../psb-tarslip-link-probe");
        string dest = Path.Combine(_tmpDir, "esldest");
        Directory.CreateDirectory(dest);

        RunLines($"Invoke-BashTar -xf '{PsQuote(archive)}' --directory='{PsQuote(dest)}'");

        Assert.False(File.Exists(Path.Combine(dest, "link.txt")),
            "an escaping symlink must not be created");
    }

    // ===================== Unsupported-flag classifier =====================

    [Fact]
    public void Tar_ValidButUnsupportedLongFlag_ReportsNotSupported()
    {
        // --bzip2 is a valid GNU tar option ps-bash does not implement.
        // It lands in the operand list and the classifier must report
        // "recognized but not supported" rather than treating it as a filename.
        // (Short -j is silently consumed by the bundle handler — only long form reachable here.)
        string arc = Path.Combine(_tmpDir, "dummy.tar");
        var (_, errs) = RunWithErrors($"Invoke-BashTar -xf '{PsQuote(arc)}' --bzip2");
        Assert.Contains(errs, m => m.Contains("not supported", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Tar_UnrecognizedLongOption_BashParityMessage()
    {
        string arc = Path.Combine(_tmpDir, "dummy2.tar");
        var (_, errs) = RunWithErrors($"Invoke-BashTar -xf '{PsQuote(arc)}' --bogus");
        Assert.Contains(errs, m =>
            m.Contains("unrecognized option", StringComparison.OrdinalIgnoreCase)
            && m.Contains("--bogus", StringComparison.Ordinal));
    }

    [Fact]
    public void Tar_BundledBzip2_ReportsNotSupported_NotSilentlyUncompressed()
    {
        // -cjf must NOT silently write an uncompressed tar (bzip2 has no managed
        // .NET codec). The bundle handler now refuses it clearly (exit 2).
        string src = Path.Combine(_tmpDir, "z.txt");
        File.WriteAllText(src, "x");
        string arc = Path.Combine(_tmpDir, "z.tar.bz2");
        var (_, errs) = RunWithErrors(
            $"Invoke-BashTar -cjf '{PsQuote(arc)}' '{PsQuote(src)}'");
        Assert.Contains(errs, m => m.Contains("not supported", StringComparison.OrdinalIgnoreCase));
        Assert.False(File.Exists(arc), "no archive should be written when the codec is unsupported");
    }

    [Fact]
    public void Tar_AutoCompress_GzipByExtension_RoundTrips()
    {
        // -a/--auto-compress picks gzip from a .tgz/.tar.gz extension.
        string src = Path.Combine(_tmpDir, "auto.txt");
        File.WriteAllText(src, "auto-compress-payload");
        string arc = Path.Combine(_tmpDir, "auto.tar.gz");

        RunLines($"Invoke-BashTar -caf '{PsQuote(arc)}' '{PsQuote(src)}'");
        Assert.True(File.Exists(arc));
        // Confirm it really is gzip (magic 0x1f 0x8b), not a bare tar.
        byte[] head = File.ReadAllBytes(arc);
        Assert.True(head.Length > 2 && head[0] == 0x1f && head[1] == 0x8b, "archive must be gzip-compressed");

        string[] listed = RunLines($"Invoke-BashTar -taf '{PsQuote(arc)}'");
        Assert.Contains("auto.txt", listed);
    }

    [Fact]
    public void Tar_KeepOldFiles_DoesNotOverwriteExisting()
    {
        string src = Path.Combine(_tmpDir, "keep.txt");
        File.WriteAllText(src, "fromarchive");
        string arc = Path.Combine(_tmpDir, "keep.tar");
        RunLines($"Invoke-BashTar -cf '{PsQuote(arc)}' '{PsQuote(src)}'");

        string dest = Path.Combine(_tmpDir, "kdest");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "keep.txt"), "preexisting");

        var (_, errs) = RunWithErrors(
            $"Invoke-BashTar -xkf '{PsQuote(arc)}' --directory='{PsQuote(dest)}'");
        Assert.Equal("preexisting", File.ReadAllText(Path.Combine(dest, "keep.txt")));
        Assert.Contains(errs, m => m.Contains("File exists", StringComparison.OrdinalIgnoreCase));
    }

    // ===================== Review 2026-10-21: hard links, -k, gzip integrity, self-archive =====================

    private static string WriteTar(string path, Action<System.Formats.Tar.TarWriter> fill)
    {
        using (var fs = File.Create(path))
        using (var w = new System.Formats.Tar.TarWriter(fs, System.Formats.Tar.TarEntryFormat.Pax))
            fill(w);
        return path;
    }

    private static System.Formats.Tar.PaxTarEntry RegularEntry(string name, string text)
        => new(System.Formats.Tar.TarEntryType.RegularFile, name)
        { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };

    [Fact]
    public void Tar_Extract_OverExistingHardLink_DoesNotTouchTheOutsideName()
    {
        string dest = Path.Combine(_tmpDir, "hl-dest");
        Directory.CreateDirectory(dest);
        string outside = Path.Combine(_tmpDir, "hl-outside.txt");
        File.WriteAllText(outside, "OUTSIDE-ORIGINAL");
        RunLines($"New-Item -ItemType HardLink -Path '{PsQuote(Path.Combine(dest, "protected"))}' -Target '{PsQuote(outside)}' | Out-Null");
        string arc = WriteTar(Path.Combine(_tmpDir, "hl.tar"), w => w.WriteEntry(RegularEntry("protected", "REPLACED")));

        RunWithErrors($"Invoke-BashTar -xf '{PsQuote(arc)}' --directory='{PsQuote(dest)}'");

        Assert.Equal("REPLACED", File.ReadAllText(Path.Combine(dest, "protected")));
        Assert.Equal("OUTSIDE-ORIGINAL", File.ReadAllText(outside));
    }

    [Fact]
    public void Tar_KeepOldFiles_HardLinkMember_DoesNotReplaceExisting()
    {
        string dest = Path.Combine(_tmpDir, "kl-dest");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "protected"), "ORIGINAL");
        string arc = WriteTar(Path.Combine(_tmpDir, "kl.tar"), w =>
        {
            w.WriteEntry(RegularEntry("payload", "REPLACED"));
            w.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.HardLink, "protected") { LinkName = "payload" });
        });

        var (_, errs) = RunWithErrors($"Invoke-BashTar -xkf '{PsQuote(arc)}' --directory='{PsQuote(dest)}'");

        Assert.Equal("ORIGINAL", File.ReadAllText(Path.Combine(dest, "protected")));
        Assert.Contains(errs, m => m.Contains("File exists", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, ExitOf($"Invoke-BashTar -xkf '{PsQuote(arc)}' --directory='{PsQuote(dest)}'"));
    }

    private string MakeGzipTar(string name, Action<byte[], string> corrupt)
    {
        string tar = WriteTar(Path.Combine(_tmpDir, name + ".tar"), w => w.WriteEntry(RegularEntry("a.txt", "hello")));
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(File.ReadAllBytes(tar));
        string path = Path.Combine(_tmpDir, name + ".tgz");
        File.WriteAllBytes(path, ms.ToArray());
        corrupt(ms.ToArray(), path);
        return path;
    }

    [Theory]
    [InlineData("trunc", true)]
    [InlineData("badcrc", false)]
    public void Tar_Gzip_BadTrailer_ListAndExtractFail(string name, bool truncate)
    {
        string path = MakeGzipTar(name, (bytes, p) =>
        {
            if (truncate) File.WriteAllBytes(p, bytes[..^8]);
            else { bytes[^8] ^= 0xFF; File.WriteAllBytes(p, bytes); }
        });
        string dest = Path.Combine(_tmpDir, name + "-out");
        Directory.CreateDirectory(dest);

        Assert.Equal(2, ExitOf($"Invoke-BashTar -tzf '{PsQuote(path)}' | Out-Null"));
        Assert.Equal(2, ExitOf($"Invoke-BashTar -xzf '{PsQuote(path)}' --directory='{PsQuote(dest)}'"));
    }

    [Fact]
    public void Tar_Gzip_GoodArchive_StillSucceeds()
    {
        string path = MakeGzipTar("good", (_, _) => { });
        Assert.Equal(0, ExitOf($"Invoke-BashTar -tzf '{PsQuote(path)}' | Out-Null"));
    }

    [Fact]
    public void Tar_Create_ArchiveInsideSourceTree_SkipsItselfAndArchivesTheRest()
    {
        string dir = Path.Combine(_tmpDir, "self");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
        File.WriteAllText(Path.Combine(dir, "z.txt"), "z");
        string arc = Path.Combine(dir, "backup.tar");

        Assert.Equal(0, ExitOf($"Invoke-BashTar -cf '{PsQuote(arc)}' --directory='{PsQuote(dir)}' '{PsQuote(dir)}'"));

        string[] listed = RunLines($"Invoke-BashTar -tf '{PsQuote(arc)}'");
        Assert.Contains(listed, l => l.EndsWith("a.txt"));
        Assert.Contains(listed, l => l.EndsWith("z.txt"));
        Assert.DoesNotContain(listed, l => l.EndsWith("backup.tar"));
    }

    [Fact]
    public void Tar_Create_HardLinkOfTheArchiveInsideSourceTree_IsSkippedByIdentity()
    {
        string dir = Path.Combine(_tmpDir, "selflink");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
        string arc = Path.Combine(_tmpDir, "selflink.tar");
        File.WriteAllText(arc, "");
        string alias = Path.Combine(dir, "alias.tar");
        RunLines($"New-Item -ItemType HardLink -Path '{PsQuote(alias)}' -Target '{PsQuote(arc)}' | Out-Null");
        Assert.True(File.Exists(alias), "the hard link must exist before tar runs");

        Assert.Equal(0, ExitOf($"Invoke-BashTar -cf '{PsQuote(arc)}' --directory='{PsQuote(dir)}' '{PsQuote(dir)}'"));

        string[] listed = RunLines($"Invoke-BashTar -tf '{PsQuote(arc)}'");
        Assert.Contains(listed, l => l.EndsWith("a.txt"));
        Assert.DoesNotContain(listed, l => l.EndsWith("alias.tar"));
    }
    // ===================== Shared ordered parser: behaviour (oracle: GNU tar 1.35) =====================

    private int ExitOf(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        pwsh.AddScript("$ErrorActionPreference='Continue'").Invoke();
        pwsh.Commands.Clear();
        var r = pwsh.AddScript(script + " 2>$null; $LASTEXITCODE").Invoke();
        pwsh.Commands.Clear();
        return (int)r[^1].BaseObject;
    }

    [Fact]
    public void Tar_OldStyleWord_CreatesListsAndExtracts()
    {
        // `tar czf a.tgz dir`, `tar tf a.tgz`, `tar xzf a.tgz -C out`: the first word is an old-style option
        // bundle (quoted here so the binder sees plain strings, as the transpiler emits them).
        string src = Path.Combine(_tmpDir, "os.txt");
        File.WriteAllText(src, "old-style");
        string archive = Path.Combine(_tmpDir, "os.tgz");
        string outDir = Path.Combine(_tmpDir, "os-out");
        Directory.CreateDirectory(outDir);

        RunLines($"Invoke-BashTar 'czf' '{PsQuote(archive)}' '{PsQuote(src)}'");
        Assert.True(File.Exists(archive));
        Assert.Contains("os.txt", RunLines($"Invoke-BashTar 'tzf' '{PsQuote(archive)}'"));
        RunLines($"Invoke-BashTar 'xzf' '{PsQuote(archive)}' '-C' '{PsQuote(outDir)}'");
        Assert.Equal("old-style", File.ReadAllText(Path.Combine(outDir, "os.txt")));
    }

    [Fact]
    public void Tar_CreateWithChangeDir_ArchivesMembersRelativeToDir()
    {
        // GNU: `tar cf a.tar -C d f` archives d/f as `f`. The old cmdlet ignored -C on create.
        string d = Path.Combine(_tmpDir, "cdir");
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "f.txt"), "in-d");
        string archive = Path.Combine(_tmpDir, "cd.tar");

        RunLines($"Invoke-BashTar '-cf' '{PsQuote(archive)}' '-C' '{PsQuote(d)}' 'f.txt'");
        Assert.Equal(new[] { "f.txt" }, RunLines($"Invoke-BashTar '-tf' '{PsQuote(archive)}'"));
    }

    [Fact]
    public void Tar_DirectCallBareDashCapitalC_StillMeansChangeDir()
    {
        // Pester calls `tar -xf $a -C $out` directly: the case-insensitive binder routes -C to the `C` decoy.
        string src = Path.Combine(_tmpDir, "dc.txt");
        File.WriteAllText(src, "direct");
        string archive = Path.Combine(_tmpDir, "dc.tar");
        string outDir = Path.Combine(_tmpDir, "dc-out");
        Directory.CreateDirectory(outDir);

        RunLines($"Invoke-BashTar -cf '{PsQuote(archive)}' '{PsQuote(src)}'");
        RunLines($"Invoke-BashTar -xf '{PsQuote(archive)}' -C '{PsQuote(outDir)}'");
        Assert.Equal("direct", File.ReadAllText(Path.Combine(outDir, "dc.txt")));
    }

    [Theory]
    [InlineData("Invoke-BashTar '--zzz'", 64)]                          // parse error: EX_USAGE
    [InlineData("Invoke-BashTar '-f'", 64)]
    [InlineData("Invoke-BashTar '-e'", 64)]
    [InlineData("Invoke-BashTar '-f' 'x.tar'", 2)]                      // no mode: GNU exit 2
    [InlineData("Invoke-BashTar '-cx' '-f' 'x.tar'", 2)]                // two modes
    [InlineData("Invoke-BashTar '-xf' 'x.tar' '--strip-components=x'", 2)]
    [InlineData("Invoke-BashTar '-cf' 'x.tar' '--bzip2'", 2)]           // valid-but-unsupported
    [InlineData("Invoke-BashTar '-r'", 2)]
    public void Tar_ExitStatuses_MatchGnuTar(string script, int expected)
    {
        Assert.Equal(expected, ExitOf(script));
    }}
