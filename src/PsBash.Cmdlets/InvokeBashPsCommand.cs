using System.Globalization;
using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashPs</c> function
/// (REFACTOR-2 follow-on). Lists running processes, matching the GNU
/// coreutils / BSD <c>ps</c> surface as the psm1 oracle implemented it.
///
/// Behavioral parity oracle: the original psm1 <c>Invoke-BashPs</c>. Flag
/// surface preserved byte-for-byte:
/// <list type="bullet">
/// <item><c>aux</c> / <c>-aux</c> — BSD all-processes form.</item>
/// <item><c>-e</c> / <c>-A</c> — show all processes.</item>
/// <item><c>-f</c> — full-format output.</item>
/// <item><c>-u USER</c> — filter by user.</item>
/// <item><c>-p PID</c> — filter by single PID (oracle: single int, last wins).</item>
/// <item><c>--sort COL</c> / <c>--sort=-COL</c> — sort with optional descending.</item>
/// <item><c>-o COL,COL,...</c> — custom output columns.</item>
/// </list>
///
/// Cross-platform process enumeration:
/// <list type="bullet">
/// <item>Linux: walk <c>/proc/[pid]</c> directly (oracle: <c>Get-LinuxProcEntry</c>).</item>
/// <item>Windows / macOS: <c>System.Diagnostics.Process.GetProcesses()</c> plus
/// platform-specific batch metadata lookup (<c>Win32_Process</c> CIM on Windows,
/// <c>/bin/ps</c> on macOS) — same shape the oracle's
/// <c>Get-DotNetProcEntry</c> assembled.</item>
/// </list>
///
/// Output: typed <c>PsBash.PsEntry</c> PSObjects with the same property set the
/// oracle emitted (PID, PPID, User, CPU, Memory, MemoryMB, VSZ, RSS, TTY, Stat,
/// Start, Time, Command, CommandLine, ProcessName, WorkingSet, BashText).
/// BashText carries the format-mode rendered line (aux / default / custom).
///
/// Common-parameter collisions (declared as explicit params per the playbook
/// table — exact param-name match beats common-parameter prefix-match under
/// the PSCmdlet binder):
/// <list type="bullet">
/// <item><c>-e</c> — prefix-collides with <c>-ErrorAction</c> /
/// <c>-ErrorVariable</c>. Declared as <see cref="SwitchParameter"/>
/// <see cref="E"/>.</item>
/// <item><c>-A</c> — bare token <c>-A</c> case-folds to <c>-a</c> under the
/// case-insensitive binder, prefix-matching the catch-all
/// <see cref="Arguments"/>. Declared as <see cref="SwitchParameter"/>
/// <see cref="A"/>.</item>
/// <item><c>-p</c> — prefix-collides with <c>-PipelineVariable</c> /
/// <c>-ProgressAction</c>. Declared as nullable string <see cref="P"/>
/// (the oracle takes a single PID value).</item>
/// <item><c>-o</c> — prefix-collides with <c>-OutVariable</c> /
/// <c>-OutBuffer</c>. Declared as nullable string <see cref="O"/>.</item>
/// <item><c>-f</c> / <c>-u</c> / <c>--sort</c> / <c>aux</c> — no PowerShell
/// common-parameter prefix collision; stay in <see cref="Arguments"/> and are
/// decoded by the manual scan.</item>
/// </list>
///
/// Directive 12 (injection probe): the <c>-p</c> value is parsed via
/// <see cref="int.TryParse(string, out int)"/> — a non-integer (e.g.
/// <c>$(throw 'pwn')</c> arriving as a literal string) silently falls through
/// to "no filter match" with no output and no exception. No user-controlled
/// token is concatenated into a script body.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashPs")]
[OutputType("PsBash.PsEntry")]
public sealed class InvokeBashPsCommand : BashCmdlet
{
    [Parameter] public SwitchParameter E { get; set; }
    [Parameter] public SwitchParameter A { get; set; }
    [Parameter] public string? P { get; set; }
    [Parameter] public string? O { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }
    /// <summary>procps-ng ps's GNU long options (parser.c <c>parse_gnu_option</c>): any other <c>--NAME</c> is its error.</summary>
    private static readonly HashSet<string> s_procpsLongOptions = new(StringComparer.Ordinal)
    {
        "Group", "User", "cols", "columns", "context", "cumulative", "deselect", "forest", "format", "group", "headers",
        "help", "info", "lines", "no-headers", "no-heading", "noheaders", "noheading", "pid", "ppid", "quick-pid", "rows",
        "sid", "signames", "sort", "tty", "user", "version", "width",
    };

