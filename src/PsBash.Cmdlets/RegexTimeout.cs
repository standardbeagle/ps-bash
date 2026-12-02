using System.Management.Automation;
using System.Text.RegularExpressions;

namespace PsBash.Cmdlets;

/// <summary>
/// A regex match that ran out of its time budget. GNU grep/sed/awk/expr/find match with automata that cannot blow up;
/// .NET's engine backtracks, so a pattern such as <c>^(a+)+$</c> against a long run of <c>a</c> is exponential. The
/// host bounds every match (<c>HostRegexTimeout</c>, <c>PSBASH_REGEX_TIMEOUT_SECS</c>; awk its own 5 s), and the
/// <see cref="RegexMatchTimeoutException"/> it throws is a fatal error of the command: ONE wording for every tool
/// (<c>grep: regular expression match timed out</c>) and the tool's trouble status, never the raw .NET text with a
/// status of 0 (grep printed "The Regex engine has timed out ..." and exited 0).
/// </summary>
internal static class RegexTimeout
{
    internal const string Message = "regular expression match timed out";

    /// <summary>True when <paramref name="ex"/> is (or wraps) a regex match timeout.</summary>
    internal static bool Is(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is RegexMatchTimeoutException) return true;
        return false;
    }

    /// <summary>Report the timeout as <paramref name="tool"/>'s error and set its exit status (grep/awk/expr 2, sed 4, find 1).</summary>
    internal static void Report(PSCmdlet cmdlet, string tool, int status)
    {
        FileSystemHelpers.WriteBashError(cmdlet, $"{tool}: {Message}");
        FileSystemHelpers.SetLastExitCode(cmdlet, status);
    }
}
