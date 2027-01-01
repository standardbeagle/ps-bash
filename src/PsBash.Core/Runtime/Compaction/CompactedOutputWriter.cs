using PsBash.Core.Runtime.Ipc;

namespace PsBash.Core.Runtime.Compaction;

/// <summary>
/// Compact output of one command (docs/specs/compact-output.md): trades streaming for a bounded summary. Every frame
/// (BOTH stdout and stderr) is held in memory until the command finishes, then reduced by <see cref="FilterEngine"/> and
/// written to its own stream.
/// </summary>
internal sealed class CompactedOutputWriter
{
    // Intake caps (M6): FilterEngine reduces on EMIT, not intake, so without a
    // ceiling a high-volume command grows the held frames until the launcher OOMs. Crossing either
    // cap degrades the run to streaming (digest forfeited, memory bounded).
    private const int IntakeMaxFrames = 200_000;
    private const long IntakeMaxBytes = 32L * 1024 * 1024; // 32 MB

    private readonly string _command;
    private readonly string? _routeKey;
    private readonly Action<string, StreamTag> _streamFrame;
    private readonly List<OutputFrame> _frames = new();
    private long _bytes;
    private bool _streaming; // the intake cap was crossed: the rest of the command goes straight out

    public CompactedOutputWriter(string command, string? routeKey, Action<string, StreamTag> streamFrame)
    {
        _command = command;
        _routeKey = routeKey;
        _streamFrame = streamFrame;
    }

    /// <summary>How many frames are held and not yet written.</summary>
    public int Held => _frames.Count;

    public void Write(string text, StreamTag tag)
    {
        if (_streaming)
        {
            _streamFrame(text, tag);
            return;
        }
        _bytes += text.Length;
        _frames.Add(new OutputFrame(tag, text));
        if (_frames.Count <= IntakeMaxFrames && _bytes <= IntakeMaxBytes) return;

        Console.Error.Write("ps-bash: --compact-output exceeded its buffer cap; streaming the rest\n");
        foreach (var f in _frames) _streamFrame(f.Text, f.Stream);
        // Written: a later transport reset must not write them again as a partial digest.
        _frames.Clear();
        _streaming = true;
    }

    /// <summary>The command ended: write the digest of what is held. Nothing to do when the cap was crossed.</summary>
    public void Finish(int exitCode, bool timedOut)
    {
        if (_streaming) return;
        var compacted = FilterEngine.Apply(_command, exitCode, timedOut, _frames, FilterLibrary.ResolveActive(), routeKey: _routeKey);
        foreach (var frame in compacted.Frames) _streamFrame(frame.Text, frame.Stream);
        if (compacted.FailureCut && TryWriteFailureTee(_command, _frames) is { } teePath)
            _streamFrame(FilterEngine.FullCopyNote(compacted.Frames, teePath), StreamTag.Stdout);
    }

    /// <summary>
    /// The connection broke: write a partial digest, so the output collected so far is seen and not silently dropped.
    /// Best effort: a failure here must not mask the transport reset.
    /// </summary>
    public void FlushPartial()
    {
        if (_frames.Count == 0) return;
        try { Finish(125, timedOut: false); }
        catch { /* partial flush is best-effort */ }
    }

    internal static string? TryWriteFailureTee(string command, IReadOnlyList<OutputFrame> frames)
    {
        try
        {
            var dir = Path.Combine(PsBashRuntimeDirectory.EnsureDirectory(), "tee");
            Directory.CreateDirectory(dir);
            var leaf = FilterEngine.SplitCommand(command).Command;
            var safe = string.Concat((string.IsNullOrWhiteSpace(leaf) ? "command" : leaf)
                .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            var path = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fffffff}_{safe}.log");
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, RawBytes.Encoding);
            foreach (var frame in frames) writer.Write(frame.Text);
            return path;
        }
        catch
        {
            return null;
        }
    }
}
