using System.Collections;
using System.Management.Automation;
using PsBash.Core;
using PsBash.Core.Transpiler;
using PsBash.Testing;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>A host's store for one session (<see cref="IShellVariables"/>): starts as a copy of the process environment.</summary>
internal sealed class HostVariables : IShellVariables
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _values = new(ShellExports.NameComparer);

    public HostVariables()
    {
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables()) _values[(string)e.Key] = (string?)e.Value ?? "";
    }

    public string? Get(string name) { lock (_gate) return _values.GetValueOrDefault(name); }
    public void Set(string name, string? value) { lock (_gate) { if (value is null) _values.Remove(name); else _values[name] = value; } }
    public IReadOnlyCollection<KeyValuePair<string, string>> Entries() { lock (_gate) return [.. _values]; }
}

/// <summary>Two sessions in one process, each with a store its host attached (<see cref="ShellVariablesSession"/>).</summary>
public sealed class HostedSessionsFixture : IDisposable
{
    public PowerShell A { get; } = Open();
    public PowerShell B { get; } = Open();

    internal static PowerShell Open()
    {
        var ps = PwshTestFixture.Create(ShellSecretsSession.UseShellEnvironmentDrive);
        ShellVariablesSession.Attach(ps.Runspace, new HostVariables());
        return ps;
    }

    internal static void Close(PowerShell ps)
    {
        ShellVariablesSession.Detach(ps.Runspace);
        ps.Runspace.Dispose();
        ps.Dispose();
    }

    public void Dispose() { Close(A); Close(B); }
}

