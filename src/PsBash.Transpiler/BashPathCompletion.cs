namespace PsBash.Core;

/// <summary>
/// Filename completion for a bash command line, as readline's default completion does it: the word under the cursor
/// read with bash's quoting, completed against the filesystem, and written back quoted so the line still means the
/// path. A pure function of the line, a working directory and a home directory, so every host that edits a bash line
/// (an embedding terminal's command bar, a line editor) completes the same word the same way.
///
/// <list type="bullet">
///   <item>Which words are paths (<see cref="WordAt"/>): every argument, a redirect target (<c>&gt; out</c>,
///   <c>2&gt;/tmp/x</c>, <c>&lt;in</c>), the value of an assignment (<c>X=/us</c>) or of a <c>--opt=</c>, and a command
///   word that names a file (<c>./run</c>, <c>/usr/bin/x</c>, <c>~/bin/x</c>). Not a flag (<c>-l</c>), a variable
///   (<c>$HO</c>), a command substitution, or a bare command name: those are the host's other completers'.</item>
///   <item>Where they resolve: <c>~</c> and <c>~/x</c> against <c>home</c> (unquoted only, as bash expands them), a
///   relative path against <c>cwd</c>. The <c>~</c> is kept as typed.</item>
///   <item>What is offered: entries starting with the typed name (case-sensitive; case-insensitive when nothing matches
///   exactly), dot-files only when the name typed starts with <c>.</c>; directories only after <c>cd</c>,
///   <c>pushd</c>, <c>rmdir</c> and <c>z</c>; directories and executables in the command position.</item>
///   <item>How they are written: in the quoting the word was started in — <c>my\ file</c> unquoted, <c>'my file'</c>,
///   <c>"my file"</c>. A directory ends in <c>/</c> and leaves the quote open so the next Tab goes on into it; a file
///   closes the quote and is followed by a space, so the next argument can be typed.</item>
/// </list>
/// </summary>
public static class BashPathCompletion
{
    /// <summary>Commands whose argument is a directory (bash's <c>complete -d</c> set, and the smart cd's <c>z</c>).</summary>
    private static readonly HashSet<string> DirectoryCommands = new(StringComparer.Ordinal) { "cd", "pushd", "rmdir", "z" };

    /// <summary>
    /// Completes the word at <paramref name="cursor"/> as a path. Null when that word is not a path (see
    /// <see cref="WordAt"/>): the caller's other completers own it. An empty candidate list means a path with no
    /// match. At most <paramref name="maxCandidates"/> candidates, ordinal order; <see cref="BashPathCompletions.Truncated"/>
    /// says when there were more.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="cursor">The caret, 0..<c>line.Length</c>.</param>
    /// <param name="cwd">The directory a relative path resolves against (the session's, not the process's).</param>
    /// <param name="home">What <c>~</c> means; null leaves a <c>~</c> word uncompleted.</param>
    /// <param name="maxCandidates">The most candidates returned.</param>
    public static BashPathCompletions? Complete(string line, int cursor, string cwd, string? home, int maxCandidates = 500)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(cwd);
        var word = WordAt(line, cursor);
        if (word is null || !word.IsPath) return null;

        var value = word.Value;
        // A bare ~ is home itself: bash completes it to ~/ (the next Tab lists home).
        if (value == "~" && word.TildeExpands && !string.IsNullOrEmpty(home) && Directory.Exists(home))
            return new BashPathCompletions(word.ValueStart, cursor - word.ValueStart, [new BashPathCandidate("~/", "~/", true)], false);
        int slash = value.LastIndexOf('/');
        if (OperatingSystem.IsWindows()) slash = Math.Max(slash, value.LastIndexOf('\\'));
        var typedDir = slash >= 0 ? value[..(slash + 1)] : "";
        var namePrefix = value[(slash + 1)..];

        var dir = ResolveDirectory(typedDir, cwd, home, word.TildeExpands);
        var empty = new BashPathCompletions(word.ValueStart, cursor - word.ValueStart, [], false);
        if (dir is null) return empty;

        List<(string Name, bool IsDir)> entries;
        try
        {
            if (!Directory.Exists(dir)) return empty;
            entries = Matching(dir, namePrefix, StringComparison.Ordinal, word.DirectoriesOnly, word.IsCommand);
            if (entries.Count == 0)
                entries = Matching(dir, namePrefix, StringComparison.OrdinalIgnoreCase, word.DirectoriesOnly, word.IsCommand);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                   or System.Security.SecurityException)
        {
            return empty;
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        bool truncated = entries.Count > maxCandidates;
        var candidates = new List<BashPathCandidate>(Math.Min(entries.Count, maxCandidates));
        foreach (var (name, isDir) in entries.Take(maxCandidates))
        {
            var path = typedDir + name + (isDir ? "/" : "");
            candidates.Add(new BashPathCandidate(Render(path, word.Quote, isDir), isDir ? name + "/" : name, isDir));
        }
        return new BashPathCompletions(word.ValueStart, cursor - word.ValueStart, candidates, truncated);
    }

