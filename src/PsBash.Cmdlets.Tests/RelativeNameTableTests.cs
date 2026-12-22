using System.Management.Automation;
using System.Management.Automation.Language;
using System.Reflection;
using System.Text.RegularExpressions;
using PsBash.Core.Transpiler;
using Xunit;
using Xunit.Sdk;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Every command of the module that takes a path is shown to look a relative one up in the shell's folder, in the folder
/// where that is hard: named with a <c>\</c>, which PowerShell's location cannot enter
/// (<see cref="SessionDirectoryTests"/>, the <c>InAFolderNamedWithABackslash_</c> theories). The commands come from the
/// module itself, so a new one fails here until it has such a case or an entry saying why it needs none. This also covers
/// what <see cref="SessionDirectoryGuardTests"/> cannot see: a command that hands the name to a .NET file call as it is.
/// </summary>
public class RelativeNameTableTests
{
    /// <summary>Commands without a case: the reason, then their names.</summary>
    private static readonly (string Why, string Commands)[] NoCase =
    [
        ("takes no path", """
            Clear-BashFd ConvertTo-BashCapture ConvertTo-PowerShell Enter-BashJobTurn Enter-BashNativeStdin Exit-BashNativeStdin
            Format-Compact Get-BashHook New-BashFdStdin Read-BashFd Test-BashSyntax Write-BashFd
            Register-BashChpwdHook Register-BashPromptHook Unregister-BashChpwdHook Unregister-BashPromptHook
            Invoke-BashAlias Invoke-BashArith Invoke-BashBind Invoke-BashBrowse Invoke-BashCaller Invoke-BashComplete
            Invoke-BashCompopt Invoke-BashDeclare Invoke-BashDisown Invoke-BashEcho Invoke-BashEnable Invoke-BashExpr
            Invoke-BashFalse Invoke-BashFc Invoke-BashGetopts Invoke-BashHelp Invoke-BashHostname Invoke-BashId Invoke-BashKill
            Invoke-BashLet Invoke-BashLogout Invoke-BashPendingSignals Invoke-BashPing Invoke-BashPrintenv Invoke-BashPrintf
            Invoke-BashPs Invoke-BashRead Invoke-BashSeq Invoke-BashShift Invoke-BashShopt Invoke-BashSleep Invoke-BashSuspend
            Invoke-BashTestInt Invoke-BashTimes Invoke-BashTput Invoke-BashTr Invoke-BashTraceroute Invoke-BashTrap
            Invoke-BashTrue Invoke-BashUlimit Invoke-BashUmask Invoke-BashUname Invoke-BashUnset Invoke-BashWait
            Invoke-BashWhoami Invoke-BashYes Resolve-JqDotPath
            """),
        ("text only: cuts the name it is given, opens nothing", "Invoke-BashBasename Invoke-BashDirname"),
        ("runs a body it is given; the names in it are looked up by the commands in it", """
            Invoke-BashBg Invoke-BashEval Invoke-BashFg Invoke-BashJobs Invoke-BashKeepStderr Invoke-BashPipeGate
            Invoke-BashPipeStage Invoke-ProcessSub Invoke-ProcessSubPipeline Invoke-ProcessSubSource Invoke-ProcessSubString
            """),
        ("asks for a terminal before it looks at a folder; reads it through SessionDirectory.StartOf", "Invoke-BashGitTui"),
        ("nothing in ps-bash calls it with a name of the user's: a helper kept for the module's exported surface", """
            Open-BashFileReader Read-BashFileBytes Read-BashFileLines Read-BashFileRaw Read-BashFileStreaming
            Write-BashFileRaw Write-BashFileText
            """),
        ("called by a command that has a case, with the path it resolved", "Get-BashItem Get-BashLsProviderEntries"),
    ];

    private static readonly string[] Theories =
    [
        nameof(SessionDirectoryTests.InAFolderNamedWithABackslash_AWriteLandsThere),
        nameof(SessionDirectoryTests.InAFolderNamedWithABackslash_AChangeLandsThere),
        nameof(SessionDirectoryTests.InAFolderNamedWithABackslash_AReadIsFromThere),
    ];

    // The names the cases use all start with z, a letter no option or text in them starts with; `.` is the folder itself.
    private static readonly Regex RelativeName = new(@"^(\S*=)?(\./)?z|^\./?$", RegexOptions.Compiled);

