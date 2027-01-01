using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>find</c>'s walk of a starting point: lazy and depth first, a directory listed when the walk reaches it. The
/// options set how far it goes; <see cref="Expression"/> is evaluated at each entry and may end it (<see cref="Quit"/>).
/// </summary>
internal sealed class FindWalker
{
    private readonly PSCmdlet _cmdlet;
    private readonly DirLookahead<List<FileSystemInfo>> _listings =
        new(dir => FileSystemHelpers.ListChildrenNoFollow(new DirectoryInfo(dir)));
    private string? _rootDevice;             // the current starting point's device (FileIdentity.TryGetDeviceId)
    private readonly List<(string Real, string Display)> _ancestors = new();
    /// <summary>Windows: each directory's inode and ctime facts in one listing (<see cref="WindowsDirCache"/>).</summary>
    private readonly WindowsDirCache _dirListings = new();

    public int FollowMode;                   // 0 = -P, 1 = -H, 2 = -L
    public int MaxDepth = int.MaxValue, MinDepth;
    public bool DepthFirst;
    public bool NoIndex;                     // --no-index: ask each file, not its directory's listing
    public bool ListAhead = true;            // off when the walk itself may change the tree or skip parts of it
    public bool OneFilesystem;               // -xdev / -mount: stay on the starting point's filesystem
    public Func<FindCtx, bool> Expression = static _ => true;

    /// <summary>Set by <c>-quit</c>: nothing more is visited.</summary>
    public bool Quit;

    /// <summary>A file system loop was found and reported.</summary>
    public bool HadError { get; private set; }

    public FindWalker(PSCmdlet cmdlet) => _cmdlet = cmdlet;

    public void Walk(FileSystemInfo startingPoint, string display)
    {
        _ancestors.Clear();
        WalkItem(startingPoint, display, display, 0);
    }

    /// <summary>
    /// Visit one entry and (when it is a directory) its children. Returns false once <c>-quit</c> was executed.
    /// The expression runs once per entry: before the children by default, after them under <c>-depth</c>/<c>-delete</c>;
    /// a directory whose evaluation set <c>-prune</c> is not entered (ignored under <c>-depth</c>). A link is a leaf
    /// unless the policy follows it (<c>-L</c> everywhere, <c>-H</c> for the command-line roots).
    /// </summary>
    private bool WalkItem(FileSystemInfo item, string display, string start, int depth)
    {
        bool follow = FollowMode == 2 || (FollowMode == 1 && depth == 0);
        bool linkEntry = FindStat.IsLinkEntry(item);
        FileSystemInfo eff = item;
        bool resolved = false;
        if (follow && linkEntry)
        {
            var t = FindStat.TryResolveLink(item);
            if (t is not null) { eff = t; resolved = true; }
        }
        bool linkLeaf = linkEntry && !resolved;
        bool isDir = eff is DirectoryInfo && !linkLeaf;

        string? real = null;
        if (isDir && follow)
        {
            real = eff.FullName.TrimEnd('\\', '/');
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var (anc, ancDisplay) in _ancestors)
            {
                if (string.Equals(anc, real, cmp))
                {
                    HadError = true;
                    FileSystemHelpers.WriteStderr(_cmdlet, $"find: File system loop detected; ‘{display}’ is part of the same file system loop as ‘{ancDisplay}’.");
                    return true;
                }
            }
        }

        var ctx = new FindCtx
        {
            Item = item, Eff = eff, Resolved = resolved, IsDir = isDir, LinkLeaf = linkLeaf, Display = display, Start = start, Depth = depth,
        };
        ctx.StatFn = () => FindStat.Read(item, eff, resolved, NoIndex ? null : _dirListings);

        bool evaluate = depth >= MinDepth;
        if (evaluate && !DepthFirst)
        {
            Expression(ctx);
            if (Quit) return false;
        }

        // -xdev / -mount: a directory on another filesystem than the starting point is still evaluated (GNU prints
        // the mount point) but never entered. The device is that of the entry as walked (the link's target when
        // it was followed); one in-process lstat per directory, only under -xdev.
        bool otherDevice = false;
        if (OneFilesystem && isDir && depth < MaxDepth)
        {
            string? dev = FileIdentity.TryGetDeviceId(eff.FullName);
            if (depth == 0) _rootDevice = dev;
            else otherDevice = InvokeBashFindCommand.CrossesDevice(_rootDevice, dev);
        }

        if (isDir && !otherDevice && depth < MaxDepth && !(ctx.Prune && !DepthFirst))
        {
            if (follow) _ancestors.Add((real!, display));
            try
            {
                var children = _listings.Take(eff.FullName);
                for (int c = 0; c < children.Count; c++)
                {
                    var child = children[c];
                    if (ListAhead && !OneFilesystem && child is DirectoryInfo && depth + 1 < MaxDepth)
                        _listings.Start(FileSystemHelpers.DirectoriesFrom(children, c));
                    if (NoIndex) FileSystemHelpers.AskFile(child);
                    string childDisplay = display.EndsWith('/') ? display + child.Name : display + "/" + child.Name;
                    if (!WalkItem(child, childDisplay, start, depth + 1)) return false;
                }
            }
            finally
            {
                if (follow) _ancestors.RemoveAt(_ancestors.Count - 1);
            }
        }

        if (evaluate && DepthFirst)
        {
            Expression(ctx);
            if (Quit) return false;
        }
        return true;
    }
}
