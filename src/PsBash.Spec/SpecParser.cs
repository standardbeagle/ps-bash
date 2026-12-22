using System.Text;

namespace PsBash.Spec;

/// <summary>
/// Reads and writes the Oils spec-test format (see docs/specs/spec-suite.md section 2): <c>####</c> starts a case, the
/// script follows, and <c>## stdout:</c>, <c>## status:</c>, <c>## STDOUT: ... ## END</c> give the expected result.
/// <c>## OK bash ...</c> / <c>## BUG bash ...</c> add an acceptable alternative for bash; annotations naming another
/// shell are kept out of the model. <c>## XFAIL ps-bash ID reason</c>, <c>## timeout: N</c>, <c>## real-launcher</c> are ps-bash's own.
/// <c>## XFAIL ps-bash@linux,macos ID reason</c> is a gap on those systems only; elsewhere the case must pass.
/// <para>
/// The reader REFUSES a file (<see cref="SpecFormatException"/>) whose expected output would be run as script: a script
/// line after a case's first directive, a block it does not know or that never ends, and a script that ends in its own
/// expected output. REGRESSION: the numbered headings upstream also uses (<c>## BUG-2 dash STDOUT:</c>) were unknown, so
/// the heading was dropped and the lines under it became commands. 25 cases ran their expected output, and one of those
/// lines was <c>n</c>, on GitHub's Ubuntu image the Node version manager, which began to replace files in /usr/local.
/// </para>
/// </summary>
public static partial class SpecParser
{
    // Upstream numbers a second heading of the same kind: OK, OK-2, BUG-3, N-I.
    [System.Text.RegularExpressions.GeneratedRegex(@"^(OK|BUG|N-I)(-\d+)?$")]
    private static partial System.Text.RegularExpressions.Regex Qualifier();

