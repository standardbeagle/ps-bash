using PsBash.Core.Platform;

namespace PsBash.Cmdlets;

/// <summary>
/// The directory listings one command has read (Windows): each directory's entries — file id, attributes, change
/// time — read in one pass (<see cref="WindowsFileFacts.TryReadDirectory"/>) the first time any of its entries is
/// asked about, so <c>ls -c</c> / <c>find -ls</c> over N entries make one listing per directory instead of N opens.
/// Holds the <see cref="Keep"/> most recently used directories — <c>find</c> returns to a directory's entries after
/// each subtree, so its ancestors must stay while it is deep; made per command,
/// never shared, so it can never answer from an earlier command's view. Empty answers everywhere but Windows.
/// </summary>
internal sealed class WindowsDirCache
{
    internal const int Keep = 64;

    private readonly List<(string Dir, Dictionary<string, WindowsDirEntry>? Entries)> _dirs = new();

    /// <summary>The listing's facts for <paramref name="fullPath"/>, or null (no parent, not listable, not in it —
    /// e.g. spelled in another case than the directory spells it).</summary>
    public WindowsDirEntry? Lookup(string fullPath)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var trimmed = fullPath.TrimEnd('\\', '/');
        var dir = Path.GetDirectoryName(trimmed);
        var name = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(dir) || name.Length == 0) return null;

        Dictionary<string, WindowsDirEntry>? entries = null;
        int at = _dirs.Count - 1;   // the directory asked about last, almost always
        while (at >= 0 && !string.Equals(_dirs[at].Dir, dir, StringComparison.OrdinalIgnoreCase)) at--;
        if (at >= 0)
        {
            var hit = _dirs[at];
            entries = hit.Entries;
            if (at != _dirs.Count - 1) { _dirs.RemoveAt(at); _dirs.Add(hit); }
        }
        else
        {
            entries = WindowsFileFacts.TryReadDirectory(dir);
            if (_dirs.Count >= Keep) _dirs.RemoveAt(0);
            _dirs.Add((dir, entries));
        }
        return entries is not null && entries.TryGetValue(name, out var e) ? e : null;
    }
}
