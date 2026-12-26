using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>… | ConvertTo-BashNativeStdin NAME | NAME args</c>: what a pipe, a <c>&lt; file</c>, a heredoc or a
/// here-string feeds a program, as the BYTES bash would write.
/// <para>
/// PowerShell hands a native program one formatted STRING per pipeline object and ends each with
/// <c>\r\n</c> — so every <c>\n</c> became <c>\r\n</c> (<c>ssh host 'bash -s' &lt; script</c> failed with
/// <c>$'hostname\r'</c>), an unterminated last line gained a newline, and bytes that are not UTF-8 were
/// re-encoded. A <c>byte[]</c> object is the one thing it writes raw (and streams), so when NAME resolves to
/// a real program every record becomes its exact bytes (<see cref="NativeStdinBridge.RecordBytes"/>: the text,
/// plus a <c>\n</c> unless the record is unterminated).
/// </para>
/// <para>
/// When NAME is a function, alias or cmdlet (which PowerShell would run instead) it must keep receiving what
/// it always did — the record's TEXT (a transpiled bash function also keeps the unterminated mark) — so only a resolved application gets bytes. Resolution is at run time,
/// exactly as <see cref="EnterBashNativeStdinCommand"/> does it, because the emitter cannot know what a name
/// resolves to.
/// </para>
/// <para>
/// One exception: ps-bash's OWN cmdlets (any cmdlet implemented in PsBash.Cmdlets — <c>Format-Styled</c>,
/// <c>Show-Styled</c>, …, reached by name or alias) take the records UNCHANGED, objects and all, exactly as a mapped
/// <c>Invoke-Bash*</c> stage does. They read records, not lines, so <c>ls -la | Format-Styled</c> styles the
/// <c>LsEntry</c> objects instead of a column of line lengths. Spec: <c>emitter-strategy.md</c> §Objects between
/// stages.
/// </para>
/// </summary>
[Cmdlet(VerbsData.ConvertTo, "BashNativeStdin")]
[OutputType(typeof(byte[]), typeof(string))]
public sealed class ConvertToBashNativeStdinCommand : BashCmdlet
{
    [Parameter(Mandatory = true, Position = 0)]
    public string Name { get; set; } = "";

    [Parameter(ValueFromPipeline = true)]
    [AllowNull]
    [AllowEmptyString]
    public object? InputObject { get; set; }

    private bool _native;
    private bool _bashFunction;
    private bool _standIn;
    private bool _own;

    protected override void BeginProcessing()
    {
        base.BeginProcessing();
        _native = EnterBashNativeStdinCommand.ResolvesToApplication(this, Name);
        if (_native) return;
        using var probe = PsBash.Core.CommandHashTable.Probe();
        // A program file the OS cannot start (`./script` with a #! line on Windows) resolves to its stand-in
        // (PsBash.Core.ProgramLaunch.StandInScript), which feeds the records to ps-bash's bash or turns them into the
        // interpreter's bytes itself: it gets them unchanged.
        try
        {
            // The lookup hook's replacement script block comes back as a FunctionInfo (a ScriptInfo elsewhere).
            _standIn = InvokeCommand.GetCommand(Name, CommandTypes.All) is CommandInfo ci and (FunctionInfo or ScriptInfo)
                       && PsBash.Core.ProgramLaunch.IsRunnableStandIn(ci.Definition);
        }
        catch { _standIn = false; }
        if (_standIn) return;
        _own = IsOwnCmdlet(this, Name);
        if (_own) return;
        // A function the transpiler emitted (it saves $global:BashPositional first) reads its input with bash
        // commands, which understand an unterminated record; a hand-written PowerShell function gets plain strings.
        _bashFunction = InvokeCommand.GetCommand(Name, CommandTypes.Function) is FunctionInfo fn
            && fn.Definition.Contains("$global:BashPositional", StringComparison.Ordinal);
    }

    /// <summary>True when <paramref name="name"/> resolves (directly or through an alias) to a cmdlet ps-bash
    /// implements: it reads pipeline records itself and gets them as they are.</summary>
    internal static bool IsOwnCmdlet(PSCmdlet cmdlet, string name)
    {
        try
        {
            CommandInfo? info = cmdlet.InvokeCommand.GetCommand(name, CommandTypes.Alias | CommandTypes.Cmdlet | CommandTypes.Function);
            for (int hops = 0; info is AliasInfo alias && hops < 8; hops++)
            {
                info = alias.ResolvedCommand;
            }

            return info is CmdletInfo ci && ci.ImplementingType?.Assembly == typeof(BashCmdlet).Assembly;
        }
        catch
        {
            return false;
        }
    }

    protected override void ProcessRecord()
    {
        if (_standIn || _own)
        {
            WriteObject(InputObject);
            return;
        }
        if (!_native)
        {
            // A bash function keeps the "no final newline" mark: `printf ab | f` must not hand f's commands "ab\n".
            WriteObject(_bashFunction
                ? BashRuntime.BytesRecord(BashRuntime.RecordBytes(InputObject))
                : BashRuntime.GetBashText(InputObject));
            return;
        }

        var bytes = NativeStdinBridge.RecordBytes(InputObject);
        if (bytes.Length > 0) WriteObject(bytes, enumerateCollection: false);
    }
}
