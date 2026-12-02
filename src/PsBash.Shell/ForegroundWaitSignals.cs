using System.Runtime.InteropServices;

namespace PsBash.Shell;

/// <summary>
/// The launcher's stance while it only WAITS for a host that owns the terminal (<c>ps-bash -i</c> on inherited stdio,
/// a <c>-c</c> TUI run): the keyboard signals are the host's to act on, never the launcher's death.
/// <para>Ctrl+C (SIGINT; Windows CTRL_C_EVENT) and Ctrl+\ (SIGQUIT; Windows CTRL_BREAK_EVENT) go to every process of
/// the terminal's foreground job, the launcher included. The host cancels its running command and keeps its prompt, but
/// the launcher had no handler and died by the default action; its parent shell then took the terminal back, and the
/// host, now a background job, failed its next read ("worker connection lost; exiting", TUI-EVAL #1). bash's own
/// stance while it waits for a foreground job is the same: the job gets the signal, the shell does not die of it.</para>
/// <para>The handlers only cancel the default action. They are process handlers, not <c>SIG_IGN</c>, so a program the
/// launcher would start still gets the default dispositions.</para>
/// </summary>
internal sealed class ForegroundWaitSignals : IDisposable
{
    private readonly PosixSignalRegistration[] _registrations;

    private ForegroundWaitSignals(PosixSignalRegistration[] registrations) => _registrations = registrations;

    /// <summary>Keep the launcher alive through Ctrl+C / Ctrl+\ until disposed.</summary>
    public static ForegroundWaitSignals Install() => new(
    [
        PosixSignalRegistration.Create(PosixSignal.SIGINT, static ctx => ctx.Cancel = true),
        PosixSignalRegistration.Create(PosixSignal.SIGQUIT, static ctx => ctx.Cancel = true),
    ]);

    public void Dispose()
    {
        foreach (var r in _registrations) r.Dispose();
    }
}