    /// <summary>
    /// The word the caret is in, read with bash's quoting and operators (<c>|</c> <c>;</c> <c>&amp;</c> <c>(</c>
    /// <c>)</c> start a new command; <c>&lt;</c> <c>&gt;</c> with an optional fd make the next word a redirect target).
    /// Null when the caret is inside a construct whose words are not a command's arguments (a <c>$(</c> or backtick
    /// substitution, a <c>${</c> expansion, a comment).
    /// </summary>
    public static BashWordAtCursor? WordAt(string line, int cursor)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (cursor < 0 || cursor > line.Length) return null;
        bool windows = OperatingSystem.IsWindows();

        int wordStart = -1;              // start of the current word; -1 between words
        var value = new System.Text.StringBuilder();
        BashQuoteStyle startQuote = BashQuoteStyle.None;
        bool inSingle = false, inDouble = false;
        bool startedUnquoted = true;
        bool sawExpansion = false;       // a $ or ` in the word: not a literal path
        int valueStart = -1;             // where the path part of the word starts (after X= or --opt=)
        int valueOffset = 0;             // the value's length at valueStart
        bool commandPosition = true;     // the next word is a command name
        bool assignmentWord = false;
        bool redirectTarget = false;     // the next word follows < or >
        bool currentIsRedirect = false;
        string? commandName = null;

        void EndWord()
        {
            if (wordStart < 0) return;
            if (currentIsRedirect) { /* the target, not a command word */ }
            else if (commandPosition && !assignmentWord) { commandName = value.ToString(); commandPosition = false; }
            wordStart = -1;
            value.Clear();
            sawExpansion = false;
            assignmentWord = false;
            currentIsRedirect = false;
            valueStart = -1;
        }

        void StartWord(int i)
        {
            wordStart = i;
            valueStart = i;
            valueOffset = 0;
            startQuote = BashQuoteStyle.None;
            startedUnquoted = true;
            currentIsRedirect = redirectTarget;
            redirectTarget = false;
        }

        for (int i = 0; i < cursor; i++)
        {
            char c = line[i];
            if (inSingle)
            {
                if (c == '\'') inSingle = false; else value.Append(c);
                continue;
            }
            if (inDouble)
            {
                if (c == '"') { inDouble = false; continue; }
                if (c == '\\' && i + 1 < cursor && line[i + 1] is '"' or '\\' or '$' or '`') { value.Append(line[++i]); continue; }
                if (c is '$' or '`') sawExpansion = true;
                value.Append(c);
                continue;
            }

            if (c is ' ' or '\t' or '\n') { EndWord(); continue; }

            if (c is '|' or ';' or '&' or '(' or ')' || c is '<' or '>')
            {
                // An fd before a redirect (2>) belongs to the operator, not to a word.
                bool fdPrefix = c is '<' or '>' && wordStart >= 0 && startQuote == BashQuoteStyle.None
                                && value.Length > 0 && value.ToString().All(char.IsAsciiDigit) && i - wordStart == value.Length;
                if (fdPrefix) { wordStart = -1; value.Clear(); }
                else if (c == '&' && i > 0 && line[i - 1] is '<' or '>') { /* >& is part of the redirect */ continue; }
                else EndWord();

                if (c is '<' or '>')
                {
                    while (i + 1 < cursor && line[i + 1] is '<' or '>' or '&' or '|') i++;
                    redirectTarget = true;
                    continue;
                }
                if (c == '&' && i + 1 < cursor && line[i + 1] == '>') { i++; redirectTarget = true; continue; }
                // A command separator or a subshell: the next word is a command again.
                commandPosition = true;
                commandName = null;
                redirectTarget = false;
                continue;
            }

            if (wordStart < 0)
            {
                if (c == '#') return null; // a comment to the end of the line
                StartWord(i);
            }

            if (c == '\'')
            {
                if (i == valueStart) { startQuote = BashQuoteStyle.Single; startedUnquoted = false; }
                inSingle = true;
                continue;
            }
            if (c == '"')
            {
                if (i == valueStart) { startQuote = BashQuoteStyle.Double; startedUnquoted = false; }
                inDouble = true;
                continue;
            }
            if (c == '\\')
            {
                // bash: a backslash quotes the next character. On Windows a backslash before an ordinary character is a
                // path separator people type (C:\Users), so only a special character is taken as escaped there.
                if (i + 1 < cursor && (!windows || IsSpecial(line[i + 1]))) { value.Append(line[++i]); continue; }
                if (i + 1 >= cursor && !windows) continue; // a trailing backslash: the escape of a character not typed yet
                value.Append(c);
                continue;
            }
            if (c is '$' or '`') sawExpansion = true;
            if (c == '=' && !sawExpansion && startQuote == BashQuoteStyle.None && valueStart == wordStart)
            {
                var head = value.ToString();
                if (commandPosition && IsName(head)) assignmentWord = true;
                if (assignmentWord || (head.StartsWith('-') && !commandPosition))
                {
                    value.Append(c);
                    valueStart = i + 1;
                    valueOffset = value.Length;
                    continue;
                }
            }
            value.Append(c);
        }

