using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>grep</c> with operands: names each file as GNU does, walks directories, reads ahead of the scanner and sets the
/// exit status. Matching and output are the <see cref="GrepScanner"/>'s.
/// </summary>
internal sealed class GrepFileSearch
{
    private readonly InvokeBashGrepCommand _cmdlet;
    private readonly InvokeBashGrepCommand.GrepArgs _plan;
    private readonly GrepScanner _scanner;
    private readonly SearchScreen? _screen;
    private readonly List<string> _operands;
    private readonly Func<string, bool>? _walkFilter;
    private readonly List<PSObject> _stdin = new();

    /// <summary>
    /// An input operand could not be read (missing / unreadable / a directory). GNU grep then exits 2
    /// whatever else matched — even under <c>-s</c> — except <c>-q</c> with a selected
    /// line (0). Sticky, because the final match-count status would otherwise overwrite it.
    /// </summary>
    private bool _operandReadError;

    public GrepFileSearch(InvokeBashGrepCommand cmdlet, InvokeBashGrepCommand.GrepArgs plan, GrepScanner scanner,
        SearchScreen? screen, List<string> operands)
    {
        _cmdlet = cmdlet;
        _plan = plan;
        _scanner = scanner;
        _screen = screen;
        _operands = operands;
        _walkFilter = BuildRecursiveFileFilter(plan.Include, plan.Exclude, plan.ExcludeDir);
    }

    /// <summary>The pipeline's input is also the command's output (<see cref="InvokeBashGrepCommand.RefusesOwnOutput"/>): not searched, status 2.</summary>
    public bool StdinRefused { get; set; }

    /// <summary>The file being searched starts with a byte order mark.</summary>
    public bool FileHasMark { get; private set; }

    /// <summary>A pipeline record, kept for a <c>-</c> operand.</summary>
    public void AddStdin(PSObject record)
    {
        if (_operands.Contains("-")) _stdin.Add(record);
    }

    public void Run()
    {
        var plan = _plan;
        var scanner = _scanner;
        var operands = _operands;
        bool noIgnore = BashFileSystem.DefaultFilteringDisabled();
        var opList = operands.Count > 0 ? operands : new List<string> { "." };
        bool nameForOperands = plan.ForceFileName || (!plan.SuppressFileName && opList.Count > 1);
        bool nameInWalk = plan.ForceFileName || !plan.SuppressFileName;

        foreach (var raw in opList)
        {
            if (scanner.QuitAll) break;
            if (raw == "-")
            {
                SearchStdinOperand(nameForOperands);
                continue;
            }

            bool existed = false;
            // Every name grep prints is the operand AS TYPED (GNU), never the resolved absolute path.
            foreach (var (fp, shown) in FileSystemHelpers.ResolveOperands(_cmdlet, raw))
            {
                if (scanner.QuitAll) break;
                if (Directory.Exists(fp))
                {
                    existed = true;
                    if (plan.Directories == GrepDirectories.Recurse)
                    {
                        // grep -r searches dot-files too — only the prune set (.git, bin, obj, node_modules, …)
                        // is skipped; PSBASH_SEARCH_NO_IGNORE turns the prune set off (GNU parity).
                        var files = BashFileSystem.EnumerateSearchEntries(
                            fp, includeIgnored: noIgnore, includeHidden: true, plan.FollowLinks, onLoop: dir =>
                                FileSystemHelpers.WriteStderr(_cmdlet, $"grep: {WalkDisplayName(shown, operands.Count == 0, fp, dir)}: warning: recursive directory loop"));
                        // --include / --exclude / --exclude-dir apply to the recursive directory walk
                        // (an explicitly-named file is always searched, per grep semantics).
                        if (_walkFilter != null) files = files.Where(e => _walkFilter(e.FullName));
                        // -v selects the lines that do not match, and -z does not cut on newlines.
                        var screen = plan.Invert || plan.NullData ? null : _screen;
                        // Files are read ahead of their turn; matching and output stay here, in order.
                        foreach (var (entry, ready, readError) in OrderedParallel.Select(files,
                                     e => ReadAhead(e, plan, screen)))
                        {
                            if (scanner.QuitAll) break;
                            // A pipe or socket in the tree: GNU reads one only when it is named. Opening it waited forever.
                            if (ready is null && readError is null && !BashFileSystem.IsPlainFile(entry.FullName)) continue;
                            SearchFile(entry.FullName, WalkDisplayName(shown, implicitRoot: operands.Count == 0, fp, entry.FullName),
                                nameInWalk, walked: true, noIgnore, () => readError is not null ? throw readError
                                    : ready ?? BashFileSystem.OpenRead(entry.FullName, plan.NoIndex ? null : entry.Listed));
                        }
                    }
                    else if (plan.Directories == GrepDirectories.Read)
                    {
                        if (!plan.NoMessages)
                            FileSystemHelpers.WriteBashError(_cmdlet, $"grep: {BashPath.ToShell(raw)}: Is a directory");
                        _operandReadError = true;
                        // GNU then goes on as with an empty file: -c prints its 0 and -L its name.
                        SearchFile(fp, shown, nameForOperands, walked: false, noIgnore, () => new MemoryStream([], writable: false));
                    }
                    continue;
                }
                if (File.Exists(fp) || FileSystemHelpers.IsNullDevice(fp))
                {
                    existed = true;
                    if (plan.Devices == GrepDevices.Skip && IsDeviceFile(fp)) continue;
                    SearchFile(fp, shown, nameForOperands, walked: false, noIgnore, () => BashFileSystem.OpenRead(fp));
                }
            }
            if (!existed)
            {
                // -s / --no-messages suppresses the diagnostic but still sets the failure code.
                if (!plan.NoMessages)
                    FileSystemHelpers.WriteBashError(_cmdlet, $"grep: {BashPath.ToShell(raw)}: No such file or directory");
                _operandReadError = true;
            }
        }

        int exit = scanner.QuitAll ? 0 : _operandReadError || StdinRefused ? 2 : scanner.AnyMatch ? 0 : 1;
        FileSystemHelpers.SetLastExitCode(_cmdlet, exit);
    }

