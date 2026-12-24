namespace PsBash.Testing;

/// <summary>
/// The condition for a test that could harm the machine it runs on if the code under test is wrong: only a machine GitHub
/// hosts, which is thrown away afterwards. Each test project has its own gate that skips on it (this assembly takes no xunit
/// reference), and a <see cref="FirstCallGuard"/> test for the gate.
/// </summary>
public static class GitHubMachine
{
    public const string Category = "ChangesFiles";

    public const string OnlyThere = "only on GitHub's own machines (GITHUB_ACTIONS=true and RUNNER_ENVIRONMENT=github-hosted)";

    public static bool IsThis
        => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
        && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";
}
