using System.Reflection;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>Which build a host is: what it says of itself, and what a launcher expects.</summary>
public static partial class HostProtocol
{
    // Keep these two ABOVE BuildIdentity, in this file. Static initializers run in the order of the text, so BuildIdentity is
    // still unset here and "build=" goes out empty. That is what hosts and launchers in use send and compare: to name the
    // build changes what an older host is taken for, and is a change of its own.
    public static string HealthPayload { get; } =
        $"ps-bash-host protocol={ProtocolVersion} build={GetBuildIdentity()}";
    public static string HealthStartingPayload { get; } =
        $"ps-bash-host protocol={ProtocolVersion} status=starting build={GetBuildIdentity()}";

    /// <summary>
    /// Build-identity string the host advertises in its health payload and
    /// writes into its metadata sidecar. Stable for the lifetime of the
    /// assembly; lets clients detect protocol-compatible-but-build-drifted
    /// hosts as Obsolete.
    /// </summary>
    public static string BuildIdentity { get; } = ResolveBuildIdentity();

    private static string GetBuildIdentity() => BuildIdentity;

    private static string ResolveBuildIdentity()
    {
        var asm = typeof(HostProtocol).Assembly;
        return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString()
            ?? "unknown";
    }

    /// <summary>
    /// <see cref="BuildIdentity"/> augmented with the host binary's file stamp
    /// (last-write-time + size). The bare <see cref="BuildIdentity"/> is the
    /// assembly <c>InformationalVersion</c>, which does NOT change between dev
    /// rebuilds of the same <c>&lt;Version&gt;</c> — so without this, a launcher
    /// happily reuses a daemon running OLD code after a recompile (the stale-host
    /// trap). The stamp folds the actual on-disk binary into the identity:
    /// <list type="bullet">
    /// <item>the launcher computes it from the host binary it will spawn
    /// (<c>_hostBinaryPath</c>);</item>
    /// <item>the host computes it from its own executable
    /// (<see cref="Environment.ProcessPath"/>).</item>
    /// </list>
    /// Because the launcher spawns exactly that file, both sides stat the same
    /// physical file and agree — until a rebuild changes it, at which point the
    /// running daemon's recorded identity no longer matches and the
    /// obsolete-replacement path fires. If the file cannot be stat'd the bare
    /// version is returned, so a stat failure degrades to the prior version-only
    /// behavior instead of looping on respawn.
    /// </summary>
    public static string BuildIdentityFor(string? hostBinaryPath)
    {
        var stamp = BinaryStamp(hostBinaryPath);
        return stamp is null ? BuildIdentity : $"{BuildIdentity}#{stamp}";
    }

    private static string? BinaryStamp(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return $"{fi.LastWriteTimeUtc.Ticks:x}-{fi.Length:x}";
        }
        catch
        {
            return null;
        }
    }
}