    /// <summary>
    /// GNU's name for a file found by the recursive walk: the root as typed + <c>/</c> + the path below it
    /// (<c>grep -r x dir</c> -> <c>dir/a/b</c>; <c>dir/</c> does not double the slash; with no operand the
    /// implicit <c>.</c> root contributes nothing: <c>a/b</c>).
    /// </summary>
    internal static string WalkDisplayName(string shownRoot, bool implicitRoot, string rootFull, string file)
    {
        string rel = BashPath.ToShell(Path.GetRelativePath(rootFull, file));
        if (implicitRoot) return rel;
        if (shownRoot.EndsWith('/') || shownRoot.EndsWith('\\')) return shownRoot + rel;
        return shownRoot + "/" + rel;
    }

    private static Stream? ReadAhead(BashFileSystem.DirEntry file, InvokeBashGrepCommand.GrepArgs plan, SearchScreen? screen)
    {
        var bytes = BashFileSystem.TryReadAhead(file.FullName, plan.NoIndex ? null : file.Listed);
        // A file without a matching line is searched as an empty one; a binary one keeps its own rules.
        return screen is not null && !plan.InitialTab && bytes is MemoryStream ms && ms.TryGetBuffer(out var buffer)
            && !buffer.AsSpan().Contains((byte)0) && screen.RulesOut(buffer, plan.ByteOffset) ? new MemoryStream([], 0, 0, false, true) : bytes;
    }

    private static bool IsDeviceFile(string path)
    {
        if (FileSystemHelpers.IsNullDevice(path)) return true;
        try { return (new FileInfo(path).Attributes & FileAttributes.Device) != 0; }
        catch { return false; }
    }

    /// <summary>The <c>-</c> operand: the pipeline records collected in <see cref="AddStdin"/>.</summary>
    private void SearchStdinOperand(bool showName)
    {
        var scanner = _scanner;
        if (StdinRefused) return;
        scanner.Begin(_plan.Label ?? InvokeBashGrepCommand.StdinLabel, showName, startBinary: false, sizeHint: -1);
        var feeder = new GrepStdinFeeder(scanner, _plan.NullData);
        foreach (var record in _stdin)
            if (!feeder.Add(record, passOriginal: false)) break;
        if (!scanner.SourceDone) feeder.Flush();
        scanner.End();
    }

