using System.Collections.Immutable;
using PsBash.Core.Parser.Ast;

namespace PsBash.Core.Parser;

/// <summary>
/// A program's operands reach it as bash made them. PowerShell expands <c>*</c>, <c>?</c>, <c>[ ]</c> and a leading <c>~</c>
/// in every argument to a program that is not written in quotes: <c>prog $((x))~</c>, <c>prog ~"$e"</c>. One-word operands are
/// put in quotes here; splatted ones go through <c>Resolve-BashProgram</c> (<see cref="EmitCommandWithSplatArgs"/>).
/// </summary>
public static partial class PsEmitter
{
    private static bool IsJoinedOrCommandSubExpr(string emitted) =>
        emitted.StartsWith("(-join @(", StringComparison.Ordinal)
        || emitted.StartsWith(CommandSubStringPrefix, StringComparison.Ordinal);

    /// <summary>True when a non-split operand of a program emits as a joined/command-sub expression (which cannot be
    /// safely wrapped in <c>"$(...)"</c> because PowerShell's expandable-string scanner counts parens inside quotes, so it
    /// must be hoisted into a variable and passed quoted as <c>"$__bashsplatN"</c>).</summary>
    private static bool NeedsHoistedQuoteForProgram(CompoundWord word) =>
        !IsUnquotedSplitWord(word) && !HasBraceExpansion(word.Parts)
        && MayHoldPattern(word.Parts, atStart: true)
        && TryGetStaticArgValue(word) is null
        && (EmbedsCommandSubInString(word.Parts, inDq: false)
            || HasStringHostileVar(word.Parts)
            || word.Parts.Any(p => p is WordPart.ProcessSub));

    /// <summary><paramref name="emitted"/>, or the same single value as a quoted string when it could hold a pattern at run time.</summary>
    private static string KeepFromExpansion(CompoundWord word, string emitted)
    {
        if (emitted.Length == 0 || emitted[0] is '"' or '\'' or '@' || IsJoinedOrCommandSubExpr(emitted))
            return emitted;
        // A glob, a brace list or an array is not one value.
        if (IsUnquotedSplitWord(word) || HasBraceExpansion(word.Parts)) return emitted;
        if (!MayHoldPattern(word.Parts, atStart: true)) return emitted;
        if (TryGetStaticArgValue(word) is { } text) return TransformWordPath(PsBuild.SingleQuote(text));
        return "\"$(" + PsBuild.ArgValue(emitted) + ")\"";
    }

    /// <summary><c>prog --% x</c>: PowerShell takes the word for itself, quoted or not, so <c>Invoke-BashNative</c> starts the program.</summary>
    private static bool PassesStopParsing(Command.Simple cmd)
        => cmd.Words.Skip(1).Any(w => TryGetStaticArgValue(w) == "--%") && IsProgramName(cmd);

    /// <summary>failglob: the expansion error ends only its own statement, so stop before the command runs.</summary>
    private const string FailglobStop = "if (-not $?) { return }; ";

    /// <summary>The statement after a hoisted operand of an array command: a failed pattern abandons the command.</summary>
    private static string StopIfExpansionFailed(CompoundWord word)
        => IsGlobWord(word) || IsBraceGlobWord(word) ? "; if (-not $?) { return }" : "";

    /// <summary>The operand's arguments as the elements of an array: a split word's fields, a brace list's items, else one string.</summary>
    private static string OperandValues(CompoundWord word)
    {
        if (OrderedArgDashLiteral(word) is { } dash) return PsBuild.SingleQuote(dash);
        if (IsUnquotedSplitWord(word)) return EmitUnquotedSplitWordArray(word);
        string text = EmitArgWord(word);
        if (text.Length > 0 && (text[0] is '\'' or '"' || IsJoinedOrCommandSubExpr(text)))
            return text; // a quoted token or joined/command-sub expression is a string expression already (and must not sit inside "$(...)")
        string value = PsBuild.ArgValue(text);
        return HasBraceExpansion(word.Parts) ? value : "\"$(" + value + ")\"";
    }

    /// <summary>True when the parts can come out with a <c>*</c>, <c>?</c>, <c>[</c> or a leading <c>~</c>; a number cannot.</summary>
    private static bool MayHoldPattern(ImmutableArray<WordPart> parts, bool atStart)
    {
        for (int i = 0; i < parts.Length; i++)
        {
            string? text = parts[i] switch
            {
                WordPart.Literal l => l.Value,
                WordPart.EscapedLiteral e => e.Value,
                WordPart.SingleQuoted q => q.Value,
                WordPart.ArithSub or WordPart.TildeSub { User: not ("+" or "-") } or WordPart.ProcessSub or WordPart.SimpleVarSub { Name: "?" or "#" or "$" or "!" } => "",
                WordPart.DoubleQuoted d when !MayHoldPattern(d.Parts, atStart && i == 0) => "",
                _ => null,
            };
            if (text is null || text.AsSpan().IndexOfAny('*', '?', '[') >= 0 || atStart && text.StartsWith('~')) return true;
        }
        return false;
    }
}
