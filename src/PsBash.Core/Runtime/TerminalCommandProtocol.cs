using System.Text.RegularExpressions;

namespace PsBash.Core.Runtime;

/// <summary>
/// <c>ps-bash -c CMD</c> on a real terminal whose CMD runs a full-screen viewer (<c>gtui</c>, <c>avtui</c>,
/// <c>Show-Styled</c>, <c>browse</c>). Such a viewer draws on, and reads keys from, the console of the process it runs
/// in, so it can only run in a host whose stdio IS the terminal. The shared daemon's stdio is pipes, so the viewer
/// refused ("needs an interactive terminal", DEMOS.md R12) although the REPL and the module ran it. For these commands
/// the launcher spawns a host on its own stdio, as it does for <c>ps-bash -i</c>, to run that one command (the host
/// side is <c>PsBash.Host.TerminalCommand</c>).
/// <para>The launcher → host contract: the host argument <see cref="Argument"/>, the transpiled PowerShell in the
/// environment variable <see cref="CommandVariable"/> (consumed and removed by the host before it runs anything), and
/// the host's exit status is the command's.</para>
/// </summary>
public static class TerminalCommandProtocol
{
    /// <summary>The host argument that selects the one-command-on-the-terminal mode.</summary>
    public const string Argument = "--terminal-command";

    /// <summary>The environment variable carrying the transpiled command to the host.</summary>
    public const string CommandVariable = "PSBASH_TERMINAL_COMMAND";

    /// <summary>Above this many characters the text is not passed in the environment (Windows caps a variable at 32767).</summary>
    public const int MaxCommandLength = 30000;

    // A command word that opens a full-screen viewer in the host process: at a command position (start, after `;`, `&`,
    // `|`, `(`, `{`, `!`, a newline, `then`/`do`/`else`, or a pipe), and not part of a longer word.
    private static readonly Regex ViewerWord = new(
        @"(?:^|[;&|({!\n]|\b(?:then|do|else|time)\b)\s*(?:command\s+)?(?:gtui|avtui|Show-Styled|browse|Invoke-BashGitTui|Invoke-BashFfmpegTui|Invoke-BashBrowse)(?=$|[\s;&|)}])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// True when <paramref name="bashCommand"/> may run a full-screen viewer. A lexical estimate over the raw text: a
    /// false "yes" only costs a cold host for that one command (its output still reaches the same terminal); a false
    /// "no" is the old refusal.
    /// </summary>
    public static bool MayRunViewer(string bashCommand) =>
        !string.IsNullOrEmpty(bashCommand) && ViewerWord.IsMatch(bashCommand);
}
