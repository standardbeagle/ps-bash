using System.Buffers;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// Tells, on a read-ahead thread and without a string per line, that no line of a file can match, so the search can treat
/// the file as having no lines. Never wrong in that direction; "may match" sends the file through the ordinary search.
/// </summary>
internal sealed class SearchScreen
{
    private static readonly SearchValues<char> Special = SearchValues.Create("\\^$.|?*+()[]{}#\r\n");

    private readonly byte[][]? _literals;
    private readonly IReadOnlyList<Regex> _regexes;
    private readonly ConcurrentBag<Regex[]> _idle = new();   // a Regex shared by threads allocates a runner per contended call

    /// <param name="regexes">The search's own regexes: a line is selected when one of them matches it.</param>
    /// <param name="literals">The patterns as typed when each is a case-sensitive plain string (or fixed), else null.</param>
    internal SearchScreen(IReadOnlyList<Regex> regexes, IReadOnlyList<string>? literals)
    {
        _regexes = regexes;
        _literals = literals?.Select(RawBytes.GetBytes).ToArray();
    }

    /// <summary>The patterns, when every one of them can only match text that contains it.</summary>
    internal static IReadOnlyList<string>? Literals(IReadOnlyList<string> patterns, bool fixedString, bool ignoreCase)
    {
        if (ignoreCase) return null;
        foreach (var p in patterns)
            if (fixedString ? p.AsSpan().IndexOfAny('\r', '\n') >= 0 : p.AsSpan().IndexOfAny(Special) >= 0) return null;
        return patterns;
    }

    /// <summary>True when no line of <paramref name="bytes"/>, read as <see cref="BashFileSystem.ReadTextLines(Stream, bool)"/> reads it, can match.</summary>
    internal bool RulesOut(ReadOnlySpan<byte> bytes, bool exact)
    {
        if (!exact && BashFileSystem.HasUtf16Bom(bytes)) return false;
        if (_literals is { } literals)
        {
            foreach (var literal in literals)
                if (bytes.IndexOf(literal) >= 0) return false;
            return true;
        }
        if (!exact && bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];

        var chars = ArrayPool<char>.Shared.Rent(bytes.Length + 1);
        if (!_idle.TryTake(out var regexes))
            regexes = _regexes.Select(r => new Regex(r.ToString(), r.Options, r.MatchTimeout)).ToArray();
        try
        {
            ReadOnlySpan<char> rest = chars.AsSpan(0, RawBytes.Encoding.GetChars(bytes, chars));
            while (!rest.IsEmpty)
            {
                int nl = rest.IndexOf('\n');
                var line = nl < 0 ? rest : rest[..nl];
                if (!exact && nl > 0 && line[^1] == '\r') line = line[..^1];
                foreach (var regex in regexes)
                    if (regex.IsMatch(line)) return false;
                rest = nl < 0 ? default : rest[(nl + 1)..];
            }
            return true;
        }
        catch (RegexMatchTimeoutException) { return false; }   // the search itself reports it
        finally
        {
            _idle.Add(regexes);
            ArrayPool<char>.Shared.Return(chars);
        }
    }
}
