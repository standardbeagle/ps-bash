using System.Text.Json;
using System.Text.Json.Serialization;
using PsBash.Core.Runtime;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// Sidecar JSON record written beside the canonical endpoint when a host
/// starts. Lets a launcher distinguish a stale endpoint (no live process) from
/// an obsolete-but-running host (process alive but wrong protocol/build), and
/// verify ownership before any invasive cleanup. Per
/// <c>docs/specs/host-lifecycle-contract.md</c>. <c>sessionAnchor</c> is the session the host lives for
/// (<c>pid:startTicks</c>; absent when it has none): a launcher nested in the host's command gives a host it spawns
/// that same session (<see cref="IpcTransportFactory.EnclosingHostAnchor"/>).
/// </summary>
/// <remarks>
/// The record's <c>owner</c> is a display user name; it is advisory and, like
/// the rest of the sidecar, is no longer the ownership proof on its own. The
/// runtime directory (0700, per-user) gates who can write the record at all,
/// and the kill gate (<see cref="HostOwnership.Classify(HostMetadata?, string, out string)"/>) additionally probes
/// the live process uid on POSIX. The user name is still matched against
/// <see cref="Environment.UserName"/>.
/// </remarks>
public sealed record HostMetadata(
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("executablePath")] string ExecutablePath,
    [property: JsonPropertyName("protocolVersion")] int ProtocolVersion,
    [property: JsonPropertyName("buildIdentity")] string BuildIdentity,
    [property: JsonPropertyName("transportScheme")] string TransportScheme,
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("startedAt")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("owner")] string Owner,
    [property: JsonPropertyName("stateful")] bool Stateful = false,
    [property: JsonPropertyName("sessionAnchor")] string? SessionAnchor = null)
{
    private const long MaxMetadataBytes = 64 * 1024;

    /// <summary>
    /// Path of the metadata sidecar derived from a resolved endpoint: it lives next
    /// to the socket so a single ownership check covers both.
    /// </summary>
    public static string PathFor(string scheme, string endpoint)
    {
        if (scheme == "unix") return endpoint + ".host.json";
        throw new ArgumentException($"Unknown scheme '{scheme}' (expected unix).", nameof(scheme));
    }

    /// <summary>
    /// Atomically write the sidecar via temp-file + replace so a reader
    /// can never observe a torn JSON document. Caller owns the deletion of
    /// the file on graceful shutdown via <see cref="Remove"/>.
    /// </summary>
    /// <returns><c>true</c> if the sidecar was written; <c>false</c> if a
    /// transient/permission failure prevented it.</returns>
    /// <remarks>
    /// BEST-EFFORT BY CONTRACT. The sidecar is advisory: <see cref="TryRead"/>
    /// treats an absent or malformed sidecar as "no ownership info" and the
    /// launcher falls through to the no-metadata (stale-or-orphaned) policy. So
    /// a write that loses a race — a sibling launcher cleaning a "stale"
    /// endpoint, antivirus, the chaos/burn-in harness deleting the file
    /// mid-flight — must NEVER crash the host: a bound, serving host is worth
    /// far more than its ownership metadata. The burn-in surfaced exactly this:
    /// an unhandled <see cref="UnauthorizedAccessException"/> from this method
    /// killed a serving host (exit 0xE0434352). We retry once for the common
    /// momentary race, then return false with the reason in <paramref name="error"/>;
    /// the host logs it. Programming errors
    /// (<see cref="ArgumentException"/> from an unknown scheme) still throw.
    /// </remarks>
    public bool Write(string scheme, string endpoint, out string? error)
    {
        error = null;
        var path = PathFor(scheme, endpoint);
        var dir = System.IO.Path.GetDirectoryName(path);
        var tmp = path + ".tmp";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, HostMetadataJsonContext.Default.HostMetadata));
                try { File.Move(tmp, path, overwrite: true); }
                catch { try { File.Delete(tmp); } catch { } throw; }
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"{path}: {ex.GetType().Name}: {ex.Message}";
            }
            // Clean up a half-written temp so a retry (or a later TryRead of a
            // sibling's write) never trips over our orphan.
            try { File.Delete(tmp); } catch { }
        }
        return false;
    }

    /// <summary><see cref="Write(string, string, out string?)"/> for a caller with no use for the reason.</summary>
    public bool Write(string scheme, string endpoint) => Write(scheme, endpoint, out _);

    /// <summary>
    /// Read and parse the sidecar. Returns <c>null</c> when the file is
    /// absent OR malformed — both states are "no trustworthy ownership
    /// information," and callers must fall through to the no-metadata
    /// policy (treat endpoint as stale-or-orphaned). Returning null instead
    /// of throwing keeps the launcher's startup path simple.
    /// </summary>
    public static HostMetadata? TryRead(string scheme, string endpoint) => TryReadPath(PathFor(scheme, endpoint));

    /// <summary>Every readable sidecar in <paramref name="dir"/> (the runtime directory holds the hosts' endpoints).</summary>
    public static List<HostMetadata> ReadAll(string dir) => ReadAll(dir, "*");

    /// <summary>The readable sidecars in <paramref name="dir"/> of the endpoints whose file name matches <paramref name="endpointPattern"/>.</summary>
    public static List<HostMetadata> ReadAll(string dir, string endpointPattern)
    {
        var all = new List<HostMetadata>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(dir, endpointPattern + ".host.json"))
                if (TryReadPath(path) is { } meta) all.Add(meta);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return all;
    }

    private static HostMetadata? TryReadPath(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var json = BoundedTextFile.Read(
                path,
                MaxMetadataBytes,
                "Host metadata sidecar exceeds the maximum supported size.");
            return JsonSerializer.Deserialize(json, HostMetadataJsonContext.Default.HostMetadata);
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }

    /// <summary>
    /// Best-effort removal of the sidecar. Used by hosts on graceful exit
    /// and by launchers cleaning a verified-stale endpoint.
    /// </summary>
    public static void Remove(string scheme, string endpoint)
    {
        try
        {
            var path = PathFor(scheme, endpoint);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { /* sidecar leak is recoverable; next launcher overwrites */ }
        catch (UnauthorizedAccessException) { /* same */ }
    }

    private static readonly JsonSerializerOptions SerializerOptions = new(HostMetadataJsonContext.Default.Options)
    {
        WriteIndented = true,
    };
}

/// <summary>
/// Source-generated <see cref="JsonSerializerContext"/> for <see cref="HostMetadata"/>.
/// Required because <c>PsBash.Shell</c> is published with <c>PublishAot=true</c>,
/// which sets <c>JsonSerializerIsReflectionEnabledByDefault=false</c>. Without a
/// source-generated context, <c>JsonSerializer.Deserialize&lt;HostMetadata&gt;</c>
/// throws <c>InvalidOperationException: Reflection-based serialization has been disabled</c>
/// at every host-metadata read — which crashes <c>ps-bash.exe</c> on first run
/// and breaks every differential test that spawns the launcher.
/// </summary>
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(HostMetadata))]
internal partial class HostMetadataJsonContext : JsonSerializerContext
{
}
