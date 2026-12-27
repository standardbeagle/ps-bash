using System.Management.Automation;
using PsBash.Host.Runtime;
using PsBash.Core.Transpiler;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// An unknown command must not rebuild the command-not-found module index (`Get-Module -ListAvailable`, ~8 s on a
/// typical PSModulePath) in every pooled runspace: the index is made once per host process and shared. Asserted by
/// COUNTING the index loads (<c>PsBash.AutoloadIndexLoads</c>, SdkRunspaceSetup.ps1), not by timing a miss against
/// `echo` (the earlier CommandNotFoundPerfTests in PsBash.Shell.Tests, which a loaded box could fail).
/// Oracle note (Directive 1): host-internal caching, no bash oracle.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class CommandNotFoundIndexTests : IClassFixture<HostWorkerFixture>
{
    private readonly HostWorkerFixture _fixture;
    public CommandNotFoundIndexTests(HostWorkerFixture fixture) { _fixture = fixture; }

    private static int Loads() => AppContext.GetData("PsBash.AutoloadIndexLoads") is int n ? n : 0;

    private async Task MissIn(SdkWorker worker)
    {
        var lines = new List<string>();
        worker.OutputCallback = lines.Add;
        await worker.ExecuteAsync(BashTranspiler.Transpile("__psbash_no_such_cmd__; echo after-miss")!);
        Assert.Contains(lines, l => l.Contains("after-miss", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownCommand_InASecondRunspace_ReusesTheHostsIndex()
    {
        await MissIn(_fixture.CreateWorker());
        int afterFirst = Loads();
        Assert.True(afterFirst >= 1, "a command-not-found never consulted the module index");

        await MissIn(_fixture.CreateWorker());
        await MissIn(_fixture.CreateWorker());

        Assert.Equal(afterFirst, Loads());
    }

    [Fact]
    public async Task TheIndexOnDisk_IsUsedOnlyWithoutAdministratorRights()
    {
        const string Data = "PsBash.AutoloadIndex";
        await MissIn(_fixture.CreateWorker());
        var made = (PSObject)AppContext.GetData(Data)!;
        var file = Path.Combine(PsBash.Core.HostTempPath.Get(), "ps-bash", $"autoload-index-{made.Properties["Fingerprint"].Value}.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "{}"); // an index that knows no command: seen when it is read
            AppContext.SetData(Data, null);
            await MissIn(_fixture.CreateWorker());
            var index = ((PSObject)AppContext.GetData(Data)!).Properties["Index"].Value;
            int commands = ((System.Collections.IDictionary)(index is PSObject o ? o.BaseObject : index)).Count;
            Assert.Equal(PsBash.Core.Platform.AdministratorRights.OfThisProcess == false, commands == 0);
        }
        finally
        {
            File.Delete(file); // a cache: the next host makes it again
            AppContext.SetData(Data, made);
        }
    }
}