        if (wordStart < 0) StartWord(cursor);

        var full = value.ToString();
        var pathValue = valueStart > wordStart ? full[valueOffset..] : full;
        // A word whose opening quote was closed (`'a b'c`) is written back unquoted, with escapes. A quote still open
        // that the word did not start with (`a'b c`, `'a'"b`) cannot be written back faithfully: leave the word alone.
        var openQuote = inSingle ? BashQuoteStyle.Single : inDouble ? BashQuoteStyle.Double : BashQuoteStyle.None;
        if (openQuote != BashQuoteStyle.None && openQuote != startQuote) return null;
        var quote = openQuote;

        bool isCommand = commandPosition && !currentIsRedirect && !assignmentWord;
        bool isPath;
        if (sawExpansion) isPath = false;
        else if (currentIsRedirect || assignmentWord || valueStart > wordStart) isPath = true;
        else if (isCommand) isPath = LooksLikePath(pathValue);
        else isPath = !(pathValue.StartsWith('-') && quote == BashQuoteStyle.None);

        var dirsOnly = !isCommand && !currentIsRedirect && commandName is not null && DirectoryCommands.Contains(commandName);
        return new BashWordAtCursor(
            Start: wordStart,
            ValueStart: valueStart > wordStart ? valueStart : wordStart,
            Value: pathValue,
            Quote: quote,
            IsCommand: isCommand,
            IsRedirectTarget: currentIsRedirect,
            IsPath: isPath,
            DirectoriesOnly: dirsOnly,
            TildeExpands: startedUnquoted,
            CommandName: isCommand ? null : commandName);
    }

    /// <summary>
    /// <paramref name="path"/> written as a bash word in <paramref name="quote"/>: unquoted with backslash escapes,
    /// or inside the quote the word was started with. A complete name (<paramref name="isDirectory"/> false) closes the
    /// quote and adds a space; a directory leaves it open so the next completion goes on inside it. A leading
    /// <c>~</c> or <c>~/</c> stays unescaped in the unquoted form, so it still expands.
    /// </summary>
    public static string Render(string path, BashQuoteStyle quote, bool isDirectory)
    {
        ArgumentNullException.ThrowIfNull(path);
        var sb = new System.Text.StringBuilder(path.Length + 4);
        switch (quote)
        {
            case BashQuoteStyle.Single:
                sb.Append('\'').Append(path.Replace("'", "'\\''"));
                if (!isDirectory) sb.Append("' ");
                break;
            case BashQuoteStyle.Double:
                sb.Append('"');
                foreach (var ch in path)
                {
                    if (ch is '"' or '\\' or '$' or '`') sb.Append('\\');
                    sb.Append(ch);
                }
                if (!isDirectory) sb.Append("\" ");
                break;
            default:
                for (int i = 0; i < path.Length; i++)
                {
                    char ch = path[i];
                    // Windows: a backslash in a path is a separator (see WordAt), never escaped.
                    bool windowsSeparator = ch == '\\' && OperatingSystem.IsWindows();
                    if (!windowsSeparator && IsSpecial(ch)) sb.Append('\\');
                    sb.Append(ch);
                }
                if (!isDirectory) sb.Append(' ');
                break;
        }
        return sb.ToString();
    }

    /// <summary>Characters bash would read as something other than part of a word, quoted with a backslash.</summary>
    private static bool IsSpecial(char c) => c is ' ' or '\t' or '\n' or '\'' or '"' or '\\' or '$' or '`' or '&' or '|'
        or ';' or '<' or '>' or '(' or ')' or '*' or '?' or '[' or ']' or '!' or '#' or '{' or '}';

    private static bool IsName(string s)
    {
        if (s.Length == 0 || !(char.IsAsciiLetter(s[0]) || s[0] == '_')) return false;
        foreach (var ch in s) if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_')) return false;
        return true;
    }

    /// <summary>bash: a command word containing a slash (or naming home) is a file to run, not a $PATH lookup.</summary>
    private static bool LooksLikePath(string word) =>
        word.Contains('/') || word.StartsWith('~') || word.StartsWith('.')
        || (OperatingSystem.IsWindows() && (word.Contains('\\') || (word.Length >= 2 && word[1] == ':')));

    private static string? ResolveDirectory(string typedDir, string cwd, string? home, bool tildeExpands)
    {
        var dir = typedDir;
        if (tildeExpands && (dir == "~" || dir.StartsWith("~/", StringComparison.Ordinal)))
        {
            if (string.IsNullOrEmpty(home)) return null;
            dir = home + dir[1..];
        }
        else if (tildeExpands && dir.StartsWith('~'))
        {
            return null; // ~user: another account's home, which this does not look up
        }
        if (dir.Length == 0) return cwd;
        try
        {
            return Path.IsPathRooted(dir) ? Path.GetFullPath(dir) : Path.GetFullPath(Path.Combine(cwd, dir));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static List<(string Name, bool IsDir)> Matching(string dir, string prefix, StringComparison comparison,
        bool directoriesOnly, bool executablesOnly)
    {
        var found = new List<(string, bool)>();
        bool showHidden = prefix.StartsWith('.');
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            var name = entry.Name;
            if (!name.StartsWith(prefix, comparison)) continue;
            if (!showHidden && name.StartsWith('.')) continue;
            bool isDir = entry is DirectoryInfo || (entry.LinkTarget is not null && Directory.Exists(entry.FullName));
            if (directoriesOnly && !isDir) continue;
            if (executablesOnly && !isDir && !ExecutableLookup.IsExecutableFile(entry.FullName)) continue;
            found.Add((name, isDir));
        }
        return found;
    }
}