    /// <summary>
    /// Search one file. The binary probe (a NUL in the first 96 KiB) decides how a match is reported; files
    /// found by the recursive WALK that are binary stay skipped silently (ps-bash's default recursive prune —
    /// <c>PSBASH_SEARCH_NO_IGNORE</c> or <c>-a</c> searches them).
    /// </summary>
    private void SearchFile(string path, string shown, bool showName, bool walked, bool noIgnore, Func<Stream> open)
    {
        var scanner = _scanner;
        var plan = _plan;
        if (_cmdlet.RefusesOwnOutput(path, shown)) { _operandReadError = true; return; }
        bool failed = false;
        try
        {
            bool device = DevicePath.IsDevice(path);
            // One open serves the binary probe, the size and the text (a device or a pipe is only read, never probed).
            using var fs = device ? null : open();
            bool binary = false;
            if (fs is { CanSeek: true } && plan.Binary != GrepBinaryMode.Text && !plan.NullData)
            {
                binary = walked ? BashFileSystem.ProbeBinary(fs) : GrepIo.ProbeNul(fs);
                if (walked && binary && !noIgnore) return;
            }
            long size = !plan.InitialTab ? -1 : FileSystemHelpers.IsNullDevice(path) ? 0 : fs is { CanSeek: true } ? fs.Length : -1;

            FileHasMark = fs is { CanSeek: true } && StartsWithMark(fs);
            scanner.Begin(shown, showName, binary, size, typed: true);
            foreach (var (text, term) in fs is null
                         ? GrepIo.ReadRecords(path, plan.NullData, exact: plan.ByteOffset)
                         : GrepIo.ReadRecords(fs, plan.NullData, exact: plan.ByteOffset))
                if (!scanner.Feed(text, term, null)) break;
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex) || RegexTimeout.Is(ex)) throw;   // a timeout is no read error
            EmitGrepReadError(path, ex);
            failed = true;
        }
        if (!failed) scanner.End();
    }

    private static bool StartsWithMark(Stream fs)
    {
        Span<byte> head = stackalloc byte[3];
        long at = fs.Position;
        int n = fs.ReadAtLeast(head, 3, throwOnEndOfStream: false);
        fs.Position = at;
        return n == 3 && head.SequenceEqual("\uFEFF"u8);
    }

    private void EmitGrepReadError(string path, Exception ex)
    {
        string msg = FileSystemHelpers.ReadErrorMessage(ex);
        string normalized = BashPath.ToShell(path);
        FileSystemHelpers.WriteBashError(_cmdlet, $"grep: {normalized}: {msg}");
        _operandReadError = true;
        FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
    }

    /// <summary>
    /// Build the recursive-search filename predicate from the include/exclude/exclude-dir globs, or
    /// null when none were given (so the common case adds no per-file cost). Matches each glob against
    /// the file's BASE name (and, for exclude-dir, each ancestor directory name) case-sensitively,
    /// like GNU grep. Applied only to the recursive directory walk — explicitly-named files are always
    /// searched, per grep semantics.
    /// </summary>
    private static Func<string, bool>? BuildRecursiveFileFilter(
        List<string> includeGlobs, List<string> excludeGlobs, List<string> excludeDirGlobs)
    {
        if (includeGlobs.Count == 0 && excludeGlobs.Count == 0 && excludeDirGlobs.Count == 0)
            return null;

        // Compile once (cold path — LINQ is fine here). The returned predicate runs once PER FILE on
        // the recursive walk, so it uses hand foreach over these arrays, not `.Any(lambda)`: a
        // capturing lambda would allocate a fresh closure + enumerator on every file (GC pressure on
        // a 100k-file tree).
        var inc = includeGlobs.Select(g => WildcardPattern.Get(g, WildcardOptions.None)).ToArray();
        var exc = excludeGlobs.Select(g => WildcardPattern.Get(g, WildcardOptions.None)).ToArray();
        var excDir = excludeDirGlobs.Select(g => WildcardPattern.Get(g, WildcardOptions.None)).ToArray();

        return path =>
        {
            var name = Path.GetFileName(path);

            if (inc.Length > 0)
            {
                bool included = false;
                foreach (var g in inc) { if (g.IsMatch(name)) { included = true; break; } }
                if (!included) return false;
            }

            foreach (var g in exc) { if (g.IsMatch(name)) return false; }

            if (excDir.Length > 0)
            {
                var dir = Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(dir))
                {
                    var seg = Path.GetFileName(dir);
                    if (seg.Length > 0)
                        foreach (var g in excDir) { if (g.IsMatch(seg)) return false; }
                    var parent = Path.GetDirectoryName(dir);
                    if (parent == dir) break;
                    dir = parent;
                }
            }
            return true;
        };
    }
}
