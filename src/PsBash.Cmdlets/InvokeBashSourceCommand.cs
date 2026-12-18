using System.Management.Automation;
using PsBash.Core.Transpiler;

namespace PsBash.Cmdlets;

/// <summary>
/// Reads a bash script file, transpiles it, and sources it into the caller's scope.
/// If the file has a .ps1 extension it is dot-sourced natively.
/// Positional arguments are passed through $global:BashPositional.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashSource")]
public sealed class InvokeBashSourceCommand : BashCmdlet
{
    [Parameter(Position = 0, Mandatory = true)]
    public string? Path { get; set; }

    [Parameter(Position = 1, ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    /// <summary>
    /// Return the code to source as a script block instead of running it — the transpiler emits
    /// <c>. $(Invoke-BashSource -AsScriptBlock f …)</c> so the CALLER dot-sources it and its output
    /// streams. Run here, <c>InvokeScript</c> can only hand the output back once the file finished.
    /// </summary>
    [Parameter(DontShow = true)]
    public SwitchParameter AsScriptBlock { get; set; }

    private static int _positionalSaves;

    protected override void ProcessRecord()
    {
        var code = Prepare();
        if (AsScriptBlock)
        {
            WriteObject(code ?? ScriptBlock.Create(""));
            return;
        }
        if (code is not null)
        {
            // InvokeScript RETURNS the output instead of writing it; it was discarded, so a
            // sourced file's `echo` printed nothing.
            foreach (var record in InvokeCommand.InvokeScript(useLocalScope: false, code, input: null, args: null))
                WriteObject(record);
        }
    }

    /// <summary>The code that sources <see cref="Path"/> in the caller's scope, or null when there is
    /// nothing to run (missing or unreadable file — error written, status 1 — or an empty one).</summary>
    private ScriptBlock? Prepare()
    {
        if (string.IsNullOrEmpty(Path))
            return null;
        // `source` has no options: `source -Q f` is bash's usage error, status 2 (it looked for a file `-Q`, status 1).
        if (FileSystemHelpers.TryRejectBuiltinOptions(this, "source", new[] { Path }, ""))
            return null;

        // A device name is never a file (DevicePath; docs/specs/paths.md "Device names"): `. /dev/stdin <<< "$code"`,
        // `cmd | source /dev/fd/0` run the shell's stdin, `. /dev/fd/3` what is left of fd 3, `. /dev/null` nothing.
        // REGRESSION: the name was mapped to a path (C:\dev\stdin) and reported "No such file or directory".
        var device = PsBash.Core.DevicePath.Classify(Path);
        string resolvedPath = device != PsBash.Core.DeviceKind.None ? Path : FindOnPath(Path) ?? ResolveSourcePath(Path);

        if (device == PsBash.Core.DeviceKind.None && !System.IO.File.Exists(resolvedPath))
        {
            if (TryCreateOptionalSnapshot(resolvedPath, Path))
                return null;

            // bash: `s.sh: line 3: ./nofile: No such file or directory`, status 1 -- the shell's own diagnostic
            // (ShellDiagnostic), as for a redirect that cannot be opened. It read `ps-bash: ./nofile: ...`.
            FileSystemHelpers.WriteBashError(this, ShellDiagnostic.Prefix(SessionState) + $"{Path}: No such file or directory");
            return null;
        }

        if (device == PsBash.Core.DeviceKind.None && System.IO.Path.GetExtension(resolvedPath).Equals(".ps1", StringComparison.OrdinalIgnoreCase))
            return ScriptBlock.Create(". " + PsBash.Core.Parser.PsBuild.SingleQuote(resolvedPath));

        string content;
        try
        {
            content = device == PsBash.Core.DeviceKind.Stdin ? TakeStdinText() : BashFileSystem.ReadAllTextRaw(resolvedPath);
        }
        catch (IOException ex)
        {
            WriteError(new ErrorRecord(
                ex,
                "SourceReadFailed",
                ErrorCategory.ReadError,
                resolvedPath));
            FileSystemHelpers.SetLastExitCode(this, 1);
            return null;
        }

        // bash: sourcing a file with no commands succeeds (`false; . empty.sh; echo $?` -> 0).
        if (string.IsNullOrWhiteSpace(content))
        {
            FileSystemHelpers.SetLastExitCode(this, 0);
            return null;
        }

        string result;
        using (RuntimeOptionHints.Apply(SessionState))
            // With a stdin scope active (`... | source f`, a read loop's body, a redirected group) the file's commands read it, as eval text does.
            result = BashTranspiler.Transpile(content, TranspileContext.Eval, null, SharedStdin.Get(SessionState) is not null);
        if (string.IsNullOrEmpty(result))
        {
            FileSystemHelpers.SetLastExitCode(this, 0);
            return null;
        }

        // bash: `source f a b` sets $1.. to a b for the file, then RESTORES the caller's; with no
        // arguments the caller's positional parameters stay visible. This used to clear them
        // (`set -- a b; . ./lib.sh; echo $1` printed nothing) and never restored after args. The
        // saved value gets its own global — a nested `source x args` runs in the same scope.
        if (Arguments is { Length: > 0 })
        {
            string saved = "__psbash_srcpos" + Interlocked.Increment(ref _positionalSaves);
            SessionState.PSVariable.Set("global:" + saved, SessionState.PSVariable.GetValue("global:BashPositional"));
            SessionState.PSVariable.Set("global:BashPositional", Arguments.Cast<object>().ToArray());
            result = "try {\n" + result + "\n} finally { $global:BashPositional = $global:" + saved
                + "; Remove-Variable -Name " + saved + " -Scope Global -ErrorAction SilentlyContinue }";
        }
        // BASH_SOURCE[0] is the sourced file, as typed (`source "$DIR/lib.sh"` -> "$DIR/lib.sh"), for as long
        // as it runs; the caller's file is BASH_SOURCE[1]. Scripts find their own directory from it.
        // A `return` in the file ends the source, not the function that sourced it: the eval-return flag its text
        // set (the file is transpiled as eval text) is spent here.
        string quotedPath = PsBash.Core.Parser.PsBuild.SingleQuote(PsBash.Core.BashPath.ToShell(Path));
        // Its diagnostics show its own lines (`./lib.sh: line 2:`), and the caller's line is put back when it ends.
        result = PsBash.Core.Parser.PsBuild.SourceLinesScope(result);
        result = "$global:BASH_SOURCE = @(" + quotedPath + ") + @($global:BASH_SOURCE); try {\n" + result
            + "\n} finally { $global:BASH_SOURCE = @($global:BASH_SOURCE | Select-Object -Skip 1); " + PsBash.Core.Parser.PsBuild.EvalReturnVar + " = $false }";
        return ScriptBlock.Create(result);
    }
    /// <summary>The rest of the shell's stdin (the stdin scope this command runs in), as text: <c>source /dev/stdin</c>.</summary>
    private string TakeStdinText()
    {
        var stdin = SharedStdin.Get(SessionState);
        var text = new System.Text.StringBuilder();
        while (SharedStdin.TryTake(stdin, out var record)) text.Append(BashRuntime.RecordBytes(record));
        return text.ToString();
    }

    // The shared runtime path policy (ProviderPath → RuntimePath.Map). This used to carry its own
    // copy — /tmp → GetTempPath (not $env:TEMP) and /c/ — only under PSBASH_UNIX_PATHS=1, so
    // `. $d/f` (d=/tmp) and `cat $d/f` could name different files.
    private string ResolveSourcePath(string rawPath) => FileSystemHelpers.ProviderPath(this, rawPath);

    /// <summary>
    /// bash's <c>sourcepath</c> (on by default): a name with no slash is looked up in PATH first, as a regular file
    /// (a directory of that name is skipped), and only then in the working directory. <c>PATH=dir:$PATH; . cmd</c>
    /// read ./cmd and failed. A relative entry is relative to the shell's directory. Null when not found.
    /// </summary>
    private string? FindOnPath(string name)
    {
        if (name.IndexOfAny(['/', '\\']) >= 0 || !InvokeBashShoptCommand.IsEnabled("sourcepath")) return null;
        string pathValue = BashVariableStore.Get("PATH") ?? "";
        // A prefix binding (`PATH=dir:$PATH . f`) may still hold bash's ':' separators.
        if (OperatingSystem.IsWindows()) pathValue = PsBash.Core.ExecutableLookup.ToWindowsPathList(pathValue);
        foreach (var dir in pathValue.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = ResolveSourcePath(dir.TrimEnd('/', '\\') + "/" + name);
                if (System.IO.File.Exists(candidate)) return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or PSInvalidOperationException) { }
        }
        return null;
    }

    private bool TryCreateOptionalSnapshot(string resolvedPath, string rawPath)
    {
        var fileName = System.IO.Path.GetFileName(rawPath);
        if (!fileName.Contains("snapshot", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!fileName.Contains("claude", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var dir = System.IO.Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(resolvedPath, string.Empty);
            WorkspaceCache.NotifyEntryChange(resolvedPath);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
