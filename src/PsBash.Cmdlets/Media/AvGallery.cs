using System.Globalization;
using System.Management.Automation;

namespace PsBash.Cmdlets.Media;

/// <summary>
/// The decision logic behind <c>avtui</c>, the interactive media gallery: which key means what, and
/// what each action actually does to the focused row. Kept separate from the Strata render loop (and
/// free of any Strata reference) so the keymap and the produce-an-artifact actions are unit-testable
/// without a terminal — the same split <c>psgit</c> / <c>gtui</c> uses.
/// </summary>
internal static class AvGallery
{
    /// <summary>An action the gallery takes for a keypress.</summary>
    public enum AvTuiAction
    {
        None,
        Up,
        Down,
        ToggleExpand,
        Screenshot,
        Gif,
        Clip,
        Refresh,
        Quit,
    }

    /// <summary>avtui's usage text (<c>avtui --help</c>).</summary>
    public const string Usage =
        "Usage: avtui [DIR | FILE]\n" +
        "An interactive gallery of the media files in DIR (default: the current directory), newest first.\n" +
        "  j/k, Up/Down     move            PgUp/PgDn, Home/End  page, first/last\n" +
        "  Enter, Space     show the row's full probe detail\n" +
        "  s                screenshot from the middle of the clip  (NAME-shot-TIME.png)\n" +
        "  g                5-second demo GIF                       (NAME-demo.gif)\n" +
        "  c                10-second browser-safe MP4              (NAME-demo.mp4)\n" +
        "  r                rescan\n" +
        "  q, Esc, Ctrl+C   quit (Esc or q also cancels a running capture)\n" +
        "A capture never replaces a file: an existing NAME-demo.mp4 makes it NAME-demo-2.mp4.\n" +
        "Needs ffmpeg/ffprobe on PATH and a terminal on stdin and stdout.";

    /// <summary>Map a keystroke to a gallery action (pure — unit-tested; the loop wiring is not).</summary>
    public static AvTuiAction Decide(ConsoleKey key, char ch) => (key, ch) switch
    {
        (ConsoleKey.Q, _) or (ConsoleKey.Escape, _) => AvTuiAction.Quit,
        (ConsoleKey.DownArrow, _) or (_, 'j') => AvTuiAction.Down,
        (ConsoleKey.UpArrow, _) or (_, 'k') => AvTuiAction.Up,
        (ConsoleKey.Enter, _) or (ConsoleKey.Spacebar, _) => AvTuiAction.ToggleExpand,
        (_, 's') => AvTuiAction.Screenshot,
        (_, 'g') => AvTuiAction.Gif,
        (_, 'c') => AvTuiAction.Clip,
        (_, 'r') => AvTuiAction.Refresh,
        _ => AvTuiAction.None,
    };

    /// <summary>The outcome of a gallery action, as the footer line reports it.</summary>
    public sealed record ActionResult(bool Ok, string Message, string? OutputPath = null);

    /// <summary>
    /// The plan an action runs for the focused media row, or a refusal. Defaults are chosen so a single keystroke
    /// yields something immediately useful: a still from the middle of the clip, a 5-second GIF / 10-second clip from
    /// the start. <b>Never replaces a file</b>: the output is the first free name of <c>clip-demo.mp4</c>,
    /// <c>clip-demo-2.mp4</c>, <c>clip-demo-3.mp4</c>…, and ffmpeg runs with <c>-n</c>, so a file that appears at
    /// that name in the meantime fails the action instead of being overwritten.
    /// </summary>
    public static (AvPlan? Plan, string? Refusal) PlanFor(AvTuiAction action, PSObject? row, Func<string, bool>? exists = null)
    {
        var path = row?.Properties["Path"]?.Value?.ToString();
        if (string.IsNullOrEmpty(path))
        {
            return (null, "no file selected");
        }

        var kind = row?.Properties["class"]?.Value?.ToString() ?? "unknown";
        if (kind == Unreadable)
        {
            return (null, $"{Path.GetFileName(path)} could not be read by ffprobe");
        }

        if (kind is "audio" or "unknown")
        {
            return (null, $"{Path.GetFileName(path)} has no video track");
        }

        var duration = Duration(row);
        var middle = duration > 0 ? duration / 2 : 0;
        AvPlan? plan = action switch
        {
            AvTuiAction.Screenshot => FfmpegPlan.Shot(
                path, middle, FfmpegPlan.FreeOutput(FfmpegPlan.DefaultOutput(path, "shot", ".png", middle), exists)),
            AvTuiAction.Gif => FfmpegPlan.Gif(
                path, from: 0, duration: Window(duration, 5), fps: 12, width: 800,
                output: FfmpegPlan.FreeOutput(FfmpegPlan.DefaultOutput(path, "demo", ".gif"), exists)),
            AvTuiAction.Clip => FfmpegPlan.Clip(
                path, from: 0, duration: Window(duration, 10), width: 0, crf: 22, mute: false,
                output: FfmpegPlan.FreeOutput(FfmpegPlan.DefaultOutput(path, "demo", ".mp4"), exists)),
            _ => null,
        };

        return plan is null ? (null, "nothing to do") : (FfmpegPlan.NoClobber(plan), null);
    }