    [Fact]
    public void EveryCommand_HasARelativeNameCase_OrAReasonWhyNot()
    {
        var commands = Commands();
        var covered = Covered();
        var entries = NoCase.SelectMany(g => g.Commands.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToList();
        var problems = new List<string>();

        problems.AddRange(commands.Where(c => !covered.Contains(c) && !entries.Contains(c, StringComparer.OrdinalIgnoreCase))
            .Select(c => c + ": no case. If it takes a path, add one with a relative name to a SessionDirectoryTests theory "
                + "(what deletes or rewrites: to AChangeLandsThere); if not, an entry here."));
        problems.AddRange(entries.Where(e => !commands.Contains(e)).Select(e => e + ": has an entry but is no command of the module"));
        problems.AddRange(entries.Where(covered.Contains).Select(e => e + ": has a case, so its entry is out of date"));
        problems.AddRange(entries.GroupBy(e => e).Where(g => g.Count() > 1).Select(g => g.Key + ": listed twice"));
        problems.AddRange(ExportedAliases().Where(a => a.Command is null || !commands.Contains(a.Command))
            .Select(a => $"alias {a.Name}: stands for {a.Command ?? "nothing"}, which is not in this table"));

        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(commands.Count > 150 && covered.Count > 70, $"found too little: {commands.Count} commands, {covered.Count} with a case");
    }

    /// <summary>Every cmdlet type, and every module function that is a command or takes a path.</summary>
    private static HashSet<string> Commands()
    {
        var cmdlets = typeof(SessionDirectory).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<CmdletAttribute>()).OfType<CmdletAttribute>().Select(c => c.VerbName + "-" + c.NounName);
        var functions = Module.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: true).Cast<FunctionDefinitionAst>()
            .Where(f => Regex.IsMatch(f.Name, "^Invoke-(Bash|ProcessSub)", RegexOptions.IgnoreCase)
                || (f.Parameters ?? f.Body.ParamBlock?.Parameters)?.Any(p => Regex.IsMatch(p.Name.VariablePath.UserPath, "Path|File|Dir", RegexOptions.IgnoreCase)) == true)
            .Select(f => f.Name);
        return cmdlets.Concat(functions).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<(string Name, string? Command)> ExportedAliases()
    {
        var set = Module.FindAll(a => a is CommandAst c && c.GetCommandName() == "Set-Alias", searchNestedScriptBlocks: true).Cast<CommandAst>()
            .Select(c => c.CommandElements.OfType<StringConstantExpressionAst>().Select(s => s.Value).ToArray())   // Set-Alias NAME VALUE Global AllScope
            .ToLookup(v => v[1], v => v[2], StringComparer.Ordinal);
        var manifest = (HashtableAst)Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PsBash.psd1"))).Find(a => a is HashtableAst, false)!;
        var exported = manifest.KeyValuePairs.Single(p => p.Item1.SafeGetValue() is "AliasesToExport").Item2
            .FindAll(a => a is StringConstantExpressionAst, false).Cast<StringConstantExpressionAst>().Select(s => s.Value).ToList();
        Assert.NotEmpty(exported);
        return exported.Select(n => (n, set[n].FirstOrDefault()));
    }

    /// <summary>The commands that a case in the folder named with a backslash hands a relative name, read from what ps-bash makes of the case.</summary>
    private static HashSet<string> Covered()
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var theory in Theories.Select(n => typeof(SessionDirectoryTests).GetMethod(n)!))
            foreach (var bash in theory.GetCustomAttributes<DataAttribute>().SelectMany(d => d.GetData(theory)).Select(row => (string)row[0]))
                foreach (var command in Parse(BashTranspiler.Transpile(bash)!).FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>())
                    if (command.GetCommandName() is { } name && command.CommandElements.Skip(1).Any(TakesARelativeName))
                        covered.Add(name);
        return covered;
    }

    // Not into a script block among the arguments: a name in there is another command's.
    private static bool TakesARelativeName(CommandElementAst element)
        => element is not ScriptBlockExpressionAst && element.FindAll(a => a is StringConstantExpressionAst or ExpandableStringExpressionAst, searchNestedScriptBlocks: false)
            .Any(a => RelativeName.IsMatch(a is StringConstantExpressionAst s ? s.Value : ((ExpandableStringExpressionAst)a).Value));

    private static readonly ScriptBlockAst Module = Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PsBash.psm1")));

    private static ScriptBlockAst Parse(string script)
    {
        var ast = Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
        return ast;
    }
}
