using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Runtime.Ipc;

/// <summary>
/// A host is kept per user and per rights (docs/specs/host-lifecycle-contract.md). Two real processes with different
/// rights are in PsBash.Shell.Tests, HostPerRightsTests; here one process stands in for the other side.
/// </summary>
public sealed class ProcessRightsTests : IDisposable
{
    public void Dispose()
    {
        ProcessRights.AdministratorOverride = null;
        PsBashRuntimeDirectory.TempPathOverride = null;
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, null, false)]    // not proven: refused
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, null, true)]
    public void AHost_WithAdministratorRights_ServesOnlyProvenAdministrators(bool self, bool? peer, bool served)
        => Assert.Equal(served, ProcessRights.HostMayServe(self, peer));

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, null, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, null, true)]
    public void ALauncher_UsesOnlyAHostWithItsOwnRights(bool self, bool? peer, bool used)
        => Assert.Equal(used, ProcessRights.LauncherMayUse(self, peer));

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, null, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, null, false)]     // an administrator's host that this launcher may not ask about
    public void ALauncher_ReplacesOnlyAHostProvenToHaveItsRights(bool self, bool? host, bool replaced)
        => Assert.Equal(replaced, ProcessRights.MayReplace(self, host));

    // What keeps a sidecar whose pid went to another program from being taken for a live host.
    [Fact]
    public void AProcessThatIsNoHost_IsNotALiveHost() => Assert.False(StaleArtifactReaper.IsHostAlive(Environment.ProcessId));

    // Whatever the two sides know of each other, no pair with different rights ends in a served command.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoPairWithDifferentRights_IsEverServed(bool host)
    {
        foreach (bool? hostSees in new bool?[] { !host, null })
            foreach (bool? launcherSees in new bool?[] { host, null })
                Assert.False(ProcessRights.HostMayServe(host, hostSees) && ProcessRights.LauncherMayUse(!host, launcherSees));
    }

    [SkippableFact]
    public void TheEndpoint_DiffersPerRights_AndEachSideIsListedForBoth()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");
        var root = Path.Combine(Path.GetTempPath(), "r-" + Guid.NewGuid().ToString("N")[..8]);
        PsBashRuntimeDirectory.TempPathOverride = () => root;
        try
        {
            string DirectoryFor(bool administrator)
            {
                ProcessRights.AdministratorOverride = () => administrator;
                return IpcTransportFactory.SocketDirectory();
            }
            var admin = DirectoryFor(true);
            var normal = DirectoryFor(false);
            Assert.NotEqual(admin, normal);

            Directory.CreateDirectory(admin);
            var endpoint = Path.Combine(admin, "host-x.sock");
            Assert.True(new HostMetadata(1, "x", 1, "b", "unix", endpoint, DateTimeOffset.UtcNow, "o").Write("unix", endpoint));
            // Self is normal now: an administrator's host is known to `host list` and `host gc`, and never joined.
            Assert.Contains(IpcTransportFactory.AllHostSidecars(), h => h.Endpoint == endpoint);
            Assert.DoesNotContain(IpcTransportFactory.ReachableHostSidecars(), h => h.Endpoint == endpoint);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    // A host of 0.15.15 or older may have administrator rights and checks nobody: this version must not look for it.
    [SkippableFact]
    public void OnWindows_TheSocketName_IsNotThatOfAnOlderVersion()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");
        Assert.DoesNotMatch("^host-", Path.GetFileName(IpcTransportFactory.ResolveEndpoint().Endpoint));
    }

    // The process at the other end is this test process: its real rights against the ones it claims to have.
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConnection_IsJudgedByTheOtherProcesssToken(bool claimOtherRights)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");
        bool real = ProcessRights.OfProcess(Environment.ProcessId) ?? throw new InvalidOperationException("own token unreadable");
        Assert.Equal(real, ProcessRights.Administrator);
        var path = Path.Combine(Path.GetTempPath(), $"r-{Guid.NewGuid().ToString("N")[..8]}.sock");
        await using var host = new UnixSocketTransport(path);
        await host.ListenAsync();
        ProcessRights.AdministratorOverride = () => claimOtherRights ? !real : real;
        await using var launcher = new UnixSocketTransport(path);
        if (claimOtherRights)
        {
            var refused = await Assert.ThrowsAsync<HostUnavailableException>(() => launcher.ConnectAsync());
            Assert.Contains("administrator rights", refused.Message);
            return;
        }
        var accepted = host.AcceptAsync();
        await using var mine = await launcher.ConnectAsync();
        await using var theirs = await accepted.WaitAsync(PsBash.Testing.HangGuard.Limit);
        await mine.WriteAsync(new byte[] { 42 });
        Assert.Equal(42, theirs.ReadByte());
    }
}
