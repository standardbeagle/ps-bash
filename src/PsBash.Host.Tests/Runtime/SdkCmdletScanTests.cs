using PsBash.Host.Runtime;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// A cold host registers the PowerShell SDK's cmdlets from assembly metadata (<see cref="CmdletTypeScanner"/>)
/// instead of <c>GetTypes()</c> on each SDK assembly: the metadata scan must find exactly the cmdlets the eager scan
/// found, in the same order, or a runspace would lose (or gain) a built-in command.
/// Oracle note (Directive 1): host-internal, no bash equivalent; hand-written asserts.
/// </summary>
[Collection("SdkHost")]
public class SdkCmdletScanTests
{
    [Fact]
    public void MetadataScan_FindsTheEagerScansCmdlets_InEverySdkAssembly()
    {
        // Loads the command assemblies (Utility, Management, Security) the way a host does.
        SdkRunspace.CreateBaseSessionState();
        var assemblies = SdkRunspace.SdkCmdletAssemblies().ToList();
        Assert.Contains(assemblies, a => a.GetName().Name == "System.Management.Automation");
        Assert.Contains(assemblies, a => a.GetName().Name == "Microsoft.PowerShell.Commands.Utility");

        foreach (var assembly in assemblies)
        {
            var eager = CmdletTypeScanner.FromAllTypes(assembly).Select(c => c.Item1.FullName).ToList();
            var metadata = CmdletTypeScanner.FindCmdletTypes(assembly).Select(c => c.Type.FullName).ToList();
            Assert.True(eager.SequenceEqual(metadata),
                $"{assembly.GetName().Name}: eager-only [{string.Join(", ", eager.Except(metadata))}], " +
                $"metadata-only [{string.Join(", ", metadata.Except(eager))}], or a different order");
        }
    }

    [Fact]
    public void BaseSessionState_HasTheSdkCmdletsABashRuntimeUses()
    {
        var iss = SdkRunspace.CreateBaseSessionState();
        var names = iss.Commands.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // SMA's own (Get-Command lives in System.Management.Automation) and the command assemblies'.
        foreach (var cmdlet in new[] { "Get-Command", "Import-Module", "Write-Output", "Get-Location", "Get-Item", "Get-Acl" })
        {
            if (cmdlet == "Get-Acl" && !OperatingSystem.IsWindows()) continue; // Security's ACL cmdlets are Windows-only
            Assert.Contains(cmdlet, names);
        }
    }
}
