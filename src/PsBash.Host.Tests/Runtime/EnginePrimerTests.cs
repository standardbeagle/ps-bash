using PsBash.Host.Runtime;
using Xunit;

namespace PsBash.Host.Tests.Runtime;

/// <summary>
/// The cold-start primer must really run a script (else it warms nothing) and must not fail.
/// Oracle note (Directive 1): host-internal, no bash equivalent; hand-written asserts.
/// </summary>
[Collection("SdkHost")]
public class EnginePrimerTests
{
    [Fact]
    public void Prime_RunsItsScriptCleanly()
    {
        Assert.True(EnginePrimer.Prime());
    }
}
