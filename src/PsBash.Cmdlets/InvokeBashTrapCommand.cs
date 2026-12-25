using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashTrap</c> function
/// (REFACTOR-2 follow-on, alias/trap batch). Registers signal handler script
/// blocks. Maintains the psm1 module-scoped <c>$global:BashTrapHandlers</c>
/// dictionary (signal name → action text) and, for ERR / EXIT signals, sets
/// the corresponding <c>$global:__BashTrapERR</c> / <c>$global:__BashTrapEXIT</c>
/// scriptblock so <c>InvokeBashEvalCommand</c> and the EXIT-on-shutdown path
/// fire them. This cmdlet only registers / lists; firing is done elsewhere.
///
/// State ownership: the dictionary stays in psm1 module scope; the cmdlet
/// reads / mutates it via parameter-bound <see cref="PSCmdlet.InvokeCommand"/>
/// scripts. <c>$global:__BashTrapERR</c> / <c>$global:__BashTrapEXIT</c> are
/// set in the same scripts so the eval pipeline observes them.
///
/// <para><b>Colliding flag:</b> <c>-p</c> prefix-collides with
/// <c>-PipelineVariable</c> / <c>-ProgressAction</c> — declared as
/// <see cref="SwitchParameter"/> <c>P</c> so the binder's exact-name match
/// routes the bare token here. <c>-l</c> has no PowerShell common-parameter
/// prefix overlap and stays in <see cref="Arguments"/>.</para>
///
/// <para><b>Directive 12:</b> the action body is bound positionally via
/// <c>$args</c> on the parameter-bound InvokeScript call. The body is then
/// converted into a scriptblock inside the runspace via
/// <c>[scriptblock]::Create</c> — same as the oracle. The cmdlet host never
/// re-parses the action as PowerShell on its own; an attacker-controlled
/// action only runs when the trap fires (which is by design — the user asked
/// for it).</para>
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashTrap")]
[OutputType(typeof(PSObject))]
public sealed class InvokeBashTrapCommand : BashCmdlet
{
    /// <summary>
    /// <c>-p</c> print. Declared explicitly because the bare token prefix-
    /// matches <c>-PipelineVariable</c> / <c>-ProgressAction</c>. Naming the
    /// parameter literally <c>P</c> wins the binder's exact-name match before
    /// prefix matching runs. Bash <c>trap -p</c> just lists handlers (same as
    /// the no-arg form), so <c>-p</c> is accepted and treated as a list hint.
    /// </summary>
    [Parameter]
    public SwitchParameter P { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    private static readonly string[] WellKnownSignals =
    {
        "EXIT", "ERR", "INT", "TERM", "HUP", "QUIT", "PIPE", "ALRM", "USR1", "USR2"
    };

    private static readonly HashSet<string> PseudoSignals = new(StringComparer.Ordinal) { "EXIT", "ERR", "DEBUG", "RETURN" };

    /// <summary>
    /// A bash signal spec (<c>INT</c>, <c>SIGINT</c>, <c>2</c>, <c>0</c>, <c>ERR</c>, <c>RTMIN+1</c>, <c>50</c>) as its bare
    /// upper-case name (<c>RTMAX-14</c> for 50, <c>32</c> for the nameless pair), or null when it is not one. A real signal
    /// resolves through kill's validator (<see cref="InvokeBashKillCommand.TryResolveSignalSpec"/>), the one name table, so
    /// a spec <c>kill</c> sends is one <c>trap</c> can catch. REGRESSION: this kept its own 1-31 table, so
    /// <c>trap … RTMIN+1</c> was "invalid signal specification" and number 50 was named <c>RTMIN+16</c>.
    /// </summary>
    internal static string? NormalizeSignal(string spec)
    {
        if (spec.Length > 0 && char.IsAsciiDigit(spec[0]))
        {
            if (!int.TryParse(spec, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)) return null;
            if (n == 0) return "EXIT";
        }
        else
        {
            // EXIT/ERR/DEBUG/RETURN are no signals: bash refuses `SIGEXIT`.
            var name = spec.ToUpperInvariant();
            if (PseudoSignals.Contains(name)) return name;
        }
        return InvokeBashKillCommand.TryResolveSignalSpec(spec, out var resolved) ? resolved[3..] : null;
    }

    protected override void EndProcessing()
    {
        var args = Arguments ?? Array.Empty<string>();

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "trap", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "trap"))
            {
                WriteObject(line);
            }
            return;
        }

        // -p print mode: list current handlers (same shape as no-args).
        // -l listing mode: enumerate well-known signal names.
        bool printMode = P.IsPresent;
        if (!printMode && args.Length > 0 && args[0] == "-p") { printMode = true; args = args[1..]; }
        if (printMode && args.Length > 0 && args[0] == "--") args = args[1..];
        if (printMode && args.Length > 0)
        {
            // `trap -p SIG...`: the traps of those signals, in the order named. A word that is no signal is bash's
            // "invalid signal specification", status 1, and the others are still printed. REGRESSION: the operands were
            // ignored, so every trap was listed and a bad signal returned 0.
            var traps = GetTrapDict();
            foreach (var word in args)
            {
                if (NormalizeSignal(word.Trim()) is not { } sig)
                {
                    FileSystemHelpers.WriteBuiltinError(this, $"trap: {word}: invalid signal specification");
                    continue;
                }
                if (traps is not null && traps.Contains(sig)) EmitHandler(sig, traps[sig]?.ToString() ?? "");
            }
            return;
        }
        if (printMode || args.Length == 0)
        {
            EmitHandlerList();
            return;
        }

        if (args.Length == 1 && args[0] == "-l")
        {
            var obj = new PSObject();
            obj.TypeNames.Insert(0, "PsBash.TrapOutput");
            obj.Properties.Add(new PSNoteProperty("Signal", null));
            obj.Properties.Add(new PSNoteProperty("Action", null));
            obj.Properties.Add(new PSNoteProperty("BashText", string.Join(" ", WellKnownSignals)));
            WriteObject(obj);
            return;
        }

        // trap ACTION SIGNAL... or trap - SIGNAL... (reset) or trap '' SIGNAL...
        // (also reset — empty action drops the handler).
        string? action;
        bool resetMode;
        int firstSignal;

        if (args[0] == "--" && args.Length > 1) args = args[1..];
        if (args[0] == "-")
        {
            action = null;
            resetMode = true;
            firstSignal = 1;
        }
        else if (args.Length > 1 && IsUnsignedInteger(args[0]))
        {
            // "If ARG is absent or an unsigned integer, each SIGNAL_SPEC is reset": the integer is itself a signal spec.
            action = null;
            resetMode = true;
            firstSignal = 0;
        }
        else if (args[0].Length > 1 && args[0][0] == '-' && args[0] != "--")
        {
            var (word, bad) = FileSystemHelpers.FindInvalidBuiltinOption(args, "lp") ?? (args[0], '\0');
            FileSystemHelpers.WriteBuiltinInvalidOption(this, "trap", word, bad);
            return;
        }
        else
        {
            action = args[0];
            resetMode = false;
            firstSignal = 1;
        }

        if (args.Length == 1 && !resetMode)
        {
            // One operand: a signal spec resets that signal, anything else is a usage error.
            if (NormalizeSignal(args[0]) is { } only) { action = null; resetMode = true; firstSignal = 0; }
            else
            {
                FileSystemHelpers.WriteBashError(this, "trap: usage: trap [-lp] [[arg] signal_spec ...]");
                FileSystemHelpers.SetLastExitCode(this, 2);
                return;
            }
        }

        var signals = new List<string>();
        for (int i = firstSignal; i < args.Length; i++)
        {
            if (NormalizeSignal(args[i].Trim()) is { } sig) { signals.Add(sig); continue; }
            FileSystemHelpers.WriteBashError(this, $"trap: {args[i]}: invalid signal specification");
            FileSystemHelpers.SetLastExitCode(this, 1);
        }

        var dict = GetTrapDict();
        // A real signal now has a disposition in this shell: a signal sent to it from now on waits for the statement
        // boundary, where its trap table is read (PsBash.Core.ShellSignals). A reset counts too (conservative: the
        // boundary then applies the default).
        if (signals.Exists(s => !PseudoSignals.Contains(s)))
            PsBash.Core.ShellSignals.NoteTrapSet(ShellSignalTraps.CurrentRunspace);
        foreach (var signal in signals)
        {
            bool drop = resetMode || action == "";
            // `trap '' USR2` IGNORES the signal (kept as an empty action so `kill -USR2 $$` does nothing);
            // only EXIT/ERR/RETURN have no meaning as "ignore" and are simply dropped.
            if (!resetMode && action == "" && dict != null)
            {
                dict[signal] = "";
                if (signal is "EXIT" or "ERR" or "RETURN" or "DEBUG")
                    InvokeCommand.InvokeScript("param($n) Set-Variable -Name $n -Value ([scriptblock]::Create('')) -Scope Global -Force", "__BashTrap" + signal);
                continue;
            }
            if (drop)
            {
                if (dict != null && dict.Contains(signal))
                {
                    dict.Remove(signal);
                }
                if (signal == "EXIT" || signal == "ERR" || signal == "RETURN" || signal == "DEBUG")
                {
                    var name = "__BashTrap" + signal;
                    InvokeCommand.InvokeScript(
                        "param($n) Set-Variable -Name $n -Value $null -Scope Global -Force",
                        name);
                }
                continue;
            }

            // Register the action: store text in the dict directly; publish
            // ERR/EXIT scriptblocks via parameter-bound InvokeScript (action
            // text flows positionally, never into the script body).
            if (dict != null)
            {
                dict[signal] = action!;
            }
            if (signal == "EXIT" || signal == "ERR" || signal == "RETURN" || signal == "DEBUG")
            {
                var slotName = "__BashTrap" + signal;
                InvokeCommand.InvokeScript(
                    "param($name, $a) Set-Variable -Name $name -Value ([scriptblock]::Create($a)) -Scope Global -Force",
                    slotName, TranspileAction(action!, signal));
            }
        }
    }

    private static bool IsUnsignedInteger(string s)
    {
        s = s.Trim();
        return s.Length > 0 && s.All(char.IsAsciiDigit);
    }

    /// <summary>
    /// The action is bash text (<c>$?</c>, <c>$((..))</c>, ...), so it runs transpiled, and ONLY transpiled: an action that
    /// does not parse as bash is stored, and its syntax error is reported when the trap fires, as bash does. In an ERR /
    /// DEBUG / EXIT / RETURN action <c>$LINENO</c> is the line of the command the trap fired for; a real signal's action
    /// (<paramref name="signal"/> USR1, TERM, ...) counts its own lines, as bash does.
    /// REGRESSION: an action that failed to transpile but parsed as PowerShell ran as written, so bash data in a trap
    /// (<c>trap "$x" EXIT</c>) became PowerShell code. Guard BashTextNeverRunsAsPowerShellTests.
    /// </summary>
    internal static string TranspileAction(string action, string? signal = null)
    {
        bool realSignal = signal is not null && signal.Length > 0 && !PseudoSignals.Contains(signal);
        if (!realSignal)
            action = action.Replace("${LINENO}", "$__psbLine").Replace("$LINENO", "$__psbLine");
        try { return PsBash.Core.Transpiler.BashTranspiler.TranspileTrapAction(action, signal ?? "") ?? ""; }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            // Stored, and reported when the trap fires. Raw text here made `[scriptblock]::Create` throw at `trap` time
            // and stopped the script.
            var msg = "trap: syntax error in trap action: `" + action.Replace("\r", "").Replace("\n", " ") + "'";
            return "Write-Error " + PsBash.Core.Parser.PsBuild.SingleQuote(msg) + " -ErrorAction Continue; $global:LASTEXITCODE = 2";
        }
    }

    /// <summary>
    /// Read the psm1-owned global dictionary directly via SessionState. Same
    /// reason as <c>InvokeBashAliasCommand.GetAliasDict</c>: going through
    /// InvokeScript's binary-module scope wrapper obscured enumeration of a
    /// non-empty dict under .NET 8 PowerShell SDK in the test runspace.
    /// </summary>
    private System.Collections.IDictionary? GetTrapDict()
    {
        var v = SessionState.PSVariable.Get("global:BashTrapHandlers")
                ?? SessionState.PSVariable.Get("BashTrapHandlers");
        return v?.Value as System.Collections.IDictionary;
    }

    private void EmitHandlerList()
    {
        var dict = GetTrapDict();
        if (dict == null)
        {
            return;
        }
        var entries = new List<(int Order, string Signal, string Action)>();
        foreach (System.Collections.DictionaryEntry entry in dict)
        {
            var key = entry.Key?.ToString() ?? "";
            // bash lists by signal number: EXIT, then 1-64, then DEBUG/ERR/RETURN.
            int order = key switch
            {
                "EXIT" => 0, "DEBUG" => 1000, "ERR" => 1001, "RETURN" => 1002,
                _ => InvokeBashKillCommand.TryResolveSignalSpec(key, out var resolved) ? InvokeBashKillCommand.SignalNumber(resolved) : 2000,
            };
            entries.Add((order, key, entry.Value?.ToString() ?? ""));
        }
        entries.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : string.CompareOrdinal(a.Signal, b.Signal));
        foreach (var (_, signal, action) in entries) EmitHandler(signal, action);
    }

    /// <summary>One <c>trap -- 'ACTION' SIGNAL</c> line, as <c>trap -p</c> prints it.</summary>
    private void EmitHandler(string signal, string action)
    {
        // The pseudo signals are listed bare, the nameless 32/33 as numbers (`trap -- 'x' 32`), every other signal as SIGNAME.
        bool numeric = signal.Length > 0 && signal.All(char.IsAsciiDigit);
        var shown = PseudoSignals.Contains(signal) || numeric ? signal : "SIG" + signal;
        var obj = new PSObject();
        obj.TypeNames.Insert(0, "PsBash.TrapOutput");
        obj.Properties.Add(new PSNoteProperty("Signal", signal));
        obj.Properties.Add(new PSNoteProperty("Action", action));
        obj.Properties.Add(new PSNoteProperty("BashText", $"trap -- '{action.Replace("'", "'\\''")}' {shown}"));
        WriteObject(obj);
    }
}
