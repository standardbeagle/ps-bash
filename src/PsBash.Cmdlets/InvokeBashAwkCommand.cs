using System.Management.Automation;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashAwk</c> function web
/// (REFACTOR-2 follow-on). The psm1 implementation was a regex/string-scan
/// approximation of awk; this cmdlet drives a real recursive-descent interpreter
/// (<see cref="AwkInterpreter"/> → <see cref="AwkParser"/> →
/// <see cref="AwkMachine"/>), closing the five differential parity gaps the psm1
/// version could not express (field string-concat, <c>+=</c> accumulation,
/// <c>index()</c> in print position, <c>split()</c> into an array, <c>if/else</c>).
///
/// Flags: <c>-F FS</c> field separator (also joined <c>-FFS</c>), <c>-v VAR=VAL</c>
/// pre-BEGIN assignment, <c>-f FILE</c> program file. <c>-v</c> prefix-collides
/// with the <c>-Verbose</c> common parameter (a bare <c>-v</c> would bind to
/// <c>-Verbose</c> and the assignment would be lost), so it is declared as the
/// value-bearing <see cref="V"/> decoy; the joined <c>-vVAR=VAL</c> form and all
/// other flags flow through <see cref="Arguments"/> via
/// <c>ValueFromRemainingArguments</c> and the manual scan in
/// <see cref="EndProcessing"/>.
///
/// Input: with no file operands, records come from the pipeline (stdin mode);
/// otherwise each operand is a data file read via the streaming
/// <see cref="BashFileSystem"/> primitive with NR cumulative across files and
/// FNR reset per file. File-open errors emit through
/// <see cref="FileSystemHelpers.WriteBashError"/> (one ErrorRecord). Output is one BashObject per output line.
///
/// Oracle: GNU awk via <c>AwkDifferentialTests</c> (byte-level bash parity) and
/// the hand-asserted <c>InvokeBashAwkFileModeTests</c>.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashAwk")]
[OutputType(typeof(PSObject))]
public sealed class InvokeBashAwkCommand : BashCmdlet
{
    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    /// <summary>
    /// <c>-v VAR=VAL</c> — declared explicitly because the bare token <c>-v</c>
    /// prefix-collides with the <c>-Verbose</c> common parameter and would
    /// otherwise be silently bound (the assignment dropped) before reaching
    /// <see cref="Arguments"/>. Value-bearing so <c>-v x=5</c> captures the
    /// assignment text; repeated <c>-v</c> accumulate.
    /// </summary>
    [Parameter]
    public string[]? V { get; set; }

    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    // INPUT MODES (memory bound). Three, chosen once the program is parsed:
    //  1. stdin, STREAMING (no file operands, no main-input getline): BEGIN runs in BeginProcessing,
    //     each pipeline record is fed to the machine in ProcessRecord as it arrives, END runs in
    //     EndProcessing. Nothing collects stdin.
    //  2. stdin, BUFFERED (no file operands, program has a plain `getline [var]` or `getline < "-"`):
    //     a main-input getline PULLS the next record from inside a rule, but this cmdlet is push-driven
    //     (the pipeline hands us records in ProcessRecord). Decided statically from the AST
    //     (AwkProgram.UsesMainInput): only such programs buffer stdin (O(input) memory); every record is
    //     collected in ProcessRecord and the WHOLE run (BEGIN, main loop, END) happens in EndProcessing
    //     as a pull loop over the buffer — BEGIN is deferred too, so a BEGIN-time getline sees the first
    //     record. Output stays on the cmdlet thread (no worker thread, no queue).
    //  3. FILE operands: the machine pulls from AwkMainInput (files opened lazily, one at a time), BEGIN
    //     runs in BeginProcessing, the main loop and END in EndProcessing; getline crosses file
    //     boundaries exactly like the main loop (FNR reset, FILENAME updated). If the program has a
    //     main-input getline the pipeline (if any) is buffered for `getline < "-"` and BEGIN is deferred
    //     to EndProcessing too, so a BEGIN-time `getline < "-"` sees the piped records.
    private AwkMachine? _machine;
    private AwkProgram? _program;
    private AwkShell? _shell;
    private List<string> _files = new();
    private readonly List<string> _stdinBuffer = new();
    private int _fileError;
    private bool _stdinMode;
    private bool _bufferStdin;  // mode 2, or mode 3 with a getline that may read the pipeline
    private bool _halt;     // version/help/usage/syntax/runtime error: ignore everything that follows