    /// <summary>procps-ng ps's short usage, after its error line (<c>usage()</c> without a help section).</summary>
    private const string ProcpsUsage =
        "\nUsage:\n ps [options]\n\n Try 'ps --help <simple|list|output|threads|misc|all>'\n  or 'ps --help <s|l|o|t|m|a>'\n for additional help text.\n\nFor more details see ps(1).";

    /// <summary>Sort keys the propName switch below actually maps. Anything
    /// else is a GNU ps error ("unknown sort specifier"), not a silent PID
    /// fallback.</summary>
    private static readonly HashSet<string> s_knownSortKeys = new(StringComparer.Ordinal)
    {
        "pid", "ppid", "cpu", "%cpu", "mem", "%mem", "rss", "vsz", "user", "comm", "time",
    };

    /// <summary>
    /// Parses a bash <c>ps -p</c> operand: GNU accepts a comma- and/or
    /// space-separated list of PIDs (<c>-p 1,2</c>, <c>-p "1 2"</c>), not just
    /// a single integer. Returns <c>true</c> with the parsed PID set on success.
    /// Returns <c>false</c> (a syntax error) when the operand contains any
    /// non-integer token or yields no PID at all — GNU ps errors with
    /// "process ID list syntax error" (exit 1) rather than silently listing
    /// every process. Verified against the WSL oracle (<c>ps -p abc</c> /
    /// <c>ps -p 1,abc</c> → that message, exit 1).
    /// </summary>
    private static bool TryParsePidList(string value, out HashSet<int> pids)
    {
        pids = new HashSet<int>();
        foreach (var token in value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
            {
                return false; // non-integer token → GNU "process ID list syntax error".
            }
            pids.Add(pid);
        }
        return pids.Count > 0; // an all-separator / empty operand is also a syntax error.
    }

    /// <summary>Windows' Idle (PID 0) and System (PID 4): owned by no user, whatever session the shell is in.</summary>
    internal static bool IsKernelPseudoProcess(int pid) => pid is 0 or 4;