    /// <summary>
    /// Run one produce-an-artifact action against the focused media row (see <see cref="PlanFor"/>).
    /// <paramref name="stop"/> cancels a running encode (the gallery's Esc / q while it works) and kills ffmpeg.
    /// </summary>
    public static ActionResult Act(AvTuiAction action, PSObject? row, string? workingDir, CancellationToken stop = default)
    {
        var (plan, refusal) = PlanFor(action, row);
        if (plan is null)
        {
            return new ActionResult(false, refusal ?? "nothing to do");
        }

        try
        {
            var result = AvRunner.RunPlan(plan, workingDir, stop);
            if (stop.IsCancellationRequested)
            {
                TryDelete(plan.OutputPath); // a half-written artifact is not one
                return new ActionResult(false, $"{plan.Kind}: cancelled");
            }

            if (result.TimedOut)
            {
                return new ActionResult(false, $"{plan.Kind}: timed out");
            }

            if (result.ExitCode != 0)
            {
                var line = (result.Stderr ?? string.Empty).Replace("\r\n", "\n").Split('\n')
                    .FirstOrDefault(l => l.Length > 0) ?? $"exit {result.ExitCode}";
                return new ActionResult(false, $"{plan.Kind}: {line}");
            }

            return new ActionResult(true, $"wrote {Path.GetFileName(plan.OutputPath)}", plan.OutputPath);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new ActionResult(false, "ffmpeg is not on PATH (install ffmpeg)");
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            return new ActionResult(false, (ex.InnerException ?? ex).Message);
        }
    }

    /// <summary>The <c>class</c> of a row for a media file ffprobe could not read: listed, never acted on.</summary>
    public const string Unreadable = "unreadable";

    /// <summary>The gallery's rows, how many files were found, and why the list is empty when it must say so.</summary>
    public sealed record MediaScan(List<PSObject> Rows, string? Error);

    /// <summary>Probes run at once (each is a short ffprobe child): enough to hide process start-up, bounded so a big
    /// folder does not fork a hundred children.</summary>
    internal static int ProbeParallelism => Math.Clamp(Environment.ProcessorCount, 2, 8);

    /// <summary>
    /// Probe every media file under <paramref name="target"/> (plus <paramref name="extra"/> files, the artifacts
    /// this session wrote, so a gallery opened on one file still lists what it made) into <c>PsBash.MediaInfo</c>
    /// rows, newest first. Probes run in parallel (<see cref="ProbeParallelism"/>); <paramref name="progress"/> gets
    /// the number done so far. A file ffprobe cannot read is listed as <see cref="Unreadable"/>. A missing target or
    /// a missing ffprobe is reported as the scan's error instead of an empty list.
    /// </summary>
    public static MediaScan FetchMedia(
        string target, string? workingDir, IEnumerable<string>? extra = null, Action<int, int>? progress = null,
        CancellationToken stop = default)
    {
        if (!File.Exists(target) && !Directory.Exists(target))
        {
            return new MediaScan(new List<PSObject>(), $"{target}: No such file or directory");
        }

        var paths = AvRunner.ScanMedia(target).ToList();
        var known = new HashSet<string>(paths, StringComparer.Ordinal);
        var added = false;
        foreach (var p in extra ?? Array.Empty<string>())
        {
            if (File.Exists(p) && known.Add(p))
            {
                paths.Add(p);
                added = true;
            }
        }

        if (added)
        {
            paths = paths.OrderByDescending(p => SafeWriteTime(p)).ToList();
        }

        var rows = new PSObject?[paths.Count];
        var done = 0;
        var noProbe = 0;
        try
        {
            Parallel.For(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = ProbeParallelism, CancellationToken = stop }, i =>
            {
                if (Volatile.Read(ref noProbe) != 0)
                {
                    return;
                }

                try
                {
                    var r = AvRunner.RunPlan(FfmpegPlan.Probe(paths[i]), workingDir);
                    var summary = r.ExitCode == 0 ? FfprobeReport.Parse(paths[i], r.Stdout) : null;
                    rows[i] = summary is not null
                        ? InvokeBashFfmpegCommand.ToMediaInfo(summary)
                        : UnreadableRow(paths[i], FirstLine(r.Stderr) ?? (r.TimedOut ? "probe timed out" : "not a media file"));
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    Interlocked.Exchange(ref noProbe, 1);
                }
                catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
                {
                    rows[i] = UnreadableRow(paths[i], ex.Message);
                }

                progress?.Invoke(Interlocked.Increment(ref done), paths.Count);
            });
        }
        catch (OperationCanceledException)
        {
            // quit while probing: whatever finished is the list
        }

        if (noProbe != 0)
        {
            return new MediaScan(new List<PSObject>(), "ffprobe is not on PATH (install ffmpeg: winget install Gyan.FFmpeg, brew install ffmpeg, apt install ffmpeg)");
        }

        return new MediaScan(rows.Where(r => r is not null).Select(r => r!).ToList(), null);
    }

    /// <summary>A listed-but-unusable row for a file ffprobe could not read.</summary>
    internal static PSObject UnreadableRow(string path, string reason)
    {
        var o = new PSObject();
        o.TypeNames.Insert(0, "PsBash.MediaInfo");
        var name = Path.GetFileName(path);
        o.Properties.Add(new PSNoteProperty("Path", path));
        o.Properties.Add(new PSNoteProperty("Name", name));
        o.Properties.Add(new PSNoteProperty("Error", reason));
        o.Properties.Add(new PSNoteProperty("class", Unreadable));
        o.Properties.Add(new PSNoteProperty("BashText", $"{name}  (unreadable: {reason})"));
        return o;
    }

    private static DateTime SafeWriteTime(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try { File.Delete(path); }
        catch { /* best effort: leave it for the user */ }
    }

    private static string? FirstLine(string? text)
        => (text ?? string.Empty).Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);

    /// <summary>A clip window that never exceeds what the source actually has.</summary>
    internal static double Window(double duration, double requested)
        => duration > 0 ? Math.Min(duration, requested) : requested;

    private static double Duration(PSObject? row)
    {
        var raw = row?.Properties["Duration"]?.Value;
        return raw switch
        {
            double d => d,
            int i => i,
            long l => l,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) => p,
            _ => 0,
        };
    }
}
