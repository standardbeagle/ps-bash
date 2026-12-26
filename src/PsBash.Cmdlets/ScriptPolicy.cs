using System.Diagnostics.CodeAnalysis;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Management.Automation.Runspaces;
using System.Reflection;

namespace PsBash.Cmdlets;

/// <summary>What the computer's script policy (AppLocker, App Control) asks of PowerShell. PowerShell's own enum is
/// not public in its Linux and macOS builds.</summary>
internal enum ScriptPolicyMode { None, Audit, Enforce }

/// <summary>ps-bash does not run here, and the message says why.</summary>
internal sealed class ScriptPolicyException(string message) : InvalidOperationException(message);

/// <summary>
/// ps-bash follows the computer's script policy: the one place that asks for it, and the only one that creates a runspace
/// (guard <c>ScriptPolicyGuardTests</c>). Compiled into PsBash.Cmdlets and PsBash.Host, which share no assembly that knows
/// PowerShell; <c>PsBash.psm1</c> asks the same question at its top.
/// <para>
/// Under an enforced policy <c>pwsh</c> runs in Constrained Language Mode. ps-bash does not run there at all, rather than run
/// in part: the PowerShell it generates calls .NET between a script's commands, each such call fails on its own and the
/// script goes on, so after a <c>cd</c> that did not happen the next command would work in another folder.
/// </para>
/// Spec: docs/specs/host-lifecycle-contract.md, "Script policy".
/// </summary>
internal static class ScriptPolicy
{
    /// <summary>Exit status of a command that is refused (bash: found, but cannot be executed).</summary>
    internal const int RefusedExitCode = 126;

    private const string Consequence = "ps-bash needs full PowerShell, so it does not run here. ";

    /// <summary>For a test: an answer used when it is stricter than the computer's own, never to loosen it.</summary>
    internal static readonly AsyncLocal<Func<ScriptPolicyMode>?> AskForTests = new();

    /// <summary>Why ps-bash does not run, in words for the user, or null when it does. <paramref name="caller"/> is the session
    /// a cmdlet was called from: one that is limited itself (whoever limited it) gets nothing from ps-bash that is not.</summary>
    internal static string? Refusal(SessionState? caller = null)
    {
        var (mode, unanswered) = Answer();
        if (mode == ScriptPolicyMode.Enforce)
            return (unanswered is null
                    ? "this computer's script policy limits PowerShell. "
                    : $"Windows did not say which script policy this computer has ({unanswered}). ")
                + Consequence + "If you need it, ask whoever manages the computer.";
        // Under an audit policy PowerShell names the mode constrained too, but only records what it would refuse.
        if (mode != ScriptPolicyMode.Audit && caller is not null && caller.LanguageMode != PSLanguageMode.FullLanguage)
            return "this PowerShell session is limited (" + caller.LanguageMode + "). " + Consequence.TrimEnd();
        return null;
    }

    /// <summary>Throws <see cref="ScriptPolicyException"/> where <see cref="Refusal"/> has a reason.</summary>
    internal static void ThrowIfRefused(SessionState? caller = null)
    {
        if (Refusal(caller) is { } why) throw new ScriptPolicyException(why);
    }

    /// <summary>A runspace on <paramref name="state"/>, not opened yet. Throws where ps-bash does not run.</summary>
    internal static Runspace CreateRunspace(InitialSessionState state, PSHost? host = null)
    {
        ThrowIfRefused();
        return host is null ? RunspaceFactory.CreateRunspace(state) : RunspaceFactory.CreateRunspace(host, state);
    }

    /// <summary><see cref="CreateRunspace"/> for an empty state, in which PowerShell allows no script by default (<c>EnginePrimer</c>).</summary>
    internal static Runspace CreateScriptRunspace(InitialSessionState empty)
    {
        ThrowIfRefused();
        empty.LanguageMode = PSLanguageMode.FullLanguage;
        return CreateRunspace(empty);
    }

    /// <summary>The computer's answer. One that Windows does not give counts as an enforced policy.</summary>
    internal static (ScriptPolicyMode Mode, string? Unanswered) Answer()
    {
        var own = OperatingSystem.IsWindows() ? Ask(AskWindows) : default;
        return AskForTests.Value is { } test && Ask(test) is var other && other.Mode > own.Mode ? other : own;
    }

    internal static (ScriptPolicyMode Mode, string? Unanswered) Ask(Func<ScriptPolicyMode> question)
    {
        try
        {
            var mode = question();
            return Enum.IsDefined(mode) ? (mode, null) : (ScriptPolicyMode.Enforce, $"unknown answer {(int)mode}");
        }
        catch (Exception ex)
        {
            return (ScriptPolicyMode.Enforce, ex.GetType().Name);
        }
    }

    // The question pwsh asks at its start; PowerShell keeps the answer for the life of the process. Asked by name: the type is
    // public only in PowerShell's Windows build, and one build of ours serves every system. Not found throws: see Ask.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "PowerShell's own assembly, never trimmed; a type not found counts as an enforced policy.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "As above.")]
    private static ScriptPolicyMode AskWindows()
    {
        var policy = typeof(PSObject).Assembly.GetType("System.Management.Automation.Security.SystemPolicy", throwOnError: true)!;
        var ask = policy.GetMethod("GetSystemLockdownPolicy", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)
            ?? throw new MissingMethodException(policy.Name, "GetSystemLockdownPolicy");
        return ask.Invoke(null, BindingFlags.DoNotWrapExceptions, null, null, null)?.ToString() switch
        {
            "None" => ScriptPolicyMode.None,
            "Audit" => ScriptPolicyMode.Audit,
            "Enforce" => ScriptPolicyMode.Enforce,
            _ => (ScriptPolicyMode)100,
        };
    }
}
