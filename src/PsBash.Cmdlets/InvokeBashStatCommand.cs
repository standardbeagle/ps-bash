using System.Globalization;
using System.Management.Automation;
using System.Text;
using PsBash.Cmdlets.Args;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashStat</c> function
/// (REFACTOR-2 Phase 4 follow-on). Reports file metadata in the GNU coreutils
/// <c>stat</c> shape: a default multi-line block, <c>-t</c> terse one-line
/// form, or <c>-c FORMAT</c> / <c>--printf FORMAT</c> caller-driven format.
///
/// Facts: <see cref="StatFacts"/> (one in-process <c>lstat</c> per operand on Unix; no child process).
/// Format engine: GNU coreutils 9.4 <c>stat.c</c> (file mode) — every conversion
/// (<c>%a %A %b %B %C %d %D %f %F %g %G %h %i %m %n %N %o %r %R %s %t %T %u %U %w %W %x %X %y %Y %z %Z</c>,
/// <c>%Hd %Ld %Hr %Lr</c>) with printf flags, width and precision; an unknown conversion letter prints
/// <c>?</c>, a malformed directive is "invalid directive" (exit 1). <c>-t</c> is GNU's terse format
/// (16 fields); the default block is GNU's.
/// <list type="bullet">
/// <item><c>-c FORMAT</c> — output is the formatted text + newline.</item>
/// <item><c>--printf=FORMAT</c> — the format's own backslash escapes are expanded, no newline added.</item>
/// </list>
///
/// Flag-collision audit (per the playbook table):
/// <list type="bullet">
/// <item><c>-c FORMAT</c> — bare <c>-c</c> prefix-collides with <c>-Confirm</c>
/// under the cmdlet binder. Declared as the value-bearing <see cref="C"/>
/// parameter (literal single-letter name beats common-parameter prefix
/// match). The psm1 oracle's only short-form pattern is the separated
/// <c>-c FORMAT</c>; a joined <c>-cFORMAT</c> token would land in
/// <see cref="Arguments"/> and is recovered post-parse to match the oracle's
/// <c>-eq '-c'</c> dispatch (the oracle did not match a joined form, so we
/// don't synthesize one; tokens starting with <c>-c</c> that aren't bare
/// <c>-c</c> are passed through unchanged).</item>
/// <item><c>-t</c> — no PowerShell common-parameter prefix collision; stays
/// in <see cref="Arguments"/>.</item>
/// <item><c>--printf=FORMAT</c> — long form, no collision; stays in
/// <see cref="Arguments"/> and is recovered by the manual <c>^--printf=(.+)$</c>
/// regex.</item>
/// </list>
///
/// AOT safety: no <see cref="ScriptBlock"/> construction; <c>--help</c> and
/// the not-found <c>Get-BashItem</c> shim route through parameter-bound
/// <see cref="CommandInvocationIntrinsics.InvokeScript(string, object[])"/>.
/// Missing operands route through
/// <see cref="FileSystemHelpers.WriteBashError"/> and set
/// <c>$global:LASTEXITCODE = 1</c>.
///
/// Directive 12: format strings are walked character-by-character — a
/// <c>%n$(throw 'pwn')</c> token reaches the spec switch, emits the literal
/// <c>$(throw 'pwn')</c> tail unmodified, and is never re-parsed as
/// PowerShell. The format-string value never feeds an <c>InvokeScript</c> body.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashStat")]
[OutputType(typeof(PSObject))]
public sealed class InvokeBashStatCommand : BashCmdlet
{
    private const string OptFormat = "format", OptPrintf = "printf", OptTerse = "terse", OptCached = "cached";

    /// <summary>GNU <c>stat</c> options ps-bash refuses (follow-links and file-system status need a
    /// different probe); classified by the shared parser, exit 2.</summary>
    private static readonly string[] StatValidButUnsupported =
        { "-L", "--dereference", "-f", "--file-system" };

