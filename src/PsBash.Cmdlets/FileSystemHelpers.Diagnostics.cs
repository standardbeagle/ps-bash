using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

// What a command says when it fails: errno texts, stderr records, usage and option errors.
internal static partial class FileSystemHelpers
{
    /// <summary>
    /// The strerror text for a failed read open: a missing file / directory, or a name Windows cannot
    /// even parse (<c>*</c>, <c>?</c> in an unmatched glob: ERROR_INVALID_NAME), is ENOENT's
    /// "No such file or directory"; anything else keeps the exception's own message. The one
    /// definition every reader uses (the per-cmdlet copies missed the invalid-name case, so
    /// <c>cat '*.zz'</c> said "The filename, directory name, or volume label syntax is incorrect").
    /// </summary>
    /// <summary>
    /// <see cref="ReadErrorMessage(Exception)"/> knowing the path: on a drive that does not exist
    /// (<c>/x</c> → <c>X:\</c> under <c>PSBASH_UNIX_PATHS</c>) .NET raises "Access to the path 'X:\'
    /// is denied" for the bare root; bash reports the path missing.
    /// </summary>
    public static string ReadErrorMessage(Exception ex, string path)
    {
        if (OperatingSystem.IsWindows() && Path.GetPathRoot(path) is { Length: 3 } root
            && root[1] == ':' && !Directory.Exists(root))
            return "No such file or directory";
        return ReadErrorMessage(ex);
    }

    public static string ReadErrorMessage(Exception ex)
    {
        static bool NotFound(Exception e) =>
            e is FileNotFoundException or DirectoryNotFoundException
            || (OperatingSystem.IsWindows() && e is IOException && (e.HResult & 0xFFFF) == 0x7B); // ERROR_INVALID_NAME
        // EACCES: no access, or (Windows only) a file another process holds open without sharing —
        // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION. The raw .NET text ("The process cannot
        // access the file … because it is being used by another process") is no bash message.
        static bool Denied(Exception e) =>
            e is UnauthorizedAccessException
            || (OperatingSystem.IsWindows() && e is IOException && (e.HResult & 0xFFFF) is 0x20 or 0x21);
        if (ex is BashFileSystem.IsDirectoryException) return ex.Message;
        if (NotFound(ex) || (ex.InnerException is { } inner && NotFound(inner)))
            return "No such file or directory";
        if (Denied(ex) || (ex.InnerException is { } inner2 && Denied(inner2)))
            return "Permission denied";
        return ex.Message;
    }

    /// <summary>
    /// Emit a bash-style error to the cmdlet's error stream so that callers
    /// using <c>2&gt;$null</c> can suppress it, <c>2&gt;&amp;1</c> can merge
    /// it into the pipeline, and the ps-bash host (SdkWorker) prints it to
    /// stderr inline, exactly once. Sets <c>$global:LASTEXITCODE = 1</c>.
    /// <para>
    /// Pester sets <c>$ErrorActionPreference = Stop</c> inside <c>It</c>
    /// blocks. The PowerShell runtime translates a non-terminating
    /// <see cref="PSCmdlet.WriteError"/> into a terminating
    /// <see cref="System.Management.Automation.PipelineStoppedException"/>
    /// AFTER the record has already been deposited into the cmdlet's
    /// error stream. We catch and swallow that exception so the cmdlet
    /// continues running; the ErrorRecord remains in the stream and is
    /// captured by the outer <c>2&gt;&amp;1</c> or filtered by
    /// <c>2&gt;$null</c>. This matches bash's "errors don't terminate the
    /// script unless <c>set -e</c>" semantics — which the transpiler models
    /// elsewhere through explicit <c>$global:__BashErrexit</c> flow.
    /// </para>
    /// </summary>
    public static void WriteBashError(PSCmdlet cmdlet, string message)
    {
        SetLastExitCode(cmdlet, 1);
        WriteStderr(cmdlet, message);
    }

