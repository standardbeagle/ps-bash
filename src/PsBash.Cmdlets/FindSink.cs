using System.Text;

namespace PsBash.Cmdlets;

/// <summary>Where a <c>-fprint</c>, <c>-fprint0</c>, <c>-fprintf</c> or <c>-fls</c> action writes: a file, or find's own stdout or stderr.</summary>
internal abstract class FindSink : IDisposable
{
    public abstract void Write(string text);
    public virtual void Dispose() { }
}

internal sealed class FindFileSink : FindSink
{
    private readonly StreamWriter _w;
    public FindFileSink(StreamWriter w) { _w = w; }
    public override void Write(string text) => _w.Write(text);
    public override void Dispose() => _w.Dispose();
}

/// <summary>/dev/stdout: complete lines are ordinary records, a trailing partial line is an exact-bytes record.</summary>
internal sealed class FindStdoutSink : FindSink
{
    private readonly InvokeBashFindCommand _cmd;
    public FindStdoutSink(InvokeBashFindCommand cmd) { _cmd = cmd; }
    public override void Write(string text)
    {
        int start = 0;
        while (true)
        {
            int nl = text.IndexOf('\n', start);
            if (nl < 0) break;
            _cmd.WriteLine(text.Substring(start, nl - start));
            start = nl + 1;
        }
        if (start < text.Length) _cmd.WriteExact(text.Substring(start));
    }
}

internal sealed class FindStderrSink : FindSink
{
    private readonly InvokeBashFindCommand _cmd;
    private readonly StringBuilder _pending = new();
    public FindStderrSink(InvokeBashFindCommand cmd) { _cmd = cmd; }
    public override void Write(string text)
    {
        _pending.Append(text);
        while (true)
        {
            var s = _pending.ToString();
            int nl = s.IndexOf('\n');
            if (nl < 0) break;
            FileSystemHelpers.WriteStderr(_cmd, s.Substring(0, nl));
            _pending.Remove(0, nl + 1);
        }
    }
    public override void Dispose() { if (_pending.Length > 0) FileSystemHelpers.WriteStderr(_cmd, _pending.ToString()); }
}
