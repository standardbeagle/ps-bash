using System.Collections;
using System.Runtime.InteropServices;
using PsBash.Core.Runtime;
using PsBash.Host.Runtime;
using PsBash.Host.Server;

namespace PsBash.Host;

/// <summary>
/// Host side of <see cref="TerminalCommandProtocol"/>: run the one command the launcher passed, in a runspace whose
/// console is the launcher's terminal, and exit with its status. Ctrl+C stops the command (status 130), as in the REPL;
/// Ctrl+\ does not end the host.
/// </summary>
internal static class TerminalCommand
{
    public const string Argument = TerminalCommandProtocol.Argument;

    public static async Task<int> RunAsync(int? launcherPid)
    {
        var command = Environment.GetEnvironmentVariable(TerminalCommandProtocol.CommandVariable);
        // Consumed: nothing the command starts (a nested ps-bash, a program) may see it.
        Environment.SetEnvironmentVariable(TerminalCommandProtocol.CommandVariable, null);
        if (string.IsNullOrEmpty(command))
        {
            Console.Error.WriteLine("ps-bash-host: " + Argument + " without a command");
            return 2;
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            // Off the signal thread: see InteractiveShell.OnCancelKeyPress.
            ThreadPool.UnsafeQueueUserWorkItem(static c => c.TryCancel(), cts, preferLocal: false);
        };
        Console.CancelKeyPress += onCancel;
        using var quit = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGQUIT, static ctx => ctx.Cancel = true);
        // The launcher gone (killed), the command is stopped and the host ends.
        await using var deathWatcher = ParentDeathWatcher.TryCreate(launcherPid, cts);
        try
        {
            await using var worker = SdkWorker.Create();
            return await worker.ExecuteAsync(command, cts.Token, CurrentEnvironment());
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>The environment as the launcher set it (it adds the <c>-c</c> markers before spawning this host).</summary>
    private static List<KeyValuePair<string, string>> CurrentEnvironment()
    {
        var entries = new List<KeyValuePair<string, string>>();
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string name)
                entries.Add(new KeyValuePair<string, string>(name, e.Value as string ?? string.Empty));
        return entries;
    }
}