    /// <summary>gawk 5.2's short option letters (its getopt string <c>F:f:v:W;bcCd::D::e:E:ghi:Il:L::nNo::Op::MPrSstVYZ:</c>).</summary>
    private const string GawkShortOptions = "FfvWbcCdDeEghiIlLnNoOpMPrSstVYZ";

    /// <summary>gawk 5.2's long options (getopt_long: a unique prefix selects one, so any prefix of these is known).</summary>
    private static readonly string[] GawkLongOptions =
    {
        "assign", "bignum", "characters-as-bytes", "copyright", "debug", "dump-variables", "exec", "field-separator",
        "file", "gen-pot", "help", "include", "lint", "lint-old", "load", "no-optimize", "non-decimal-data", "nostalgia",
        "optimize", "parsedebug", "persist", "posix", "pretty-print", "profile", "re-interval", "sandbox", "source",
        "trace", "traditional", "use-lc-numeric", "version",
    };

    /// <summary>
    /// The gawk long option <paramref name="name"/> (no leading <c>--</c>, no <c>=value</c>) names, as getopt_long
    /// resolves it: an exact name, else the one option it is a prefix of (<c>sand</c> → <c>sandbox</c>). Null when it
    /// names none or is ambiguous (<c>p</c>: posix, pretty-print, profile, …) — gawk's usage error either way.
    /// </summary>
    internal static string? ResolveGawkLong(string name)
    {
        if (name.Length == 0) return null;
        string? found = null;
        foreach (var o in GawkLongOptions)
        {
            if (o == name) return o;
            if (!o.StartsWith(name, StringComparison.Ordinal)) continue;
            if (found is not null) return null; // ambiguous
            found = o;
        }
        return found;
    }

    /// <summary>The outcome of scanning awk's argv (<see cref="ScanOptions"/>). Pure data.</summary>
    internal sealed class AwkOptions
    {
        public string? FieldSeparator;
        public readonly List<string> Assignments = new();
        public readonly List<string> ProgramFiles = new();
        public string? ProgramText;
        public readonly List<string> Files = new();
        public bool Sandbox;
        public bool Help;
        public bool Version;
        /// <summary>A gawk option ps-bash does not implement, as GNU names it (<c>-P</c>, <c>--posix</c>): refused, exit 2.</summary>
        public string? Unsupported;
        /// <summary>gawk's usage error (status 1): the usage text on stderr, after <see cref="UsageMessage"/> when set.</summary>
        public bool Usage;
        public string? UsageMessage;
        /// <summary>Non-fatal diagnostics (an unknown <c>-W name</c> is ignored with a warning).</summary>
        public readonly List<string> Warnings = new();

        public void AddOperand(string arg)
        {
            if (ProgramFiles.Count == 0 && ProgramText == null) ProgramText = arg;
            else Files.Add(arg);
        }

        public bool Stopped => Unsupported is not null || Usage || Help || Version;
    }

