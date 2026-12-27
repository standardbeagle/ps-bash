using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace PsBash.Core.Runtime;

/// <summary>
/// Windows: where a process with administrator rights keeps its module copies, <c>%ProgramFiles%\ps-bash-modules</c>.
/// Only SYSTEM and Administrators have rights there, and that is checked on each use. Beside the package folder of an
/// install for all users, not in it: an upgrade moves that folder away, and a module copy in use would hold it.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class AdministratorModuleDirectory
{
    // Protected: nothing is inherited from the parent. OW (owner rights) read-only: a file made here may belong to the
    // user, and without this entry its owner could always change its rights.
    private const string OwnRights = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;OW)";

    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    // Generic write and generic all have no name in FileSystemRights.
    private const FileSystemRights Changes = (FileSystemRights)0x50000000
        | FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes
        | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <summary>The path, from Windows itself: the <c>ProgramFiles</c> variable is not asked.</summary>
    public static string GetPath()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return Path.IsPathFullyQualified(programs)
            ? Path.Combine(programs, "ps-bash-modules")
            : throw new InsecureRuntimeDirectoryException("Windows names no Program Files folder; ps-bash with administrator rights keeps its module there.");
    }

    /// <summary>Create <paramref name="path"/> with its own rights unless it is there, and <see cref="Check"/> it.</summary>
    public static void Ensure(string path)
    {
        Create(path);
        Check(path);
    }

    /// <summary>Create <paramref name="path"/> with its own rights; one that is there stays as it is, unchecked.</summary>
    public static void Create(string path)
    {
        // Each directory gets them and names its owner: the default owner of what a process makes can be the user.
        var rights = new DirectorySecurity();
        rights.SetSecurityDescriptorSddlForm(OwnRights);
        new DirectoryInfo(path).Create(rights);
    }

    /// <summary>Throws unless <paramref name="path"/> is a real directory that only administrators own and can change.</summary>
    public static void Check(string path)
    {
        var directory = new DirectoryInfo(path);
        if ((directory.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw Refused(path, "is not a directory");
        var security = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsAdministrators(owner))
            throw Refused(path, "does not belong to the administrators");
        // Without an access list everybody has all rights; .NET shows that as one entry for Everyone.
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & Changes) != 0
                && !IsAdministrators((SecurityIdentifier)rule.IdentityReference))
                throw Refused(path, $"can be changed by {rule.IdentityReference.Value}");
    }

    private static bool IsAdministrators(SecurityIdentifier who)
        => who.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || who.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || who.Value == TrustedInstaller;

    private static InsecureRuntimeDirectoryException Refused(string path, string why)
        => new($"ps-bash module directory '{path}' {why}; refusing to use it with administrator rights.");
}
