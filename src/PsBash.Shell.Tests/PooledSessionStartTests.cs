using System.Diagnostics;
using System.Text;
using PsBash.Testing;
using Xunit;

namespace PsBash.Shell.Tests;

/// <summary>
/// A nested shell (<c>sh -c</c>, <c>bash -c</c>) and a background job run in sessions the host keeps and reuses. Each starts
/// as a fresh child of the shell that starts it, whoever used the session before, one after the other or at the same time.
/// Oracle: bash 5.2 and 5.3 print each caller's own values in every line (a child process has its parent's exported
/// environment and nothing else). The cases only print.
/// </summary>
public class PooledSessionStartTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);

    /// <summary>What each kind of child sees; one line per child: name, HOME, ~, a variable, then what others could leave.</summary>
    private const string Look =
        "N='printf \"%s home=%s tilde=%s mark=%s left=%s ro=%s arr=%s func=%s glob=%s null=%s args=%s\\n\" "
        + "\"$W\" \"$HOME\" ~ \"${MARK-unset}\" \"${LEFT-unset}\" \"${RO-unset}\" \"${arr[*]-unset}\" \"$(type -t g)\" "
        + "\"$(set -o | grep -c \"^noglob.*on\")\" \"$(shopt nullglob | grep -c on)\" \"$#\"'; export N; "
        + "W=own; eval \"$N\"; W=sh sh -c \"$N\"; W=bash bash -c \"$N\"; W=deep bash -c 'sh -c \"$N\"'; "
        + "(W=sub; eval \"$N\"); { W=job; eval \"$N\"; } & wait; echo \"$(W=cmdsub bash -c \"$N\")\"";

    /// <summary>Children that change everything they can, HOME included, and end.</summary>
    private const string Leave =
        "bash -c 'HOME=/assigned; export LEFT=nested; readonly RO=1; arr=(1 2); g() { :; }; set -f; shopt -s nullglob; set -- q r; cd /; false'; "
        + "{ HOME=/job; export LEFT=job; arr=(9); shopt -s nullglob; cd /; } & wait; (HOME=/sub; export LEFT=sub; set -f); ";

    [SkippableFact]
    public async Task OneAfterTheOther_EachCallerSeesOnlyItsOwn()
    {
        var endpoint = Start(out var temp);
        try
        {
            await Check(endpoint, temp, "one", "aaa", "");
            await Check(endpoint, temp, "two", null, Leave);
            await Check(endpoint, temp, "two", null, "");
            await Check(endpoint, temp, "one", "bbb", Leave);
            await Check(endpoint, temp, "two", null, "");
        }
        finally { Stop(endpoint, temp); }
    }

    [SkippableFact]
    public async Task AtTheSameTime_EachCallerSeesOnlyItsOwn()
    {
        var endpoint = Start(out var temp);
        try
        {
            await Check(endpoint, temp, "one", "first", ""); // the host is up
            for (int round = 0; round < 3; round++)
                await Task.WhenAll(Enumerable.Range(0, 3).Select(i =>
                    Check(endpoint, temp, "home" + i, i == 0 ? null : $"mark{round}{i}", (i + round) % 2 == 0 ? Leave : "")));
        }
        finally { Stop(endpoint, temp); }
    }

    /// <summary>A subshell and a command substitution that set HOME change nothing for the shell that runs them.</summary>
    [SkippableFact]
    public async Task HomeSetInASubshell_EndsWithTheSubshell()
    {
        const string script = "HOME=/a; (HOME=/sub; echo in ~); echo after ~; x=$(HOME=/cs; echo ~); echo $x ~; (HOME=/p; (HOME=/q); echo inner ~); "
            + "echo a | (HOME=/pipe; cat); echo end ~ $HOME";
        var endpoint = Start(out var temp);
        try
        {
            Assert.Equal("in /sub\nafter /a\n/cs /a\ninner /p\na\nend /a /a", await Run(endpoint, temp, null, script));
        }
        finally { Stop(endpoint, temp); }
    }

    /// <summary>What <c>read</c> and <c>printf -v</c> set in a nested shell or a job stays there, an exported name included.</summary>
    [SkippableFact]
    public async Task ReadAndPrintfV_InAChild_StayInTheChild()
    {
        const string script =
            "export v=mine; w=own; bash -c 'read v w <<< \"a b\"; printf -v v new; printf -v x new; export v; echo in $v $w $x'; "
            + "{ read v w <<< 'c d'; printf -v v job; } & wait; echo out $v $w ${x-unset}; sh -c 'echo child $v ${x-unset}'";
        var endpoint = Start(out var temp);
        try
        {
            for (int call = 0; call < 2; call++)
                Assert.Equal("in new b new\nout mine own unset\nchild mine unset", await Run(endpoint, temp, null, script));
        }
        finally { Stop(endpoint, temp); }
    }

    /// <summary>
    /// A caller without HOME, and a shell that unset it: <c>~</c> is the account's own folder in every child (bash: the user
    /// database), never what a caller before it had or set.
    /// </summary>
    [SkippableFact]
    public async Task WithoutHome_TildeIsTheAccountsFolder()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows: $HOME is the user profile, not the variable HOME");
        var endpoint = Start(out var temp);
        try
        {
            var account = PsBash.Core.Platform.AccountNames.CurrentHomeFolder();
            Assert.NotNull(account);
            const string children = "echo own ~; sh -c 'echo sh ~'; bash -c \"sh -c 'echo deep ~'\"; { echo job ~; } & wait";
            var expected = $"own {account}\nsh {account}\ndeep {account}\njob {account}";
            await Check(endpoint, temp, "one", "aaa", Leave);
            Assert.Equal(expected, await Run(endpoint, null, null, children));
            await Check(endpoint, temp, "one", "aaa", Leave);
            Assert.Equal(expected[(expected.IndexOf('\n') + 1)..^($"\njob {account}".Length)],
                await Run(endpoint, Path.Combine(temp, "one"), null, "unset HOME; sh -c 'echo sh ~'; bash -c \"sh -c 'echo deep ~'\""));
        }
        finally { Stop(endpoint, temp); }
    }

    private static async Task Check(string endpoint, string temp, string home, string? mark, string before)
    {
        var folder = Path.Combine(temp, home);
        Directory.CreateDirectory(folder);
        var h = folder.Replace('\\', '/');
        var expected = new[] { "own", "sh", "bash", "deep", "sub", "job", "cmdsub" }.Select(w =>
            $"{w} home={h} tilde={h} mark={mark ?? "unset"} left=unset ro=unset arr=unset func= glob=0 null=0 args=0");
        Assert.Equal(string.Join("\n", expected), await Run(endpoint, folder, mark, before + Look));
    }

    /// <summary>One call to the host; its output, errors included. No <paramref name="folder"/>: no HOME.</summary>
    private static async Task<string> Run(string endpoint, string? folder, string? mark, string script)
    {
        // Windows: $HOME is the user profile there (SdkWorker).
        var env = new Dictionary<string, string?>
        {
            [OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME"] = folder, ["MARK"] = mark, ["LEFT"] = null,
        };
        var psi = PsBashTestProcess.Create(["-c", script], env: env, ipcEndpoint: endpoint);
        psi.RedirectStandardOutput = true; psi.StandardOutputEncoding ??= Encoding.UTF8;
        psi.RedirectStandardError = true; psi.StandardErrorEncoding ??= Encoding.UTF8;
        psi.RedirectStandardInput = true;
        psi.UseShellExecute = false;
        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(Limit);
        return (await stdout).Replace("\r\n", "\n").Trim() + (await stderr).Trim();
    }

    private static string Start(out string temp)
    {
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        temp = Directory.CreateTempSubdirectory("psb-pool-").FullName;
        return PsBashTestProcess.CreateEndpoint();
    }

    private static void Stop(string endpoint, string temp)
    {
        var colon = endpoint.IndexOf(':');
        try
        {
            if (PsBash.Core.Runtime.Ipc.HostMetadata.TryRead(endpoint[..colon], endpoint[(colon + 1)..])?.Pid is int pid and > 0)
            {
                using var host = Process.GetProcessById(pid);
                host.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* already gone */ }
        try { Directory.Delete(temp, recursive: true); } catch (IOException) { /* best effort */ }
    }
}