    /// <summary>
    /// Scan awk's argv as gawk 5.2's getopt does (<c>F:f:v:W;bcCd::D::e:E:ghi:Il:L::nNo::Op::MPrSstVYZ:</c>): short
    /// options bundle (<c>-Sf prog</c>, <c>-vx=1</c>), a value is the rest of the word or the next word, long options
    /// take a unique prefix and <c>=value</c> or the next word, <c>-W name[=value]</c> is <c>--name[=value]</c>, and
    /// option parsing ends at <c>--</c> or the first operand (the program text, or the first file when <c>-f</c> gave
    /// the program; POSIX). Implemented: <c>-F -f -v -S/--sandbox -h -V</c>. Every other gawk option stops the scan as
    /// <see cref="AwkOptions.Unsupported"/> — never an operand. REGRESSION: <c>awk --sandbox -f p.awk</c> dropped
    /// <c>--sandbox</c> and ran <c>system()</c>; <c>awk -P 'prog'</c> took <c>-P</c> as the program text.
    /// </summary>
    internal static AwkOptions ScanOptions(string[] args)
    {
        var o = new AwkOptions();
        bool optionsEnded = false;
        for (int i = 0; i < args.Length && !o.Stopped; i++)
        {
            string arg = args[i];
            if (optionsEnded) { o.AddOperand(arg); continue; }
            if (arg == "--") { optionsEnded = true; continue; }
            if (arg.Length < 2 || arg[0] != '-') { optionsEnded = true; o.AddOperand(arg); continue; }
            if (arg[1] == '-') { LongOption(o, args, ref i, arg.Substring(2), fromW: false); continue; }

            for (int j = 1; j < arg.Length && !o.Stopped; j++)
            {
                char c = arg[j];
                if (c is 'F' or 'f' or 'v' or 'W')
                {
                    string? value = j + 1 < arg.Length ? arg.Substring(j + 1) : i + 1 < args.Length ? args[++i] : null;
                    if (value is null) { o.Usage = true; o.UsageMessage = $"awk: option requires an argument -- {c}"; break; }
                    switch (c)
                    {
                        case 'F': o.FieldSeparator = ProcessEscapes(value); break;
                        case 'f': o.ProgramFiles.Add(value); break;
                        case 'v': o.Assignments.Add(value); break;
                        default: LongOption(o, args, ref i, value, fromW: true); break;
                    }
                    break; // the value took the rest of the word
                }
                if (c == 'S') o.Sandbox = true;
                else if (c == 'h') o.Help = true;
                else if (c == 'V') o.Version = true;
                else if (GawkShortOptions.Contains(c)) o.Unsupported = "-" + c;
                else o.Usage = true; // not a gawk option: usage text, status 1 (REGRESSION: `awk -Q` ran `-Q` as the program)
            }
        }
        return o;
    }

    /// <summary>One long option <paramref name="body"/> (<c>name[=value]</c>), from <c>--body</c> or <c>-W body</c>.</summary>
    private static void LongOption(AwkOptions o, string[] args, ref int i, string body, bool fromW)
    {
        int eq = body.IndexOf('=');
        string name = eq < 0 ? body : body.Substring(0, eq);
        string? value = eq < 0 ? null : body.Substring(eq + 1);
        if (ResolveGawkLong(name) is not { } option)
        {
            // gawk: an unknown `-W name` is a warning and ignored; an unknown or ambiguous `--name` the usage error.
            if (fromW) o.Warnings.Add($"awk: option `-W {body}' unrecognized, ignored");
            else o.Usage = true;
            return;
        }
        switch (option)
        {
            case "file":
            case "field-separator":
            case "assign":
                value ??= i + 1 < args.Length ? args[++i] : null;
                if (value is null) { o.Usage = true; o.UsageMessage = $"awk: option '--{option}' requires an argument"; return; }
                if (option == "file") o.ProgramFiles.Add(value);
                else if (option == "assign") o.Assignments.Add(value);
                else o.FieldSeparator = ProcessEscapes(value);
                return;
            case "sandbox":
                if (value is not null) { o.Usage = true; o.UsageMessage = "awk: option '--sandbox' doesn't allow an argument"; return; }
                o.Sandbox = true;
                return;
            case "help": o.Help = true; return;
            case "version": o.Version = true; return;
            default: o.Unsupported = "--" + option; return;
        }
    }