/// <summary>How a word on a bash line was quoted where it starts.</summary>
public enum BashQuoteStyle
{
    /// <summary>Unquoted; special characters are escaped with a backslash.</summary>
    None,
    /// <summary>Opened with <c>'</c>.</summary>
    Single,
    /// <summary>Opened with <c>"</c>.</summary>
    Double,
}

/// <summary>The word under the caret, as <see cref="BashPathCompletion.WordAt"/> read it.</summary>
/// <param name="Start">Where the word starts in the line.</param>
/// <param name="ValueStart">Where its path starts: after <c>NAME=</c> or <c>--opt=</c>, else <paramref name="Start"/>. A
/// completion replaces the line from here to the caret.</param>
/// <param name="Value">The path typed so far, quotes removed and escapes resolved.</param>
/// <param name="Quote">The quote the word is still inside (<see cref="BashQuoteStyle.None"/> when none is open).</param>
/// <param name="IsCommand">The word is the command name.</param>
/// <param name="IsRedirectTarget">The word follows a redirect operator.</param>
/// <param name="IsPath">The word is completed as a path.</param>
/// <param name="DirectoriesOnly">The command takes a directory (<c>cd</c>, <c>pushd</c>, <c>rmdir</c>, <c>z</c>).</param>
/// <param name="TildeExpands">A leading <c>~</c> means home here (the word is not quoted at its start).</param>
/// <param name="CommandName">The command this word is an argument of, when known.</param>
public sealed record BashWordAtCursor(int Start, int ValueStart, string Value, BashQuoteStyle Quote, bool IsCommand,
    bool IsRedirectTarget, bool IsPath, bool DirectoriesOnly, bool TildeExpands, string? CommandName);

/// <summary>One path a completion offers.</summary>
/// <param name="CompletionText">The text that replaces the word: quoted for bash, a directory ending in <c>/</c>, a file
/// followed by a space.</param>
/// <param name="ListItemText">The entry's own name, as a list shows it (a directory with its <c>/</c>).</param>
/// <param name="IsDirectory">The entry is a directory (or a link to one).</param>
public sealed record BashPathCandidate(string CompletionText, string ListItemText, bool IsDirectory);

/// <summary>A path completion: the span of the line it replaces and what may replace it.</summary>
/// <param name="ReplacementIndex">Where the replaced span starts.</param>
/// <param name="ReplacementLength">Its length (up to the caret).</param>
/// <param name="Candidates">What may replace it, ordinal order; empty when nothing matches.</param>
/// <param name="Truncated">There were more matches than were returned.</param>
public sealed record BashPathCompletions(int ReplacementIndex, int ReplacementLength,
    IReadOnlyList<BashPathCandidate> Candidates, bool Truncated);
