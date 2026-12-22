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
    /// <summary><paramref name="emitted"/>, or the same single value as a quoted string when it could hold a pattern at run time.</summary>
    private static string KeepFromExpansion(CompoundWord word, string emitted)
    {
        if (emitted.Length == 0 || emitted[0] is '"' or '\'' or '@') return emitted;
        // A glob, a brace list or an array is not one value.
        if (IsUnquotedSplitWord(word) || HasBraceExpansion(word.Parts) || word.Parts.Any(p => p is WordPart.ProcessSub)) return emitted;
        if (!MayHoldPattern(word.Parts, atStart: true)) return emitted;
        return "\"$(" + PsBuild.ArgValue(emitted) + ")\"";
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
                WordPart.ArithSub or WordPart.TildeSub or WordPart.SimpleVarSub { Name: "?" or "#" or "$" or "!" } => "",
                WordPart.DoubleQuoted d when !MayHoldPattern(d.Parts, atStart && i == 0) => "",
                _ => null,
            };
            if (text is null || text.AsSpan().IndexOfAny('*', '?', '[') >= 0 || atStart && text.StartsWith('~')) return true;
        }
        return false;
    }
}
