using System.Collections.Immutable;
using PsBash.Core.Parser.Ast;

namespace PsBash.Core.Parser;

/// <summary>
/// The word guard: a command that deletes or overwrites is not run when one of its words did not stay one argument.
/// <c>xargs -I{} rm -rf {}/build</c> once became <c>rm -rf x /build</c>; the shapes known to split are fixed where they
/// split, and this stops the next one from naming a file the script never wrote. Two proofs, and nothing less, trigger it:
/// the parser met two word tokens with no blank between them (<see cref="Command.Simple.SplitWord"/>), or a word's emitted
/// text is more than one PowerShell argument (<see cref="PsArgumentText.IsSplit"/>).
/// </summary>
public static partial class PsEmitter
{
    /// <summary>The first word of the command being emitted that is proven split.</summary>
    [ThreadStatic]
    private static string? _splitWord;

    /// <summary>
    /// Commands that can delete, overwrite or change what a wrong operand names. Whole names, no options: only a proven split
    /// is refused, so a harmless form (<c>tar -t</c>, <c>git log</c>) loses nothing by being on the list.
    /// </summary>
    private static readonly HashSet<string> OverwritingCommands = new(StringComparer.Ordinal)
    {
        "rm", "rmdir", "unlink", "shred", "mv", "cp", "ln", "install", "dd", "truncate", "tee", "rsync", "split",
        "chmod", "chown", "chgrp", "tar", "unzip", "git",
    };

    /// <summary>Commands whose operands name another command to run.</summary>
    private static readonly HashSet<string> CommandCarriers = new(StringComparer.Ordinal)
    {
        "xargs", "find", "sudo", "doas", "env", "command", "exec", "timeout", "nohup", "nice", "time", "flock", "setsid", "busybox",
    };

    /// <summary>Notes a word whose <paramref name="emitted"/> argument text is split, and returns the text.</summary>
    private static string GuardArgument(CompoundWord word, string emitted)
    {
        if (_splitWord is null && PsArgumentText.IsSplit(emitted)) _splitWord = WordAsWritten(word);
        return emitted;
    }

    /// <summary>
    /// A redirect target whose <paramref name="emitted"/> text is split names no file: its open fails as an ambiguous redirect
    /// does (status 1, the command does not run), instead of emptying a file named by the first piece.
    /// </summary>
    private static string EmitGuardedTarget(CompoundWord word)
    {
        string? noted = _splitWord; // the target's own answer is the ambiguous redirect, not the command's refusal
        string emitted = TransformRedirectTarget(EmitArgWord(word));
        _splitWord = noted;
        return PsArgumentText.IsSplit(emitted) ? OneWordOrAmbiguous("", word) : emitted;
    }

    /// <summary>Emits <paramref name="cmd"/>, or its refusal when it could delete or overwrite and a word of it is split.</summary>
    private static string EmitSimple(Command.Simple cmd)
    {
        string? outer = _splitWord;
        _splitWord = cmd.SplitWord;
        try
        {
            string text = EmitSimpleCore(cmd);
            return _splitWord is { } split && MayOverwrite(cmd) ? RefuseSplitWord(cmd, split) : text;
        }
        finally { _splitWord = outer; }
    }

    /// <summary>One error line and status 2, in place of the command (<see cref="PsBuild.NotSupported"/>'s form).</summary>
    private static string RefuseSplitWord(Command.Simple cmd, string split)
    {
        string name = cmd.Words.IsDefaultOrEmpty ? ">" : WordAsWritten(cmd.Words[0]);
        return PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote(
            $"{name}: not run: ps-bash cannot pass '{split}' as one argument, and this command can delete or overwrite files; quote the whole word"))
            + "; " + PsBuild.SetStatus(2);
    }

    /// <summary>
    /// True when the command, or a command it carries (<c>xargs rm</c>, <c>find -exec mv</c>), deletes or overwrites files. A
    /// name known only at run time (<c>$RM x</c>, <c>"$cmd" x</c>) may be any of them, so it counts too. Redirects have their own guard (<see cref="EmitGuardedTarget"/>).
    /// </summary>
    internal static bool MayOverwrite(Command.Simple cmd)
    {
        // The lexer cut a word: it may have been a redirect's target, whose first piece would be emptied.
        if (cmd.SplitWord is not null && !cmd.Redirects.IsDefaultOrEmpty && cmd.Redirects.Any(r => r.Op is ">" or ">|" or "&>")) return true;
        if (cmd.Words.IsDefaultOrEmpty) return false;
        string? name = CommandBaseName(cmd.Words[0]);
        if (name is null || OverwritingCommands.Contains(name)) return true;
        if (name == "sed") return cmd.Words.Skip(1).Any(IsSedInPlace);
        if (!CommandCarriers.Contains(name)) return false;
        for (int i = 1; i < cmd.Words.Length; i++)
        {
            if (TryGetStaticArgValue(cmd.Words[i]) == "-delete") return true;
            if (CommandBaseName(cmd.Words[i]) is not { } carried) return true; // `env "$cmd" x`: known only at run time
            if (OverwritingCommands.Contains(carried) || carried == "sed" && cmd.Words.Skip(i + 1).Any(IsSedInPlace)) return true;
        }
        return false;
    }

    /// <summary><c>-i</c>, <c>-i.bak</c>, <c>-Ei</c>, <c>-ni</c>, <c>--in-place</c>: an <c>i</c> after flags that take no value.</summary>
    private static bool IsSedInPlace(CompoundWord word)
    {
        if (TryGetStaticArgValue(word) is not { Length: > 1 } a || a[0] != '-') return false;
        if (a.StartsWith("--i", StringComparison.Ordinal)) return true;
        for (int i = 1; i < a.Length; i++)
        {
            if (a[i] == 'i') return true;
            if (a[i] is not ('n' or 'r' or 'E' or 's' or 'u' or 'z' or 'b')) return false;
        }
        return false;
    }

    private static string? CommandBaseName(CompoundWord word) =>
        TryGetStaticArgValue(word) is { } text ? text[(text.LastIndexOf('/') + 1)..] : null;
}
