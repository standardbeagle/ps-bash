using System.Management.Automation;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// GNU quotes an operand AS TYPED in every diagnostic (<c>cat: nosuchfile: No such file or
/// directory</c>), never the resolved full path. Readers resolve operands against PowerShell's
/// location before touching the file, so their messages were built from the full path. This is the
/// ONE place that maps a path in a message back to the operand: <see cref="FileSystemHelpers.WriteStderr"/>
/// (the sink every cmdlet diagnostic goes through) calls <see cref="Rewrite"/>.
/// <list type="number">
/// <item>An operand a cmdlet resolved through <see cref="FileSystemHelpers.ResolveOperandPaths"/> /
/// <see cref="FileSystemHelpers.ResolveOperands"/> was <see cref="Remember"/>ed (resolved path →
/// text as typed, so <c>./x</c> stays <c>./x</c>); its resolved path in the message becomes that text.</item>
/// <item>Any other path below the working directory (a cmdlet that resolves on its own) loses the
/// directory prefix: relative, forward slashes.</item>
/// </list>
/// Where GNU prints the name with <c>quotef</c> (<see cref="QuotesNames"/>), it is quoted here too
/// (<c>cat: 'a*': ...</c>, <c>cat: '': ...</c>): <see cref="GnuQuote.IfNeeded"/>.
/// A path that is already as typed (a mutator's message, an absolute operand outside the working
/// directory) contains no unmapped cwd prefix and passes through untouched.
/// </summary>
internal static class OperandDisplay
{
    private sealed class Names
    {
        public readonly Dictionary<string, string> ResolvedToTyped = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Typed = new(StringComparer.OrdinalIgnoreCase);
    }

    // Per cmdlet INSTANCE: a fresh invocation starts clean, and the table dies with the cmdlet.
    private static readonly ConditionalWeakTable<PSCmdlet, Names> Table = new();

    private static string Key(string path) => BashPath.ToShell(path).TrimEnd('/');

    /// <summary>Record that <paramref name="resolved"/> is what the user typed as <paramref name="typed"/>.</summary>
    public static void Remember(PSCmdlet cmdlet, string resolved, string typed)
    {
        if (string.IsNullOrEmpty(resolved) || string.IsNullOrEmpty(typed)) return;
        var names = Table.GetOrCreateValue(cmdlet);
        names.ResolvedToTyped[Key(resolved)] = typed;
        names.Typed.Add(Key(typed));
    }

    /// <summary><paramref name="message"/> with every resolved path shown as the operand was typed.</summary>
    public static string Rewrite(PSCmdlet cmdlet, string message)
    {
        if (message.Length == 0) return message;
        string? cwd;
        try { cwd = SessionDirectory.StartOf(cmdlet.SessionState); }
        catch { return message; } // non-filesystem location / no session state
        if (string.IsNullOrEmpty(cwd)) return message;

        Table.TryGetValue(cmdlet, out var names);
        int done = QuoteName(message, names, out string quoted);
        return quoted + PathInMessage(cwd).Replace(message[done..], m =>
            message.AsSpan(0, done + m.Index).EndsWith(SessionDirectory.FolderGoneException.Says, StringComparison.Ordinal)
                ? m.Value : Display(m.Value, m.Groups["rest"].Value, names));
    }

    /// <summary>The coreutils commands that name a file with <c>quotef</c> after <c>CMD: </c>. Those that always quote it
    /// (<c>head: cannot open 'x'</c>) and the tools outside coreutils (grep, sed, gzip: the bare name) are not here.</summary>
    private static readonly HashSet<string> QuotesNames = new(StringComparer.Ordinal)
    {
        "base64", "cat", "comm", "cut", "expand", "fold", "join", "md5sum", "nl", "od", "paste", "sha1sum", "sha256sum",
        "sort", "unexpand", "uniq", "wc",
    };

    /// <summary>
    /// For a message <c>CMD: NAME: why</c> of a <see cref="QuotesNames"/> command, <paramref name="quoted"/> is its start up
    /// to and with NAME, as typed and quoted; the result is how much of the message that covers (0: no operand there).
    /// NAME is looked up, longest first, because it may itself hold <c>": "</c> or a space.
    /// </summary>
    private static int QuoteName(string message, Names? names, out string quoted)
    {
        quoted = string.Empty;
        int start = message.IndexOf(": ", StringComparison.Ordinal);
        if (start < 0 || !QuotesNames.Contains(message[..start])) return 0;
        start += 2;
        const string sortPrefix = "cannot read: ";
        if (message.StartsWith("sort: ", StringComparison.Ordinal) && message.AsSpan(start).StartsWith(sortPrefix, StringComparison.Ordinal)) start += sortPrefix.Length;

        for (int end = message.LastIndexOf(": ", StringComparison.Ordinal); end >= start;
             end = end == 0 ? -1 : message.LastIndexOf(": ", end - 1, StringComparison.Ordinal))
        {
            string name = message[start..end];
            if (name.Length > 0)
            {
                if (names is null) continue;
                if (names.ResolvedToTyped.TryGetValue(Key(name), out var typed)) name = typed;
                else if (!names.Typed.Contains(Key(name))) continue;
            }
            quoted = message[..start] + GnuQuote.IfNeeded(name);
            return end;
        }
        return 0;
    }

    private static string Display(string full, string rest, Names? names)
    {
        string key = Key(full);
        if (names is not null)
        {
            if (names.ResolvedToTyped.TryGetValue(key, out var typed)) return typed;
            // Already the operand as typed (an absolute operand inside the working directory).
            if (names.Typed.Contains(key)) return full;
        }
        return rest.Length == 0 ? "." : BashPath.ToShell(rest);
    }

    // cwd (either slash style, case-insensitive on Windows) then an optional separator + remainder
    // that runs to the closing quote (’ of GnuQuote.Locale before a ": ") / ": " / whitespace / end of message.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> Patterns = new();

    private static Regex PathInMessage(string cwd)
    {
        var dir = cwd.Length > 1 ? cwd.TrimEnd('\\', '/') : cwd;
        if (Patterns.TryGetValue(dir, out var cached)) return cached;
        if (Patterns.Count > 64) Patterns.Clear(); // a script that cds through many directories
        var sb = new StringBuilder();
        var parts = dir.Split('\\', '/');
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append(@"[\\/]");
            sb.Append(Regex.Escape(parts[i]));
        }
        var options = RegexOptions.CultureInvariant;
        if (OperatingSystem.IsWindows()) options |= RegexOptions.IgnoreCase;
        // The cwd must start a path token (not sit inside a longer one), and end at a separator or
        // delimiter so /tmp/abc does not match inside /tmp/abcd.
        var re = new Regex(
            @"(?<![\w.\-])" + sb + @"(?:[\\/](?<rest>[^'`\r\n]*?))?(?=['`]|’?: |\s|$)",
            options);
        Patterns[dir] = re;
        return re;
    }
}
