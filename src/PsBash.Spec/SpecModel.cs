namespace PsBash.Spec;

/// <summary>What one run of a case's script produced.</summary>
public sealed record ExecResult(int ExitCode, string Stdout, string Stderr, long WallMs = 0)
{
    /// <summary>The directory the case ran in, when it had one of its own.</summary>
    public string? CaseDir { get; init; }
}

/// <summary>An expected outcome. A null member is "not checked" (the Oils convention).</summary>
public sealed record Expectation(string? Stdout, int? Status, string? Stderr = null);

/// <summary>
/// One case of a spec file. <see cref="Primary"/> is the recorded real-bash outcome; <see cref="Alternatives"/>
/// are further acceptable outcomes (<c>## OK bash ...</c>). <see cref="Xfail"/> marks a known ps-bash gap.
/// </summary>
public sealed record SpecCase(
    string Name,
    string Script,
    Expectation Primary,
    IReadOnlyList<Expectation> Alternatives,
    XfailMark? Xfail,
    TimeSpan? Timeout,
    bool RealLauncher);

/// <summary>
/// <c>## XFAIL ps-bash &lt;id&gt; &lt;reason&gt;</c>: <see cref="Id"/> names a heading in intentional-differences.md or a GAP row.
/// <c>ps-bash@linux,macos</c> limits the mark to those systems (<see cref="Systems"/>; null or empty means every one).
/// <c>owner=NAME</c> before the reason says who answers for it (<see cref="Owner"/>).
/// <para><c>## NOW ps-bash@linux {"status":0,"stdout":"..."}</c> is what ps-bash does there today (<see cref="Now"/>, by
/// system). A case that fails in any other way than that is a new failure, not the known one.</para>
/// </summary>
public sealed record XfailMark(string Id, string Reason, IReadOnlyList<string>? Systems = null, string? Owner = null,
    IReadOnlyDictionary<string, KnownOutcome>? Now = null)
{
    /// <summary>The system this process runs on, as a mark names it.</summary>
    public static string Current { get; } = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    /// <summary>True when the case is a known gap on <paramref name="system"/>. Where it is not, the case must pass.</summary>
    public bool AppliesTo(string system) => Systems is not { Count: > 0 } || Systems.Contains(system);
}

/// <summary>What a known gap gives today, with the run's own paths replaced (<see cref="SpecRunner.Portable"/>).</summary>
public sealed record KnownOutcome(int Status, string Stdout);

/// <summary>A spec file that must not be run: read as written, it would run something other than its cases' scripts.</summary>
public sealed class SpecFormatException(string path, string caseName, int line, string problem)
    : FormatException($"{path}:{line}: case '{caseName}': {problem}");

/// <summary>A parsed spec file: free header text plus its cases.</summary>
public sealed record SpecFile(string Path, string Header, IReadOnlyList<SpecCase> Cases);

public enum Verdict { Pass, Fail, XFail, XPass }

public sealed record CaseResult(SpecCase Case, Verdict Verdict, ExecResult? Actual, string? Diff);
