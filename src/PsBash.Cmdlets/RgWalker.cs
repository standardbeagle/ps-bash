namespace PsBash.Cmdlets;

/// <summary>
/// rg's directory walk: lazy, deterministic (files of a directory in ordinal order, then its sub-directories), with the
/// default prune set (<see cref="BashFileSystem.DefaultPrunedDirectories"/>) and hidden-entry filter applied BEFORE
/// descent, plus <c>--max-depth</c>, <c>-L/--follow</c> (symlink / junction loops are cut by a visited-set) and a
/// per-file filter (globs / types). Symbolic links are skipped unless following. Paths come out as
/// <c>rootDisplay + separator + relative</c> — "as typed", like ripgrep — or just the relative path when the root was
/// implicit (no operand).
/// </summary>
internal static class RgWalker
{
    internal sealed class Options
    {
        internal bool IncludeIgnored, IncludeHidden, Follow;
        internal int MaxDepth = -1;
        internal Func<string, bool>? Accept;
    }

    internal static IEnumerable<(string Abs, string Display, ListedStamp? Listed)> Walk(string rootAbs, string rootDisplay, Options o)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<(string Dir, string Display, int Depth)>();
        stack.Push((rootAbs, rootDisplay, 0));
        var listings = new DirLookahead<List<BashFileSystem.DirEntry>>(BashFileSystem.GetDirectoryEntries);
        if (o.Follow) visited.Add(Canonical(rootAbs));

        while (stack.Count > 0)
        {
            var (dir, display, depth) = stack.Pop();

            List<BashFileSystem.DirEntry> listing;
            try { listing = listings.Take(dir); }
            catch { listing = new(); }
            if (o.MaxDepth < 0 || depth + 1 <= o.MaxDepth)
            {
                var files = new List<BashFileSystem.DirEntry>();
                foreach (var e in listing) if (!e.IsDirectory) files.Add(e);
                files.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));
                foreach (var f in files)
                {
                    if (!o.IncludeHidden && f.Name.StartsWith('.')) continue;
                    if (!o.Follow && f.IsSymlink) continue;
                    if (o.Accept is { } accept && !accept(f.FullName)) continue;
                    yield return (f.FullName, Join(display, f.Name), f.Listed);
                }
            }

            if (o.MaxDepth >= 0 && depth + 1 >= o.MaxDepth) continue;

            var subdirs = new List<BashFileSystem.DirEntry>();
            foreach (var e in listing) if (e.IsDirectory) subdirs.Add(e);
            subdirs.Sort((a, b) => string.CompareOrdinal(b.FullName, a.FullName));
            foreach (var sdEntry in subdirs)
            {
                string name = sdEntry.Name;
                if (!o.IncludeHidden && name.StartsWith('.')) continue;
                if (!o.IncludeIgnored && BashFileSystem.DefaultPrunedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                if (sdEntry.IsSymlink)
                {
                    if (!o.Follow) continue;
                    if (!visited.Add(Canonical(sdEntry.FullName))) continue;   // loop
                }
                stack.Push((sdEntry.FullName, Join(display, name), depth + 1));
            }
            listings.Start(stack.Select(d => d.Dir));
        }
    }

    private static string Canonical(string dir)
    {
        try
        {
            var info = new DirectoryInfo(dir);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return Path.GetFullPath(target?.FullName ?? info.FullName);
        }
        catch { return dir; }
    }

    private static string Join(string display, string name) => PsBash.Core.BashPath.Child(display, name);
}
