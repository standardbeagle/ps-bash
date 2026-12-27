using System.Text.RegularExpressions;
using PsBash.Core.Runtime.Ipc;

namespace PsBash.Core.Runtime.Compaction;

/// <summary>A piece of output tagged with the stream it came from.</summary>
public readonly record struct OutputFrame(StreamTag Stream, string Text);

/// <summary>Text primitives of the compaction layer: frames to lines, runs of equal lines, ANSI stripping.</summary>
internal static class CompactionText
{
    /// <summary>One output line, with the line end it had: <c>\n</c>, <c>\r\n</c>, or none.</summary>
    internal readonly record struct Line(StreamTag Stream, string Text, string End = "\n");

    // CSI / SGR escape sequences (colour, cursor moves). Bounded, linear — no ReDoS risk.
    private static readonly Regex AnsiPattern =
        new(@"\x1b\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

    /// <summary>
    /// The lines of the output. A frame need not hold whole lines: text without a newline goes on in the next frame of
    /// the same stream (<c>printf a; printf b</c> is one line).
    /// </summary>
    internal static List<Line> SplitFrames(IReadOnlyList<OutputFrame> frames)
    {
        var lines = new List<Line>();
        foreach (var frame in frames)
        {
            string text = frame.Text;
            for (int start = 0; start < text.Length;)
            {
                int nl = text.IndexOf('\n', start);
                int stop = nl < 0 ? text.Length : nl;
                string end = nl < 0 ? "" : "\n";
                if (nl > start && text[nl - 1] == '\r') { stop--; end = "\r\n"; }
                string piece = text[start..stop];
                if (lines.Count > 0 && lines[^1] is { End: "" } open && open.Stream == frame.Stream)
                    lines[^1] = new Line(frame.Stream, open.Text + piece, end);
                else
                    lines.Add(new Line(frame.Stream, piece, end));
                start = nl < 0 ? text.Length : nl + 1;
            }
        }
        return lines;
    }

    /// <summary>
    /// A run of equal lines becomes its first line and <c>[the line above N more times]</c>, where that is shorter.
    /// </summary>
    internal static List<Line> CollapseRuns(List<Line> lines)
    {
        var result = new List<Line>(lines.Count);
        for (int i = 0; i < lines.Count;)
        {
            int next = i + 1;
            while (lines[i].End.Length > 0 && next < lines.Count && lines[next] == lines[i]) next++; // `.` and `.` are no two lines
            result.Add(lines[i]);
            string marker = $"[the line above {next - i - 1} more times]";
            if ((next - i - 1) * (lines[i].Text.Length + 1) > marker.Length + 1)
                result.Add(new Line(lines[i].Stream, marker));
            else
                result.AddRange(lines[(i + 1)..next]);
            i = next;
        }
        return result;
    }

    internal static string StripAnsi(string value) => AnsiPattern.Replace(value, string.Empty);
}
