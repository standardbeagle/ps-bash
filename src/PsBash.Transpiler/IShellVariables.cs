namespace PsBash.Core;

/// <summary>
/// The variables of ONE session, kept by the program that hosts it: what a host with several sessions in one process
/// attaches to a session's runspace (<c>PsBash.Cmdlets.ShellVariablesSession.Attach</c>). ps-bash then reads and writes the
/// session's variables there, by every route (<c>$x</c>, <c>read</c>, <c>printf -v</c>, <c>(( ))</c>, <c>PATH</c> lookup, a
/// program's environment), and never in the process environment.
/// <para>Contract:</para>
/// <list type="bullet">
/// <item><b>Set to empty is set.</b> After <c>Set(name, "")</c>, <see cref="Get"/> returns <c>""</c> and <see cref="Entries"/>
/// lists the name: bash tells <c>x=</c> from <c>unset x</c> (<c>${x-unset}</c>).</item>
/// <item>Names are compared as the environment compares them: without case on Windows, exactly elsewhere.</item>
/// <item>What the session starts with is the host's decision; ps-bash copies nothing in.</item>
/// <item>The <c>$env:</c> of the session's runspace must be the same store, since transpiled bash reads <c>$x</c> as
/// <c>$env:x</c>: the host's own provider over it, or ps-bash's (<c>ShellSecretsSession.UseShellEnvironmentDrive</c>).</item>
/// <item>Any thread may call; a call must not wait for the session's pipeline.</item>
/// </list>
/// </summary>
public interface IShellVariables
{
    /// <summary>The value; <c>""</c> when set to empty, null only when the variable is not set.</summary>
    string? Get(string name);

    /// <summary>Sets the variable (<c>""</c> is a value); null unsets it.</summary>
    void Set(string name, string? value);

    /// <summary>Every variable that is set, as a copy: the session may change while the caller walks it.</summary>
    IReadOnlyCollection<KeyValuePair<string, string>> Entries();
}