    /// <summary>
    /// One line on the command's stderr WITHOUT touching the exit status: the error stream is the
    /// only channel the host delivers to stderr, so an interactive prompt (<c>rm -i</c>) that GNU
    /// writes there rides it too. The host ends the line; GNU's prompt has no newline.
    /// </summary>
    public static void WriteStderr(PSCmdlet cmdlet, string message)
    {
        // Every diagnostic names an operand as typed, not its resolved full path (OperandDisplay), and a variable by its
        // bash name, not its store name (`path: readonly variable`, BashNameCase).
        WriteStderrRecord(cmdlet, OperandDisplay.Rewrite(cmdlet, PsBash.Core.BashNameCase.ToBashText(message)), null);
    }

    /// <summary>
    /// Exact bytes on the command's stderr (a child process's captured stderr): not rewritten, and no newline is
    /// added when the text does not end in one (<see cref="PsBash.Core.StderrRecord"/>). Through the error stream,
    /// so <c>2&gt; f</c>, <c>2&gt;&amp;1</c> and <c>$( … 2&gt;&amp;1)</c> see it — Console.Error bypasses them.
    /// </summary>
    public static void WriteStderrBytes(PSCmdlet cmdlet, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        WriteErrorRecord(cmdlet, StderrBytesRecord(text));
    }

    /// <summary>The record <see cref="WriteStderrBytes"/> writes, for a stream that is not a cmdlet's (<see cref="NestedShell"/>).</summary>
    internal static ErrorRecord StderrBytesRecord(string text) =>
        StderrTextRecord(text, text.EndsWith('\n') ? null : PsBash.Core.StderrRecord.NoTrailingNewlineMarker);

    private static void WriteStderrRecord(PSCmdlet cmdlet, string message, object? targetObject) =>
        WriteErrorRecord(cmdlet, StderrTextRecord(message, targetObject));

    private static ErrorRecord StderrTextRecord(string message, object? targetObject) =>
        new(new System.IO.IOException(message), "BashError", ErrorCategory.NotSpecified, targetObject);

    /// <summary>
    /// True when <paramref name="token"/> looks like an option (a dash flag),
    /// as opposed to an operand (file / pattern). A lone <c>-</c> (stdin) and
    /// the bare <c>--</c> end-of-options marker are NOT option-like — callers
    /// handle those separately. Mirrors how the GNU getopt parsers decide a
    /// token is an option before deciding it is unknown.
    /// </summary>
    public static bool IsOptionLike(string token)
        => token.Length > 1 && token[0] == '-' && token != "--";

