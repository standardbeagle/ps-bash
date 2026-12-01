using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// xUnit collection for a test class that CAPS and fills the process-wide thread pool
/// (<see cref="JobTurnTests.SilentEarlierJobsGrace_HoldsWithEveryPoolThreadBusy"/>). <c>DisableParallelization = true</c>:
/// xUnit runs it alone, after every parallel collection, so no other class runs while the pool is capped. The reason is
/// the shared process state, not timing: no member measures elapsed time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ThreadPoolSaturationCollection
{
    public const string Name = "thread-pool-saturation";
}
