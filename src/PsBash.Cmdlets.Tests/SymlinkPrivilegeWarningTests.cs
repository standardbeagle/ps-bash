using PsBash.Cmdlets;
using PsBash.Core;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// A symbolic link refused by Windows for want of Developer Mode (ERROR_PRIVILEGE_NOT_HELD) is told apart from every
/// other failure, so only it names that setting. Spec: docs/specs/system-warnings.md.
/// </summary>
public class SymlinkPrivilegeWarningTests
{
    [Fact]
    public void OnlyThePrivilegeErrorIsTheSetting()
    {
        Assert.True(FileLinks.IsSymlinkPrivilegeMissing(new IOException("x", unchecked((int)0x80070522))));
        Assert.False(FileLinks.IsSymlinkPrivilegeMissing(new IOException("x", unchecked((int)0x80070050))));   // file exists
        Assert.False(FileLinks.IsSymlinkPrivilegeMissing(new UnauthorizedAccessException()));                   // folder ACL
    }

    [Fact]
    public void TheLineNamesTheSettingAndHowToHideIt()
    {
        var line = SystemWarnings.Format(SystemWarnings.SymlinkPrivilege, "T");
        Assert.Equal("ps-bash: warning: T (hide this warning: PSBASH_NO_WARN=symlink-privilege)", line);
    }
}
