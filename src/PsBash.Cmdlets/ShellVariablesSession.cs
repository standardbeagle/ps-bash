using System.Management.Automation.Runspaces;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// What a program that hosts several sessions in one process does so that each keeps its own variables:
/// <code>
/// ShellSecretsSession.UseShellEnvironmentDrive(iss);     // or an Env: provider of the host's own over the same store
/// var rs = RunspaceFactory.CreateRunspace(host, iss); rs.Open();
/// ShellVariablesSession.Attach(rs, variables);           // before the session's first command
/// ...
/// ShellVariablesSession.Detach(rs);                      // when the session ends
/// </code>
/// Without it a session's variables are the process environment, as in ps-bash itself. Spec: environment-model.md section 15.
/// </summary>
public static class ShellVariablesSession
{
    /// <summary>The session in <paramref name="runspace"/> keeps its variables in <paramref name="variables"/> from now on.</summary>
    public static void Attach(Runspace runspace, IShellVariables variables)
    {
        ArgumentNullException.ThrowIfNull(runspace);
        ShellSecretsSession.InstallOwner();
        ScalarOverlay.ForHost(variables).Attach(runspace);
    }

    /// <summary><see cref="Attach(Runspace, IShellVariables)"/> for a host that binds ps-bash at run time: the three members
    /// of <see cref="IShellVariables"/> as delegates, under the same contract.</summary>
    public static void Attach(Runspace runspace, Func<string, string?> get, Action<string, string?> set,
        Func<IReadOnlyCollection<KeyValuePair<string, string>>> entries)
    {
        ArgumentNullException.ThrowIfNull(get);
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entries);
        Attach(runspace, new Delegates(get, set, entries));
    }

    /// <summary>The session ended: ps-bash lets go of its store.</summary>
    public static void Detach(Runspace runspace) => ScalarOverlay.Detach(runspace);

    private sealed class Delegates(Func<string, string?> get, Action<string, string?> set,
        Func<IReadOnlyCollection<KeyValuePair<string, string>>> entries) : IShellVariables
    {
        public string? Get(string name) => get(name);
        public void Set(string name, string? value) => set(name, value);
        public IReadOnlyCollection<KeyValuePair<string, string>> Entries() => entries();
    }
}
