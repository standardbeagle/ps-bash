namespace PsBash.Cmdlets;

/// <summary>
/// A byte size with an optional suffix (head/tail counts are <see cref="Args.GnuNumber"/>), as coreutils options read one (gnulib <c>xstrtol</c> with base 0): an optional
/// <c>+</c>, then <c>0x</c> hex, leading-<c>0</c> octal or decimal digits, then a letter for a power of 1024, the letter with
/// <c>iB</c> (the same) or with <c>B</c> / <c>D</c> (a power of 1000). A suffix alone means one of it.
/// </summary>
/// <param name="Value">The scaled value; more than <see cref="ulong.MaxValue"/> is capped just above it.</param>
/// <param name="HasDigits">False when only a suffix was given.</param>
/// <param name="Suffix">The suffix as typed.</param>
internal readonly record struct GnuSizeNumber(UInt128 Value, bool HasDigits, string Suffix)
{
    private static readonly UInt128 TooLarge = (UInt128)ulong.MaxValue + 1;

    /// <summary>The power a suffix letter stands for (K = 1), 0 for none.</summary>
    private static int Exponent(char letter) => letter switch
    {
        'k' or 'K' => 1, 'm' or 'M' => 2, 'g' or 'G' => 3, 't' or 'T' => 4, 'P' => 5, 'E' => 6, 'Z' => 7, 'Y' => 8,
        'R' => 9, 'Q' => 10, _ => 0,
    };

    /// <summary>
    /// Parses <paramref name="text"/>, allowing the suffix letters in <paramref name="letters"/>. On failure
    /// <paramref name="error"/> is GNU's wording (<c>xstrtol_fatal</c>) without the command name, quoting
    /// <paramref name="spec"/>, the argument as typed.
    /// </summary>
    public static bool TryParse(string text, string letters, string spec, string option, ulong max, out GnuSizeNumber number,
        out string? error)
    {
        number = default;
        error = null;
        int i = text.StartsWith('+') ? 1 : 0;
        uint radix = 10;
        if (i < text.Length && text[i] == '0')
        {
            bool hex = i + 2 < text.Length && text[i + 1] is 'x' or 'X' && char.IsAsciiHexDigit(text[i + 2]);
            radix = hex ? 16u : 8u;
            if (hex) i += 2;
        }
        int first = i;
        UInt128 value = 0;
        for (; i < text.Length && Digit(text[i]) is var d && d < radix; i++)
            value = UInt128.Min(value * radix + d, TooLarge);
        bool hasDigits = i > first;
        string suffix = hasDigits ? text[i..] : text;

        if (!hasDigits && (suffix.Length == 0 || !letters.Contains(suffix[0])))
        {
            error = Invalid(option, spec);
            return false;
        }
        if (!hasDigits) value = 1;
        if (suffix.Length > 0)
        {
            int exponent = letters.Contains(suffix[0]) ? Exponent(suffix[0]) : 0;
            uint scale = suffix[1..] switch { "" or "iB" => 1024, "B" or "D" => 1000, _ => 0 };
            if (exponent == 0 || scale == 0)
            {
                error = $"invalid suffix in {option} argument '{spec}'";
                return false;
            }
            for (int k = 0; k < exponent; k++) value = UInt128.Min(value * scale, TooLarge);
        }
        if (value > max)
        {
            error = $"{option} argument '{spec}' too large";
            return false;
        }
        number = new GnuSizeNumber(value, hasDigits, suffix);
        return true;
    }

    public static string Invalid(string option, string spec) => $"invalid {option} argument '{spec}'";

    private static uint Digit(char c) => c switch
    {
        >= '0' and <= '9' => (uint)(c - '0'),
        >= 'a' and <= 'f' => (uint)(c - 'a' + 10),
        >= 'A' and <= 'F' => (uint)(c - 'A' + 10),
        _ => uint.MaxValue,
    };
}
