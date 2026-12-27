using System.Text.RegularExpressions;
using static PsBash.Cmdlets.InvokeBashSedCommand;

namespace PsBash.Cmdlets;

/// <summary>What one sed address tests.</summary>
internal enum SedAddressKind
{
    /// <summary><c>N</c>: line N. As the end of a range, "through line N".</summary>
    Line,
    /// <summary><c>$</c>: the last input line.</summary>
    Last,
    /// <summary><c>FIRST~STEP</c>.</summary>
    Step,
    /// <summary><c>/re/</c>.</summary>
    Regex,
    /// <summary><c>+N</c>, only as the end of a range: N lines after its start.</summary>
    Plus,
    /// <summary><c>~N</c>, only as the end of a range: through the next line number that is a multiple of N.</summary>
    Multiple,
}

/// <summary>One address of a sed command, or with <see cref="End"/> the start of a range.</summary>
internal sealed class SedAddress
{
    public SedAddressKind Kind;
    /// <summary>The line number of <c>N</c>, the first line of <c>FIRST~STEP</c>, the N of <c>+N</c> and <c>~N</c>.</summary>
    public int Number;
    public int Step;
    /// <summary>The sed regex as typed (<c>--debug</c> lists it).</summary>
    public string? Pattern;
    /// <summary>The regex compiled when the script is parsed, with its <c>I</c> / <c>M</c> flags: what the engine matches with.</summary>
    public Regex? Rx;
    /// <summary>The second address, when this is a range.</summary>
    public SedAddress? End;
}

/// <summary>
/// Whether a command's address selects the current line: GNU sed 4.9's <c>match_address_p</c>, one object per command
/// with a range. The state moves only when the command is REACHED, and the regexes see the pattern space as it is then:
/// <c>s/3/z/;/3/,/6/d</c> never starts its range, and a range inside a <c>{ }</c> that is skipped does not move.
/// <list type="bullet">
/// <item><b>Outside</b>: the first address starts the range (a line number: that line or any later one, so a line
/// swallowed by <c>N</c> does not lose the range). An end that is already reached selects this line alone.</item>
/// <item><b>Inside</b>: every line, up to the end. The end regex is looked for from the line after the start.</item>
/// <item><b>Over</b>: a range that began at a line NUMBER does not begin again; any other goes back to Outside.</item>
/// </list>
/// </summary>
internal sealed class SedRange
{
    private enum State { Outside, Inside, Over }

    private readonly SedAddress _start;
    private readonly SedAddress _end;
    private State _state;
    private long _lastLine;   // Inside: the line the range ends on (Line, Plus and Multiple ends)

    public SedRange(SedAddress address)
    {
        _start = address;
        _end = address.End!;
        // `0,/re/`: inside from before the first line, so the regex may end the range on line 1.
        if (_start is { Kind: SedAddressKind.Line, Number: 0 }) _state = State.Inside;
    }

    /// <summary>The range goes on after the line just tested: a ranged <c>c</c> prints its text only when it does not.</summary>
    public bool IsOpen => _state == State.Inside;

    /// <param name="line">The current line number.</param>
    /// <param name="command">The command the range belongs to, handed on to <paramref name="matches"/>.</param>
    /// <param name="matches">Tests one plain address (never a range) against the current line and pattern space.</param>
    public bool Selects(int line, SedCommand command, Func<SedAddress, SedCommand, bool> matches)
    {
        if (_state == State.Inside)
        {
            switch (_end.Kind)
            {
                case SedAddressKind.Line:
                    if (line >= _lastLine) Close();
                    return line <= _lastLine;
                case SedAddressKind.Plus or SedAddressKind.Multiple:
                    if (line >= _lastLine) Close();
                    return true;
                case SedAddressKind.Last:
                    return true;   // nothing runs after the last line, so the range never has to close
                default:
                    if (matches(_end, command)) Close();
                    return true;
            }
        }

        bool numbered = _start.Kind == SedAddressKind.Line;
        if (_state == State.Over || !(numbered ? line >= _start.Number : matches(_start, command))) return false;

        switch (_end.Kind)
        {
            case SedAddressKind.Line:
                if (line >= _end.Number)
                {
                    Close();
                    return !numbered || line == _start.Number || line == _end.Number;
                }
                _lastLine = _end.Number;
                break;
            case SedAddressKind.Plus:
                if (_end.Number == 0) { Close(); return true; }
                _lastLine = (long)line + _end.Number;
                break;
            case SedAddressKind.Multiple:
                if (_end.Number == 0) { Close(); return true; }
                _lastLine = ((long)line / _end.Number + 1) * _end.Number;
                break;
            case SedAddressKind.Step:
                // Unlike a regex, `first~step` may end the range on the line that starts it (`4,0~4p` prints line 4).
                if (matches(_end, command)) { Close(); return true; }
                break;
        }
        _state = State.Inside;
        return true;
    }

    private void Close() => _state = _start.Kind == SedAddressKind.Line ? State.Over : State.Outside;
}

/// <summary>One address as it stands in a script. <see cref="Regex"/> is set for <see cref="SedAddressKind.Regex"/> only.</summary>
internal readonly record struct SedScannedAddress(SedAddressKind Kind, int Number, int Step, SedRegexAddress Regex, int End)
{
    /// <summary>
    /// The address at <paramref name="pos"/>, or false when none starts there. The ONE reader of the address grammar: the
    /// script splitter and the command parser both use it, so they cannot disagree about where a command begins.
    /// <c>+N</c> and <c>~N</c> are addresses only as the <paramref name="second"/> of a range. Blanks may stand around
    /// the <c>~</c> and after the <c>+</c>; a missing number is 0.
    /// </summary>
    public static bool TryRead(string s, int pos, bool second, out SedScannedAddress address)
    {
        address = default;
        if (pos >= s.Length) return false;
        if (SedDelimited.StartsRegexAddress(s, pos))
        {
            var regex = SedDelimited.ScanRegexAddress(s, pos);
            address = new(SedAddressKind.Regex, 0, 0, regex, regex.End);
            return true;
        }
        switch (s[pos])
        {
            case '$':
                address = new(SedAddressKind.Last, 0, 0, default, pos + 1);
                return true;
            case '+' or '~' when second:
                int count = ReadNumber(s, SkipBlanks(s, pos + 1), out int after);
                address = new(s[pos] == '+' ? SedAddressKind.Plus : SedAddressKind.Multiple, count, 0, default, after);
                return true;
            case >= '0' and <= '9':
                int number = ReadNumber(s, pos, out int end);
                int tilde = SkipBlanks(s, end);
                if (tilde >= s.Length || s[tilde] != '~')
                {
                    address = new(SedAddressKind.Line, number, 0, default, end);
                    return true;
                }
                int step = ReadNumber(s, SkipBlanks(s, tilde + 1), out end);
                // `first~0` is the line `first`, as a range's end too.
                address = new(step == 0 ? SedAddressKind.Line : SedAddressKind.Step, number, step, default, end);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The digits at <paramref name="pos"/> as a number (0 for none, the largest int for more than that).</summary>
    private static int ReadNumber(string s, int pos, out int end)
    {
        end = pos;
        while (end < s.Length && char.IsAsciiDigit(s[end])) end++;
        return end == pos ? 0 : int.TryParse(s.AsSpan(pos, end - pos), out int n) ? n : int.MaxValue;
    }

    private static int SkipBlanks(string s, int pos)
    {
        while (pos < s.Length && s[pos] is ' ' or '\t') pos++;
        return pos;
    }
}
