using System.Management.Automation;

namespace PsBash.Cmdlets.Tests;

/// <summary>The <see cref="SessionState"/> a cmdlet in <c>pwsh</c>'s runspace gets, for the path rules that take one.</summary>
internal static class TestSession
{
    internal static SessionState Of(PowerShell pwsh)
    {
        pwsh.Commands.Clear();
        var session = (SessionState)pwsh.AddScript("$ExecutionContext.SessionState").Invoke()[0].BaseObject;
        pwsh.Commands.Clear();
        return session;
    }
}
