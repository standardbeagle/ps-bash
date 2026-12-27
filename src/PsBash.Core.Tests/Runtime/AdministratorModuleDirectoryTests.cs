using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Runtime;

/// <summary>
/// Windows: where a process with administrator rights keeps its module copies (docs/specs/host-lifecycle-contract.md).
/// Oracle note (qa-rubric Directive 1): bash has no such folder, so there is nothing to compare with.
/// </summary>
public sealed class AdministratorModuleDirectoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "m-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }

    [SkippableFact]
    public void ADirectoryMadeWithItsOwnRights_IsUsed_AndSoIsWhatIsMadeInIt()
    {
        SkipUnlessAdministrator();
        if (!OperatingSystem.IsWindows()) return;
        AdministratorModuleDirectory.Ensure(_path);
        AdministratorModuleDirectory.Ensure(_path); // the next process finds it there
        var inner = Path.Combine(_path, "module");
        AdministratorModuleDirectory.Ensure(inner);
        File.WriteAllText(Path.Combine(inner, "file"), "x");
    }

    [SkippableFact]
    public void ADirectoryWithTheRightsOfItsParent_IsRefused()
    {
        SkipUnlessAdministrator();
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_path); // in the user's temp folder: the user's own entry comes with it
        Assert.Throws<InsecureRuntimeDirectoryException>(() => AdministratorModuleDirectory.Ensure(_path));
    }

    [SkippableTheory]
    [InlineData(FileSystemRights.WriteData)]
    [InlineData(FileSystemRights.AppendData)]
    [InlineData(FileSystemRights.Delete)]
    [InlineData(FileSystemRights.ChangePermissions)]
    public void ADirectorySomebodyElseCanChange_IsRefused(FileSystemRights right)
    {
        SkipUnlessAdministrator();
        if (!OperatingSystem.IsWindows()) return;
        AdministratorModuleDirectory.Ensure(_path);
        Change(s => s.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, AccessControlType.Allow)));
        AdministratorModuleDirectory.Check(_path); // reading is no change
        Change(s => s.AddAccessRule(new FileSystemAccessRule(Users, right, AccessControlType.Allow)));
        var refused = Assert.Throws<InsecureRuntimeDirectoryException>(() => AdministratorModuleDirectory.Check(_path));
        Assert.Contains(Users.Value, refused.Message);
    }

    [SkippableFact]
    public void ADirectoryOfTheUser_IsRefused()
    {
        SkipUnlessAdministrator();
        if (!OperatingSystem.IsWindows()) return;
        AdministratorModuleDirectory.Ensure(_path);
        using var me = WindowsIdentity.GetCurrent();
        Change(s => s.SetOwner(me.User!));
        var refused = Assert.Throws<InsecureRuntimeDirectoryException>(() => AdministratorModuleDirectory.Check(_path));
        Assert.Contains("does not belong to the administrators", refused.Message);
    }

    [SkippableFact]
    public void TheModuleOfThisProcess_IsWhereItsRightsSay()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");
        if (!OperatingSystem.IsWindows()) return;
        var parent = Path.GetDirectoryName(Path.GetDirectoryName(ModuleExtractor.ExtractEmbedded()));
        Assert.Equal(ProcessRights.Administrator ? AdministratorModuleDirectory.GetPath() : PsBashRuntimeDirectory.GetPath(), parent);
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier Users => new(WellKnownSidType.BuiltinUsersSid, null);

    [SupportedOSPlatform("windows")]
    private void Change(Action<DirectorySecurity> change)
    {
        var directory = new DirectoryInfo(_path);
        var security = directory.GetAccessControl();
        change(security);
        directory.SetAccessControl(security);
    }

    private static void SkipUnlessAdministrator()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");
        Skip.IfNot(ProcessRights.Administrator, "needs a Windows administrator: nobody else can give a folder to the administrators");
    }
}
