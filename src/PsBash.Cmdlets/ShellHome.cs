using System.Management.Automation;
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
    /// <summary>
    /// Make <paramref name="home"/> (shell form) the session's home where <paramref name="current"/> is another. Null, no
    /// HOME: the account's folder, as bash's <c>~</c>. Through the variable provider, whose <c>force</c> replaces a
    /// read-only variable without running a pipeline.
    /// </summary>
    public static void Set(ProviderIntrinsics provider, object? current, string? home)
    {
        home ??= AccountNames.CurrentHomeFolder() is { } account ? BashPath.ToShell(account) : "";
        if (string.Equals((current as PSObject)?.BaseObject as string ?? current as string, home, StringComparison.Ordinal)) return;
        provider.Item.Set(["Variable:HOME"],
            new PSVariable("HOME", home, ScopedItemOptions.ReadOnly | ScopedItemOptions.AllScope), force: true, literalPath: true);
    }
}
