using System.Collections.Immutable;
using PsBash.Core.Parser;

namespace PsBash.Core.Parser.Ast;

/// <summary>
/// Base type for all command nodes.
/// Modeled after oils syntax.asdl command variants.
/// </summary>
public abstract record Command : BashNode
{
    /// <summary>
    /// A simple command: words with optional environment pairs and redirects.
    /// Modeled after oils command.Simple.
    /// <see cref="Line"/> is the line the command starts on (<c>$LINENO</c>, the DEBUG trap). <see cref="ReportLine"/> is
    /// the line bash gives the command once parsed -- its diagnostics (<c>s.sh: line N: x: command not found</c>) and
    /// the <c>BASH_LINENO</c> of a function it calls: the line where the token after its first word ENDS, because bash
    /// numbers the command when it reads that token (<c>x \&lt;nl&gt; arg</c> on 2 is line 3, <c>x 'a&lt;nl&gt;b'</c> on 9
    /// is 10, <c>x a \&lt;nl&gt; b</c> on 4 stays 4). 0 when not computed: use <see cref="Line"/>.
    /// <see cref="SplitWord"/> is the text of a word the lexer handed over in pieces, which only a lexer bug can do:
    /// a command that deletes or overwrites is then not run (<c>PsEmitter.WordGuard</c>).
    /// </summary>
    public sealed record Simple(
        ImmutableArray<CompoundWord> Words,
        ImmutableArray<EnvPair> EnvPairs,
        ImmutableArray<Redirect> Redirects,
        ImmutableArray<HereDoc> HereDocs = default,
        int Line = 0,
        int ReportLine = 0,
        string? SplitWord = null) : Command;

    /// <summary>
    /// A pipeline of commands connected by <c>|</c> or <c>|&amp;</c>.
    /// <see cref="Time"/> is the <c>time</c> / <c>time -p</c> keyword in front of it.
    /// Modeled after oils command.Pipeline.
    /// </summary>
    public sealed record Pipeline(
        ImmutableArray<Command> Commands,
        ImmutableArray<string> Ops,
        bool Negated,
        PipelineTime Time = PipelineTime.None) : Command;

    /// <summary>
    /// Commands joined by <c>&amp;&amp;</c> or <c>||</c>.
    /// Modeled after oils command.AndOr.
    /// </summary>
    public sealed record AndOrList(
        ImmutableArray<Command> Commands,
        ImmutableArray<string> Ops) : Command;

    /// <summary>
    /// A list of commands separated by <c>;</c> or newline.
    /// Modeled after oils command.CommandList.
    /// </summary>
    public sealed record CommandList(ImmutableArray<Command> Commands) : Command;

    /// <summary>
    /// A bare assignment command, e.g. <c>x=1 y=2</c>, or <c>local</c> / <c>export</c> NAME=VAL.
    /// <see cref="IsExport"/> matters for errexit: <c>export X=$(false)</c> has the status of
    /// <c>export</c> (0), unlike a bare <c>X=$(false)</c>.
    /// Modeled after oils command.ShAssignment.
    /// </summary>
    public sealed record ShAssignment(
        ImmutableArray<Assignment> Pairs,
        bool IsLocal = false,
        bool IsExport = false,
        bool IsReadonly = false,
        bool IsNameref = false,
        bool IsAssoc = false,
        bool IsDeclare = false,
        int Line = 0,
        // `declare -a`: an INDEXED array is declared (refused on an associative one).
        bool IsIndexed = false,
        // `declare -A m=(…) 2>/dev/null`: the builtin's own redirects (its error goes there).
        ImmutableArray<Redirect> Redirects = default,
        // `v=t export w=1`: the prefix the parser folded away (gone when export ends, except under `set -o posix`).
        ImmutableArray<Assignment> TempPrefix = default,
        // The export attribute the declaration sets on its names: +1 (`declare -x`, `local -x`), -1 (`export -n`,
        // `declare +x`), 0 none. `export NAME` itself is IsExport.
        int ExportAttr = 0,
        // `local -i n` / `declare -l s` in a function: the value attributes a local declaration sets (letters of "ilu",
        // null for none). REGRESSION: they were parsed and dropped, so `local -i k=1+1` held "1+1".
        string? Attrs = null,
        // The builtin a local declaration was made with (`local`, `declare`, `typeset`): its diagnostics name it.
        string? Builtin = null,
        // `declare -g a=(…)` / `readonly a=(…)`: a declaration that is global even when a function runs it (eval text,
        // which cannot know whether one does, keeps any other `declare`'s array local to the running function).
        bool IsGlobal = false,
        // `declare -g a=(…)` (not `readonly`): the whole array is the shell's global even when a running function holds
        // a local array of the name (bash; `readonly` and a subscripted pair write the one in sight).
        bool RequestsGlobal = false,
        // `export -f NAME`: the names are functions (one that is not is refused: `export: NAME: not a function`, status 1).
        bool IsFunctionExport = false) : Command;

