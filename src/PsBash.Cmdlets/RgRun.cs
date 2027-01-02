using System.Diagnostics;
using System.Management.Automation;
using System.Text.RegularExpressions;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// One <c>rg</c> run after its arguments are read: patterns, regex, inputs, search, stats, exit status. The search and
/// its lines are <see cref="RgSearcher"/>'s, the directory walk is <see cref="RgWalker"/>'s.
/// </summary>
internal sealed class RgRun
{
    private readonly PSCmdlet _cmdlet;
    private readonly InvokeBashRgCommand.RgArgs _plan;
    private readonly List<PSObject> _pipeline;
    private readonly Stopwatch _total = Stopwatch.StartNew();

    public RgRun(PSCmdlet cmdlet, InvokeBashRgCommand.RgArgs plan, List<PSObject> pipeline)
    {
        _cmdlet = cmdlet;
        _plan = plan;
        _pipeline = pipeline;
    }

    /// <summary>Where the rest of the work happens: patterns, regex, inputs, search, stats, exit status.</summary>
    public void Run()
    {
        var plan = _plan;
        var total = _total;
        var operands = plan.Operands;

        // ---- patterns: -e, -f, or the first operand (not with --files) ----
        var patterns = new List<string>(plan.Patterns);
        bool sawPatternFile = false;
        foreach (var pf in plan.PatternFiles)
        {
            sawPatternFile = true;
            if (!TryReadPatternFile(pf, patterns)) { FileSystemHelpers.SetLastExitCode(_cmdlet, 2); return; }
        }
        if (!plan.FilesList && patterns.Count == 0 && !sawPatternFile)
        {
            if (operands.Count == 0)
            {
                FileSystemHelpers.WriteBashError(_cmdlet, "rg: ripgrep requires at least one pattern to execute a search");
                FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
                return;
            }
            patterns.Add(operands[0]);
            operands.RemoveAt(0);
        }

        // ---- terminal-dependent defaults (see StdoutIsTerminal) ----
        bool tty = StdoutIsTerminal();
        // A pipe is the input even when nothing came through it: `true | rg x` finds nothing, and does not search the folder.
        bool pipelineMode = (_pipeline.Count > 0 || _cmdlet.MyInvocation.ExpectingInput) && operands.Count == 0 && !plan.FilesList;
        var colors = ColorEnabled(plan) ? new RgColors() : null;
        colors?.Apply(plan.ColorSpecs);

        var inputs = new List<RgFile>();
        bool pathError = false;
        bool multipleFiles = false;
        RgSource? stdinSource = null;

        // ---- inputs ----
        var types = plan.Types;
        var walkOpts = new RgWalker.Options
        {
            IncludeIgnored = plan.NoIgnore || BashFileSystem.DefaultFilteringDisabled(),
            IncludeHidden = plan.Hidden,
            Follow = plan.Follow,
            MaxDepth = plan.MaxDepth,
        };
        walkOpts.Accept = BuildAccept(plan, types);

        if (pipelineMode)
        {
            stdinSource = BuildStdinSource(plan);
        }
        else
        {
            var targets = operands.Count > 0 ? operands : new List<string> { "" };
            int fileTargets = 0;
            bool anyDir = false;
            var found = new List<RgFile>();
            foreach (var target in targets)
            {
                bool implicitRoot = target.Length == 0;
                string abs;
                try
                {
                    abs = FileSystemHelpers.ProviderPath(_cmdlet, 
                        implicitRoot ? "." : FileSystemHelpers.NormalizeOperandPath(target));
                }
                catch
                {
                    FileSystemHelpers.WriteBashError(_cmdlet, $"rg: {target}: No such file or directory (os error 2)");
                    pathError = true;
                    continue;
                }
                if (Directory.Exists(abs))
                {
                    anyDir = true;
                    foreach (var f in RgWalker.Walk(abs, implicitRoot ? "" : target, walkOpts))
                        found.Add(new RgFile(f.Abs, f.Display, false, plan.NoIndex ? null : f.Listed));
                }
                else if (File.Exists(abs) || FileSystemHelpers.IsNullDevice(abs))
                {
                    fileTargets++;
                    found.Add(new RgFile(abs, target, true, null));
                }
                else
                {
                    FileSystemHelpers.WriteBashError(_cmdlet, $"rg: {target}: No such file or directory (os error 2)");
                    pathError = true;
                }
            }
            multipleFiles = anyDir || fileTargets > 1;
            inputs = found;
            if (plan.SortKey is { } sk && sk != "none") inputs = SortInputs(inputs, sk, plan.SortReverse);
        }

        // ---- --files: list, no search ----
        if (plan.FilesList)
        {
            int printed = 0;
            foreach (var inp in inputs)
            {
                printed++;
                if (plan.Null) _cmdlet.WriteObject(BashRuntime.TextRecord(inp.Display + "\0", true));
                else _cmdlet.WriteObject(BashRuntime.NewBashObject(inp.Display));
            }
            FileSystemHelpers.SetLastExitCode(_cmdlet, pathError ? 2 : printed == 0 ? 1 : 0);
            return;
        }

        // ---- regex ----
        if (!TryBuildRegex(plan, patterns, out var regex, out var regexError))
        {
            FileSystemHelpers.WriteBashError(_cmdlet, regexError!);
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
            return;
        }

        // ---- settings ----
        bool vimgrep = plan.Vimgrep;
        bool lineNumbers = pipelineMode ? plan.LineNumberMode == true : plan.LineNumberMode ?? tty;
        bool heading = !vimgrep && (plan.HeadingMode ?? tty);
        bool showPath = pipelineMode
            ? plan.WithFilename == true
            : plan.WithFilename ?? (multipleFiles || vimgrep);
        bool json = plan.Json && !plan.CountOnly && !plan.CountMatches && !plan.FilesOnly && !plan.FilesWithout;
        var settings = new RgSettings
        {
            Regex = regex!,
            Invert = plan.Invert,
            Multiline = plan.Multiline,
            OnlyMatching = plan.OnlyMatching,
            Quiet = plan.Quiet,
            Json = json,
            Passthru = plan.Passthru,
            Trim = plan.Trim,
            Null = plan.Null,
            ByteOffset = plan.ByteOffset,
            Column = plan.Column,
            Vimgrep = vimgrep,
            CountOnly = plan.CountOnly,
            CountMatches = plan.CountMatches,
            FilesWith = plan.FilesOnly,
            FilesWithout = plan.FilesWithout,
            LineNumbers = lineNumbers,
            UseHeading = heading && showPath,
            ShowPath = showPath,
            Stats = plan.Stats,
            Replace = plan.Replace,
            Before = plan.Passthru ? int.MaxValue / 2 : plan.Before,
            After = plan.Passthru ? int.MaxValue / 2 : plan.After,
            MaxCount = plan.MaxCount,
            Colors = colors,
        };

        var stats = new RgStats();
        var searcher = new RgSearcher(settings, Sink, stats);
        var searching = new Stopwatch();
        bool anyMatch = false;
        bool neverMatch = patterns.Count == 0;   // an empty -f file matches nothing
        var read = new RgReadOptions
        {
            Text = plan.Text,
            SearchZip = plan.SearchZip,
            Exact = plan.ByteOffset || json,
        };
        if (plan.EncodingLabel is { } label && RgInput.TryResolveEncoding(label, out var enc, out var none, out _))
        {
            read.Encoding = enc;
            read.NoDecode = none;
        }

        // Each of these selects or prints something for lines that do not match, or matches across lines.
        var screen = plan.Invert || plan.Multiline ? null : new SearchScreen([regex!],
            SearchScreen.Literals(patterns, plan.Fixed, ignoreCase: plan.CaseMode is 'i' or 'S'));
        if (!neverMatch)
        {
            if (stdinSource is not null)
            {
                searching.Start();
                anyMatch = searcher.SearchOne(stdinSource);
                searching.Stop();
            }
            else
            {
                // Files are read and split into lines ahead of their turn; matching and output stay here, in order.
                foreach (var (inp, ready, readError) in OrderedParallel.Select(inputs, f => ReadAhead(f, read, screen)))
                {
                    if (!inp.Explicit && !ready.Done && readError is null && !BashFileSystem.IsPlainFile(inp.Abs)) continue; // a pipe, a socket
                    RgSource? src;
                    try
                    {
                        if (readError is not null) throw readError;
                        src = ready.Done ? ready.Source : RgInput.Read(inp.Abs, inp.Display, inp.Explicit, read, inp.Listed);
                    }
                    catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
                    {
                        FileSystemHelpers.WriteBashError(_cmdlet, $"rg: {inp.Display}: {ex.Message}");
                        pathError = true;
                        continue;
                    }
                    if (src is null) continue;
                    searching.Start();
                    bool m = searcher.SearchOne(src);
                    searching.Stop();
                    if (m) { anyMatch = true; if (plan.Quiet) break; }
                }
            }
        }

        if (json) searcher.WriteJsonSummary(total, searching.Elapsed);
        else if (plan.Stats) WriteStats(stats, searching.Elapsed, total.Elapsed);

        int exit = plan.Quiet && anyMatch ? 0 : pathError ? 2 : anyMatch ? 0 : 1;
        FileSystemHelpers.SetLastExitCode(_cmdlet, exit);
    }

