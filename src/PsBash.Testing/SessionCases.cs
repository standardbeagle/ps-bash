using System.Text.Json;

namespace PsBash.Testing;

/// <summary>One step of a <see cref="SessionCase"/>: <paramref name="Run"/> in session <paramref name="In"/> (<c>a</c>,
/// <c>b</c>) prints <paramref name="Prints"/>.</summary>
public sealed record SessionStep(string In, string Run, string Prints);

/// <summary>
/// The shared table of small scripts and bash's recorded answers (<c>SessionCases.json</c>, plain data, so a program that
/// hosts ps-bash can run it too). Three runners here: bash itself and ps-bash as a program
/// (<c>Differential.Tests/SessionCasesTests</c>), and two sessions in one process
/// (<c>Cmdlets.Tests/HostSessionVariablesTests</c>).
/// </summary>
public sealed record SessionCase(string Name, SessionStep[] Steps)
{
    private static readonly Lazy<SessionCase[]> Loaded = new(() =>
    {
        using var stream = typeof(SessionCase).Assembly.GetManifestResourceStream("SessionCases.json")!;
        return JsonSerializer.Deserialize<Table>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Cases;
    });

    private sealed record Table(string About, SessionCase[] Cases);

    public static IReadOnlyList<SessionCase> All => Loaded.Value;

    public static IEnumerable<object[]> Names() => All.Select(c => new object[] { c.Name });

    public static SessionCase Named(string name) => All.Single(c => c.Name == name);

    /// <summary>Session <paramref name="session"/>'s steps as one script for a shell of its own; <see cref="Mark"/> ends each step's output.</summary>
    public string ProgramFor(string session)
        => "cd \"$(mktemp -d)\" || exit 1; mkdir -p " + session + "/zsub; cd " + session + "; echo " + session + " > zwho; echo " + session + "-sub > zsub/zwho\n"
           + string.Concat(Steps.Where(s => s.In == session).Select(s => s.Run + "\necho " + Mark + "\n"));

    public const string Mark = "=====";
}