    /// <summary>
    /// An if/elif/else statement.
    /// Modeled after oils command.If.
    /// <see cref="EndLine"/> (here and on every compound command) is the source line the command ends on, its trailing
    /// redirects and here-document bodies included; 0 = unknown. bash names the end line of the statement being run in a
    /// compound command's redirect error (docs/specs/error-handling.md "Redirect open errors").
    /// </summary>
    public sealed record If(
        ImmutableArray<IfArm> Arms,
        Command? ElseBody,
        ImmutableArray<Redirect> Redirects = default,
        int EndLine = 0) : Command;

    /// <summary>
    /// A test expression: <c>[ ... ]</c> or <c>[[ ... ]]</c>.
    /// The inner words are stored without the surrounding brackets.
    /// <see cref="Line"/> (here and on <see cref="ForIn"/>, <see cref="ForArith"/>, <see cref="Case"/>,
    /// <see cref="ArithCommand"/>) is the source line the command starts on, for <c>trap DEBUG</c>; 0 = unknown.
    /// </summary>
    public sealed record BoolExpr(
        ImmutableArray<CompoundWord> Inner,
        bool Extended,
        int Line = 0) : Command;

    /// <summary>
    /// A for-in loop: <c>for x in a b c; do body; done</c>.
    /// An empty list means implicit <c>$@</c> (<c>for x; do ...</c>).
    /// </summary>
    public sealed record ForIn(
        string Var,
        ImmutableArray<CompoundWord> List,
        Command Body,
        ImmutableArray<Redirect> Redirects = default,
        bool ExplicitIn = false,
        int Line = 0,
        int EndLine = 0) : Command
    {
        /// <summary>The STORE name of the loop variable (<see cref="PsBash.Core.BashNameCase.ToStore(string)"/>).</summary>
        public string Var { get; init; } = PsBash.Core.BashNameCase.ToStore(Var);
    }

    /// <summary>
    /// A <c>select</c> menu loop: <c>select x in a b c; do body; done</c> —
    /// identical grammar to <see cref="ForIn"/>. ps-bash does not implement the
    /// interactive menu/REPL behavior; the emitter reports it as not supported at run time (status 2) rather than
    /// aborting the whole transpile, so the rest of the script still runs. <paramref name="Redirects"/> are the
    /// redirections after <c>done</c> (<c>done &lt;&lt;&lt; 2</c>), parsed so they do not end the parse.
    /// </summary>
    public sealed record Select(
        string Var,
        ImmutableArray<CompoundWord> List,
        Command Body,
        ImmutableArray<Redirect> Redirects = default,
        int EndLine = 0) : Command
    {
        /// <summary>The STORE name of the menu variable (<see cref="PsBash.Core.BashNameCase.ToStore(string)"/>).</summary>
        public string Var { get; init; } = PsBash.Core.BashNameCase.ToStore(Var);
    }

    /// <summary>
    /// A C-style arithmetic for loop: <c>for ((init; cond; step)); do body; done</c>.
    /// Empty clauses are represented by <see langword="null"/>; non-empty clauses retain
    /// both their typed arithmetic tree and exact source text.
    /// </summary>
    public sealed record ForArith(
        ArithmeticSyntax? Init,
        ArithmeticSyntax? Cond,
        ArithmeticSyntax? Step,
        Command Body,
        ImmutableArray<Redirect> Redirects = default,
        int Line = 0,
        int EndLine = 0) : Command
    {
        /// <summary>
        /// Legacy source-compatible constructor; empty clauses remain explicitly absent.
        /// Migration note: the primary properties are intentionally typed; use <c>Init?.Source</c>,
        /// <c>Cond?.Source</c>, and <c>Step?.Source</c> when source text is required.
        /// </summary>
        public ForArith(string init, string cond, string step, Command body, ImmutableArray<Redirect> redirects = default)
            : this(ParseOptional(init), ParseOptional(cond), ParseOptional(step), body, redirects) { }

        private static ArithmeticSyntax? ParseOptional(string source) =>
            string.IsNullOrWhiteSpace(source) ? null : BashArithmeticParser.Parse(source);
    }

    /// <summary>
    /// A while or until loop: <c>while cmd; do body; done</c> / <c>until cmd; do body; done</c>.
    /// When <paramref name="IsUntil"/> is true, the condition is logically negated.
    /// </summary>
    public sealed record While(
        bool IsUntil,
        Command Cond,
        Command Body,
        ImmutableArray<Redirect> Redirects = default,
        int EndLine = 0) : Command;