    /// <summary>
    /// Emit the message + exit code for an option-looking token a cmdlet could
    /// not consume, classifying it against the command's known-valid flag
    /// universe (<paramref name="validButUnsupported"/>):
    /// <list type="bullet">
    /// <item><b>Valid bash flag we don't implement</b> (in the set) → a specific
    /// "recognized but not supported by ps-bash" message. This deliberately
    /// diverges from bash (which would honor the flag) in favor of a clear
    /// refusal over silently-wrong output — the project's stated policy that
    /// every valid bash parameter maps to *something*.</item>
    /// <item><b>Not a real flag</b> (typo / garbage) → bash-parity
    /// <c>unrecognized option '--foo'</c> (long) or <c>invalid option -- 'x'</c>
    /// (short), matching GNU getopt_long.</item>
    /// </list>
    /// Both set <c>$LASTEXITCODE = 2</c> (grep/getopt usage-error convention).
    /// The <paramref name="validButUnsupported"/> lookup strips any <c>=value</c>
    /// suffix from long options so <c>--include=*.c</c> matches <c>--include</c>.
    /// </summary>
    /// <summary>
    /// Scans a resolved operand list for an option-looking token (an unknown
    /// flag that fell through a cmdlet's parser into the operand/file list) and,
    /// if found, emits the classified option error (<see cref="WriteOptionError"/>)
    /// for the FIRST such token and returns <c>true</c> so the caller can bail
    /// before treating the flag as a filename. Returns <c>false</c> when every
    /// operand is genuine. Use this in file-mode cmdlets whose flag parser (e.g.
    /// <c>ConvertFromBashArgs</c> or a static scan) routes unknown flags into the
    /// operand list. Do NOT use it for commands whose operands may legitimately
    /// start with <c>-</c> (echo / printf / seq treat a leading dash as literal).
    /// </summary>
    public static bool TryWriteOperandOptionError(
        PSCmdlet cmdlet, string cmd, IEnumerable<string> operands,
        ISet<string> validButUnsupported)
    {
        foreach (var op in operands)
        {
            if (IsOptionLike(op))
            {
                WriteOptionError(cmdlet, cmd, op, validButUnsupported);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Handle a <c>--version</c> request uniformly across commands so tooling can identify ps-bash.
    /// When <paramref name="args"/> contains <c>--version</c>, emits a single GNU-style line
    /// <c>{commandName} (ps-bash) {version}</c> and returns true (the caller should then return).
    /// The version is the real ps-bash module version, read from the runspace global
    /// <c>$global:PsBashVersion</c> the module sets at load; falls back to "unknown" if unavailable.
    /// </summary>
    public static bool TryHandleVersion(PSCmdlet cmdlet, string commandName, string[]? args)
    {
        if (args is null || Array.IndexOf(args, "--version") < 0)
            return false;

        string version;
        try { version = cmdlet.GetVariableValue("global:PsBashVersion") as string ?? "unknown"; }
        catch { version = "unknown"; }

        cmdlet.WriteObject(BashRuntime.NewBashObject($"{commandName} (ps-bash) {version}\n"));
        return true;
    }

    /// <summary>
    /// Report the first scan error of the shared ordered parser
    /// (<see cref="Args.ParsedArgs.Error"/>) with its GNU wording and exit status
    /// (<see cref="Args.ParsedArgs.ErrorExitCode"/>: 2 for a valid-but-unsupported option, else the
    /// command's usage status — 1 for GNU file tools), and return <c>true</c> so the caller can bail. Returns <c>false</c> when the parse was clean.
    /// The message text lives in <see cref="Args.ArgError.Message"/> (pure, unit-tested); this
    /// is only the cmdlet-side sink.
    /// </summary>
    public static bool TryWriteParseError(PSCmdlet cmdlet, string cmd, Args.ParsedArgs parsed)
    {
        if (parsed.Error is not { } err) return false;
        // A usage error is followed by the tool's hint line(s); ps-bash's own "recognized but not supported" is not one.
        if (err.Kind == Args.ArgErrorKind.ValidButUnsupported)
        {
            WriteBashError(cmdlet, err.Message(cmd));
            SetLastExitCode(cmdlet, parsed.ErrorExitCode);
        }
        else WriteUsageError(cmdlet, cmd, err.Message(cmd), parsed.ErrorExitCode);
        return true;
    }

    /// <summary>
    /// A GNU usage error: <paramref name="message"/> (<c>seq: invalid floating point argument: ‘x’</c>), then the tool's
    /// <see cref="UsageHint"/> (<c>Try 'seq --help' for more information.</c>), status <paramref name="status"/>.
    /// </summary>
    public static void WriteUsageError(PSCmdlet cmdlet, string cmd, string message, int status = 1)
    {
        if (UsageHint(cmd) is { } hint) message += "\n" + hint;
        WriteBashError(cmdlet, message);
        SetLastExitCode(cmdlet, status);
    }

    /// <summary>
    /// bash's report of an option a BUILTIN does not have (<c>sh_invalidopt</c> + <c>builtin_usage</c>): the shell's
    /// diagnostic prefix (<c>bash: line 1: </c>), <c>NAME: OPT: invalid option</c>, then <c>NAME: usage: SYNOPSIS</c>
    /// (the synopsis <c>help -s</c> prints), status 2. <paramref name="word"/> is the argument as typed; bash names a
    /// long option <c>--</c> and a short one by its first unknown letter (<see cref="BuiltinOptionSpelling"/>).
    /// REGRESSION: <c>pwd --bogus</c>, <c>jobs -Q</c>, <c>mapfile --x</c>, <c>times -Q</c> printed nothing, status 0.
    /// Guard: <c>Differential.Tests/UnknownOptionGuardTests</c>.
    /// </summary>
    public static void WriteBuiltinInvalidOption(PSCmdlet cmdlet, string builtin, string word, char bad = '\0')
    {
        WriteStderr(cmdlet, BuiltinInvalidOptionMessage(ShellDiagnostic.Prefix(cmdlet.SessionState), builtin,
            BuiltinOptionSpelling(word, bad)));
        SetLastExitCode(cmdlet, 2);
    }

    /// <summary>
    /// bash's <c>internal_getopt</c> check for a builtin whose options are the letters <paramref name="letters"/> (those
    /// in <paramref name="valueLetters"/> take an argument, attached or the next word): the leading option words, up to
    /// <c>--</c>, a lone <c>-</c> or the first operand, are scanned and the first unknown one is reported through
    /// <see cref="WriteBuiltinInvalidOption"/> (true: the caller stops). Parsing the known ones stays with the caller.
    /// </summary>
    public static bool TryRejectBuiltinOptions(PSCmdlet cmdlet, string builtin, IReadOnlyList<string> args, string letters,
        string valueLetters = "")
    {
        if (FindInvalidBuiltinOption(args, letters, valueLetters) is not var (word, bad)) return false;
        WriteBuiltinInvalidOption(cmdlet, builtin, word, bad);
        return true;
    }

    /// <summary>
    /// <see cref="TryRejectBuiltinOptions"/> for a builtin written in the psm1 (<c>jobs</c>, <c>wait</c>; reached through
    /// <c>BashRuntime.BuiltinOptionError</c>): the whole diagnostic (<paramref name="prefix"/> = <c>ShellDiagnostic.Prefix</c>),
    /// or null when every option is known. The caller writes it to stderr and sets status 2.
    /// </summary>
    internal static string? BuiltinOptionError(string builtin, string[]? args, string letters, string valueLetters, string prefix)
        => FindInvalidBuiltinOption(args ?? Array.Empty<string>(), letters, valueLetters) is var (word, bad)
            ? BuiltinInvalidOptionMessage(prefix, builtin, BuiltinOptionSpelling(word, bad))
            : null;

    /// <summary>The first option word bash would reject and its bad letter (<c>'\0'</c> for a <c>--NAME</c>), or null (pure;
    /// <see cref="PsBash.Core.Parser.BuiltinOptions.FindInvalid"/>, shared with the emitter).</summary>
    internal static (string Word, char Bad)? FindInvalidBuiltinOption(IReadOnlyList<string> args, string letters, string valueLetters = "")
        => PsBash.Core.Parser.BuiltinOptions.FindInvalid(args, letters, valueLetters);

    /// <summary>The text of <see cref="WriteBuiltinInvalidOption"/> (pure).</summary>
    internal static string BuiltinInvalidOptionMessage(string prefix, string builtin, string option)
        => prefix + BuiltinUsageMessage(builtin, $"{builtin}: {option}: invalid option");

    /// <summary>
    /// A builtin's failure, as bash's <c>builtin_error</c> reports it: the shell's diagnostic prefix (<c>bash: line 1: </c>),
    /// then <paramref name="message"/> (<c>dirs: 5: directory stack index out of range</c>), and status
    /// <paramref name="status"/>. A builtin's bad-argument path ends here or in <see cref="WriteBuiltinUsageError"/>.
    /// REGRESSION: <c>dirs +5</c>, <c>jobs %9</c>, <c>mapfile -u 9</c> had no failure path at all (status 0, silent), and
    /// <see cref="WriteBashError"/> drops the prefix bash prints before a builtin's error.
    /// </summary>
    public static void WriteBuiltinError(PSCmdlet cmdlet, string message, int status = 1)
    {
        WriteStderr(cmdlet, ShellDiagnostic.Prefix(cmdlet.SessionState) + message);
        SetLastExitCode(cmdlet, status);
    }

    /// <summary>
    /// A builtin's usage error (bash <c>builtin_error</c> + <c>builtin_usage</c>): <see cref="WriteBuiltinError"/> with
    /// <c>NAME: usage: SYNOPSIS</c> after <paramref name="message"/>, status 2 (<c>dirs: +x: invalid number</c>).
    /// </summary>
    public static void WriteBuiltinUsageError(PSCmdlet cmdlet, string builtin, string message)
        => WriteBuiltinError(cmdlet, BuiltinUsageMessage(builtin, message), 2);

    /// <summary><paramref name="message"/> and the builtin's usage line, the synopsis <c>help -s</c> prints (pure).</summary>
    internal static string BuiltinUsageMessage(string builtin, string message)
        => message + (InvokeBashHelpCommand.Topics.TryGetValue(builtin, out var topic) ? $"\n{builtin}: usage: {topic.Synopsis}" : "");

    /// <summary>
    /// How bash's <c>internal_getopt</c> names a bad option word: <c>--</c> for any <c>--NAME</c> (a builtin has no long
    /// options), else <c>-</c> and the first letter it does not know (<paramref name="bad"/>; the word's first letter when
    /// not given).
    /// </summary>
    internal static string BuiltinOptionSpelling(string word, char bad = '\0')
        => PsBash.Core.Parser.BuiltinOptions.Spelling(word, bad);

    /// <summary>
    /// GNU's "missing operand" usage error, the ONE spelling every command uses: <c>CMD: missing operand</c> (or
    /// <c>missing operand after 'LAST'</c>), then the tool's <see cref="UsageHint"/>, status <paramref name="exitCode"/>
    /// (1 for coreutils; <c>expr</c> 2, <c>nohup</c>/<c>env</c> 125). Guard: <c>MissingOperandGuardTests</c>.
    /// </summary>
    public static void WriteMissingOperand(PSCmdlet cmdlet, string cmd, string? after = null, int exitCode = 1, string? why = null)
    {
        WriteBashError(cmdlet, MissingOperandMessage(cmd, after, why));
        SetLastExitCode(cmdlet, exitCode);
    }

    /// <summary>
    /// The file tools' spelling of <see cref="WriteMissingOperand"/> (cp, mv, ln, install, touch): <c>CMD: missing file
    /// operand</c>, or <c>CMD: missing destination file operand after 'SRC'</c> (the source quoted as <c>quoteaf</c>),
    /// then the usage hint, status 1. REGRESSION: touch and install left out the hint.
    /// </summary>
    public static void WriteMissingFileOperand(PSCmdlet cmdlet, string cmd, string? destinationAfter = null)
    {
        string message = destinationAfter is null
            ? $"{cmd}: missing file operand"
            : $"{cmd}: missing destination file operand after {GnuQuote.Always(destinationAfter)}";
        WriteBashError(cmdlet, UsageHint(cmd) is { } hint ? message + "\n" + hint : message);
        SetLastExitCode(cmdlet, 1);
    }

    /// <summary>
    /// GNU's "extra operand" usage error (<see cref="ExtraOperandMessage"/>), status <paramref name="status"/> (1; sort
    /// and diff 2).
    /// </summary>
    public static void WriteExtraOperand(PSCmdlet cmdlet, string cmd, string operand, string? why = null, int status = 1)
    {
        WriteBashError(cmdlet, ExtraOperandMessage(cmd, operand, why));
        SetLastExitCode(cmdlet, status);
    }

    /// <summary>
    /// The text of GNU's "extra operand" usage error, the one spelling every command uses (guard
    /// <c>ExtraOperandGuardTests</c>): <c>CMD: extra operand ‘X’</c>, then <paramref name="sameLine"/> on that line (sort
    /// -c's " not allowed with -c"), an optional explanation line (<paramref name="why"/>: tr's "Only one string may be
    /// given ..."), and the tool's usage hint unless <paramref name="hint"/> is false. The operand is quoted as the tool
    /// quotes it (<see cref="QuotesExtraOperandForTheShell"/>). REGRESSION: comm, base64, uniq and split spelled it
    /// themselves with ASCII quotes and no hint, date with ASCII quotes, basename named no operand at all.
    /// </summary>
    public static string ExtraOperandMessage(string cmd, string operand, string? why = null, string? sameLine = null, bool hint = true)
    {
        string quoted = QuotesExtraOperandForTheShell(cmd) ? GnuQuote.Always(operand) : GnuQuote.Locale(operand);
        string message = $"{cmd}: extra operand {quoted}{sameLine}";
        if (why is not null) message += "\n" + why;
        if (hint && UsageHint(cmd) is { } usage) message += "\n" + usage;
        return message;
    }

    /// <summary>
    /// The tools whose "extra operand" quotes the operand for the shell (<c>quoteaf</c>: <c>'x'</c>, also under a UTF-8
    /// locale) rather than with the locale's quotation marks (<c>quote()</c>: <c>‘x’</c>): GNU coreutils 9.4 cp, mv, ln,
    /// install, join, sort and wc, and diffutils' diff (WSL Ubuntu-24.04, C.UTF-8).
    /// </summary>
    internal static bool QuotesExtraOperandForTheShell(string cmd)
        => cmd is "cp" or "mv" or "ln" or "install" or "join" or "sort" or "wc" or "diff";

    /// <summary>
    /// The text of <see cref="WriteMissingOperand"/> for a pure plan that carries its error as a string: the
    /// first line (the operand after which one is missing quoted as gnulib <c>quote()</c>,
    /// <c>chmod: missing operand after ‘755’</c>), then the usage hint.
    /// </summary>
    public static string MissingOperandMessage(string cmd, string? after = null, string? why = null)
    {
        string message = after is null ? $"{cmd}: missing operand" : $"{cmd}: missing operand after {GnuQuote.Locale(after)}";
        if (why is not null) message += "\n" + why; // tr: "Two strings must be given when translating."
        return UsageHint(cmd) is { } hint ? message + "\n" + hint : message;
    }

    /// <summary>What a tool prints after a usage error's first line: <see cref="PsBash.Core.UsageErrors.Hint"/>.</summary>
    internal static string? UsageHint(string cmd) => PsBash.Core.UsageErrors.Hint(cmd);

    /// <summary>
    /// Act on a <c>--help</c> / <c>--version</c> the shared parser resolved from an ABBREVIATION
    /// (<c>--vers</c>); the exact spellings are handled earlier by each cmdlet. Requires the
    /// command's <see cref="Args.OptSpecSet"/> to be built with <c>gnuInfoOptions: true</c>.
    /// Returns true when it produced the output and the cmdlet should return.
    /// </summary>
    public static bool TryHandleInfoOptions(PSCmdlet cmdlet, string cmd, Args.ParsedArgs parsed)
    {
        if (parsed.Has(Args.OptSpecSet.VersionId))
            return TryHandleVersion(cmdlet, cmd, new[] { "--version" });

        if (parsed.Has(Args.OptSpecSet.HelpId))
        {
            foreach (var line in cmdlet.InvokeCommand.InvokeScript("param($n) Show-BashHelp $n", cmd))
                cmdlet.WriteObject(line);
            return true;
        }
        return false;
    }

    public static void WriteOptionError(
        PSCmdlet cmdlet, string cmd, string token,
        ISet<string> validButUnsupported, int usageExitCode = 2)
    {
        string lookup = token;
        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            int eq = token.IndexOf('=');
            if (eq >= 0) lookup = token.Substring(0, eq);
        }

        bool isLong = token.StartsWith("--", StringComparison.Ordinal);
        // For a short bundle (-Zx) the offending option is the first char
        // that is not recognized; the catalog stores single-letter short
        // flags as e.g. "-P", so probe the bundle char-by-char.
        if (!isLong && token.Length > 2)
        {
            foreach (var ch in token.Substring(1))
            {
                string single = "-" + ch;
                if (validButUnsupported.Contains(single))
                {
                    lookup = single;
                    break;
                }
            }
        }

        if (validButUnsupported.Contains(lookup))
        {
            WriteBashError(cmdlet, $"{cmd}: option '{lookup}' is recognized but not supported by ps-bash");
        }
        else if (isLong)
        {
            WriteBashError(cmdlet, $"{cmd}: unrecognized option '{token}'");
        }
        else
        {
            // GNU getopt reports the first offending short char.
            char bad = token.Length > 1 ? token[1] : '-';
            WriteBashError(cmdlet, $"{cmd}: invalid option -- '{bad}'");
        }
        if (UsageHint(cmd) is { } hint) WriteBashError(cmdlet, hint);
        SetLastExitCode(cmdlet, usageExitCode);
    }
}
