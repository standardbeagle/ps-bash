using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PsBash.Core;
using PsBash.Core.Platform;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>$HOME</c>, which <c>~</c> also is, of one session. PowerShell keeps it read-only and in every scope, so whatever puts
/// a session's variables back must do it here: an ordinary write is refused, and code that skips read-only variables
/// leaves the old value (a pooled session kept an earlier caller's, and a shell its subshell's).
/// </summary>
internal static class ShellHome
{
    // By the cmdlet's type: a script may have a Set-Variable function of its own (PsEmitter, HOME=). In place: PowerShell shares
    // one variable object between all scopes, so a new one put into a subshell's scope would leave the shell's as it is.
    private const string SetScript =
        "param($h) & $ExecutionContext.InvokeCommand.GetCmdletByTypeName('Microsoft.PowerShell.Commands.SetVariableCommand') "
        + "-Name HOME -Value $h -Option ReadOnly,AllScope -Scope Global -Force -ErrorAction Stop";

    /// <summary>
    /// The home of the shell running on this thread is <paramref name="home"/> again (shell form). Throws when it is not:
    /// a script must not go on in another home.
    /// </summary>
    public static void Restore(SessionState session, string? home)
    {
        if (home is null || Same(session.PSVariable.GetValue("HOME"), home)) return;
        using (var ps = PowerShell.Create(RunspaceMode.CurrentRunspace))
            ps.AddScript(SetScript, useLocalScope: true).AddArgument(home).Invoke();
        MustBe(session.PSVariable.GetValue("HOME"), home);
    }

    /// <summary>
    /// The idle <paramref name="rs"/> gets <paramref name="home"/> (shell form); null, no HOME: the account's folder, as
    /// bash's <c>~</c>. PowerShell's own <c>~</c> there follows, as in the shell's session (SdkWorker). Throws when the home
    /// could not be set: the session still has another caller's and must not be used.
    /// </summary>
    public static void HandOver(Runspace rs, string? home)
    {
        home ??= AccountNames.CurrentHomeFolder() is { } account ? BashPath.ToShell(account) : "";
        if (Same(rs.SessionStateProxy.GetVariable("HOME"), home)) return;
        using (var ps = PowerShell.Create())
        {
            ps.Runspace = rs;
            ps.AddScript(SetScript, useLocalScope: true).AddArgument(home).Invoke();
        }
        MustBe(rs.SessionStateProxy.GetVariable("HOME"), home);
        if (home.Length > 0) rs.SessionStateProxy.Provider.GetOne("FileSystem").Home = BashRuntime.MapPath(home);
    }

    private static void MustBe(object? current, string home)
    {
        if (!Same(current, home)) throw new InvalidOperationException("the shell's HOME could not be set");
    }

    private static bool Same(object? current, string home) =>
        string.Equals((current is PSObject wrapped ? wrapped.BaseObject : current) as string, home, StringComparison.Ordinal);
}
