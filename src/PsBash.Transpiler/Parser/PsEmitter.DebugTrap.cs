using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// `trap ... DEBUG`: the action before each command. Whether a unit sets one is decided on its text in PsEmitter.DebugTrapMode.cs.
public static partial class PsEmitter
{
    // Text that sets a DEBUG trap and runs other commands: every top-level simple command first runs it (bash semantics).
    // A lone `trap 'cmd' DEBUG` (an interactive prompt hook) keeps its directory-change mapping (SetsDebugTrapForOtherCommands).
    [ThreadStatic]
    private static bool _debugTrapMode;

    // ── trap DEBUG ───────────────────────────────────────────────────────────────────────
    // bash runs the DEBUG action before every simple command (assignments, `[[ ]]`, `(( ))` included), before each
    // `for` iteration and arithmetic-for clause, and before `case`, with $LINENO = that command's line. A function
    // (no functrace), a subshell and `$( )` do not inherit it; a pipeline runs it in the parent for each simple stage,
    // in order, and not inside a compound stage. Everything here is gated on DebugActive: other scripts emit as before.

    /// <summary>Nesting of pipeline stages being emitted while DEBUG is on: their bodies do not run the action.</summary>
    [ThreadStatic]
    private static int _debugSuppress;

    private static bool DebugActive => _debugTrapMode && _functionDepth == 0 && _subshellDepth == 0 && _debugSuppress == 0;

    /// <summary>The DEBUG run for a command on <paramref name="line"/>, or "" (no line, or DEBUG not active here).</summary>
    private static string DebugAt(int line) =>
        (line > 0 || PsBuild.InTrapAction) && DebugActive ? PsBuild.DebugTrapRun(line, _errexitMode ? ErrexitExitStatement() : null) : "";

    /// <summary>The DEBUG runs bash makes as <paramref name="cmd"/> starts: one per simple command it runs first.</summary>
    private static string DebugLead(Command cmd) => cmd switch
    {
        Command.Simple s => DebugAt(s.Line),
        Command.ShAssignment a => DebugAt(a.Line),
        Command.BoolExpr b => DebugAt(b.Line),
        Command.ArithCommand a => DebugAt(a.Line),
        Command.Case c => DebugAt(c.Line),
        Command.Pipeline p => string.Concat(p.Commands.Select(stage =>
            stage is Command.Simple or Command.ShAssignment or Command.BoolExpr or Command.ArithCommand ? DebugLead(stage) : "")),
        _ => "",
    };

    /// <summary><paramref name="emit"/> with <paramref name="cmd"/>'s DEBUG lead in front; a pipeline's stages are emitted
    /// with the action off (each simple stage already ran it in the lead).</summary>
    private static string WithDebugLead(Command cmd, Func<string> emit)
    {
        string lead = DebugLead(cmd);
        if (cmd is not Command.Pipeline { Commands.Length: > 1 }) return lead + emit();
        _debugSuppress++;
        try { return lead + emit(); }
        finally { _debugSuppress--; }
    }

    /// <summary>
    /// <c>a &amp;&amp; b || c</c> while DEBUG is on, as statements: PowerShell's chain operands cannot hold the action's
    /// statement, so each operand runs as a statement (with its own lead) when the status so far allows it. Left to
    /// right, as bash groups it: <c>||</c> runs on a non-zero status, <c>&amp;&amp;</c> on zero; only the final operand is
    /// subject to errexit.
    /// </summary>
    private static string EmitDebugAndOr(Command.AndOrList andOr)
    {
        andOr = andOr with { Commands = ResolveLastArgRefs(andOr.Commands) };
        var sb = new StringBuilder();
        for (int i = 0; i < andOr.Commands.Length; i++)
        {
            var op = andOr.Commands[i];
            string text = i == andOr.Commands.Length - 1 ? EmitStatementCore(op) : WithErrexitExempt(() => EmitStatementCore(op));
            // A plain assignment leaves the earlier status in LASTEXITCODE; its own status is 0.
            if (op is Command.ShAssignment asg && !ContainsCommandSub(asg)) text += "; " + PsBuild.SetStatus(0);
            if (i == 0) sb.Append(text);
            else sb.Append("; if (").Append(PsBuild.LastStatusTest(negate: andOr.Ops[i - 1] == "||")).Append(") { ").Append(text).Append(" }");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Returns the first 8 hex characters of the MD5 hash of <paramref name="text"/>.
    /// Used to produce stable short names for hook registrations derived from command strings.
    /// </summary>
    public static string ShortHash(string text)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    /// <summary>
    /// Emits a <c>Register-BashChpwdHook</c> call for a <c>trap 'CMD' DEBUG</c> statement.
    /// Includes a first-use warning emitted once per process via <c>$global:__BashHookDebugTrapWarned</c>.
    /// </summary>
    private static string EmitTrapDebugRegister(string rawCmd, string transpiledCmd)
    {
        var hookName = ShortHash(rawCmd);
        // Single-quote the transpiled command inside the scriptblock using backtick escaping.
        // Use double-quoted string for the scriptblock body so we can interpolate safely.
        var warnLine =
            "if (-not $global:__BashHookDebugTrapWarned) { " +
            "$global:__BashHookDebugTrapWarned = $true; " +
            "Write-Warning 'ps-bash: trap DEBUG mapped to Register-BashChpwdHook (fires on directory change, not every command)' }";
        var scriptBody = PsBuild.EscapeForSingleQuote(transpiledCmd);
        return
            $"{warnLine}; " +
            (transpiledCmd.Length == 0
                ? $"Register-BashChpwdHook -Name '{hookName}' -ScriptBlock {{ }}"
                : $"Register-BashChpwdHook -Name '{hookName}' -ScriptBlock {{ Invoke-Expression '{scriptBody}' }}");
    }

    /// <summary>
    /// Emits an <c>Unregister-BashChpwdHook</c> call for a <c>trap - DEBUG</c> statement.
    /// </summary>
    private static string EmitTrapDebugUnregister(string rawCmd)
    {
        var hookName = ShortHash(rawCmd);
        return $"Unregister-BashChpwdHook -Name '{hookName}'";
    }
}
