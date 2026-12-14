namespace PsBash.Cmdlets;

/// <summary>
/// A GNU <c>--block-size</c> (coreutils <c>human.c</c>: <c>human_options</c> reads it, <c>human_readable</c> prints with it).
/// A size without a number (<c>M</c>, <c>MB</c>, <c>MiB</c>) is also printed after every count (<c>3M</c>); one with a number
/// (<c>1M</c>) is not. <c>K</c> and <c>KiB</c> are powers of 1024, <c>KB</c> and <c>KD</c> powers of 1000.
/// </summary>
/// <param name="Unit">Bytes per block; counts round up.</param>
/// <param name="Suffix">Text printed after each count (empty for a size given as a number).</param>
/// <param name="HumanBase">1024 (<c>-h</c>) or 1000 (<c>--si</c>) to scale each size on its own, else 0.</param>
internal readonly record struct GnuBlockSize(long Unit, string Suffix = "", int HumanBase = 0)
{
    public static readonly GnuBlockSize Bytes = new(1);
    public static readonly GnuBlockSize Kibi = new(1024);
    public static readonly GnuBlockSize Mebi = new(1024 * 1024);
    public static readonly GnuBlockSize Human = new(1, HumanBase: 1024);
    public static readonly GnuBlockSize Si = new(1, HumanBase: 1000);

    /// <summary>How many blocks hold <paramref name="bytes"/>, rounded up (the byte count itself when scaling per size).</summary>
    public long Count(long bytes) => bytes <= 0 ? 0 : (bytes - 1) / Unit + 1;

    /// <summary>The size as printed.</summary>
    public string Format(long bytes) => HumanBase != 0
        ? InvokeBashDuCommand.FormatBashSize(bytes, HumanBase)
        : Count(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture) + Suffix;

    /// <summary>
    /// Parses a block size. On failure <paramref name="error"/> is GNU's wording (<c>xstrtol_fatal</c>) without the command
    /// name; <paramref name="option"/> is the option as GNU names it there (<c>-B</c> or <c>--block-size</c>).
    /// </summary>
    public static bool TryParse(string spec, string option, out GnuBlockSize size, out string? error)
    {
        size = default;
        error = null;
        // A leading ' asks for the locale's digit grouping; the C locale ps-bash follows has none.
        string s = spec.StartsWith('\'') ? spec[1..] : spec;
        if (s.Length > 0 && "human-readable".StartsWith(s, StringComparison.Ordinal)) { size = Human; return true; }
        if (s.Length > 0 && "si".StartsWith(s, StringComparison.Ordinal)) { size = Si; return true; }

        // e, p, y and z are suffix letters GNU lists but gives no meaning: "invalid suffix", not "invalid argument".
        if (!GnuSizeNumber.TryParse(s, "eEgGkKmMpPtTyYzZ", spec, option, ulong.MaxValue, out var number, out error)) return false;
        if (number.Value == 0) { error = GnuSizeNumber.Invalid(option, spec); return false; }

        string shown = "";
        if (!number.HasDigits)
        {
            bool si = number.Suffix is [_, 'B'];
            char letter = char.ToUpperInvariant(number.Suffix[0]);
            shown = (si && letter == 'K' ? "k" : letter.ToString()) + (si ? "B" : number.Suffix.Length == 3 ? "iB" : "");
        }
        // No file is larger than long.MaxValue bytes, so a bigger unit counts the same.
        size = new GnuBlockSize((long)UInt128.Min(number.Value, (UInt128)long.MaxValue), shown);
        return true;
    }

    /// <summary>This size applied to a count of things, not bytes (<c>du --inodes</c>): only the unit <c>B</c> of a suffix is left.</summary>
    public GnuBlockSize ForCounts() => this with { Unit = 1, Suffix = Suffix.EndsWith('B') ? "B" : "" };

    /// <summary>
    /// The size a command uses without an option: the first that is set of <paramref name="variable"/> (<c>DU_BLOCK_SIZE</c>),
    /// <c>BLOCK_SIZE</c> and <c>BLOCKSIZE</c>; when none is, or it is malformed, 1024 (512 under <c>POSIXLY_CORRECT</c>).
    /// </summary>
    public static GnuBlockSize FromEnvironment(string variable, Func<string, string?> env)
    {
        var spec = env(variable) ?? env("BLOCK_SIZE") ?? env("BLOCKSIZE");
        if (spec is not null && TryParse(spec, "", out var size, out _)) return size;
        return env("POSIXLY_CORRECT") is null ? Kibi : new GnuBlockSize(512);
    }
}
