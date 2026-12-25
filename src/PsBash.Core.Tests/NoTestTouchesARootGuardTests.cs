using System.Text.RegularExpressions;
using Xunit;

namespace PsBash.Core.Tests;

/// <summary>
/// No test, spec case, cassette or script starts a command that deletes, moves or overwrites on the root of a drive, the
/// home folder, <c>..</c>, or a variable's folder that becomes the root when the variable is empty: not even to see it
/// refused. Such a test is harmless exactly as long as the code it tests is right; the day the guard breaks, it deletes
/// the machine it runs on. The guard's decision is tested with strings (RmRootPolicyTests).
/// <para>REGRESSION: the Pester suite ran <c>Invoke-BashRm -rf</c> on the real home folder and the real drive root, and
/// Cmdlets.Tests ran <c>rm -r --no-preserve-root /</c>. Later two tests hid the folder in <c>{Q(home)}</c>.</para>
/// <para>It reads text and starts nothing. It knows the ways this has been written here, not every way there is: a
/// command put together from parts needs the reader's eye.</para>
/// </summary>
public class NoTestTouchesARootGuardTests
{
    private static readonly Regex Command = new(
        @"(?<![\w./\\:-])(?:Invoke-Bash)?(?<cmd>rm|rmdir|mv|shred|truncate|unlink|chmod|chown|chgrp|find|cp|ln|dd|tee|install|rsync|Remove-Item|Move-Item|Copy-Item|git\s+clean)(?=\s)(?<args>[^;|&\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A whole operand: /, //, /., /*, C:\, ~, $HOME, .., ../.., a top-level folder.
    private static readonly Regex Root = new(
        @"^(?:[/\\]+(?:\.{1,2}[/\\]*)*\**|[A-Za-z]:[/\\]*(?:\.{1,2}[/\\]*)*\**|~[/\\]?\**|(?:\.\.[/\\]?)+\**"
        + @"|/(?:home|root|usr|etc|bin|sbin|lib|var|opt|boot|dev|proc|sys|mnt|Users)/?\**"
        + @"|\$\{?(?:env:)?(?:HOME|USERPROFILE|SystemDrive|SystemRoot|OLDPWD|(?:root|home)(?:Path|Dir)?)\}?[/\\]?\**"
        + @"|\{(?:root|home)(?:Path|Dir|Folder|Candidate)?\}[/\\]?\**)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "$x"/ and $x/*: the root itself when x is empty.
    private static readonly Regex EmptyVariable = new(@"^\$\{?\w+\}?[""']?/+\**$", RegexOptions.Compiled);

    /// <summary>The operand that makes <paramref name="line"/> dangerous, or null.</summary>
    internal static string? Danger(string line, bool ownDirectory)
    {
        foreach (Match m in Command.Matches(line))
        {
            var cmd = m.Groups["cmd"].Value.ToLowerInvariant();
            // Up to the end of the C# string the command is written in; `Join-Path $root x` is below the root.
            var args = Regex.Replace(Regex.Split(m.Groups["args"].Value, @"(?<!\\)""(?=[),\]])")[0], @"Join-Path\s+\S+", "");
            if (cmd.StartsWith("git", StringComparison.Ordinal)) return "git clean";
            args = Regex.Replace(args, @"\{\w+\((\w+)\)\}", "{$1}");   // {Q(home)}: the variable, quoted by a helper
            var words = Regex.Split(args.Replace("\\\"", "\"").Trim(), @"\s+")
                .Select(w => w.Trim('"', '\'', '`', '(', ')', ',', ']').Replace("\"/", "/").Replace("'/", "/"))
                .Select(w => w.Contains('{') ? w : w.TrimEnd('}')).Where(w => w.Length > 0 && !Regex.IsMatch(w, @"^\d*>")).ToList();
            if (cmd is "chmod" or "chown" or "chgrp" && !words.Any(w => w == "--recursive" || Regex.IsMatch(w, "^-[a-zA-Z]*R"))) continue;
            if (cmd is "find" && !Regex.IsMatch(line, @"\s-delete\b|-exec\w*\s+(?:rm|mv|shred|truncate)\b")) continue;
            if (cmd is "cp" or "ln" or "install" or "rsync" or "copy-item" or "dd" or "tee") words = words.TakeLast(1).ToList();
            foreach (var w in words)
            {
                var operand = w.StartsWith("of=", StringComparison.Ordinal) ? w[3..] : w;
                if (operand.StartsWith('-')) continue;
                if (Root.IsMatch(operand) || EmptyVariable.IsMatch(operand)) return operand;
                if (cmd is "rm" && !ownDirectory && operand is "*" or "./*") return operand;
            }
        }
        return null;
    }

    [Theory]
    [InlineData("rm -r / 2>&1")]
    [InlineData("EqualAsync(Tree((\"d/f\", \"x\")), \"rm -rf // 2>&1\");")]
    [InlineData("InTmp(\"Invoke-BashRm '-r' '--no-preserve-root' /\")")]
    [InlineData("$result = Invoke-BashRm -rf $homePath 2>&1")]
    [InlineData("$result = Invoke-BashRm -rf $rootPath 2>&1")]
    [InlineData("InTmp(\"Invoke-BashChmod -R --preserve-root a-w / a\")")]
    [InlineData("InTmp($\"Invoke-BashChmod -R --preserve-root u+r '{root}'\")")]
    [InlineData("Assert.Equal(\"1\", LastExit($\"Invoke-BashRm '-f' {Q(home)}\"));")]
    [InlineData("RunResult($\"Invoke-BashRm -rf {Q(rootCandidate)}\").AssertFailed(1, \"dangerous\");")]
    [InlineData("var payload = \"$(throw 'pwn');rm -rf /\";")]
    [InlineData("cd d && rm -r ..")]
    [InlineData("rm -rf ~")]
    [InlineData("rm -rf \"$HOME\"")]
    [InlineData("rm -rf \\\"$d\\\"/*")]
    [InlineData("rm -rf $d/")]
    [InlineData("Remove-Item -Recurse C:\\")]
    [InlineData("rm -rf /.")]
    [InlineData("find / -name x -delete")]
    [InlineData("mv x /")]
    [InlineData("chown -R me /usr")]
    [InlineData("dd if=x of=/")]
    [InlineData("git clean -fdx")]
    [InlineData("Eq(\"rm -f *\")")]
    public void Danger_IsSeen(string line) => Assert.NotNull(Danger(line, ownDirectory: false));

    [Theory]
    [InlineData("cd /; rm -rf \"$d\"")]
    [InlineData("rm $d/$f")]
    [InlineData("rm -r d/e/..")]
    [InlineData("chmod 644 /")]
    [InlineData("find / -name x")]
    [InlineData("cp /etc/hosts d")]
    [InlineData("rm: it is dangerous to operate recursively on '/'")]
    [InlineData("rm -rf /tmp/psb-$$")]
    [InlineData("a.rm /")]
    [InlineData("rm -f sub/*")]
    [InlineData("LastExit($\"Invoke-BashRm '-f' {Q(file)}\")")]
    [InlineData("[InlineData(\"Invoke-BashMv a b\")] // moves /")]
    [InlineData("Remove-Item -LiteralPath (Join-Path $root 'sub/f3')")]
    public void Ordinary_IsNotFlagged(string line) => Assert.Null(Danger(line, ownDirectory: false));

    [Fact]
    public void NoTestOrScript_StartsADestructiveCommandOnARoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ps-bash.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var files = new[] { "src", "spec", "tests", "scripts", "tools", "docker", "samples", "examples" }
            .Select(d => Path.Combine(root!.FullName, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Select(f => Path.GetRelativePath(root!.FullName, f).Replace('\\', '/'))
            .Where(f => !Regex.IsMatch(f, "/(?:bin|obj|node_modules|TestResults)/")
                && Regex.IsMatch(f, @"\.(?:cs|sh|ps1|psm1|cassette|txt|py)$")
                && (!f.StartsWith("src/", StringComparison.Ordinal) || Regex.IsMatch(f, "^src/[^/]*Test"))
                && !f.EndsWith("/" + nameof(NoTestTouchesARootGuardTests) + ".cs", StringComparison.Ordinal))
            .ToList();
        Assert.True(files.Count > 1000, $"only {files.Count} files read: this guard looks in the wrong place");
        Assert.Contains("tests/PsBash.Tests.ps1", files);

        var found = new List<string>();
        foreach (var file in files)
        {
            // A spec case runs in an empty directory of its own (CaseDir), so its `rm -f *` stays there.
            bool ownDirectory = file.StartsWith("spec/", StringComparison.Ordinal);
            int n = 0;
            foreach (var line in File.ReadLines(Path.Combine(root!.FullName, file)))
            {
                n++;
                var text = line.TrimStart();
                if (text.StartsWith("//", StringComparison.Ordinal) || text.StartsWith('#')) continue;
                if (Danger(line, ownDirectory) is { } operand) found.Add($"{file}:{n}: '{operand}' in: {text[..Math.Min(160, text.Length)]}");
            }
        }
        Assert.True(found.Count == 0,
            "A test must never aim a command that deletes, moves or overwrites at a root, the home folder or '..', not even to see it refused:\n"
            + string.Join("\n", found));
    }
}
