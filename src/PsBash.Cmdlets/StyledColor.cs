using System.Management.Automation;
using System.Text;
using Strata.Properties.Styling;

namespace PsBash.Cmdlets;

/// <summary>How many colours the terminal takes: the 16 ANSI ones, the xterm 256, or 24-bit.</summary>
internal enum StyledColorDepth
{
    Standard16,
    Ansi256,
    TrueColor,
}

/// <summary>
/// What a styled cell looks like, read off the Strata cascade (<see cref="StyledSheet"/>). A colour is null when no
/// rule set it, so an unstyled cell keeps the terminal's own foreground (never an explicit grey, which is unreadable
/// on a light theme).
/// </summary>
internal readonly record struct StyledCellStyle(
    ColorValue? Foreground, ColorValue? Background, bool Bold, bool Italic, bool Underline, bool Strike, bool AlignRight)
{
    public bool IsPlain => Foreground is null && Background is null && !Bold && !Italic && !Underline && !Strike;
}

/// <summary>
/// The styled cmdlets' terminal policy, the same conventions <c>ls --color=auto</c> and <c>grep --color=auto</c> follow
/// in this codebase: colour only when the output is a terminal, with the usual environment overrides; the escape
/// sequences that colour a cell; and the sanitizing that keeps DATA (a file name, a process title) from carrying escape
/// sequences of its own to the terminal.
/// </summary>
internal static class StyledColor
{
    /// <summary>
    /// Should the output carry colour? In order: an explicit <c>-Color always|never</c>; <c>FORCE_COLOR</c> (set and not
    /// <c>0</c>/<c>false</c> forces it on, <c>0</c> off); <c>NO_COLOR</c> (any non-empty value: off); <c>TERM=dumb</c>
    /// (off); otherwise only when <paramref name="tty"/>.
    /// </summary>
    public static bool Enabled(string? colorParam, bool tty, Func<string, string?> env)
    {
        switch (colorParam?.Trim().ToLowerInvariant())
        {
            case "always" or "yes" or "force" or "on":
                return true;
            case "never" or "no" or "none" or "off":
                return false;
        }

        var force = env("FORCE_COLOR");
        if (!string.IsNullOrEmpty(force))
        {
            return !(force == "0" || force.Equals("false", StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(env("NO_COLOR")))
        {
            return false;
        }

        if (string.Equals(env("TERM"), "dumb", StringComparison.Ordinal))
        {
            return false;
        }

        return tty;
    }

    /// <summary>
    /// Is this cmdlet's output going to a terminal (<c>isatty(1)</c>)? Only the LAST stage of a pipeline can be (a stage
    /// feeding another writes to a pipe). In the ps-bash shell the host's own stdout is always a pipe, so the signal is
    /// the launcher's PTY hand-off (<c>PSBASH_PTY_ATTACHED</c>), as for <c>ls</c> and <c>grep</c>
    /// (<see cref="FileSystemHelpers.StdoutIsTerminal"/>); in a PowerShell session it is the console itself. Known
    /// limit, shared with ls: the last stage of a <c>$( )</c> in the interactive shell still counts.
    /// </summary>
    public static bool StdoutIsTerminal(PSCmdlet cmdlet)
    {
        var inv = cmdlet.MyInvocation;
        if (inv.PipelinePosition < inv.PipelineLength)
        {
            return false;
        }

        if (BashRuntime.IsHostConfigTruthy("PSBASH_PTY_ATTACHED"))
        {
            return true;
        }

        try
        {
            return !Console.IsOutputRedirected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The terminal's colour depth: <c>COLORTERM=truecolor|24bit</c> or Windows Terminal → 24-bit; a
    /// <c>*256color</c> <c>TERM</c> → 256; otherwise the 16 ANSI colours, which every terminal has.</summary>
    public static StyledColorDepth Depth(Func<string, string?> env)
    {
        var colorTerm = env("COLORTERM");
        if (string.Equals(colorTerm, "truecolor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(colorTerm, "24bit", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(env("WT_SESSION")))
        {
            return StyledColorDepth.TrueColor;
        }

        return env("TERM")?.Contains("256color", StringComparison.Ordinal) == true
            ? StyledColorDepth.Ansi256
            : StyledColorDepth.Standard16;
    }

    /// <summary>The SGR reset.</summary>
    public const string Reset = "\u001b[0m";

    // Strata's named colours (ColorValue) in SGR order: 30..37, then the bright 90..97. A colour that is exactly one of
    // these is always written as its 16-colour code, whatever the depth.
    private static readonly (byte R, byte G, byte B)[] Palette16 =
    {
        (0, 0, 0), (170, 0, 0), (0, 170, 0), (170, 85, 0), (0, 0, 170), (170, 0, 170), (0, 170, 170), (170, 170, 170),
        (85, 85, 85), (255, 85, 85), (85, 255, 85), (255, 255, 85), (85, 85, 255), (255, 85, 255), (85, 255, 255), (255, 255, 255),
    };

    /// <summary>The SGR sequence that starts <paramref name="style"/>, or empty for a plain cell. Attributes first, then
    /// the colours: <c>\e[1;91m</c>.</summary>
    public static string Sgr(in StyledCellStyle style, StyledColorDepth depth)
    {
        if (style.IsPlain)
        {
            return string.Empty;
        }

        var sb = new StringBuilder("\u001b[");
        void Add(string code)
        {
            if (sb.Length > 2) sb.Append(';');
            sb.Append(code);
        }

        if (style.Bold) Add("1");
        if (style.Italic) Add("3");
        if (style.Underline) Add("4");
        if (style.Strike) Add("9");
        if (style.Foreground is { } fg) Add(ColorCode(fg, depth, background: false));
        if (style.Background is { } bg) Add(ColorCode(bg, depth, background: true));
        return sb.Append('m').ToString();
    }

    private static string ColorCode(ColorValue c, StyledColorDepth depth, bool background)
    {
        int exact = IndexOf16(c);
        if (exact < 0)
        {
            switch (depth)
            {
                case StyledColorDepth.TrueColor:
                    return $"{(background ? 48 : 38)};2;{c.R};{c.G};{c.B}";
                case StyledColorDepth.Ansi256:
                    return $"{(background ? 48 : 38)};5;{Nearest256(c)}";
            }

            exact = Nearest16(c);
        }

        int baseCode = exact < 8 ? (background ? 40 : 30) + exact : (background ? 100 : 90) + exact - 8;
        return baseCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int IndexOf16(ColorValue c)
    {
        for (int i = 0; i < Palette16.Length; i++)
        {
            if (Palette16[i] == (c.R, c.G, c.B)) return i;
        }

        return -1;
    }

    private static int Distance(int r1, int g1, int b1, int r2, int g2, int b2)
        => (r1 - r2) * (r1 - r2) + (g1 - g2) * (g1 - g2) + (b1 - b2) * (b1 - b2);

    /// <summary>The nearest of the 16 ANSI colours (Strata's palette): <c>#88ccff</c> is bright cyan, not white.</summary>
    internal static int Nearest16(ColorValue c)
    {
        int best = 0, bestD = int.MaxValue;
        for (int i = 0; i < Palette16.Length; i++)
        {
            var (r, g, b) = Palette16[i];
            int d = Distance(c.R, c.G, c.B, r, g, b);
            if (d < bestD) { bestD = d; best = i; }
        }

        return best;
    }

    private static readonly int[] CubeLevels = { 0, 95, 135, 175, 215, 255 };

    /// <summary>The nearest xterm-256 index: the 6×6×6 cube or the 24-step grey ramp.</summary>
    internal static int Nearest256(ColorValue c)
    {
        static int Level(byte v)
        {
            int best = 0, bestD = int.MaxValue;
            for (int i = 0; i < CubeLevels.Length; i++)
            {
                int d = Math.Abs(CubeLevels[i] - v);
                if (d < bestD) { bestD = d; best = i; }
            }

            return best;
        }

        int ri = Level(c.R), gi = Level(c.G), bi = Level(c.B);
        int cube = 16 + 36 * ri + 6 * gi + bi;
        int cubeD = Distance(c.R, c.G, c.B, CubeLevels[ri], CubeLevels[gi], CubeLevels[bi]);

        int grey = (c.R + c.G + c.B) / 3;
        int gIdx = Math.Clamp((grey - 8 + 5) / 10, 0, 23);
        int gv = 8 + 10 * gIdx;
        int greyD = Distance(c.R, c.G, c.B, gv, gv, gv);
        return greyD < cubeD ? 232 + gIdx : cube;
    }

    /// <summary>
    /// Text from DATA made safe to put on a terminal: every control character (C0, DEL, C1 — ESC, BEL and CSI among
    /// them) becomes <c>?</c>, as GNU <c>ls</c> shows them, so a file name or a process title cannot retitle the window,
    /// clear the screen or move the cursor. In a table cell a tab, CR or newline is layout whitespace and becomes one
    /// space; with <paramref name="keepNewlines"/> (a list value) a newline survives for the caller to break the line on.
    /// </summary>
    public static string Sanitize(string? text, bool keepNewlines = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        int i = 0;
        for (; i < text.Length; i++)
        {
            if (IsControl(text[i])) break;
        }

        if (i == text.Length)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        sb.Append(text, 0, i);
        for (; i < text.Length; i++)
        {
            char ch = text[i];
            if (!IsControl(ch))
            {
                sb.Append(ch);
                continue;
            }

            switch (ch)
            {
                case '\n' when keepNewlines:
                    sb.Append('\n');
                    break;
                case '\r' when keepNewlines && i + 1 < text.Length && text[i + 1] == '\n':
                    break; // CRLF: the LF breaks the line
                case '\t':
                case '\n':
                case '\r':
                    if (sb.Length == 0 || sb[^1] != ' ') sb.Append(' ');
                    break;
                default:
                    sb.Append('?');
                    break;
            }
        }

        return sb.ToString();
    }

    private static bool IsControl(char c) => c < 0x20 || (c >= 0x7F && c <= 0x9F);
}