    /// <summary>
    /// stat's option surface (GNU coreutils 9.4): <c>-c</c>/<c>--format=FMT</c>, <c>--printf=FMT</c>,
    /// <c>-t</c>/<c>--terse</c>, <c>--cached=MODE</c> (a hint for remote file systems; validated, no
    /// effect on a local stat). <c>-L</c>/<c>-f</c> (and their long forms) are valid-but-unsupported.
    /// Abbreviations take part as in getopt_long; the ambiguity list follows GNU's table order
    /// (<c>--f</c> = <c>'--file-system' '--format'</c>).
    /// </summary>
    private static readonly OptSpecSet StatSpec = new(
        new[]
        {
            new OptSpec(OptFormat, 'c', "format", OptKind.Value),
            new OptSpec(OptPrintf, '\0', "printf", OptKind.Value),
            new OptSpec(OptTerse, 't', "terse"),
            new OptSpec(OptCached, '\0', "cached", OptKind.Value),
        },
        StatValidButUnsupported,
        allowAbbrev: true,
        gnuInfoOptions: true,
        longOptionOrder: new[] { "dereference", "file-system", "format", "printf", "terse", "cached" });

    /// <summary>Pure argv scan (unit-test seam).</summary>
    internal static ParsedArgs ScanArgs(string[] args) => ArgParser.Parse(args, StatSpec);

    internal sealed class StatArgs
    {
        public ParsedArgs Parsed = null!;
        /// <summary>The effective format: the LAST of <c>-c</c>/<c>--format</c>/<c>--printf</c> wins (GNU).</summary>
        public string? Format;
        /// <summary>True when <see cref="Format"/> came from <c>--printf</c> (escapes expanded, no newline added).</summary>
        public bool FormatIsPrintf;
        /// <summary><c>-t</c>: only used when no format was given (GNU: a format beats terse).</summary>
        public bool Terse;
        public List<string> Operands = new();
        public string? Error;
    }

    /// <summary>
    /// Scan + validate. Fixes over the old hand scan: <c>-tc FMT</c>/<c>-cFMT</c> bundles, unique long
    /// prefixes (<c>--form</c>, <c>--term</c>), last format wins (the old scan preferred <c>--printf</c>
    /// over any <c>-c</c> regardless of order), a format given alongside <c>-t</c> wins, a dangling
    /// <c>-c</c> is "option requires an argument" (it was a file name), any unknown option is a usage
    /// error (exit 1; unknown long options used to be treated as file names), options after operands.
    /// </summary>
    internal static StatArgs Plan(string[] args)
    {
        var s = new StatArgs { Parsed = ScanArgs(args) };
        s.Operands = s.Parsed.Operands();
        if (s.Parsed.HasError) return s;

        foreach (var tok in s.Parsed.Tokens)
        {
            if (tok.Kind != ArgTokKind.Option) continue;
            switch (tok.OptId)
            {
                case OptFormat: s.Format = tok.Value; s.FormatIsPrintf = false; break;
                case OptPrintf: s.Format = tok.Value; s.FormatIsPrintf = true; break;
                case OptTerse: s.Terse = true; break;
                case OptCached:
                    if (tok.Value is not ("default" or "never" or "always"))
                    {
                        s.Error = $"stat: invalid argument '{tok.Value}' for '--cached'\n"
                            + "Valid arguments are:\n  - 'default'\n  - 'never'\n  - 'always'\n"
                            + "Try 'stat --help' for more information.";
                        return s;
                    }
                    break;
            }
        }
        if (s.Operands.Count == 0)
            s.Error = FileSystemHelpers.MissingOperandMessage("stat");
        return s;
    }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    /// <summary>
    /// The bash <c>-c FORMAT</c> (caller-driven format) value flag — declared
    /// explicitly because the bare token <c>-c</c> prefix-collides with the
    /// <c>-Confirm</c> common parameter. The parameter is literally named
    /// <c>C</c> so the binder routes by exact name (which beats a common-
    /// parameter prefix match; an <c>[Alias("c")]</c> on a longer name would
    /// not be sufficient). Re-injected as <c>-c VALUE</c> before parsing; from the
    /// transpiler (<c>PsEmitter.OrderedArgCommands</c>) every flag arrives in
    /// <see cref="Arguments"/> instead.
    /// </summary>
    [Parameter]
    public string? C { get; set; }

