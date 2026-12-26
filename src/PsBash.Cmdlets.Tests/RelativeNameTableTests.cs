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
            Clear-BashFd ConvertTo-BashCapture ConvertTo-PowerShell Enter-BashNativeStdin Exit-BashNativeStdin
            Format-Compact Get-BashHook Invoke-BashFdRoute New-BashFdStdin Read-BashFd Restore-BashFd Save-BashFd
            Test-BashFd Test-BashSyntax Write-BashFd
            Register-BashChpwdHook Register-BashPromptHook Unregister-BashChpwdHook Unregister-BashPromptHook
            Invoke-BashAlias Invoke-BashArith Invoke-BashBind Invoke-BashBrowse Invoke-BashCaller Invoke-BashComplete
            Invoke-BashCompopt Invoke-BashDeclare Invoke-BashDisown Invoke-BashEnable Invoke-BashExpr
            Invoke-BashFalse Invoke-BashFc Invoke-BashGetopts Invoke-BashHelp Invoke-BashHostname Invoke-BashId Invoke-BashKill
            Invoke-BashLet Invoke-BashLogout Invoke-BashPendingSignals Invoke-BashPing Invoke-BashPrintenv Invoke-BashPrintf
            Invoke-BashPs Invoke-BashRead Invoke-BashSeq Invoke-BashShift Invoke-BashShopt Invoke-BashSleep Invoke-BashSuspend
            Invoke-BashTestInt Invoke-BashTimes Invoke-BashTput Invoke-BashTr Invoke-BashTraceroute Invoke-BashTrap
            Invoke-BashTrue Invoke-BashUlimit Invoke-BashUmask Invoke-BashUname Invoke-BashUnset Invoke-BashWait
            Invoke-BashWhoami Invoke-BashYes Resolve-JqDotPath
            """),
        ("takes no path: `mapfile < file` is read by the redirect", "Invoke-BashMapfile"),
        ("takes no path: names where the shell stands; " + nameof(SessionDirectoryTests.InAFolderNamedWithABackslash_PwdNamesIt), "Invoke-BashPwd Invoke-BashDirs"),
        ("takes no path: goes back to a folder on the stack; " + nameof(SessionDirectoryTests.InAFolderNamedWithABackslash_PushdGoesIn_AndRefusesToKeepIt), "Invoke-BashPopd"),
        ("gets the job's folder as a full path from the job's starter", "Enter-BashJobTurn"),
        (TextOnly, "Invoke-BashBasename Invoke-BashDirname Invoke-BashEcho"),
        ("runs a body it is given; the names in it are looked up by the commands in it", """
            Invoke-BashBackground Invoke-BashBg Invoke-BashFg Invoke-BashJobs Invoke-BashKeepStderr Invoke-BashPipeGate
            Invoke-BashPipeStage Invoke-ProcessSub Invoke-ProcessSubPipeline Invoke-ProcessSubSource Invoke-ProcessSubString
            New-BashLazyStdin
            """),
        ("opens its style sheet only on a terminal; " + nameof(SessionDirectoryTests.InAFolderNamedWithABackslash_ShowStyledReadsItsSheetThere), "Show-Styled"),
        ("asks for a terminal before it looks at a folder; reads it through SessionDirectory.StartOf", "Invoke-BashGitTui"),
        ("nothing in ps-bash calls it with a name of the user's: a helper kept for the module's exported surface", """
            Open-BashFileReader Read-BashFileBytes Read-BashFileLines Read-BashFileRaw Read-BashFileStreaming
            Write-BashFileRaw Write-BashFileText
            """),
        ("called by a command that has a case, with the path it resolved", "Get-BashItem Get-BashLsProviderEntries"),
        ("expands word-field globs through SessionDirectory.StartOf; its segments arrive in a variable, covered by `e=''; echo zonl*$e` in SessionDirectoryTests", "ConvertTo-BashWords"),
    ];

    /// <summary>These are given names in cases and stay without one of their own: a name is a word to them.</summary>
    private const string TextOnly = "text only: prints or cuts the words it is given, opens nothing";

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
        var entries = Entries(NoCase);
        var problems = new List<string>();

        problems.AddRange(commands.Where(c => !covered.Contains(c) && !entries.Contains(c, StringComparer.OrdinalIgnoreCase))
            .Select(c => c + ": no case. If it takes a path, add one with a relative name to a SessionDirectoryTests theory "
                + "(what deletes or rewrites: to AChangeLandsThere); if not, an entry here."));
        problems.AddRange(entries.Where(e => !commands.Contains(e) && (StrataBuild.Enabled || e != "Show-Styled")).Select(e => e + ": has an entry but is no command of the module"));
        problems.AddRange(Entries(NoCase.Where(g => g.Why != TextOnly)).Where(covered.Contains).Select(e => e + ": has a case, so its entry is out of date"));
        problems.AddRange(entries.GroupBy(e => e).Where(g => g.Count() > 1).Select(g => g.Key + ": listed twice"));
        problems.AddRange(ExportedAliases().Where(a => a.Command is null || !commands.Contains(a.Command))
            .Select(a => $"alias {a.Name}: stands for {a.Command ?? "nothing"}, which is not in this table"));

        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(commands.Count > 150 && covered.Count > 70, $"found too little: {commands.Count} commands, {covered.Count} with a case");
    }

    private static List<string> Entries(IEnumerable<(string Why, string Commands)> groups)
        => groups.SelectMany(g => g.Commands.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToList();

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
        var aliases = ExportedAliases().Where(a => a.Command is not null).DistinctBy(a => a.Name).ToDictionary(a => a.Name, a => a.Command!, StringComparer.Ordinal);
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var theory in Theories.Select(n => typeof(SessionDirectoryTests).GetMethod(n)!))
            foreach (var bash in theory.GetCustomAttributes<DataAttribute>().SelectMany(d => d.GetData(theory)).Select(row => (string)row[0]))
                foreach (var command in Parse(BashTranspiler.Transpile(bash)!).FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>())
                    if (command.GetCommandName() is { } name && command.CommandElements.Skip(1).Any(e => TakesARelativeName(command, e)))
                        covered.Add(aliases.GetValueOrDefault(name, name));
        return covered;
    }

    // A name inside a script block or a `$(...)` among the arguments is given to the command in there, not to this one.
    private static bool TakesARelativeName(CommandAst command, CommandElementAst element)
        => element is not ScriptBlockExpressionAst && element.FindAll(a => a is StringConstantExpressionAst or ExpandableStringExpressionAst, searchNestedScriptBlocks: false)
            .Any(a => GivenTo(a) == command && RelativeName.IsMatch(a is StringConstantExpressionAst s ? s.Value : ((ExpandableStringExpressionAst)a).Value));

    private static CommandAst GivenTo(Ast name)
    {
        while (name is not CommandAst) name = name.Parent;
        return (CommandAst)name;
    }

    private static readonly ScriptBlockAst Module = Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PsBash.psm1")));

    private static ScriptBlockAst Parse(string script)
    {
        var ast = Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
        return ast;
    }
}