/// <summary>
/// A host can hand ps-bash its own session variables. The table (<see cref="SessionCase"/>) must come out as bash's, which
/// runs each session as a process of its own, and nothing a session sets may be in the process environment.
/// Spec: environment-model.md section 15.
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public sealed class HostSessionVariablesTests : IClassFixture<HostedSessionsFixture>, IDisposable
{
    private readonly HostedSessionsFixture _sessions;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psbash-host-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SortedDictionary<string, string> _before = ProcessVariables();

    public HostSessionVariablesTests(HostedSessionsFixture sessions)
    {
        _sessions = sessions;
        // The fixture runs the psm1 as a script body, so it cannot name itself for the job runspaces to import.
        BashJobRunspaces.WarmAhead(Path.Combine(AppContext.BaseDirectory, "PsBash.psm1"));
        foreach (var (ps, who) in new[] { (sessions.A, "a"), (sessions.B, "b") })
        {
            var dir = Path.Combine(_root, who);
            Directory.CreateDirectory(Path.Combine(dir, "zsub"));
            File.WriteAllText(Path.Combine(dir, "zwho"), who + "\n");
            File.WriteAllText(Path.Combine(dir, "zsub", "zwho"), who + "-sub\n");
            Bash(ps, "cd '" + BashPath.ToShell(dir) + "'");
        }
    }

    public void Dispose()
    {
        foreach (var ps in new[] { _sessions.A, _sessions.B }) Bash(ps, "cd '" + BashPath.ToShell(Path.GetTempPath()) + "'");
        SharedPwshFixture.RestoreProcessWorkingDirectory(Path.GetTempPath());
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        Assert.Equal(_before, ProcessVariables());
    }

    private static SortedDictionary<string, string> ProcessVariables()
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        // PowerShell itself writes PSModulePath when a runspace opens (a job's); it is not a session's.
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            if ((string)e.Key != "PSModulePath") all[(string)e.Key] = (string?)e.Value ?? "";
        return all;
    }

    private static string Bash(PowerShell ps, string bash)
    {
        ps.Commands.Clear();
        ps.Streams.ClearStreams();
        var output = BoundedPipeline.Invoke(ps, BashTranspiler.Transpile(bash)!, bash);
        ps.Commands.Clear();
        return string.Concat(output.Select(o => (o?.Properties["BashText"]?.Value?.ToString() ?? o?.ToString() ?? "").TrimEnd('\n') + "\n"));
    }

    public static IEnumerable<object[]> Names() => SessionCase.Names();

    [Theory]
    [MemberData(nameof(Names))]
    public void TwoSessionsInOneProcess_PrintBashsAnswers(string name)
    {
        foreach (var step in SessionCase.Named(name).Steps)
            Assert.Equal((step.In, step.Run, step.Prints), (step.In, step.Run, Bash(step.In == "a" ? _sessions.A : _sessions.B, step.Run)));
    }

    /// <summary>A session's secrets are registered for its runspace, with a host's store as without one.</summary>
    [Fact]
    public void Secrets_StayReadable_AndOutOfTheStore()
    {
        var secrets = new ShellSecrets();
        secrets.Set("ZKEY", "made-up", granted: true);
        ShellSecrets.Register(_sessions.A.Runspace, secrets);
        try
        {
            Assert.Equal("made-up\nmade-up\n", Bash(_sessions.A, "echo $ZKEY; printenv ZKEY"));
            Assert.Equal("made-up\n", Bash(_sessions.A, "bash -c 'echo $ZKEY'"));
            Assert.Equal("made-up\n", Bash(_sessions.A, "{ echo $ZKEY; } & wait"));
            Assert.Equal("[]\n", Bash(_sessions.B, "echo \"[$ZKEY]\""));
            Assert.Equal("0\n", Bash(_sessions.A, "env | grep -c made-up"));       // a listing shows the mask
            Assert.Equal("next\n", Bash(_sessions.A, "read ZKEY <<< next; echo $ZKEY"));
        }
        finally { ShellSecrets.Unregister(_sessions.A.Runspace); }
        Assert.Equal("[unset]\n", Bash(_sessions.A, "echo \"[${ZKEY-unset}]\""));
    }

    /// <summary>A program ps-bash starts gets the session's variables: its new and changed ones, and not a removed one.</summary>
    [SkippableFact]
    public void AProgram_GetsTheSessionsVariables()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows: no /usr/bin/env");
        using var process = ProcessEnv.Set(("ZGONE", "process"), ("ZCHANGED", "process"));
        using var opened = new Closing(HostedSessionsFixture.Open());
        var output = Bash(opened.Session, "unset ZGONE; read ZCHANGED <<< mine; ZNEW=new; env ZARG=1 /usr/bin/env | grep '^Z' | sort");
        Assert.Equal("ZARG=1\nZCHANGED=mine\nZNEW=new\n", output);
    }

    /// <summary>PATH is the session's for what ps-bash looks up itself (nohup), TEMP for <c>/tmp</c> on Windows.</summary>
    [Fact]
    public void PathLookup_IsTheSessions()
    {
        using var opened = new Closing(HostedSessionsFixture.Open());
        Bash(opened.Session, "PATH=/zz-one");
        opened.Session.AddScript("[PsBash.Core.ExecutableLookup]::PathDirectories()");
        Assert.Equal(["/zz-one"], opened.Session.Invoke().Select(o => o.ToString()));
        opened.Session.Commands.Clear();
        Assert.DoesNotContain("/zz-one", ExecutableLookup.PathDirectories());
    }

    /// <summary>
    /// <c>which</c> searches the session's PATH, not the process's. REGRESSION: it took the session's PATH for the
    /// process's, left the search to Get-Command, and that searched the process PATH.
    /// </summary>
    [Theory]
    [InlineData("env PATH='{0}' which zwhichprobe")]
    [InlineData("PATH='{0}'; which zwhichprobe")]
    public void Which_SearchesTheSessionsPath(string bash)
    {
        var dir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "zwhichprobe");
        File.WriteAllText(file, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var opened = new Closing(HostedSessionsFixture.Open());
        Assert.Equal(BashPath.ToShell(file) + "\n", Bash(opened.Session, string.Format(bash, BashPath.ToShell(dir))));
    }

    /// <summary>The host's side of the contract: empty is a value, null unsets, and it reads what the session wrote.</summary>
    [Fact]
    public void TheHostSeesWhatTheSessionWrote_EmptyIncluded()
    {
        var calls = new List<(string, string?)>();
        var store = new HostVariables();
        using var opened = new Closing(PwshTestFixture.Create(ShellSecretsSession.UseShellEnvironmentDrive));
        ShellVariablesSession.Attach(opened.Session.Runspace, store.Get, (n, v) => { if (n == "ze") lock (calls) calls.Add((n, v)); store.Set(n, v); }, store.Entries);
        Assert.Equal("[]\n", Bash(opened.Session, "ze=x; read ze <<< ''; echo \"[${ze-unset}]\""));
        Assert.Equal("", store.Get("ze"));
        store.Set("ze", "host");
        Assert.Equal("host\n", Bash(opened.Session, "echo $ze; unset ze"));
        Assert.Null(store.Get("ze"));
        Assert.Contains(("ze", ""), calls);
        Assert.Equal(("ze", null), calls[^1]);
    }

    [Fact]
    public void AfterDetach_NothingIsLeft()
    {
        int before = ScalarOverlay.AttachedCount;
        var ps = HostedSessionsFixture.Open();
        ShellVariablesSession.Attach(ps.Runspace, new HostVariables());     // replaces the first: still one session
        Assert.Equal(before + 1, ScalarOverlay.AttachedCount);
        HostedSessionsFixture.Close(ps);
        Assert.Equal(before, ScalarOverlay.AttachedCount);
    }

    private sealed class Closing(PowerShell ps) : IDisposable
    {
        public PowerShell Session => ps;
        public void Dispose() => HostedSessionsFixture.Close(ps);
    }
}
