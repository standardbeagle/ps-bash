namespace PsBash.Core.Parser;

/// <summary>
/// Whether the PowerShell text emitted for ONE bash word is one command argument. PowerShell ends an argument in places
/// bash does not: after a leading quoted string (<c>'a'b</c>) or parenthesised expression (<c>(x)b</c>), and before a
/// <c>(</c>, <c>{</c> or <c>,</c> in a bare word (<c>a(x)</c>).
/// </summary>
internal static class PsArgumentText
{
    private static readonly System.Buffers.SearchValues<char> MemberChars =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_:.");

    /// <summary>
    /// True when <paramref name="text"/> is certainly more than one argument. Text this reader cannot follow to its end is
    /// not called split: the answer stops commands (<see cref="PsEmitter"/>, the word guard), so it must be proven.
    /// </summary>
    internal static bool IsSplit(string text)
    {
        if (text.Length == 0) return false;
        int i;
        switch (text[0])
        {
            case '\'' or '"':
                i = SkipQuoted(text, 0);
                return i > 0 && i < text.Length;
            case '{':
                i = SkipNested(text, 0);
                return i > 0 && i < text.Length; // `{}.bak`: the script block, then `.bak`
            case '(':
                i = SkipNested(text, 0);
                break;
            case '@' or '$' when text.Length > 1 && text[1] is '(' or '{' && !(text[0] == '$' && text[1] == '{'):
                i = SkipNested(text, 1);
                break;
            case '@' when text.Length > 1 && text[1] is '\'' or '"':
                return false; // a here-string
            default:
                return BareWordEnds(text);
        }
        if (i < 0) return false;
        // `(x).Name`, `(x)[0]`: still the same expression.
        return i < text.Length && text[i] is not ('.' or '[' or ':');
    }

    /// <summary>True when an unquoted, unescaped character ends the bare word before the text does.</summary>
    private static bool BareWordEnds(string text)
    {
        // `-x.y`, `-x[y`: a parameter name ends there. Any quote, escape or `$` before it makes the word an ordinary one.
        if (text.Length > 1 && text[0] == '-' && char.IsLetter(text[1])
            && text.AsSpan().IndexOfAny("'\"`$.[") is var stop and > 0 && text[stop] is '.' or '[')
            return true;
        int i = 0;
        while (i < text.Length)
        {
            switch (text[i])
            {
                case '`':
                    i += 2;
                    continue;
                case '\'' or '"':
                    i = SkipQuoted(text, i);
                    if (i < 0) return false;
                    continue;
                case '$' when i + 1 < text.Length && text[i + 1] is '(' or '{':
                    i = SkipNested(text, i + 1);
                    if (i < 0) return false;
                    continue;
                // A method call or an index on a variable: `$a.Split(' ')`, `$a[$i, 1]`.
                case '[' when text[0] == '$':
                case '(' when IsMethodCall(text.AsSpan(0, i)):
                    i = SkipNested(text, i);
                    if (i < 0) return false;
                    continue;
                case ' ' or '\t' or '\r' or '\n' or '(' or ')' or '{' or '}' or ',' or ';' or '|' or '&':
                    return true;
                default:
                    if (PsBuild.IsPowerShellBlank(text[i])) return true;
                    i++;
                    continue;
            }
        }
        return false;
    }

    /// <summary>
    /// True for <c>$a.Split</c>, <c>$env:x.Trim</c>: a variable and member names only. In <c>$HOME/a.b(x)</c> the parenthesis
    /// starts another argument.
    /// </summary>
    private static bool IsMethodCall(ReadOnlySpan<char> head)
        => head[0] == '$' && head.Contains('.') && head[1..].IndexOfAnyExcept(MemberChars) < 0;

    /// <summary>The index past the string that opens at <paramref name="open"/>, or -1 when it does not close. A doubled quote stays inside.</summary>
    private static int SkipQuoted(string text, int open)
    {
        char quote = text[open];
        for (int i = open + 1; i < text.Length;)
        {
            char c = text[i];
            if (c == quote)
            {
                if (i + 1 >= text.Length || text[i + 1] != quote) return i + 1;
                i += 2;
            }
            else if (quote == '"' && c == '`') i += 2;
            else if (quote == '"' && c == '$' && i + 1 < text.Length && text[i + 1] == '(')
            {
                i = SkipNested(text, i + 1);
                if (i < 0) return -1;
            }
            else i++;
        }
        return -1;
    }

    /// <summary>The index past the bracket matching the one at <paramref name="open"/>, or -1. Strings, here-strings and escapes are skipped.</summary>
    private static int SkipNested(string text, int open)
    {
        // A bracket counts only against its own kind: a bare operand may hold a lone `]` (`echo a]`).
        var openers = new System.Collections.Generic.Stack<char>();
        for (int i = open; i < text.Length;)
        {
            char c = text[i];
            if (c == '`') { i += 2; continue; }
            if (c == '@' && i + 2 < text.Length && text[i + 1] is '\'' or '"' && text[i + 2] is '\n' or '\r')
            {
                int end = text.IndexOf("\n" + text[i + 1] + "@", i + 2, System.StringComparison.Ordinal);
                if (end < 0) return -1;
                i = end + 3;
                continue;
            }
            if (c is '\'' or '"')
            {
                i = SkipQuoted(text, i);
                if (i < 0) return -1;
                continue;
            }
            if (c is '(' or '{' || c == '[' && text[open] == '[') openers.Push(c);
            else if (openers.Count > 0 && c == openers.Peek() switch { '(' => ')', '{' => '}', _ => ']' })
            {
                openers.Pop();
                if (openers.Count == 0) return i + 1;
            }
            i++;
        }
        return -1;
    }
}