    /// <summary>
    /// A case/esac statement: <c>case expr in pattern) body;; esac</c>.
    /// Maps to PowerShell <c>switch</c>.
    /// </summary>
    public sealed record Case(
        CompoundWord Expr,
        ImmutableArray<CaseArm> Arms,
        ImmutableArray<Redirect> Redirects = default,
        int Line = 0,
        int EndLine = 0) : Command;

    /// <summary>
    /// A standalone arithmetic command: <c>(( expr ))</c>.
    /// Maps to PowerShell arithmetic expression or comparison.
    /// </summary>
    public sealed record ArithCommand(ArithmeticSyntax Expr, int Line = 0) : Command
    {
        /// <summary>
        /// Legacy source-compatible constructor. Migration note: the typed <see cref="Expr"/>
        /// property is intentional; use <c>Expr.Source</c> when source text is required.
        /// </summary>
        public ArithCommand(string expr) : this(BashArithmeticParser.Parse(expr)) { }
    }

    /// <summary>
    /// A function definition: <c>function name { body }</c> or <c>name() { body }</c>.
    /// Maps to PowerShell <c>function name { body }</c>.
    /// </summary>
    public sealed record ShFunction(
        string Name,
        Command Body,
        // The body exactly as written (`{ echo hi; }`, `( cd x && ls )`), kept so `declare -f` can print bash, not the
        // emitted PowerShell. Null when it cannot be sliced whole (a here-document body that lies after the function).
        string? Source = null) : Command
    {
        // The source text is presentation only: two definitions with the same name and body are the same definition.
        public bool Equals(ShFunction? other) => other is not null && Name == other.Name && Body.Equals(other.Body);
        public override int GetHashCode() => HashCode.Combine(Name, Body);
    }

    /// <summary>
    /// A subshell: <c>(cmd1; cmd2)</c> runs commands in a child process.
    /// Maps to PowerShell <c>&amp; { cmd1; cmd2 }</c>.
    /// </summary>
    /// <remarks><c>KeepsLoopLevel</c> is set for a simple pipe stage the emitter runs as a subshell (a state builtin): bash
    /// forks a simple command without leaving the loop it is in, so <c>echo q | break</c> inside a loop ends only the
    /// stage, silently, where <c>( break )</c> warns.</remarks>
    public sealed record Subshell(
        Command Body,
        ImmutableArray<Redirect> Redirects,
        int EndLine = 0,
        bool KeepsLoopLevel = false) : Command;

    /// <summary>
    /// A brace group: <c>{ cmd1; cmd2; }</c> runs commands in the current shell.
    /// Emitted inline (passthrough, same scope).
    /// </summary>
    public sealed record BraceGroup(
        Command Body,
        ImmutableArray<Redirect> Redirects = default,
        int EndLine = 0) : Command;

    /// <summary>
    /// A background command: <c>cmd &amp;</c> runs the inner command asynchronously.
    /// The <c>&amp;</c> operator is consumed in <c>ParseList()</c> and wraps the
    /// preceding command in this node. <see cref="Source"/> is the command as written (<c>sleep 5</c>), which
    /// <c>fg</c> prints when it brings the job back; null when it cannot be sliced whole (a here-document body after it).
    /// </summary>
    public sealed record Background(Command Inner, string? Source = null) : Command
    {
        // The source text is presentation only: two jobs of the same command are the same node.
        public bool Equals(Background? other) => other is not null && Inner.Equals(other.Inner);
        public override int GetHashCode() => Inner.GetHashCode();
    }
}

/// <summary>
/// A single arm of an if/elif chain: condition plus body.
/// </summary>
public sealed record IfArm(Command Cond, Command Body) : BashNode;

/// <summary>
/// How a case arm terminates, which controls fall-through:
/// <list type="bullet">
/// <item><see cref="Break"/> — <c>;;</c>: run this arm only, then leave.</item>
/// <item><see cref="FallThrough"/> — <c>;&amp;</c>: run this arm's body then the
/// NEXT arm's body unconditionally (bash 4 fall-through).</item>
/// <item><see cref="ContinueTest"/> — <c>;;&amp;</c>: run this arm, then keep
/// testing the remaining patterns.</item>
/// </list>
/// </summary>
public enum CaseTerminator { Break, FallThrough, ContinueTest }

/// <summary>
/// A single arm of a case/esac statement: one or more patterns, a body, and the
/// terminator controlling fall-through. Defaults to <see cref="CaseTerminator.Break"/>
/// (<c>;;</c>) so existing constructions are unaffected.
/// </summary>
public sealed record CaseArm(
    ImmutableArray<string> Patterns,
    Command Body,
    CaseTerminator Terminator = CaseTerminator.Break) : BashNode;

/// <summary>The <c>time</c> keyword before a pipeline: none, <c>time</c> (TIMEFORMAT / bash's default report), or <c>time -p</c> (POSIX report).</summary>
public enum PipelineTime { None, Default, Posix }