    protected override void EndProcessing()
    {
        var args = Arguments ?? Array.Empty<string>();
        if (C is not null)
        {
            var withC = new string[args.Length + 2];
            withC[0] = "-c";
            withC[1] = C;
            args.CopyTo(withC, 2);
            args = withC;
        }

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "stat", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "stat"))
            {
                WriteObject(line);
            }
            return;
        }

        var plan = Plan(args);
        if (FileSystemHelpers.TryWriteParseError(this, "stat", plan.Parsed)) return;
        if (FileSystemHelpers.TryHandleInfoOptions(this, "stat", plan.Parsed)) return;
        if (plan.Error is { } planError)
        {
            FileSystemHelpers.WriteBashError(this, planError);
            FileSystemHelpers.SetLastExitCode(this, 1);
            return;
        }
        // GNU: a format beats -t; with neither, the default multi-line block (chosen per entry: a device node
        // adds "Device type:"). -c ends each entry with a newline, --printf adds none.
        string? format = plan.Format;
        bool printf = plan.Format is not null && plan.FormatIsPrintf;
        if (format is null && plan.Terse) format = TerseFormat;
        bool needBirth = format is null || NeedsBirth(format);
        bool hadError = false;

        foreach (var target in plan.Operands)
        {
            var entry = StatFacts.Read(this, target, needBirth, out var error);
            if (entry is null)
            {
                FileSystemHelpers.WriteBashError(this, error!);
                hadError = true;
                continue;
            }

            string fmt = format ?? DefaultFormat(entry);
            if (!TryFormat(entry, fmt, printf, out var text, out var badDirective, defaultBlock: format is null))
            {
                // GNU dies at the first malformed directive (`%5`, `% %`): status 1, no further operands.
                FileSystemHelpers.WriteBashError(this, $"stat: {GnuQuote.Locale(badDirective!)}: invalid directive");
                FileSystemHelpers.SetLastExitCode(this, 1);
                return;
            }
            // -c and -t end each entry with a newline; --printf adds none, and the default block ends with its own.
            if (!printf && format is not null) text += "\n";
            // The serializer ends each record with a newline; a stored one printed a blank line after every stat.
            entry.BashText = BashRuntime.NormalizeBashText(text);
            WriteObject(ToObject(entry));
        }

        if (hadError)
        {
            FileSystemHelpers.SetLastExitCode(this, 1);
        }
    }

    private static PSObject ToObject(StatFacts e)
    {
        var obj = new PSObject();
        obj.TypeNames.Insert(0, "PsBash.StatEntry");
        obj.Properties.Add(new PSNoteProperty("Name", e.Name));
        obj.Properties.Add(new PSNoteProperty("FullPath", e.FullPath));
        obj.Properties.Add(new PSNoteProperty("IsDirectory", e.Type == 'd'));
        obj.Properties.Add(new PSNoteProperty("SizeBytes", e.Size));
        obj.Properties.Add(new PSNoteProperty("Permissions", FindStat.SymbolicMode(e.Type, e.Mode)));
        obj.Properties.Add(new PSNoteProperty("OctalPerms", Convert.ToString(e.Mode, 8).PadLeft(4, '0')));
        obj.Properties.Add(new PSNoteProperty("LinkCount", (int)Math.Min(e.Links, int.MaxValue)));
        obj.Properties.Add(new PSNoteProperty("Owner", e.Owner ?? "UNKNOWN"));
        obj.Properties.Add(new PSNoteProperty("Group", e.Group ?? "UNKNOWN"));
        obj.Properties.Add(new PSNoteProperty("Uid", e.Uid));
        obj.Properties.Add(new PSNoteProperty("Gid", e.Gid));
        obj.Properties.Add(new PSNoteProperty("Inode", (long)e.Inode));
        obj.Properties.Add(new PSNoteProperty("Blocks", e.Blocks512));
        obj.Properties.Add(new PSNoteProperty("Device", (long)e.Device));
        obj.Properties.Add(new PSNoteProperty("LastModified", e.Mtime.Local));
        obj.Properties.Add(new PSNoteProperty("MtimeEpoch", e.Mtime.Seconds));
        obj.Properties.Add(new PSNoteProperty("AccessTime", e.Atime.Local));
        obj.Properties.Add(new PSNoteProperty("AtimeEpoch", e.Atime.Seconds));
        obj.Properties.Add(new PSNoteProperty("ChangeTime", e.Ctime.Local));
        obj.Properties.Add(new PSNoteProperty("CtimeEpoch", e.Ctime.Seconds));
        obj.Properties.Add(new PSNoteProperty("BashText", e.BashText));
        return obj;
    }

    // ── format engine (GNU coreutils 9.4 stat.c, file mode) ─────────────────

    /// <summary><c>-t</c>: GNU's terse format (no SELinux context).</summary>
    internal const string TerseFormat = "%n %s %b %f %u %g %D %i %h %t %T %X %Y %Z %W %o";

    /// <summary>GNU's default block. <c>File:</c> names the operand unquoted (a link as <c>l -> target</c>); a
    /// device node gets <c>Device type:</c> after its link count.</summary>
    private static string DefaultFormat(StatFacts e) =>
        "  File: \u0001\n"
        + "  Size: %-10s\tBlocks: %-10b IO Block: %-6o %F\n"
        + (e.Type is 'c' or 'b'
            ? "Device: %Hd,%Ld\tInode: %-11i Links: %-5h Device type: %Hr,%Lr\n"
            : "Device: %Hd,%Ld\tInode: %-11i Links: %h\n")
        + "Access: (%04a/%10.10A)  Uid: (%5u/%8U)   Gid: (%5g/%8G)\n"
        + "Access: %x\nModify: %y\nChange: %z\n Birth: %w\n";

    private static bool NeedsBirth(string fmt) => fmt.Contains('W') || fmt.Contains('w');

    /// <summary>
    /// Expands <paramref name="fmt"/> for one entry, GNU's way: <c>%[flags][width][.precision]X</c> with flags
    /// <c>-0#+ '</c>; an unknown conversion letter prints <c>?</c>; a lone trailing <c>%</c> is literal; a
    /// directive that ends before its conversion, or whose conversion is not a letter (<c>%5</c>, <c>% %</c>), is
    /// "invalid directive" (<paramref name="bad"/> is its text). The format is walked character by character and a
    /// substituted value is never re-read (Directive 12): with <c>--printf</c> only the format's own backslash escapes
    /// are expanded, never a file name's.
    /// </summary>
    internal static bool TryFormat(StatFacts e, string fmt, bool printf, out string text, out string? bad,
        bool defaultBlock = false)
    {
        var sb = new StringBuilder();
        bad = null;
        text = string.Empty;
        int i = 0;
        while (i < fmt.Length)
        {
            char c = fmt[i];
            if (c == '\u0001' && defaultBlock)
            {
                // The default block's File: line (an unquoted %N).
                sb.Append(e.Operand);
                if (e.LinkTarget is { } t) sb.Append(" -> ").Append(t);
                i++;
                continue;
            }
            if (c == '\\' && printf)
            {
                int end = i + 1;
                // The literal run up to the next directive, escapes and all (\\, \NNN, \xHH): BashEscapes reads each
                // whole, and a value substituted later is never seen by it.
                while (end < fmt.Length && fmt[end] != '%') end++;
                sb.Append(BashRuntime.ExpandEscapeSequences(fmt[i..end]));
                i = end;
                continue;
            }
            if (c != '%')
            {
                sb.Append(c);
                i++;
                continue;
            }
            if (i + 1 >= fmt.Length)
            {
                sb.Append('%');
                break;
            }
            int start = i;
            i++;
            if (fmt[i] == '%')
            {
                sb.Append('%');
                i++;
                continue;
            }
            string flags = "";
            while (i < fmt.Length && fmt[i] is '-' or '0' or '#' or '+' or ' ' or '\'' or 'I') flags += fmt[i++];
            int width = -1;
            int ws = i;
            while (i < fmt.Length && char.IsAsciiDigit(fmt[i])) i++;
            if (i > ws) width = int.Parse(fmt.AsSpan(ws, i - ws), CultureInfo.InvariantCulture);
            int precision = -1;
            if (i < fmt.Length && fmt[i] == '.')
            {
                i++;
                int ps = i;
                while (i < fmt.Length && char.IsAsciiDigit(fmt[i])) i++;
                precision = i > ps ? int.Parse(fmt.AsSpan(ps, i - ps), CultureInfo.InvariantCulture) : 0;
            }
            if (i >= fmt.Length || !char.IsAsciiLetter(fmt[i]))
            {
                bad = fmt[start..Math.Min(i + 1, fmt.Length)];
                return false;
            }
            char conv = fmt[i++];
            if (conv is 'H' or 'L')
            {
                // %Hd/%Ld (st_dev) and %Hr/%Lr (st_rdev): major/minor in decimal.
                if (i < fmt.Length && fmt[i] is 'd' or 'r')
                {
                    ulong dev = fmt[i] == 'd' ? e.Device : e.RawDevice;
                    i++;
                    var layout = PsBash.Core.Platform.PosixStat.Current;
                    sb.Append(Num(conv == 'H'
                        ? PsBash.Core.Platform.PosixStat.DeviceMajor(dev, layout)
                        : PsBash.Core.Platform.PosixStat.DeviceMinor(dev, layout), flags, width, precision, 10));
                    continue;
                }
                sb.Append('?');
                continue;
            }
            sb.Append(conv switch
            {
                'a' => Num((ulong)e.Mode, flags, width, precision, 8),
                'A' => Str(FindStat.SymbolicMode(e.Type, e.Mode), flags, width, precision),
                'b' => Num((ulong)Math.Max(0, e.Blocks512), flags, width, precision, 10),
                'B' => Num(512, flags, width, precision, 10),
                'C' => Str("?", flags, width, precision),
                'd' => Num(e.Device, flags, width, precision, 10),
                'D' => Num(e.Device, flags, width, precision, 16),
                'f' => Num(e.RawMode, flags, width, precision, 16),
                'F' => Str(TypeName(e), flags, width, precision),
                'g' => Num(e.Gid, flags, width, precision, 10),
                'G' => Str(e.Group ?? "UNKNOWN", flags, width, precision),
                'h' => Num(e.Links, flags, width, precision, 10),
                'i' => Num(e.Inode, flags, width, precision, 10),
                'm' => Str(e.MountPoint(), flags, width, precision),
                'n' => Str(e.Operand, flags, width, precision),
                'N' => Str(GnuQuote.Always(e.Operand) + (e.LinkTarget is { } lt ? " -> " + GnuQuote.Always(lt) : ""),
                    flags, width, precision),
                'o' => Num((ulong)Math.Max(0, e.IoBlock), flags, width, precision, 10),
                's' => Num((ulong)Math.Max(0, e.Size), flags, width, precision, 10),
                'r' => Num(e.RawDevice, flags, width, precision, 10),
                'R' => Num(e.RawDevice, flags, width, precision, 16),
                't' => Num(PsBash.Core.Platform.PosixStat.DeviceMajor(e.RawDevice, PsBash.Core.Platform.PosixStat.Current), flags, width, precision, 16),
                'T' => Num(PsBash.Core.Platform.PosixStat.DeviceMinor(e.RawDevice, PsBash.Core.Platform.PosixStat.Current), flags, width, precision, 16),
                'u' => Num(e.Uid, flags, width, precision, 10),
                'U' => Str(e.Owner ?? "UNKNOWN", flags, width, precision),
                'w' => Str(e.Birth is { } bw ? Human(bw) : "-", flags, width, precision),
                'W' => Epoch(e.Birth ?? default, flags, width, precision),
                'x' => Str(Human(e.Atime), flags, width, precision),
                'X' => Epoch(e.Atime, flags, width, precision),
                'y' => Str(Human(e.Mtime), flags, width, precision),
                'Y' => Epoch(e.Mtime, flags, width, precision),
                'z' => Str(Human(e.Ctime), flags, width, precision),
                'Z' => Epoch(e.Ctime, flags, width, precision),
                _ => "?",
            });
        }
        text = sb.ToString();
        return true;
    }

    private static string TypeName(StatFacts e) => e.Type switch
    {
        'd' => "directory",
        'l' => "symbolic link",
        'p' => "fifo",
        's' => "socket",
        'c' => "character special file",
        'b' => "block special file",
        _ => e.Size == 0 ? "regular empty file" : "regular file",
    };

    /// <summary><c>%s</c> with printf's string flags: precision truncates, width pads (left with <c>-</c>).</summary>
    private static string Str(string s, string flags, int width, int precision)
    {
        if (precision >= 0 && s.Length > precision) s = s[..precision];
        return Pad(s, flags, width, zeroOk: false);
    }

    /// <summary>An unsigned conversion (<c>%u</c>/<c>%o</c>/<c>%x</c>): precision is a minimum digit count,
    /// <c>#</c> prefixes <c>0</c> (octal) or <c>0x</c> (hex, non-zero), <c>0</c> pads with zeros when no
    /// precision and no <c>-</c> is given.</summary>
    private static string Num(ulong v, string flags, int width, int precision, int radix)
    {
        string digits = radix switch
        {
            8 => Convert.ToString((long)v, 8),
            16 => v.ToString("x", CultureInfo.InvariantCulture),
            _ => v.ToString(CultureInfo.InvariantCulture),
        };
        if (precision >= 0 && digits.Length < precision) digits = digits.PadLeft(precision, '0');
        if (precision == 0 && v == 0) digits = "";
        string prefix = "";
        if (flags.Contains('#'))
        {
            if (radix == 8 && !digits.StartsWith('0')) prefix = "0";
            else if (radix == 16 && v != 0) prefix = "0x";
        }
        if (width > 0 && flags.Contains('0') && !flags.Contains('-') && precision < 0)
            return prefix + digits.PadLeft(width - prefix.Length, '0');
        return Pad(prefix + digits, flags, width, zeroOk: false);
    }

    private static string Pad(string s, string flags, int width, bool zeroOk)
    {
        if (width <= s.Length) return s;
        return flags.Contains('-') ? s.PadRight(width) : s.PadLeft(width, zeroOk ? '0' : ' ');
    }

    /// <summary><c>%X</c>-style seconds since the epoch; a precision adds that many digits of the fraction
    /// (nanoseconds, zero-filled past 9), as GNU's <c>out_epoch_sec</c>.</summary>
    private static string Epoch(StatTime t, string flags, int width, int precision)
    {
        string s = t.Seconds.ToString(CultureInfo.InvariantCulture);
        if (precision > 0)
        {
            string frac = t.Nanoseconds.ToString("D9", CultureInfo.InvariantCulture);
            frac = precision <= 9 ? frac[..precision] : frac + new string('0', precision - 9);
            s += "." + frac;
        }
        if (width > s.Length && flags.Contains('0') && !flags.Contains('-'))
        {
            bool neg = s.StartsWith('-');
            return neg ? "-" + s[1..].PadLeft(width - 1, '0') : s.PadLeft(width, '0');
        }
        return Pad(s, flags, width, zeroOk: false);
    }

    /// <summary><c>%x</c>-style local time: <c>2026-12-01 08:40:18.781345357 -0600</c>.</summary>
    internal static string Human(StatTime t)
    {
        var utc = DateTimeOffset.FromUnixTimeSeconds(t.Seconds);
        var offset = TimeZoneInfo.Local.GetUtcOffset(utc.UtcDateTime);
        var local = utc.ToOffset(offset);
        int mins = (int)Math.Round(offset.TotalMinutes);
        char sign = mins < 0 ? '-' : '+';
        mins = Math.Abs(mins);
        return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            + "." + t.Nanoseconds.ToString("D9", CultureInfo.InvariantCulture)
            + " " + sign + (mins / 60).ToString("D2", CultureInfo.InvariantCulture)
            + (mins % 60).ToString("D2", CultureInfo.InvariantCulture);
    }
}