    protected override void EndProcessing()
    {
        var args = Arguments ?? Array.Empty<string>();

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "ps", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "ps"))
            {
                WriteObject(line);
            }
            return;
        }

        // procps rejects a GNU long option it does not have (status 1, its usage text) — it was dropped silently.
        // Short and BSD options keep the old rule: one ps-bash does not implement is ignored.
        foreach (var a in args)
        {
            if (a == "--") break;
            if (a.Length > 2 && a.StartsWith("--", StringComparison.Ordinal)
                && !s_procpsLongOptions.Contains(a.AsSpan(2).ToString().Split('=')[0]))
            {
                FileSystemHelpers.WriteBashError(this, "error: unknown gnu long option\n" + ProcpsUsage);
                return;
            }
        }

        var options = ParseArgs(args);

        // GNU ps errors (exit 1, "error: process ID list syntax error" + usage)
        // when a -p operand contains a non-integer token — it does NOT silently
        // list every process. Verified against the WSL oracle
        // (`ps -p abc` / `ps -p 1,abc`). Emit before enumerating anything so no
        // process rows leak out.
        if (options.PidSyntaxError)
        {
            FileSystemHelpers.WriteBashError(
                this, "ps: error: process ID list syntax error\n\nUsage:\n ps [options]");
            return;
        }

        // GNU ps errors (exit 1, "error: unknown sort specifier" + usage) on a
        // --sort key it doesn't recognize rather than silently falling back to
        // PID order. Validate against the keys the switch below actually maps.
        if (options.SortKey != null && !s_knownSortKeys.Contains(options.SortKey.ToLowerInvariant()))
        {
            FileSystemHelpers.WriteBashError(
                this, "ps: error: unknown sort specifier\n\nUsage:\n ps [options]");
            return;
        }

        var entries = new PsProcessSource(this).Read(options);
        entries = PsFormat.Sort(entries, options.SortKey, options.SortDescending);
        foreach (var row in PsFormat.Rows(entries, options)) WriteObject(row);
    }

    /// <summary>
    /// Arg-parse phase: decodes flags (including the -e/-A/-f bundled forms
    /// and the pre-bound -p/-o explicit parameters) into a <see cref="PsOptions"/>.
    /// Unknown/unsupported flags are silently dropped (oracle parity).
    /// </summary>
    private PsOptions ParseArgs(string[] args)
    {
        var opts = new PsOptions
        {
            ShowAll = E.IsPresent || A.IsPresent,
            CustomFormat = O,
        };

        // Pre-bind value flags from explicit parameters.
        if (!string.IsNullOrEmpty(P))
        {
            if (TryParsePidList(P, out var parsed)) opts.FilterPidList = parsed;
            else opts.PidSyntaxError = true;
        }

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (string.Equals(arg, "aux", StringComparison.Ordinal) ||
                string.Equals(arg, "-aux", StringComparison.Ordinal))
            {
                opts.BsdAux = true;
                opts.ShowAll = true;
                continue;
            }
            if (string.Equals(arg, "-e", StringComparison.Ordinal) ||
                string.Equals(arg, "-A", StringComparison.Ordinal))
            {
                opts.ShowAll = true;
                continue;
            }
            if (string.Equals(arg, "-f", StringComparison.Ordinal))
            {
                opts.FullFormat = true;
                continue;
            }
            // Bundled short-flag forms (-ef / -Af / -fe / -fA) — decoded
            // per-char into the booleans above. Bash `ps -ef` is the
            // canonical full-process listing form; without this the bundled
            // tokens leak through the binder (E/A are declared SwitchParams
            // so the bare `-ef` does not prefix-match) and the operand scan
            // falls through to the default no-flag filter, which drops every
            // entry on the GitHub Actions Linux runner because every pid
            // either belongs to a different user or has TTY="?".
            if (arg.Length >= 2 && arg[0] == '-' && arg[1] != '-' &&
                arg.All(c => c == '-' || c == 'e' || c == 'A' || c == 'f'))
            {
                foreach (var ch in arg.Substring(1))
                {
                    if (ch == 'e' || ch == 'A') opts.ShowAll = true;
                    else if (ch == 'f') opts.FullFormat = true;
                }
                continue;
            }
            if (string.Equals(arg, "-u", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                opts.FilterUser = args[++i];
                continue;
            }
            if (string.Equals(arg, "-p", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                var pv = args[++i];
                if (TryParsePidList(pv, out var parsed)) opts.FilterPidList = parsed;
                else opts.PidSyntaxError = true; // GNU errors on a malformed list; never unfilter.
                continue;
            }
            if (string.Equals(arg, "-o", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                opts.CustomFormat = args[++i];
                continue;
            }
            if (arg.StartsWith("--sort=", StringComparison.Ordinal))
            {
                var sk = arg.Substring(7);
                if (sk.StartsWith("-", StringComparison.Ordinal))
                {
                    opts.SortDescending = true;
                    sk = sk.Substring(1);
                }
                opts.SortKey = sk;
                continue;
            }
            if (string.Equals(arg, "--sort", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                var sk = args[++i];
                if (sk.StartsWith("-", StringComparison.Ordinal))
                {
                    opts.SortDescending = true;
                    sk = sk.Substring(1);
                }
                opts.SortKey = sk;
                continue;
            }
            // Unknown / unsupported flags: oracle silently drops them.
        }

        return opts;
    }
}
