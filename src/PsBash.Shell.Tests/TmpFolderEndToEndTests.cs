using Xunit;

namespace PsBash.Shell.Tests;

/// <summary>
/// <c>/tmp</c> on Windows is the caller's temporary folder, fixed when its command starts: one rule for every place that
/// reads <c>/tmp</c>, whatever the script does to TEMP afterwards and whoever started the shared host. Elsewhere <c>/tmp</c>
/// is <c>/tmp</c>. Through the real launcher and one shared host per test.
/// <para>
/// The scripts only READ under <c>/tmp</c> where a wrong answer would be the root of the drive (<c>TEMP</c> gone, empty or
/// <c>C:\</c>): a regression then prints the wrong thing and leaves nothing there. Nothing here deletes through the shell.
/// </para>
/// </summary>
[Trait("Category", "Spawn")]
public sealed class TmpFolderEndToEndTests : IDisposable
{
    private readonly SharedTestHost _host = new();
    private readonly string _root = Directory.CreateTempSubdirectory("psb-tmp-").FullName;

    public void Dispose()
    {
        _host.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }

    private static void NeedsShell() => Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");

    private static void NeedsWindows()
    {
        NeedsShell();
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only: elsewhere /tmp is a folder of the system");
    }

    /// <summary>A private folder holding <c>marker-here</c>, whose text is the folder's own name.</summary>
    private string Folder(string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "marker-here"), name + "\n");
        return folder;
    }

    private static Dictionary<string, string?> Env(params (string Name, string? Value)[] values)
        => values.ToDictionary(v => v.Name, v => v.Value);

    private async Task<string> Prints(string script, Dictionary<string, string?>? env = null, string? cwd = null)
    {
        var (exit, stdout, stderr) = await _host.RunAsync(script, env, cwd);
        Assert.True(exit == 0, $"`{script}` ended with {exit}: {stdout}{stderr}");
        Assert.Equal("", stderr);
        return stdout.ReplaceLineEndings("\n").TrimEnd('\n');
    }

    // Every road that reads /tmp, one line each.
    private const string Roads =
        "cat /tmp/marker-here; "                              // an argument
        + "d=/tmp; cat $d/marker-here; cat \"$d/marker-here\"; " // through a variable
        + "cat < /tmp/marker-here; cat < $d/marker-here; "    // a redirection
        + "cat /tmp/marker-*; cat $d/marker-*; "              // a glob
        + "[ -f /tmp/marker-here ] && echo test; [ -f $d/marker-here ] && echo test-var; "
        + "(cd /tmp && cat marker-here); (cd $d && cat marker-here); "
        + "x=/tmp/marker-here; cat $x";

    private static string RoadsPrint(string name) => string.Join("\n",
        name, name, name, name, name, name, name, "test", "test-var", name, name, name);

    // Row 5: the script changes TEMP after the command started. Git Bash fixes /tmp when the shell starts.
    [SkippableTheory]
    [InlineData("unset TEMP")]
    [InlineData("TEMP=")]
    [InlineData("TEMP='C:\\'")]
    [InlineData("export TEMP='C:\\'")]
    [InlineData("unset TEMP TMP")]
    public async Task Tmp_StaysWhereItWas_WhenTheScriptChangesTemp(string change)
    {
        NeedsWindows();
        var mine = Folder("mine");

        Assert.Equal(RoadsPrint("mine"), await Prints(change + "; " + Roads, Env(("TEMP", mine), ("TMP", mine))));
    }

    [SkippableFact]
    public async Task Tmp_StaysWhereItWas_WhenTheScriptNamesAnotherTemp_AndWritesThere()
    {
        NeedsWindows();
        var mine = Folder("mine");
        var other = Folder("other");

        Assert.Equal(RoadsPrint("mine"), await Prints(
            $"export TEMP='{other}' TMP='{other}'; echo out > /tmp/out; d=/tmp; echo more >> $d/out; " + Roads,
            Env(("TEMP", mine), ("TMP", mine))));

        Assert.Equal(["out", "more"], File.ReadAllLines(Path.Combine(mine, "out")));
        Assert.False(File.Exists(Path.Combine(other, "out")));
    }

    // The variable itself is the script's: a program it starts gets the new value.
    [SkippableFact]
    public async Task ATempTheScriptSets_StillReachesTheProgramsItStarts()
    {
        NeedsWindows();
        var mine = Folder("mine");
        var other = Folder("other");
        var show = $"\"$SYSTEMROOT/System32/cmd.exe\" /d /c 'echo %TEMP%'";

        Assert.Equal(other + "\n" + other + "\n" + mine, await Prints(
            $"TEMP='{other}' {show}; (export TEMP='{other}'; {show}); {show}", Env(("TEMP", mine), ("TMP", mine))));
    }

    // Rows 1-4: what the caller's TEMP is when the command starts.
    [SkippableTheory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("C:\\")]
    [InlineData("C:")]
    [InlineData("\\")]
    [InlineData("here")]
    public async Task ATempThatCannotBeOne_IsPassedOverForTmp(string? temp)
    {
        NeedsWindows();
        var mine = Folder("mine");

        Assert.Equal(RoadsPrint("mine"), await Prints(Roads, Env(("TEMP", temp), ("TMP", mine)), cwd: _root));
    }

    [SkippableFact]
    public async Task TempComesBeforeTmp()
    {
        NeedsWindows();

        Assert.Equal(RoadsPrint("first"), await Prints(Roads, Env(("TEMP", Folder("first")), ("TMP", Folder("second")))));
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("")]
    public async Task WithoutTempAndTmp_TmpIsTheCallersOwnTempFolder(string? none)
    {
        NeedsWindows();
        Folder(Path.Combine("Local", "Temp"));
        var local = Path.Combine(_root, "Local");

        var name = Path.Combine("Local", "Temp");
        Assert.Equal(RoadsPrint(name), await Prints(Roads, Env(("TEMP", none), ("TMP", none), ("LOCALAPPDATA", local))));
    }

    // Row 7: no TEMP, TMP or USERPROFILE. The scratch files went to the Windows folder, which refuses them, and the first
    // command hung until its launcher gave up.
    [SkippableFact]
    public async Task WithoutTempAndProfile_ACommandStillRuns_InANormalTime()
    {
        NeedsWindows();

        var (exit, stdout, stderr) = await _host.RunAsync("echo ran; cat <(echo sub)",
            Env(("TEMP", null), ("TMP", null), ("USERPROFILE", null), ("LOCALAPPDATA", null)), limit: TimeSpan.FromSeconds(45));

        Assert.True(exit == 0, stdout + stderr);
        Assert.Equal("ran\nsub\n", stdout.ReplaceLineEndings("\n"));
        Assert.Equal("", stderr);
    }

    // TEMP in its 8.3 spelling, as on GitHub's machines: once the shell stands in the folder, pwd answers with the long one.
    // /tmp and mktemp say the same, so a script can compare them. The second folder is not there yet: mktemp makes it.
    [SkippableFact]
    public async Task AShortSpelledTemp_HasOneSpelling_ForTmpMktempAndPwd()
    {
        NeedsWindows();
        var folder = Folder("a rather long name");
        var shortName = PsBash.Testing.ShortPath.Of(folder);
        Skip.If(shortName is null, PsBash.Testing.ShortPath.None);

        foreach (var below in new[] { "", @"\not there yet" })
        {
            var temp = shortName + below;
            var lines = (await Prints("d=$(mktemp -d); cd \"$d\"; [ \"$(pwd)\" = \"$d\" ] && echo same; echo \"$d\"; echo /tmp/x",
                Env(("TEMP", temp), ("TMP", temp)))).Replace('\\', '/').Split('\n');

            var expected = (folder + below).Replace('\\', '/');
            Assert.Equal("same", lines[0]);
            Assert.StartsWith(expected + "/", lines[1]);
            Assert.Equal(expected + "/x", lines[2]);
        }
    }

    // Two callers of one host: /tmp, mktemp and <( ) are each caller's own, not the first caller's.
    [SkippableFact]
    public async Task TwoCallersOfOneHost_EachHaveTheirOwnTmp()
    {
        NeedsWindows();
        var first = Folder("first");
        var second = Folder("second");
        const string script = Roads + "; mktemp; mktemp -d; echo <(echo sub)";

        foreach (var (folder, name) in new[] { (first, "first"), (second, "second"), (first, "first") })
        {
            var lines = (await Prints(script, Env(("TEMP", folder), ("TMP", folder)))).Split('\n');
            Assert.Equal(RoadsPrint(name), string.Join("\n", lines[..^3]));
            Assert.All(lines[^3..], path => Assert.Contains($"/{Path.GetFileName(_root)}/{name}/", path.Replace('\\', '/')));
        }
        _ = _host.Pid();
    }

    // Rows 6 and 7 off Windows: <( ) keeps its file in the caller's TMPDIR, mktemp without one in /tmp.
    [SkippableFact]
    public async Task TwoCallersOfOneHost_KeepTheirScratchFilesApart()
    {
        NeedsShell();
        Skip.If(OperatingSystem.IsWindows(), "TMPDIR is not where Windows keeps temporary files");
        var first = Folder("first");
        var second = Folder("second");

        Assert.StartsWith(first + "/", await Prints("echo <(echo sub)", Env(("TMPDIR", first))));
        var pid = _host.Pid();
        Assert.StartsWith(second + "/", await Prints("echo <(echo sub)", Env(("TMPDIR", second))));
        Assert.StartsWith(second + "/", await Prints("mktemp", Env(("TMPDIR", second))));
        Assert.StartsWith("/tmp/", await Prints("echo <(echo sub)", Env(("TMPDIR", null))));
        Assert.StartsWith("/tmp/", await Prints("mktemp -u", Env(("TMPDIR", null))));
        Assert.Equal(pid, _host.Pid());
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData("here")]
    [InlineData("/")]
    public async Task ATmpdirThatCannotBeOne_IsPassedOverForTmp(string tmpdir)
    {
        NeedsShell();
        Skip.If(OperatingSystem.IsWindows(), "TMPDIR is not where Windows keeps temporary files");

        Assert.StartsWith("/tmp/", await Prints("echo <(echo sub)", Env(("TMPDIR", tmpdir)), cwd: _root));
        Assert.Equal([], Directory.GetFileSystemEntries(_root));
    }

    // Row 8: the launcher keeps the translation of a script file in its temporary folder. A name that is not a whole path
    // made that a new folder wherever the caller stood.
    [SkippableFact]
    public async Task AScriptFile_LeavesNothingInTheWorkingFolder()
    {
        NeedsShell();
        File.WriteAllText(Path.Combine(_root, "script.sh"), "echo ran\n");

        var (exit, stdout, stderr) = await _host.RunArgsAsync(["script.sh"],
            Env(("TMPDIR", "here"), ("TEMP", "here"), ("TMP", "here")), cwd: _root);

        Assert.True(exit == 0, stdout + stderr);
        Assert.Equal("ran\n", stdout.ReplaceLineEndings("\n"));
        Assert.Equal(["script.sh"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName));
    }

    // Linux and macOS: /tmp is /tmp, whatever TEMP, TMP and TMPDIR say.
    [SkippableFact]
    public async Task OffWindows_TmpIsTmp()
    {
        NeedsShell();
        Skip.If(OperatingSystem.IsWindows(), "Windows has no /tmp");
        var elsewhere = Folder("elsewhere");
        var real = Directory.CreateDirectory("/tmp/psb-real-" + Guid.NewGuid().ToString("N")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(real, "marker-here"), "real\n");
            var script = Roads.Replace("/tmp/marker", real + "/marker").Replace("d=/tmp;", $"d={real};").Replace("cd /tmp ", $"cd {real} ");
            Assert.Equal(RoadsPrint("real"), await Prints($"export TEMP={elsewhere}; {script}; echo out > {real}/out",
                Env(("TEMP", elsewhere), ("TMP", elsewhere), ("TMPDIR", elsewhere))));
            Assert.Equal("out\n", File.ReadAllText(Path.Combine(real, "out")));
        }
        finally { Directory.Delete(real, recursive: true); }
    }

    // A job is the same shell in a process of its own, a nested shell is started by this one: both keep its /tmp.
    [SkippableTheory]
    [InlineData("cat /tmp/marker-here & wait")]
    [InlineData("bash -c 'cat /tmp/marker-here'")]
    [InlineData("(cat /tmp/marker-here)")]
    [InlineData("echo $(cat /tmp/marker-here)")]
    [InlineData("f() { cat /tmp/marker-here; }; f")]
    [InlineData("eval 'cat /tmp/marker-here'")]
    public async Task WhatTheShellStarts_KeepsItsTmp(string road)
    {
        NeedsWindows();
        var mine = Folder("mine");

        Assert.Equal("mine", await Prints($"export TEMP='{Folder("other")}' TMP='C:\\'; {road}", Env(("TEMP", mine), ("TMP", mine))));
    }

    // The file of a `<` whose name comes from a variable.
    [SkippableTheory]
    [InlineData("f=/tmp/marker-here; cat < $f")]
    [InlineData("d=/tmp; while read -r l; do echo \"$l\"; done < $d/marker-here")]
    [InlineData("d=/tmp; x=$(< \"$d/marker-here\"); echo \"$x\"")]
    public async Task AnInputRedirectFromAVariable_ReadsTheCallersTmp(string script)
    {
        NeedsWindows();
        var mine = Folder("mine");

        Assert.Equal("mine", await Prints(script, Env(("TEMP", mine), ("TMP", mine))));
    }

    // Row 14 and 15: `~+` without PWD is text in bash. As an empty word it made `~+/x` the root's `/x`.
    [SkippableTheory]
    [InlineData("unset PWD; echo ~+/x", "~+/x")]
    [InlineData("unset PWD; v=~+/x; echo \"$v\"", "~+/x")]
    [InlineData("unset PWD; cat <<< ~+/x", "~+/x")]
    [InlineData("unset OLDPWD; v=~-/x; echo \"$v\"", "~-/x")]
    [InlineData("unset OLDPWD; echo ~-/x", "~-/x")]
    public async Task ATildeWithNothingBehindIt_StaysText(string script, string expected)
    {
        NeedsShell();
        Assert.Equal(expected, await Prints(script));
    }
}