    /// <summary>A file to search; <paramref name="Listed"/> is the directory listing's word on it, null to ask the file.</summary>
    private readonly record struct RgFile(string Abs, string Display, bool Explicit, ListedStamp? Listed);

    private void Sink(RgEmit e)
    {
        if (e.Original is PSObject po) _cmdlet.WriteObject(BashRuntime.PassTerminated(po));
        else if (e.File is not null && e.Line is not null) _cmdlet.WriteObject(BuildRgMatch(e.File, e.LineNumber, e.Line, e.Text));
        else if (e.Unterminated) _cmdlet.WriteObject(BashRuntime.TextRecord(e.Text, true));
        else _cmdlet.WriteObject(BashRuntime.NewBashObject(e.Text));
    }

    private bool ColorEnabled(InvokeBashRgCommand.RgArgs plan)
    {
        switch (plan.ColorWhen)
        {
            case "always" or "ansi": return true;
            case "never": return false;
        }
        var o = Environment.GetEnvironmentVariable("PSBASH_RG_COLOR")?.Trim();
        if (o is { Length: > 0 }) return BashRuntime.IsHostConfigTruthy("PSBASH_RG_COLOR");
        // "auto": a real terminal only (the launcher's PTY hand-off). PSBASH_RG_TTY alone is a LAYOUT override.
        return BashRuntime.IsHostConfigTruthy("PSBASH_PTY_ATTACHED");
    }

