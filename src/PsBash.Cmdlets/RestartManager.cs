using System.Runtime.InteropServices;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// The Windows Restart Manager, the API behind "this file is in use by …" dialogs: which processes hold a
/// file open. Every caller is on a failure path, so the session per question does not matter.
/// </summary>
internal static class RestartManager
{
    /// <summary>A process that holds a file open. <paramref name="AppName"/> is the Restart Manager's own name for it.</summary>
    internal readonly record struct Holder(int Pid, string AppName);

    /// <summary>
    /// The processes with any of <paramref name="files"/> open. Null when the Restart Manager could not answer:
    /// it refuses every query in a non-interactive logon (a user over ssh, a service) and any query a protected
    /// process is party to, and some Windows editions do not have it. An empty list is an answer: nobody.
    /// </summary>
    public static List<Holder>? Holders(string[] files)
    {
        var key = new StringBuilder(CCH_RM_SESSION_KEY + 1);
        try
        {
            if (RmStartSession(out uint session, 0, key) != 0) return null;
            try
            {
                if (RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null) != 0) return null;
                uint count = 0;
                int rc = RmGetList(session, out uint needed, ref count, null, out _);
                if (rc == 0) return new List<Holder>();
                if (rc != ERROR_MORE_DATA) return null;
                var info = new RM_PROCESS_INFO[needed];
                count = needed;
                if (RmGetList(session, out needed, ref count, info, out _) != 0) return null;
                var found = new List<Holder>();
                for (int i = 0; i < count; i++)
                    found.Add(new Holder(info[i].Process.dwProcessId, info[i].strAppName));
                return found;
            }
            finally
            {
                RmEndSession(session);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private const int CCH_RM_SESSION_KEY = 32, ERROR_MORE_DATA = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint dwSessionHandle, uint nFiles, string[]? rgsFileNames,
        uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, out uint lpdwRebootReasons);
}
