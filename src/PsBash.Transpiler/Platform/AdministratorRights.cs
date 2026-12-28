using System.Runtime.InteropServices;

namespace PsBash.Core.Platform;

/// <summary>
/// Windows: whether a token holds administrator rights, that is an enabled membership in <c>BUILTIN\Administrators</c>.
/// Here and not in PsBash.Core, because the transpile cache asks too, also inside a plain PowerShell session.
/// Public for SdkRunspaceSetup.ps1.
/// </summary>
public static partial class AdministratorRights
{
    private static readonly Lazy<bool?> s_current = new(static () =>
        OperatingSystem.IsWindows() ? IsMember(IntPtr.Zero) : false); // 0: this process's own token, readable in a sandbox too

    /// <summary>This process's rights: false on POSIX, null when Windows does not say.</summary>
    public static bool? OfThisProcess => s_current.Value;

    /// <summary>Is S-1-5-32-544 enabled in the token? One that is there for denying only is not.</summary>
    internal static unsafe bool? IsMember(IntPtr token)
    {
        byte* sid = stackalloc byte[] { 1, 2, 0, 0, 0, 0, 0, 5, 32, 0, 0, 0, 0x20, 2, 0, 0 };
        int member = 0;
        return CheckTokenMembership(token, sid, &member) == 0 ? null : member != 0;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int CheckTokenMembership(IntPtr tokenHandle, byte* sidToCheck, int* isMember);
}