    /// <summary>gawk 5.2's usage text (<c>usage()</c>), which it writes to stderr for an unknown option.</summary>
    internal const string GawkUsage =
        "Usage: awk [POSIX or GNU style options] -f progfile [--] file ...\n" +
        "Usage: awk [POSIX or GNU style options] [--] 'program' file ...\n" +
        "POSIX options:\t\tGNU long options: (standard)\n" +
        "\t-f progfile\t\t--file=progfile\n" +
        "\t-F fs\t\t\t--field-separator=fs\n" +
        "\t-v var=val\t\t--assign=var=val\n" +
        "Short options:\t\tGNU long options: (extensions)\n" +
        "\t-b\t\t\t--characters-as-bytes\n" +
        "\t-c\t\t\t--traditional\n" +
        "\t-C\t\t\t--copyright\n" +
        "\t-d[file]\t\t--dump-variables[=file]\n" +
        "\t-D[file]\t\t--debug[=file]\n" +
        "\t-e 'program-text'\t--source='program-text'\n" +
        "\t-E file\t\t\t--exec=file\n" +
        "\t-g\t\t\t--gen-pot\n" +
        "\t-h\t\t\t--help\n" +
        "\t-i includefile\t\t--include=includefile\n" +
        "\t-I\t\t\t--trace\n" +
        "\t-l library\t\t--load=library\n" +
        "\t-L[fatal|invalid|no-ext]\t--lint[=fatal|invalid|no-ext]\n" +
        "\t-M\t\t\t--bignum\n" +
        "\t-N\t\t\t--use-lc-numeric\n" +
        "\t-n\t\t\t--non-decimal-data\n" +
        "\t-o[file]\t\t--pretty-print[=file]\n" +
        "\t-O\t\t\t--optimize\n" +
        "\t-p[file]\t\t--profile[=file]\n" +
        "\t-P\t\t\t--posix\n" +
        "\t-r\t\t\t--re-interval\n" +
        "\t-s\t\t\t--no-optimize\n" +
        "\t-S\t\t\t--sandbox\n" +
        "\t-t\t\t\t--lint-old\n" +
        "\t-V\t\t\t--version\n" +
        "\n" +
        "To report bugs, use the `gawkbug' program.\n" +
        "For full instructions, see the node `Bugs' in `gawk.info'\n" +
        "which is section `Reporting Problems and Bugs' in the\n" +
        "printed version.  This same information may be found at\n" +
        "https://www.gnu.org/software/gawk/manual/html_node/Bugs.html.\n" +
        "PLEASE do NOT try to report bugs by posting in comp.lang.awk,\n" +
        "or by using a web forum such as Stack Overflow.\n" +
        "\n" +
        "gawk is a pattern scanning and processing language.\n" +
        "By default it reads standard input and writes standard output.\n" +
        "\n" +
        "Examples:\n" +
        "\tawk '{ sum += $1 }; END { print sum }' file\n" +
        "\tawk -F: '{ print $1 }' /etc/passwd";

