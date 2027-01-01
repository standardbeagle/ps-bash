namespace PsBash.Host.Runtime;

/// <summary>Console.Error for the duration of one framed command: every write becomes that command's stderr bytes.</summary>
internal sealed class SinkTextWriter(Action<string> sink) : TextWriter
{
    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
    [System.Diagnostics.CodeAnalysis.AllowNull] public override string NewLine { get => "\n"; set { } }   // bash writes LF; the frame carries exact bytes
    public override void Write(char value) => sink(value.ToString());
    public override void Write(string? value) { if (!string.IsNullOrEmpty(value)) sink(value); }
    public override void Write(char[] buffer, int index, int count) { if (count > 0) sink(new string(buffer, index, count)); }
    public override void WriteLine(string? value) => sink((value ?? "") + "\n");
}