    public static SpecFile Parse(string path, string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var header = new StringBuilder();
        var cases = new List<SpecCase>();
        int i = 0;
        while (i < lines.Length && !lines[i].StartsWith("#### ", StringComparison.Ordinal))
            header.Append(lines[i++]).Append('\n');

        while (i < lines.Length)
        {
            string name = lines[i++][5..].Trim();
            var script = new StringBuilder();
            var blocks = new List<Block>();
            XfailMark? xfail = null;
            TimeSpan? timeout = null;
            Dictionary<string, KnownOutcome>? now = null;
            bool real = false;
            bool directives = false;

            while (i < lines.Length && !lines[i].StartsWith("#### ", StringComparison.Ordinal))
            {
                string line = lines[i];
                if (!line.StartsWith("## ", StringComparison.Ordinal) && line != "##")
                {
                    // The script ends at the first directive. After it upstream only has blank lines and comments.
                    if (!directives) script.Append(line).Append('\n');
                    else if (line.Trim() is { Length: > 0 } t && t[0] != '#')
                        throw new SpecFormatException(path, name, i + 1, $"'{line}' stands after the case's first ## line, so it is neither script nor expected output");
                    i++;
                    continue;
                }
                directives = true;

                string body = line.Length > 3 ? line[3..] : "";
                i++;
                if (body.StartsWith("XFAIL ps-bash", StringComparison.Ordinal))
                {
                    if (xfail is not null) throw new SpecFormatException(path, name, i, "a second XFAIL mark; name the systems in one: ps-bash@linux,macos");
                    var rest = body["XFAIL ps-bash".Length..].Split(' ', 3);
                    string reason = rest.Length > 2 ? rest[2] : "";
                    string? owner = null;
                    if (reason.StartsWith("owner=", StringComparison.Ordinal))
                    {
                        var parts = reason["owner=".Length..].Split(' ', 2);
                        (owner, reason) = (parts[0], parts.Length > 1 ? parts[1] : "");
                    }
                    xfail = new XfailMark(rest.Length > 1 ? rest[1] : "", reason, ParseSystems(rest[0], path, name, i), owner);
                }
                else if (body.StartsWith("NOW ps-bash@", StringComparison.Ordinal))
                {
                    var rest = body["NOW ps-bash".Length..].Split(' ', 2);
                    var outcome = rest.Length > 1 ? System.Text.Json.JsonSerializer.Deserialize<KnownOutcome>(rest[1], NowJson) : null;
                    if (outcome?.Stdout is null) throw new SpecFormatException(path, name, i, "## NOW needs {\"status\":N,\"stdout\":\"...\"}");
                    foreach (var on in ParseSystems(rest[0], path, name, i))
                        if (!(now ??= []).TryAdd(on, outcome)) throw new SpecFormatException(path, name, i, $"a second ## NOW for {on}");
                }
                else if (body.StartsWith("timeout:", StringComparison.Ordinal))
                    timeout = TimeSpan.FromSeconds(double.Parse(body["timeout:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture));
                else if (body == "real-launcher")
                    real = true;
                else
                {
                    var block = ParseDirective(body, lines, ref i, path, name);
                    if (block is not null) blocks.Add(block);
                }
            }

            if (now is not null)
                xfail = xfail is null
                    ? throw new SpecFormatException(path, name, i, "## NOW without an XFAIL mark; delete it with the mark")
                    : xfail with { Now = now };
            var parsed = new SpecCase(name, TrimTrailingBlank(script.ToString()), Combine(blocks, primary: true),
                Alternatives(blocks), xfail, timeout, real);
            if (LeftoverOutput(parsed) is { } leftover)
                throw new SpecFormatException(path, name, i, $"the script ends in '{leftover}', which is expected output, not a command");
            cases.Add(parsed);
        }
        return new SpecFile(path, header.ToString(), cases);
    }

    // argv.py's list, the ble tests' `[a,b] v: x`, or a word that starts with a digit (od's and wc's output).
    [System.Text.RegularExpressions.GeneratedRegex(@"^\[(?:(['""]).*\1)?\]$|^\[[^\] ]+\] v:|^[0-9]\w*(?: \w+)*$")]
    private static partial System.Text.RegularExpressions.Regex OutputShape();

    /// <summary>
    /// The script's last command when it is expected output: a line the case also expects to be printed, or one that has
    /// the shape of output. Null when the line calls a function the script defines, or is <c>trap</c> (a case prints the
    /// commands it runs).
    /// </summary>
    private static string? LeftoverOutput(SpecCase c)
    {
        string? last = c.Script.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && l[0] != '#');
        if (last is null) return null;
        string word = last.Split(' ')[0];
        if (word == "trap" || System.Text.RegularExpressions.Regex.IsMatch(c.Script, @"(?<![\w.=-])" + System.Text.RegularExpressions.Regex.Escape(word) + @"\s*\(\s*\)"))
            return null;
        bool expected = c.Alternatives.Prepend(c.Primary).Any(e => e.Stdout is { } o && o.Split('\n').Any(l => l.Trim() == last));
        return expected || OutputShape().IsMatch(last) ? last : null;
    }

    private static readonly string[] Systems = ["linux", "macos", "windows"];

    /// <summary><c>@linux,macos</c> after <c>ps-bash</c>; empty means every system.</summary>
    private static IReadOnlyList<string> ParseSystems(string at, string path, string name, int line)
    {
        if (at.Length == 0) return [];
        var names = at[0] == '@' ? at[1..].Split(',') : [];
        if (names.Length == 0 || names.Any(n => !Systems.Contains(n)))
            throw new SpecFormatException(path, name, line, $"'ps-bash{at}': the systems are {string.Join(", ", Systems)}, as in ps-bash@linux,macos");
        return names;
    }

    /// <summary>One <c>## key: value</c> line or a <c>## KEY:</c> ... <c>## END</c> block; null when it names another shell.</summary>
    private static Block? ParseDirective(string body, string[] lines, ref int i, string path, string name)
    {
        string[] words = body.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string kind = words.Length > 0 && Qualifier().Match(words[0]) is { Success: true } q ? q.Groups[1].Value : "";
        bool alt = kind is "OK" or "BUG";
        int skip = 0;
        if (alt)
        {
            // `## OK bash stdout: x` / `## OK osh/bash STDOUT:`; only those that name bash apply here.
            if (words.Length < 3 || !words[1].Split('/').Contains("bash")) { SkipBlock(body, lines, ref i, path, name); return null; }
            skip = 2;
        }
        else if (kind == "N-I") { SkipBlock(body, lines, ref i, path, name); return null; }

        string rest = body.TrimStart();
        for (int w = 0; w < skip; w++) rest = rest[words[w].Length..].TrimStart();
        string key = rest.Split(':')[0];
        string inline = rest.Contains(':') ? rest[(rest.IndexOf(':') + 1)..].TrimStart(' ') : "";

        switch (key)
        {
            case "stdout": return new Block(alt, "stdout", inline.Length == 0 ? "" : inline + "\n");
            case "stderr": return new Block(alt, "stderr", inline.Length == 0 ? "" : inline + "\n");
            case "stdout-json": return new Block(alt, "stdout", System.Text.Json.JsonSerializer.Deserialize<string>(inline) ?? "");
            case "stderr-json": return new Block(alt, "stderr", System.Text.Json.JsonSerializer.Deserialize<string>(inline) ?? "");
            case "status": return new Block(alt, "status", inline.Trim());
            case "STDOUT":
            case "STDERR":
                var sb = new StringBuilder();
                while (i < lines.Length && lines[i] != "## END") sb.Append(lines[i++]).Append('\n');
                if (i == lines.Length) throw new SpecFormatException(path, name, i, $"'## {body}' has no ## END");
                i++; // ## END
                return new Block(alt, key.ToLowerInvariant(), sb.ToString());
            default:
                if (OpensBlock(body)) throw new SpecFormatException(path, name, i, $"'## {body}' opens a block this reader does not know");
                return null; // `## compare_shells:` and other upstream keys
        }
    }

    private static bool OpensBlock(string body)
        => body.TrimEnd().EndsWith("STDOUT:", StringComparison.Ordinal) || body.TrimEnd().EndsWith("STDERR:", StringComparison.Ordinal);

    private static void SkipBlock(string body, string[] lines, ref int i, string path, string name)
    {
        if (!OpensBlock(body)) return;
        while (i < lines.Length && lines[i] != "## END") i++;
        if (i == lines.Length) throw new SpecFormatException(path, name, i, $"'## {body}' has no ## END");
        i++;
    }

    private sealed record Block(bool Alt, string Key, string Value);

    private static Expectation Combine(List<Block> blocks, bool primary)
    {
        string? stdout = null, stderr = null; int? status = null;
        foreach (var b in blocks.Where(b => b.Alt != primary))
        {
            if (b.Key == "stdout") stdout = b.Value;
            else if (b.Key == "stderr") stderr = b.Value;
            else if (b.Key == "status" && int.TryParse(b.Value, out var s)) status = s;
        }
        return new Expectation(stdout, status, stderr);
    }

    private static IReadOnlyList<Expectation> Alternatives(List<Block> blocks)
        => blocks.Any(b => b.Alt) ? new[] { Combine(blocks, primary: false) } : Array.Empty<Expectation>();

    private static string TrimTrailingBlank(string s) => s.TrimEnd('\n') + "\n";

    /// <summary>Writes a file back in canonical form (used by <c>record</c>, which fills expectations from real bash).</summary>
    public static string Format(SpecFile file)
    {
        var sb = new StringBuilder(file.Header);
        foreach (var c in file.Cases)
        {
            sb.Append("#### ").Append(c.Name).Append('\n').Append(c.Script);
            AppendExpectation(sb, c.Primary);
            foreach (var alt in c.Alternatives) AppendExpectation(sb, alt, "OK bash ");
            if (c.Xfail is { } x) sb.Append("## XFAIL ps-bash").Append(x.Systems is { Count: > 0 } on ? "@" + string.Join(",", on) : "").Append(' ').Append(x.Id)
                .Append(x.Owner is { } owner ? " owner=" + owner : "").Append(' ').Append(x.Reason).Append('\n').Append(FormatNow(x));
            if (c.Timeout is { } t) sb.Append("## timeout: ").Append(t.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            if (c.RealLauncher) sb.Append("## real-launcher\n");
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n') + "\n";
    }

    private static string FormatNow(XfailMark x)
        => string.Concat((x.Now ?? new Dictionary<string, KnownOutcome>()).GroupBy(n => n.Value).Select(g => NowLine(g.Select(n => n.Key), g.Key)));

    /// <summary>The <c>## NOW</c> line that records <paramref name="outcome"/> for <paramref name="systems"/>.</summary>
    public static string NowLine(IEnumerable<string> systems, KnownOutcome outcome)
        => $"## NOW ps-bash@{string.Join(",", systems)} {System.Text.Json.JsonSerializer.Serialize(outcome, NowJson)}\n";

    private static readonly System.Text.Json.JsonSerializerOptions NowJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static void AppendExpectation(StringBuilder sb, Expectation e, string prefix = "")
    {
        AppendStream(sb, prefix, "stdout", "STDOUT", e.Stdout);
        AppendStream(sb, prefix, "stderr", "STDERR", e.Stderr);
        if (e.Status is { } s) sb.Append("## ").Append(prefix).Append("status: ").Append(s).Append('\n');
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonOpts = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void AppendStream(StringBuilder sb, string prefix, string small, string big, string? value)
    {
        if (value is null) return;
        if (value.Length == 0) { sb.Append("## ").Append(prefix).Append(small).Append(":\n"); return; }
        // Output with no final newline cannot be a STDOUT block (blocks always end in one): keep it exact as JSON.
        if (!value.EndsWith('\n'))
        {
            sb.Append("## ").Append(prefix).Append(small).Append("-json: ").Append(System.Text.Json.JsonSerializer.Serialize(value, JsonOpts)).Append('\n');
            return;
        }
        // The one-line form drops leading blanks when read back (`## stdout:  ff` is "ff"), so only a line that
        // starts with a non-blank may use it; anything else goes in a block, which is exact.
        if (value.Length > 1 && value.IndexOf('\n') == value.Length - 1 && value[0] != ' ')
            sb.Append("## ").Append(prefix).Append(small).Append(": ").Append(value[..^1]).Append('\n');
        else
            sb.Append("## ").Append(prefix).Append(big).Append(":\n").Append(value.EndsWith('\n') ? value : value + "\n").Append("## END\n");
    }
}