    protected override void BeginProcessing()
    {
        base.BeginProcessing();
        var args = Arguments ?? Array.Empty<string>();

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "awk", args)) { _halt = true; return; }
        if (Array.IndexOf(args, "--help") >= 0) { ShowHelp(); return; }

        var opts = ScanOptions(args);
        foreach (var w in opts.Warnings) FileSystemHelpers.WriteStderr(this, w);
        if (opts.Unsupported is { } unsupported)
        {
            FileSystemHelpers.WriteBashError(this, $"awk: option '{unsupported}' is recognized but not supported by ps-bash");
            FileSystemHelpers.SetLastExitCode(this, 2);
            _halt = true;
            return;
        }
        // An option gawk does not have (or an ambiguous prefix, a missing value) is its usage error: the usage text
        // on stderr, status 1 — never the program text. REGRESSION: `awk --bogus` ran `--bogus` as the program.
        if (opts.Usage) { UsageError(opts.UsageMessage); return; }
        if (opts.Help) { ShowHelp(); return; }
        if (opts.Version) { FileSystemHelpers.TryHandleVersion(this, "awk", new[] { "--version" }); _halt = true; return; }

        string? fieldSep = opts.FieldSeparator;
        var varAssignments = new List<string>();
        if (V != null) varAssignments.AddRange(V);
        varAssignments.AddRange(opts.Assignments);
        var programFiles = opts.ProgramFiles;
        string? programText = opts.ProgramText;
        var files = opts.Files;

        // Program text: -f files concatenated, else the first non-flag operand.
        if (programFiles.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var pf in programFiles)
            {
                string resolved;
                try { resolved = FileSystemHelpers.ProviderPath(this, pf); }
                catch (Exception ex)
                {
                    if (FileSystemHelpers.IsPipelineStop(ex)) throw;
                    FileSystemHelpers.WriteBashError(this, $"awk: can't open source file {pf}: {ex.Message}");
                    FileSystemHelpers.SetLastExitCode(this, 2);
                    _halt = true;
                    return;
                }
                if (!File.Exists(resolved))
                {
                    FileSystemHelpers.WriteBashError(this, $"awk: fatal: cannot open source file `{pf}' for reading: No such file or directory");
                    FileSystemHelpers.SetLastExitCode(this, 2);
                    _halt = true;
                    return;
                }
                sb.Append(BashFileSystem.ReadAllText(resolved));
                sb.Append('\n');
            }
            programText = sb.ToString();
        }

        // gawk with no program: its usage text on stderr, status 1.
        if (programText == null) { UsageError(null); return; }

        AwkProgram program;
        try
        {
            program = AwkInterpreter.Parse(programText);
        }
        catch (AwkInterpreter.AwkSyntaxException ex)
        {
            FileSystemHelpers.WriteBashError(this, ex.Message);
            FileSystemHelpers.SetLastExitCode(this, ex.ExitCode);
            _halt = true;
            return;
        }

        var machine = new AwkMachine(program, line => WriteObject(BashRuntime.NewBashObject(line + "\n")))
        {
            Sandbox = opts.Sandbox,
            // The error stream, not Console.Error: inside the host that bypassed 2> f and 2>&1.
            WriteStderr = text => FileSystemHelpers.WriteStderrBytes(this, text),
        };

        if (fieldSep != null) machine.SetFieldSeparator(fieldSep);
        foreach (var assign in varAssignments)
        {
            int eq = assign.IndexOf('=');
            if (eq > 0)
            {
                string name = assign.Substring(0, eq);
                string value = ProcessEscapes(assign.Substring(eq + 1));
                machine.SetVarInitial(name, AwkValue.StrNum(value));
            }
        }

        machine.Warn = msg => FileSystemHelpers.WriteStderr(this, msg);
        _machine = machine;
        _program = program;
        _files = files;
        _stdinMode = files.Count == 0;
        _bufferStdin = program.UsesMainInput;

        _shell = new AwkShell(this);
        machine.Shell = _shell;
        machine.ResolvePath = ResolveGetlineFile;

        if (_stdinMode && _bufferStdin)
        {
            // Mode 2: everything (BEGIN included) runs in EndProcessing over the buffered records.
            var source = new AwkMainInput(Array.Empty<string>(), _ => null, machine.StartFile, _stdinBuffer);
            machine.MainInput = source;
            machine.StdinInput = source;
            return;
        }

        if (!_stdinMode)
        {
            // Mode 3. `getline < "-"` reads the pipeline, which is only collected (ProcessRecord)
            // when the program can ask for it — and then BEGIN waits for it too (EndProcessing), so a
            // BEGIN-time `getline < "-"` sees the piped records.
            machine.MainInput = new AwkMainInput(files, OpenOperand, machine.StartFile, null);
            if (_bufferStdin)
            {
                machine.StdinInput = new AwkListSource(_stdinBuffer);
                return;
            }
        }

        // BEGIN runs before the first record. A runtime fault (bad dynamic regex, field index past
        // the ceiling, a regex that blows the match-time budget) must surface as an awk error with
        // whatever output was already produced flushed — never an unhandled .NET exception, which
        // would tear down the shared host runspace.
        Guarded(() =>
        {
            machine.RunBegin();
            if (!machine.Exited && _stdinMode) machine.StartFile("");
        });
    }

    // Records become LINES first: a piece without its newline (`printf a`) waits for the rest (LineAssembler).
    private readonly LineAssembler _lines = new();

    protected override void ProcessRecord()
    {
        if (_lines.Feed(InputObject) is { } record) { InputObject = record; ProcessInputRecord(); }
    }

    private void ProcessInputRecord()
    {
        if (_halt || _machine is null || InputObject is null) return;
        var machine = _machine;

        if (_bufferStdin)
        {
            // Modes 2 and 3: collect; the machine pulls from the buffer in EndProcessing / via getline.
            _stdinBuffer.AddRange(SplitRecords(InputObject));
            return;
        }
        // Input this run will never read: file operands (mode 3 without a getline on `-`), a program of BEGIN rules only
        // (gawk reads nothing then), or an `exit` already taken. Stop the producer, as gawk's exit gives it SIGPIPE,
        // instead of draining it: `yes | awk 'BEGIN{print 1}'` never ended.
        if ((!_stdinMode && !NamesStdin(_files)) || machine.Exited || _program is { Main.Count: 0, End.Count: 0 })
        {
            StopUpstream();
            return;
        }

        Guarded(() =>
        {
            foreach (var record in SplitRecords(InputObject))
            {
                machine.ProcessRecord(record);
                if (machine.Exited) break;
            }
        });
        if (machine.Exited) StopUpstream();
    }

    private bool _stoppedUpstream; // the end phase ran from ProcessRecord, before the stop

    /// <summary>
    /// Finish the run (file operands, END, output pipes, flush, status: <see cref="EndProcessing"/>), then stop the
    /// commands before awk. The end phase runs FIRST because PowerShell never completes the command that raised the
    /// stop (Select-Object -First needs nothing more), so EndProcessing would not run after it.
    /// </summary>
    private void StopUpstream()
    {
        if (!_stoppedUpstream)
        {
            _stoppedUpstream = true;
            RunEndPhase();
        }
        if (!_ending) UpstreamStop.Throw(this); // in EndProcessing the producer has finished already
    }

    private bool _ending;

    /// <summary>A `-` / `/dev/stdin` operand may reach the pipeline through the device layer: never stop it then.</summary>
    private static bool NamesStdin(List<string>? files) =>
        files is not null && files.Exists(f => f == "-" || PsBash.Core.DevicePath.Classify(f, OperatingSystem.IsWindows(), out _) == PsBash.Core.DeviceKind.Stdin);

    protected override void EndProcessing()
    {
        if (_stoppedUpstream) return; // already finished, in StopUpstream
        _ending = true;
        if (_lines.Flush() is { } last) { InputObject = last; ProcessInputRecord(); }
        if (_stoppedUpstream) return; // that last piece stopped the producer and finished the run
        RunEndPhase();
    }

    private void RunEndPhase()
    {
        if (_machine is null || _program is null) return;
        var machine = _machine;
        var program = _program;

        try
        {
            if (_halt) return; // finally still closes whatever was opened before the fault

            bool ok = Guarded(() =>
            {
                if (_bufferStdin) machine.RunBegin(); // deferred: see the INPUT MODES note

                // Files / buffered stdin are pulled through the machine's own main input, so a getline
                // inside a rule and this loop consume ONE stream. A program with neither a main rule nor
                // END never reads its input (gawk: `awk 'BEGIN{...}' missing-file` is not an error).
                if (!machine.Exited && !(_stdinMode && !_bufferStdin) && (program.Main.Count > 0 || program.End.Count > 0))
                {
                    var input = machine.MainInput!;
                    string? record;
                    while (!machine.Exited && (record = input.Next()) is not null)
                        machine.ProcessRecord(record);
                }

                machine.RunEnd();
                machine.CloseAll(); // output pipes run here; their output precedes the last held stdout lines
            });
            if (!ok) return;

            machine.Flush();

            int exit = machine.ExitCode != 0 ? machine.ExitCode : _fileError;
            FileSystemHelpers.SetLastExitCode(this, exit);
        }
        finally
        {
            // Faulted / halted runs: still flush and close every output file, run the output pipes
            // (a second CloseAll after a clean one finds nothing left to do).
            Guarded2(machine.CloseAll);
        }
    }

    /// <summary>Run a final cleanup step; an awk fault inside it is reported like any other, never thrown.</summary>
    private void Guarded2(Action body)
    {
        try { body(); }
        catch (AwkInterpreter.AwkRuntimeException ex)
        {
            FileSystemHelpers.WriteBashError(this, $"awk: {ex.Message}");
            FileSystemHelpers.SetLastExitCode(this, ex.ExitCode);
        }
    }

    protected override void StopProcessing()
    {
        // Ctrl-C / host stop: a getline blocked on a running command must not outlive the pipeline,
        // and EndProcessing will not run — release the output files and drop pipe temp data here.
        _shell?.KillAll();
        _machine?.AbortOutputs();
    }

    /// <summary>
    /// Open one file operand for the main input: an enumerator over its records, or null (reported,
    /// exit status 2) when it does not exist or cannot be named. The input then skips to the next operand.
    /// </summary>
    private IEnumerator<string>? OpenOperand(string file)
    {
        string resolved;
        try { resolved = FileSystemHelpers.ProviderPath(this, file); }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            FileSystemHelpers.WriteBashError(this, $"awk: can't open file {file}: {ex.Message}");
            _fileError = 2;
            return null;
        }
        if (!File.Exists(resolved))
        {
            FileSystemHelpers.WriteBashError(this, $"awk: fatal: cannot open file `{file}' for reading: No such file or directory");
            _fileError = 2;
            return null;
        }
        return BashFileSystem.ReadLines(resolved).GetEnumerator();
    }

    /// <summary>A getline file name as a path: relative names resolve against the PowerShell location.</summary>
    private string ResolveGetlineFile(string name)
    {
        try { return FileSystemHelpers.ProviderPath(this, name); }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex) || ex is PsBash.Core.NoTempFolderException) throw;
            return name;
        }
    }

    /// <summary>Run <paramref name="body"/>, mapping awk runtime faults to an awk error + exit 2.
    /// Returns false (and halts further processing) when it faulted.</summary>
    private bool Guarded(Action body)
    {
        if (_halt) return false;
        try
        {
            body();
            return true;
        }
        catch (AwkInterpreter.AwkRuntimeException ex)
        {
            _machine?.Flush();
            FileSystemHelpers.WriteBashError(this, $"awk: {ex.Message}");
            FileSystemHelpers.SetLastExitCode(this, ex.ExitCode);
            _halt = true;
            return false;
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            _machine?.Flush();
            RegexTimeout.Report(this, "awk", 2);
            _halt = true;
            return false;
        }
    }

    private void ShowHelp()
    {
        foreach (var line in InvokeCommand.InvokeScript("param($n) Show-BashHelp $n", "awk"))
            WriteObject(line);
        _halt = true;
    }

    /// <summary>gawk's usage error: <paramref name="message"/> (when any), then the usage text, on stderr; status 1.</summary>
    private void UsageError(string? message)
    {
        FileSystemHelpers.WriteStderr(this, message is null ? GawkUsage : message + "\n" + GawkUsage);
        FileSystemHelpers.SetLastExitCode(this, 1);
        _halt = true;
    }

    /// <summary>
    /// Records from ONE pipeline item. In ps-bash's model each pipeline object is one
    /// record — but typed objects (LsEntry, CatLine, …) carry a bare
    /// <c>BashText</c> with no trailing newline, while text sources (printf /
    /// echo -e) carry one with a trailing newline (and may pack several lines
    /// into one object). So per item: drop a single trailing line terminator,
    /// then split any remaining embedded newlines. This keeps <c>ls | awk</c>
    /// (objects without newlines) from being concatenated into one record while
    /// still splitting a multi-line text object into multiple records.
    /// </summary>
    private static IEnumerable<string> SplitRecords(PSObject item)
    {
        string text = BashRuntime.GetBashText(item);
        // An empty record is one empty line (a native program's blank line arrives as ""); only an unterminated
        // empty record (`printf ''`) is no input at all. Same contract as wc.
        if (text.Length == 0)
        {
            if (!BashRuntime.IsUnterminated(item)) yield return "";
            yield break;
        }
        // Drop exactly one trailing line terminator (the object's own line break).
        if (text.EndsWith("\r\n", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 2);
        else if (text[^1] == '\n' || text[^1] == '\r') text = text.Substring(0, text.Length - 1);

        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            int end = i > start && text[i - 1] == '\r' ? i - 1 : i;
            yield return text.Substring(start, end - start);
            start = i + 1;
        }
        yield return start == 0 ? text : text.Substring(start);
    }

    /// <summary>
    /// Process C-style escapes in <c>-F</c> / <c>-v</c> values (awk does this for
    /// command-line FS and variable assignments, e.g. <c>-F'\t'</c> → a tab).
    /// </summary>
    private static string ProcessEscapes(string s)
    {
        if (s.IndexOf('\\') < 0) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
            char nx = s[++i];
            switch (nx)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'v': sb.Append('\v'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                default: sb.Append('\\'); sb.Append(nx); break;
            }
        }
        return sb.ToString();
    }
}