    /// <summary>Not <c>Done</c>: the file is large, a device or read by its own path, and is read when its turn comes.</summary>
    private static (bool Done, RgSource? Source) ReadAhead(RgFile f, RgReadOptions read, SearchScreen? screen)
    {
        if (f.Explicit || RgInput.ReadsWhole(f.Abs, read)) return default;
        var bytes = BashFileSystem.TryReadAhead(f.Abs, f.Listed);
        if (screen is not null && bytes is MemoryStream ms && ms.TryGetBuffer(out var buffer)
            && (read.Text || RgInput.FirstNul(buffer) < 0) && screen.RulesOut(buffer, read.Exact))
            return (true, new RgSource { Display = f.Display, ByteSize = buffer.Count });
        return bytes is not null
            ? (true, RgInput.Read(f.Abs, f.Display, f.Explicit, read, () => bytes))
            : default;
    }

    private void WriteStats(RgStats s, TimeSpan searching, TimeSpan total)
    {
        _cmdlet.WriteObject(BashRuntime.NewBashObject(""));
        foreach (var l in new[]
                 {
                     $"{s.Matches} matches", $"{s.MatchedLines} matched lines", $"{s.FilesWithMatch} files contained matches",
                     $"{s.Searches} files searched", $"{s.BytesPrinted} bytes printed", $"{s.BytesSearched} bytes searched",
                     $"{searching.TotalSeconds:F6} seconds spent searching", $"{total.TotalSeconds:F6} seconds",
                 })
            _cmdlet.WriteObject(BashRuntime.NewBashObject(l));
    }

