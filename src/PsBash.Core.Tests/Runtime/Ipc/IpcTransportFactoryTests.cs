using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;
using PsBash.Testing;
using Xunit;

namespace PsBash.Core.Tests.Runtime.Ipc;

/// <summary>
/// Coverage for endpoint override resolution: CLI flag, PSBASH_IPC_ENDPOINT
/// env var, malformed/empty input, unknown scheme, and precedence between the
/// three layers. Mutates the real env var, so it runs alone
/// (<see cref="ProcessEnvironmentCollection"/>) and restores the prior values.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public class IpcTransportFactoryTests : IDisposable
{
    private readonly ProcessEnv _env;

    public IpcTransportFactoryTests()
    {
        _env = ProcessEnv.Set((IpcTransportFactory.EndpointEnvVar, null), (IpcTransportFactory.SessionEnvVar, null));
        // Pin the automatic session token off by default so the canonical-fallback
        // tests are deterministic regardless of the test runner's real parent
        // ancestry; per-session tests set this seam (or PSBASH_SESSION) explicitly.
        IpcTransportFactory.SessionAnchorOverride = () => null;
        IpcTransportFactory.EnclosingHostOverride = () => null;
    }

    public void Dispose()
    {
        _env.Dispose();
        IpcTransportFactory.SessionAnchorOverride = null;
        IpcTransportFactory.EnclosingHostOverride = null;
    }

    [Fact]
    public void ResolveEndpoint_EnclosedByAnUnregisteredHost_FallsBackToTheSessionAnchor()
    {
        // A host with no sidecar here (an interactive terminal's host) keeps the anchored session.
        IpcTransportFactory.EnclosingHostOverride = () => Anchor(int.MaxValue - 7, 1);
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(12345, 987654321);
        IpcTransportFactory.ResolveEndpoint(null, out var anchor, out var enclosing);
        Assert.Equal(Anchor(12345, 987654321), anchor);
        Assert.Null(enclosing);  // not inside a registered host: busy slots keep the contended back-off
    }

    [Fact]
    public void ResolveEndpoint_ExplicitEndpoint_ReportsNoEnclosingHost()
    {
        IpcTransportFactory.EnclosingHostOverride = () => Anchor(12345, 1);
        IpcTransportFactory.ResolveEndpoint("unix:/custom.sock", out _, out var enclosing);
        Assert.Null(enclosing);
    }

    private static ProcessIdentity Anchor(int pid, long startTicks)
        => new(pid, startTicks);

    private void SetEnv(string? value) => _env.Change(IpcTransportFactory.EndpointEnvVar, value);

    private void SetSession(string? value) => _env.Change(IpcTransportFactory.SessionEnvVar, value);

    [Fact]
    public void ResolveSlotEndpoint_Slot0IsTheBase_HigherSlotsAreDistinctSiblings()
    {
        var (s0, e0) = IpcTransportFactory.ResolveSlotEndpoint("unix", "/tmp/psb-slot-x.sock", 0);
        var (s1, e1) = IpcTransportFactory.ResolveSlotEndpoint("unix", "/tmp/psb-slot-x.sock", 1);
        var (_, e2) = IpcTransportFactory.ResolveSlotEndpoint("unix", "/tmp/psb-slot-x.sock", 2);
        Assert.Equal("unix", s0);
        Assert.Equal("unix", s1);
        Assert.Equal("/tmp/psb-slot-x.sock", e0);
        Assert.Equal("/tmp/psb-slot-x.sock-x1", e1);
        Assert.Equal("/tmp/psb-slot-x.sock-x2", e2);
    }

    [Theory]
    [InlineData("/tmp/psb-slot-x.sock", false)]
    [InlineData("/tmp/psb-slot-x.sock-x1", true)]
    [InlineData("/tmp/psb-slot-x.sock-x6", true)]
    [InlineData(@"C:\t\ps-bash\host-andyb-s21576-639301987569778510.sock", false)]
    [InlineData(@"C:\t\ps-bash\psbash-slot-0123456789ABCDEF-x3", true)]
    [InlineData("/tmp/a.sock-x", false)]
    [InlineData("/tmp/a.sock-x123", false)]
    [InlineData("/tmp/a.sock-y1", false)]
    public void IsSlotEndpoint_MatchesOnlyResolveSlotEndpointNames(string endpoint, bool expected)
        => Assert.Equal(expected, IpcTransportFactory.IsSlotEndpoint(endpoint));

    [Fact]
    public void IsSlotEndpoint_EveryResolvedSlotParsesBack()
    {
        var longBase = "/tmp/" + new string('a', 400) + ".sock";
        for (int slot = 1; slot <= IpcTransportFactory.MaxExecSlots; slot++)
        {
            Assert.True(IpcTransportFactory.IsSlotEndpoint(IpcTransportFactory.ResolveSlotEndpoint("unix", "/tmp/b.sock", slot).Endpoint));
            Assert.True(IpcTransportFactory.IsSlotEndpoint(IpcTransportFactory.ResolveSlotEndpoint("unix", longBase, slot).Endpoint));
        }
    }

    [Fact]
    public void ResolveSlotEndpoint_OverlongBase_FallsBackToShortHashedName()
    {
        var longBase = "/tmp/" + new string('a', 400) + ".sock";
        var (_, e1) = IpcTransportFactory.ResolveSlotEndpoint("unix", longBase, 1);
        var (_, e2) = IpcTransportFactory.ResolveSlotEndpoint("unix", longBase, 2);
        Assert.True(e1.Length <= IpcTransportFactory.UnixSocketPathBudget());
        Assert.NotEqual(e1, e2);
        Assert.EndsWith("-x1", e1);
    }
    [Fact]
    public void ResolveEndpoint_CliOverrideUnix_ReturnsParsedPair()
    {
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint("unix:/tmp/test.sock");
        Assert.Equal("unix", scheme);
        Assert.Equal("/tmp/test.sock", endpoint);
    }

    [Fact]
    public void ResolveEndpoint_CliOverridePipe_IsRejectedWithRemovalHint()
    {
        var ex = Assert.Throws<InvalidEndpointException>(() => IpcTransportFactory.ResolveEndpoint("pipe:psbash-test-xyz"));
        Assert.Contains("named-pipe transport was removed", ex.Message);
        Assert.Contains("unix:", ex.Message);
    }

    [Fact]
    public void ResolveEndpoint_EnvVarUnix_UsedWhenCliAbsent()
    {
        SetEnv("unix:/var/run/psbash.sock");
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint();
        Assert.Equal("unix", scheme);
        Assert.Equal("/var/run/psbash.sock", endpoint);
    }

    [Fact]
    public void ResolveEndpoint_CliBeatsEnvVar()
    {
        SetEnv("unix:/env/path.sock");
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint("unix:/cli/path.sock");
        Assert.Equal("unix", scheme);
        Assert.Equal("/cli/path.sock", endpoint);
    }

    [Fact]
    public void ResolveEndpoint_NoOverride_FallsBackToCanonical()
    {
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint();
        Assert.Equal("unix", scheme);
        Assert.False(string.IsNullOrEmpty(endpoint));
    }

    [Fact]
    public void ResolveEndpoint_NoSessionToken_OmitsSessionSuffix()
    {
        // Seam returns null and PSBASH_SESSION unset → historical per-user endpoint,
        // no "-s" session segment.
        var (_, endpoint) = IpcTransportFactory.ResolveEndpoint();
        Assert.DoesNotContain("-s", System.IO.Path.GetFileName(endpoint));
    }

    [Fact]
    public void ResolveEndpoint_ExplicitSession_FoldedIntoEndpoint()
    {
        SetSession("agent42");
        var (_, endpoint) = IpcTransportFactory.ResolveEndpoint();
        Assert.Contains("-sagent42", endpoint);
    }

    [Fact]
    public void ResolveEndpoint_DistinctSessions_ProduceDistinctEndpoints()
    {
        SetSession("alpha");
        var (_, a) = IpcTransportFactory.ResolveEndpoint();
        SetSession("beta");
        var (_, b) = IpcTransportFactory.ResolveEndpoint();
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void ResolveEndpoint_SameSession_ProducesSameEndpoint()
    {
        SetSession("shared");
        var (_, a) = IpcTransportFactory.ResolveEndpoint();
        var (_, b) = IpcTransportFactory.ResolveEndpoint();
        Assert.Equal(a, b);
    }

    [Fact]
    public void ResolveEndpoint_ExplicitSessionBeatsAutomaticToken()
    {
        // Even when the automatic (ancestor-identity) token is available, an
        // explicit PSBASH_SESSION takes precedence.
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(9999, 111);
        SetSession("explicit");
        var (_, endpoint) = IpcTransportFactory.ResolveEndpoint();
        Assert.Contains("-sexplicit", endpoint);
        Assert.DoesNotContain("9999", endpoint);
    }

    [Fact]
    public void ResolveEndpoint_AutomaticToken_IncludesAnchorStartTime()
    {
        // R07: the automatic token is "<pid>-<startTicks>", so a recycled PID is a
        // distinct key and a stable ancestor reuses one warm daemon.
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(12345, 987654321);
        // The machine's own temp root may be long (macOS, a tman job), where the start time is shortened.
        var shortRoot = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", "psbt");
        PsBashRuntimeDirectory.TempPathOverride = () => shortRoot;
        string endpoint;
        try { endpoint = IpcTransportFactory.ResolveEndpoint().Endpoint; }
        finally { PsBashRuntimeDirectory.TempPathOverride = null; }
        Assert.Contains("-s12345-987654321", endpoint);
    }

    [Fact]
    public void ResolveEndpoint_SameAnchorIdentity_ProducesSameEndpoint()
    {
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(12345, 987);
        var (_, a) = IpcTransportFactory.ResolveEndpoint();
        var (_, b) = IpcTransportFactory.ResolveEndpoint();
        Assert.Equal(a, b);
    }

    [Fact]
    public void ResolveEndpoint_RecycledPidWithNewStartTime_ProducesDistinctEndpoint()
    {
        // R07: the same PID with a different start time is a different session —
        // PID reuse can never attach an unrelated invocation to a stale daemon.
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(12345, 1000);
        var (_, a) = IpcTransportFactory.ResolveEndpoint();
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(12345, 2000);
        var (_, b) = IpcTransportFactory.ResolveEndpoint();
        Assert.NotEqual(a, b);
    }

    // GH #7: the anchor that keys the endpoint is reported so the launcher can hand it to the
    // daemon it spawns; the daemon exits once that process is gone. Only the automatic
    // token has an owning process — every other endpoint source reports none.
    [Fact]
    public void ResolveEndpoint_AutomaticToken_ReportsTheAnchorItUsed()
    {
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(12345, 987654321);
        IpcTransportFactory.ResolveEndpoint(null, out var anchor);
        Assert.Equal(Anchor(12345, 987654321), anchor);
    }

    [Fact]
    public void ResolveEndpoint_ExplicitSession_ReportsNoAnchor()
    {
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(9999, 111);
        SetSession("explicit");
        IpcTransportFactory.ResolveEndpoint(null, out var anchor);
        Assert.Null(anchor);
    }

    [Fact]
    public void ResolveEndpoint_EndpointOverride_ReportsNoAnchor()
    {
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(9999, 111);
        IpcTransportFactory.ResolveEndpoint("unix:/custom.sock", out var fromCli);
        Assert.Null(fromCli);
        SetEnv("unix:/custom.sock");
        IpcTransportFactory.ResolveEndpoint(null, out var fromEnv);
        Assert.Null(fromEnv);
    }

    [Fact]
    public void ResolveEndpoint_NoAnchorAvailable_ReportsNoAnchor()
    {
        IpcTransportFactory.ResolveEndpoint(null, out var anchor);
        Assert.Null(anchor);
    }

    [Fact]
    public void ResolveEndpoint_EndpointOverrideBeatsSession()
    {
        SetSession("ignored");
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint("unix:/custom.sock");
        Assert.Equal("unix", scheme);
        Assert.Equal("/custom.sock", endpoint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveEndpoint_EmptyOrWhitespaceCli_TreatedAsAbsent(string spec)
    {
        var (scheme, _) = IpcTransportFactory.ResolveEndpoint(spec);
        Assert.Equal("unix", scheme);
    }

    [Theory]
    [InlineData("nocolon")]
    [InlineData(":nopath")]
    [InlineData("unix:")]
    public void ResolveEndpoint_MalformedCli_Throws(string spec)
    {
        var ex = Assert.Throws<InvalidEndpointException>(() => IpcTransportFactory.ResolveEndpoint(spec));
        Assert.Contains("--ipc-endpoint", ex.Message);
        Assert.Contains(spec, ex.Message);
    }

    [Fact]
    public void ResolveEndpoint_UnknownScheme_Throws()
    {
        var ex = Assert.Throws<InvalidEndpointException>(
            () => IpcTransportFactory.ResolveEndpoint("tcp:127.0.0.1:9000"));
        Assert.Contains("tcp", ex.Message);
        Assert.Contains("Expected unix", ex.Message);
    }

    [Fact]
    public void ResolveEndpoint_EnvSocketPathPastSunPath_ThrowsNamingTheInput()
    {
        // REGRESSION: a too-long override reached UnixDomainSocketEndPoint and crashed the launcher.
        var fits = "/" + new string('a', IpcTransportFactory.UnixSocketPathBudget() - 1);
        Assert.Equal(fits, IpcTransportFactory.ResolveEndpoint("unix:" + fits).Endpoint);

        SetEnv("unix:" + fits + "b");
        var ex = Assert.Throws<InvalidEndpointException>(() => IpcTransportFactory.ResolveEndpoint());
        Assert.Contains(IpcTransportFactory.EndpointEnvVar, ex.Message);
        Assert.Contains($"AF_UNIX allows {IpcTransportFactory.UnixSocketPathBudget()}", ex.Message);
    }

    [Fact]
    public void ResolveEndpoint_MalformedEnvVar_ThrowsWithEnvVarName()
    {
        SetEnv("garbage-no-colon");
        var ex = Assert.Throws<InvalidEndpointException>(() => IpcTransportFactory.ResolveEndpoint());
        Assert.Contains(IpcTransportFactory.EndpointEnvVar, ex.Message);
    }

    [Fact]
    public void ResolveEndpoint_EndpointWithEmbeddedColons_PreservedAfterFirstColon()
    {
        // Endpoint may contain colons (Windows absolute paths). Split is on
        // the FIRST colon only — everything after is the endpoint verbatim.
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint(@"unix:C:\Users\x\sock");
        Assert.Equal("unix", scheme);
        Assert.Equal(@"C:\Users\x\sock", endpoint);
    }

    // Longest path allowed by AF_UNIX sun_path on this platform (107 on Linux/Windows, 103 on macOS).
    private static int SunPathBudget => IpcTransportFactory.UnixSocketPathBudget();

    /// <summary>
    /// A temp root sized so the per-invocation socket path leaves exactly 23 hex chars of room under the
    /// budget: enough (>= 12) to stay valid, too little for the 32-char guid, so the shortening is
    /// exercised. Independent of the machine's real temp dir, which is long on macOS and Windows runners.
    /// </summary>
    private static string LongTempRoot()
    {
        var seed = System.IO.Path.DirectorySeparatorChar == '\\' ? @"C:\t" : "/t";
        var saved = PsBashRuntimeDirectory.TempPathOverride;
        PsBashRuntimeDirectory.TempPathOverride = () => seed;
        int overhead;
        try { overhead = PsBashRuntimeDirectory.GetPath().Length - seed.Length; }
        finally { PsBashRuntimeDirectory.TempPathOverride = saved; }

        // prefix = <dir>\host-pi-<pid>-   then   <23 hex> + ".sock" (longer roots move the sockets, SocketDirectory)
        const int fixedTail = 8 + 6 + 1 /* "host-pi-", pid, '-' */ + 1 /* separator */ + 23 + 5 /* ".sock" */;
        int rootLength = SunPathBudget - overhead - fixedTail;

        // The root is a real directory the factory will create, so it must be writable: the machine's temp
        // dir when that is short enough (Linux, Windows), else /tmp (macOS's per-user temp is already long).
        var sep = System.IO.Path.DirectorySeparatorChar;
        var baseDir = System.IO.Path.GetTempPath().TrimEnd(sep);
        if (baseDir.Length + 2 > rootLength && sep == '/') baseDir = "/tmp";
        return baseDir + sep + new string('x', Math.Max(1, rootLength - baseDir.Length - 1));
    }

    // REGRESSION: under a long runtime directory (macOS's default $TMPDIR) a slot's name was hashed and did not map back
    // to its base, so a launcher nested in a slot's command chained new hosts from the slot instead of joining the session.
    [Fact]
    public void ResolveEndpoint_LongTempRoot_EverySlotMapsBackToTheSession()
    {
        PsBashRuntimeDirectory.TempPathOverride = LongTempRoot;
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(291088, 639012345678901234);
        try
        {
            var endpoint = IpcTransportFactory.ResolveEndpoint().Endpoint;
            Assert.True(IpcTransportFactory.RuntimeDirectoryIsLong());
            Assert.Matches(@"-s291088-\d{1,10}\.sock$", endpoint);
            for (int slot = 1; slot <= IpcTransportFactory.OverflowSlot(ExecOverflowTicket.Ceiling - 1); slot++)
                Assert.Equal(endpoint, IpcTransportFactory.BaseOfSlotEndpoint(
                    IpcTransportFactory.ResolveSlotEndpoint("unix", endpoint, slot).Endpoint));

            IpcTransportFactory.SessionAnchorOverride = () => Anchor(291088, 639012345678901234 + TimeSpan.TicksPerSecond);
            Assert.NotEqual(endpoint, IpcTransportFactory.ResolveEndpoint().Endpoint);   // a recycled pid is another session

            SetSession("mine");
            Assert.EndsWith("-smine.sock", IpcTransportFactory.ResolveEndpoint().Endpoint);   // a chosen name stays readable
        }
        finally { ResetSeams(); }
    }

    [Fact]
    public void StartupWarnings_LongTempRoot_WarnsOncePerHome_AndCanBeHidden()
    {
        var home = Directory.CreateTempSubdirectory("psb-warn-").FullName;
        using var env = ProcessEnv.Set(("PSBASH_HOME", home), (PsBash.Core.SystemWarnings.DisableVariable, null));
        PsBashRuntimeDirectory.TempPathOverride = LongTempRoot;
        try
        {
            var first = new StringWriter();
            StartupWarnings.ShowOnce(first);
            Assert.StartsWith("ps-bash: warning: the runtime directory '", first.ToString());
            Assert.Contains("PSBASH_NO_WARN=long-temp-path", first.ToString());

            var second = new StringWriter();
            StartupWarnings.ShowOnce(second);
            Assert.Equal("", second.ToString());
            Assert.Single(StartupWarnings.Active());   // `host status` still lists it

            env.Change(PsBash.Core.SystemWarnings.DisableVariable, "long-temp-path");
            Assert.Empty(StartupWarnings.Active());
        }
        finally
        {
            ResetSeams();
            Directory.Delete(home, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("0", true)]
    [InlineData("symlink-privilege", true)]
    [InlineData("1", false)]
    [InlineData("ALL", false)]
    [InlineData("long-temp-path", false)]
    [InlineData("symlink-privilege, long-temp-path", false)]
    public void SystemWarnings_NoWarnSetting_HidesAllOrTheListedIds(string? setting, bool shown)
        => Assert.Equal(shown, PsBash.Core.SystemWarnings.IsEnabled(PsBash.Core.SystemWarnings.LongTempPath, setting));

    [Fact]
    public void ResolvePerInvocationEndpoint_SixDigitPidAndLongTempRoot_FitsSunPathBudget()
    {
        // Reproduces the failed Differential gate: a 6-digit launcher pid under
        // the canonical long temp root produced a 108-char socket path and the
        // host died in UnixDomainSocketEndPoint construction.
        IpcTransportFactory.ProcessIdOverride = () => 291088;
        PsBashRuntimeDirectory.TempPathOverride = LongTempRoot;
        try
        {
            var (scheme, endpoint) = IpcTransportFactory.ResolvePerInvocationEndpoint();

            // The random suffix is shortened to fit; the launcher pid is kept.
            Assert.Equal("unix", scheme);
            Assert.True(
                endpoint.Length <= SunPathBudget,
                $"endpoint is {endpoint.Length} chars, exceeds the {SunPathBudget}-char sun_path budget: {endpoint}");
            Assert.Contains("291088", endpoint);
        }
        finally
        {
            ResetSeams();
        }
    }

    [Fact]
    public void ResolvePerInvocationEndpoint_SamePid_TwoCalls_AreDistinct()
    {
        // Shortening the random suffix must not lose the per-invocation
        // uniqueness that lets two concurrent launchers of the same pid
        // (e.g. a forked -c fan-out) each bind their own private socket.
        IpcTransportFactory.ProcessIdOverride = () => 291088;
        PsBashRuntimeDirectory.TempPathOverride = LongTempRoot;
        try
        {
            var (s1, e1) = IpcTransportFactory.ResolvePerInvocationEndpoint();
            var (s2, e2) = IpcTransportFactory.ResolvePerInvocationEndpoint();

            Assert.Equal(s1, s2);
            Assert.NotEqual(e1, e2);
            Assert.Contains("291088", e1);
            Assert.Contains("291088", e2);
            Assert.True(e1.Length <= SunPathBudget, $"e1 is {e1.Length} chars: {e1}");
            Assert.True(e2.Length <= SunPathBudget, $"e2 is {e2.Length} chars: {e2}");
        }
        finally
        {
            ResetSeams();
        }
    }

    // REGRESSION: a temp directory this long made every ps-bash command fail ("cannot place its control socket").
    [Fact]
    public void ResolveEndpoint_OverlongRuntimeDirectory_UsesTheShortPerUserDirectory()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), new string('x', 120));
        PsBashRuntimeDirectory.TempPathOverride = () => root;
        IpcTransportFactory.SessionAnchorOverride = () => Anchor(12345, 1);
        try
        {
            var endpoint = IpcTransportFactory.ResolveEndpoint().Endpoint;
            Assert.True(IpcTransportFactory.SocketsAreMoved());
            Assert.Equal(IpcTransportFactory.SocketDirectory(), System.IO.Path.GetDirectoryName(endpoint));
            Assert.True(endpoint.Length + 4 <= SunPathBudget, endpoint);
            Assert.True(IpcTransportFactory.ResolvePerInvocationEndpoint().Endpoint.Length <= SunPathBudget);
            Assert.StartsWith(root, PsBashRuntimeDirectory.GetPath());   // modules and scratch files stay
            Assert.Equal(endpoint, IpcTransportFactory.ResolveEndpoint().Endpoint);

            root += "y";   // another temp setting: its launchers must not join this one's host
            Assert.NotEqual(endpoint, IpcTransportFactory.ResolveEndpoint().Endpoint);
        }
        finally
        {
            ResetSeams();
        }
    }

    private static void ResetSeams()
    {
        IpcTransportFactory.ProcessIdOverride = null;
        PsBashRuntimeDirectory.TempPathOverride = null;
        IpcTransportFactory.SessionAnchorOverride = () => null;
    }
}
