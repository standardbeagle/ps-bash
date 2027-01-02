using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// What a sed script itself reaches outside its input: the files named by <c>r R w W</c> and <c>s///w</c>, kept open
/// for the whole run, and the commands of <c>e</c>. <see cref="Wire"/> hands them to the engine's <see cref="SedRuntime"/>.
/// </summary>
internal sealed class SedFiles
{
    private readonly PSCmdlet _cmdlet;
    private readonly Dictionary<string, StreamWriter> _outFiles = new();
    private readonly Dictionary<string, IEnumerator<BashFileSystem.TextLine>?> _readFiles = new();
    private readonly HashSet<string> _owedNewline = new();

    // Ctrl+C also ends a running `e` command, which has no time limit.
    private readonly CancellationTokenSource _stop = new();

    public SedFiles(PSCmdlet cmdlet) => _cmdlet = cmdlet;

    /// <summary>
    /// Hooks the new commands call: <c>w</c> files are created/truncated NOW (GNU opens every named file at
    /// program start, even one that is never written), <c>R</c> files are opened lazily and stay open, <c>r</c>
    /// reads the whole file each time, <c>e</c> runs through ps-bash itself.
    /// </summary>
    public void Wire(SedRuntime rt, List<InvokeBashSedCommand.SedCommand> commands)
    {
        foreach (var c in commands)
        {
            if (c.FileName != null && c.Type is 'w' or 'W' or 's')
                OpenOutFile(c.FileName);
        }

        rt.ReadFile = name =>
        {
            try
            {
                string path = FileSystemHelpers.ProviderPath(_cmdlet, name);
                if (!File.Exists(path)) return null;
                return BashFileSystem.ReadAllText(path);
            }
            catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex)) { return null; }
        };
        rt.ReadLine = name =>
        {
            if (!_readFiles.TryGetValue(name, out var en))
            {
                try
                {
                    string path = FileSystemHelpers.ProviderPath(_cmdlet, name);
                    en = File.Exists(path) ? BashFileSystem.ReadTextLines(path).GetEnumerator() : null;
                }
                catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex)) { en = null; }
                _readFiles[name] = en;
            }
            return en != null && en.MoveNext() ? en.Current : null;
        };
        rt.WriteFile = (name, line, end) =>
        {
            if (DevicePath.Classify(name) == DeviceKind.Stderr) { FileSystemHelpers.WriteStderr(_cmdlet, line); return; }
            if (!_outFiles.TryGetValue(name, out var w)) return;
            // Each w file has its own missing newline (SedEnd): owed by an unterminated last line, supplied by the next write.
            if (_owedNewline.Remove(name)) w.Write('\n');
            w.Write(line);
            if (end == SedEnd.Newline) w.Write('\n');
            else if (end == SedEnd.Owed) _owedNewline.Add(name);
        };
        rt.RunCommand = RunShell;
        rt.Error = message => FileSystemHelpers.WriteBashError(_cmdlet, message);
    }

    private void OpenOutFile(string name)
    {
        if (DevicePath.Classify(name) is DeviceKind.Stdout or DeviceKind.Stderr or DeviceKind.Null || _outFiles.ContainsKey(name)) return;
        try
        {
            string path = FileSystemHelpers.ProviderPath(_cmdlet, name);
            _outFiles[name] = RedirectFileWriter.OpenText(path, append: false, _cmdlet);
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            FileSystemHelpers.WriteBashError(_cmdlet, $"sed: couldn't open file {name}: {FileSystemHelpers.ReadErrorMessage(ex)}");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 4);
        }
    }

    public void Close()
    {
        foreach (var w in _outFiles.Values)
            try { w.Dispose(); } catch { /* best effort */ }
        _outFiles.Clear();
        foreach (var e in _readFiles.Values) e?.Dispose();
        _readFiles.Clear();
    }

    /// <summary>Ctrl+C: ends a running <c>e</c> command and closes the files.</summary>
    public void Stop()
    {
        _stop.Cancel();
        Close();
    }

    /// <summary>
    /// <c>e</c>: the command line runs through ps-bash itself (<c>ps-bash -c</c>, the same resolution awk's
    /// <c>system()</c>/<c>getline</c> use; <c>cmd /c</c> / <c>/bin/sh -c</c> only when no ps-bash executable is
    /// found), stdin closed, stdout returned. Bounded by <see cref="BashRuntime.RunChildProcess"/>.
    /// </summary>
    private string RunShell(string command)
    {
        // Everything sed itself wrote to a w file must be on disk for the command to see it.
        foreach (var w in _outFiles.Values) RedirectFileWriter.FlushText(w);

        var psi = new System.Diagnostics.ProcessStartInfo();
        string? exe = InvokeBashBashCommand.ResolvePsBashExecutable(_cmdlet);
        if (!string.IsNullOrEmpty(exe))
        {
            psi.FileName = exe;
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
        else if (OperatingSystem.IsWindows())
        {
            psi.FileName = "cmd.exe";
            psi.Arguments = "/d /s /c \"" + command + "\"";
        }
        else
        {
            psi.FileName = PsBash.Core.Platform.SystemTools.PosixShell;
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        SessionDirectory.StartIn(psi, _cmdlet.SessionState, psBash: !string.IsNullOrEmpty(exe));   // refused: sed stops there (Refused)

        var res = BashRuntime.RunChildProcess(psi, BashRuntime.NoTimeLimit, null, _stop.Token);
        if (!string.IsNullOrEmpty(res.Stderr)) FileSystemHelpers.WriteStderr(_cmdlet, res.Stderr.TrimEnd('\n', '\r'));
        return res.Stdout.Replace("\r\n", "\n");
    }
}