    /// <summary>
    /// The walked-file filter: the repeatable <c>-g</c>/<c>--iglob</c> filename globs (a file must match one positive glob when
    /// any were given and none of the <c>!negated</c> ones; a positive glob match also OVERRIDES the <c>-t</c>/<c>-T</c> type
    /// selection, as ripgrep's overrides do), then the type selection. Explicitly named files bypass both.
    /// </summary>
    private static Func<string, bool>? BuildAccept(InvokeBashRgCommand.RgArgs plan, RgTypes.TypeSet types)
    {
        if (plan.Globs.Count == 0 && plan.IGlobs.Count == 0 && !types.Active) return null;
        var include = new List<WildcardPattern>();
        var exclude = new List<WildcardPattern>();
        foreach (var g in plan.Globs.Concat(plan.IGlobs))
        {
            if (g.StartsWith('!') && g.Length > 1) exclude.Add(WildcardPattern.Get(g.Substring(1), WildcardOptions.IgnoreCase));
            else include.Add(WildcardPattern.Get(g, WildcardOptions.IgnoreCase));
        }
        return path =>
        {
            string name = Path.GetFileName(path);
            foreach (var g in exclude) if (g.IsMatch(name)) return false;
            if (include.Count > 0)
            {
                foreach (var g in include) if (g.IsMatch(name)) return true;
                return false;
            }
            return types.Accepts(name);
        };
    }

    private static List<RgFile> SortInputs(List<RgFile> inputs, string key, bool reverse)
    {
        IEnumerable<RgFile> sorted = key switch
        {
            "path" => inputs.OrderBy(i => BashPath.ToShell(i.Display), StringComparer.Ordinal),
            "modified" => inputs.OrderBy(i => SafeTime(() =>
                i.Listed is { } l ? new DateTime(l.WriteTicks, DateTimeKind.Utc) : File.GetLastWriteTimeUtc(i.Abs))),
            "accessed" => inputs.OrderBy(i => SafeTime(() => File.GetLastAccessTimeUtc(i.Abs))),
            "created" => inputs.OrderBy(i => SafeTime(() => File.GetCreationTimeUtc(i.Abs))),
            _ => inputs,
        };
        var list = sorted.ToList();
        if (reverse) list.Reverse();
        return list;
    }

    private static DateTime SafeTime(Func<DateTime> f)
    {
        try { return f(); } catch { return DateTime.MinValue; }
    }

    private RgSource BuildStdinSource(InvokeBashRgCommand.RgArgs plan)
    {
        var src = new RgSource { Display = "<stdin>", IsStdin = true, Items = new List<object?>() };
        foreach (var item in _pipeline)
        {
            var pieces = BashRuntime.SplitRecord(item, out _);
            foreach (var sub in pieces)
            {
                src.Lines.Add(sub);
                src.Items.Add(pieces.Length == 1 ? item : null);
                src.ByteSize += RawBytes.GetByteCount(sub) + 1;
            }
        }
        return src;
    }

    /// <summary>Read <c>-f FILE</c> (one pattern per line; <c>-</c> = the pipeline). An unreadable file is fatal (exit 2).</summary>
    private bool TryReadPatternFile(string raw, List<string> dest)
    {
        if (raw == "-")
        {
            foreach (var item in _pipeline)
                foreach (var l in BashRuntime.SplitRecord(item, out _)) dest.Add(l.TrimEnd('\r'));
            return true;
        }
        string path;
        try { path = FileSystemHelpers.ProviderPath(_cmdlet, raw); }
        catch (Exception ex) when (ex is not PsBash.Core.NoTempFolderException) { path = raw; }
        try
        {
            foreach (var l in BashFileSystem.ReadLines(path)) dest.Add(l.TrimEnd('\r'));
            return true;
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            FileSystemHelpers.WriteBashError(_cmdlet, $"rg: {raw}: No such file or directory (os error 2)");
            return false;
        }
    }

