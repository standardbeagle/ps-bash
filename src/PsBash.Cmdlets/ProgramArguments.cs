using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Whether PowerShell would hand a program other arguments than the script gave. Its native-command binder expands
/// <c>*</c>, <c>?</c>, <c>[ ]</c> (Linux, macOS) and a leading <c>~</c>, and takes <c>--%</c> as its own, in every argument that is not written in quotes in the
/// PowerShell text: a splatted array, a variable, a parenthesised value. Bash expanded the word already, so
/// <c>prog "$@"</c> with an argument <c>*</c> gave prog every file, and <c>~</c> the home directory. Such a command is
/// started by <c>Invoke-BashNative</c>, which passes the arguments as they are.
/// </summary>
internal static class ProgramArguments
{
    /// <summary>True when the binder would replace at least one of <paramref name="args"/>. Asks the provider what the
    /// binder asks it, so a pattern that matches nothing (most URLs, <c>[id].tsx</c>) leaves the command as it was.</summary>
    internal static bool Rewritten(PSCmdlet cmdlet, IEnumerable<string> args)
    {
        foreach (var arg in args)
            if (Rewritten(cmdlet, arg)) return true;
        return false;
    }

    private static bool Rewritten(PSCmdlet cmdlet, string arg)
    {
        if (arg.Length == 0) return false;
        if (arg[0] == '~' && (arg.Length == 1 || arg[1] is '/' or '\\')) return true;
        if (arg == "--%") return true; // the binder drops it and splits the rest at blanks
        if (OperatingSystem.IsWindows() || !WildcardPattern.ContainsWildcardCharacters(arg)) return false;
        try { return cmdlet.InvokeProvider.ChildItem.Get(arg, false).Count > 0; }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex)) { return false; } // the binder keeps the text then
    }
}