    /// <summary>
    /// Build the single combined regex: patterns OR-ed, <c>-F</c> escaped, <c>-w</c> as <c>\b(?:…)\b</c>, <c>-x</c> as
    /// <c>^(?:…)$</c>, smart-case, POSIX classes translated, PCRE2 (<c>-P</c>) and Rust-isms mapped through
    /// <see cref="PcreToDotNet"/>. A literal <c>\n</c> in a pattern needs <c>-U</c>, as in ripgrep.
    /// </summary>
    private static bool TryBuildRegex(InvokeBashRgCommand.RgArgs plan, List<string> patterns, out Regex? regex, out string? error)
    {
        regex = null;
        error = null;
        if (patterns.Count == 0) { regex = new Regex("(?!)"); return true; }

        bool effectiveIgnore = plan.CaseMode switch
        {
            'i' => true,
            'S' => !patterns.Exists(PatternHasUpper),
            _ => false,
        };

        var parts = new List<string>(patterns.Count);
        foreach (var raw in patterns)
        {
            string pattern = raw;
            if (plan.Fixed) pattern = Regex.Escape(pattern);
            else
            {
                if (!plan.Multiline && HasLiteralNewlineEscape(pattern))
                {
                    error = "rg: the literal \"\\n\" is not allowed in a regex\n\nConsider enabling multiline mode with the --multiline flag (or -U for short).\nWhen multiline mode is enabled, new line characters can be matched.";
                    return false;
                }
                pattern = BashRuntime.TranslatePosixClasses(pattern);
                if (!PcreToDotNet.TryTranslate(pattern, plan.Pcre, out var translated, out var terr))
                {
                    error = plan.Pcre ? $"rg: PCRE2: error compiling pattern: {terr}" : $"rg: regex parse error: {terr}";
                    return false;
                }
                pattern = translated;
            }
            if (plan.WordRegexp) pattern = "\\b(?:" + pattern + ")\\b";
            if (plan.LineRegexp) pattern = "^(?:" + pattern + ")$";
            parts.Add(pattern);
        }
        string combined = parts.Count == 1 ? parts[0] : string.Join("|", parts.Select(p => "(?:" + p + ")"));

        var opts = RegexOptions.None;
        if (effectiveIgnore) opts |= RegexOptions.IgnoreCase;
        if (plan.Multiline) opts |= RegexOptions.Multiline;
        if (plan.DotAll) opts |= RegexOptions.Singleline;
        try
        {
            regex = new Regex(combined, opts);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = plan.Pcre ? $"rg: PCRE2: error compiling pattern: {ex.Message}" : $"rg: regex parse error: {ex.Message}";
            return false;
        }
    }

    /// <summary>An unescaped backslash-n in the pattern text (an even run of backslashes before the <c>n</c> is a literal backslash).</summary>
    private static bool HasLiteralNewlineEscape(string p)
    {
        for (int i = 0; i + 1 < p.Length; i++)
        {
            if (p[i] != '\\') continue;
            if (p[i + 1] == 'n') return true;
            i++;   // skip the escaped character
        }
        return false;
    }

    /// <summary>Smart-case test: does the raw pattern contain an uppercase letter?</summary>
    private static bool PatternHasUpper(string pattern)
    {
        foreach (var c in pattern)
        {
            if (char.IsUpper(c)) return true;
        }
        return false;
    }

    /// <summary>
    /// Is this output headed for a terminal? ripgrep keys its defaults (line numbers, headings) on
    /// it. The host process's own stdout is always a pipe/IPC frame, so the signal is the launcher's
    /// hand-off: <c>PSBASH_PTY_ATTACHED=1</c> (interactive shell under a PTY). <c>PSBASH_RG_TTY</c>
    /// (<c>1</c>/<c>0</c>) overrides the LAYOUT defaults (tests, wrappers that know better); colour has its own
    /// override <c>PSBASH_RG_COLOR</c> and otherwise follows only the real PTY signal. Known limit: an interactive
    /// <c>rg x | less</c> still counts as a terminal; <c>-c</c> one-shot runs never do.
    /// </summary>
    internal static bool StdoutIsTerminal()
    {
        var o = Environment.GetEnvironmentVariable("PSBASH_RG_TTY")?.Trim();
        if (o is { Length: > 0 })
            return BashRuntime.IsHostConfigTruthy("PSBASH_RG_TTY");
        return BashRuntime.IsHostConfigTruthy("PSBASH_PTY_ATTACHED");
    }

    /// <summary>
    /// Build a typed <c>PsBash.RgMatch</c> PSObject (oracle parity).
    /// </summary>
    private static PSObject BuildRgMatch(string fileName, int lineNumber, string line, string bashText)
    {
        var obj = new PSObject(4);
        obj.TypeNames.Insert(0, "PsBash.RgMatch");
        obj.Properties.Add(new PSNoteProperty("FileName", fileName), preValidated: true);
        obj.Properties.Add(new PSNoteProperty("LineNumber", lineNumber), preValidated: true);
        obj.Properties.Add(new PSNoteProperty("Line", line), preValidated: true);
        obj.Properties.Add(new PSNoteProperty("BashText", bashText), preValidated: true);
        return obj;
    }
}
