using PsBash.Core.Runtime.Compaction;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Compaction;

[Collection(FilterLibraryCacheCollection.Name)]
public sealed class CompactChainRouteTests
{
    private const string Route = "git.stage-commit-push.v1";
    private const string FullCommand = "git add . && git commit -m save && git push";

    [Fact]
    public void Apply_RoutedSuccessfulChain_KeepsCommitAndLink()
    {
        var result = FilterEngine.Apply(
            FullCommand, 0, false,
            [Out("[main abc1234] save\n 1 file changed, 1 insertion(+)\n create mode 100644 x\n"),
                Err("Enumerating objects: 4, done.\nremote: \nremote: https://example.org/pull/new/b\nTo example.org:r.git\n   1..2  main -> main\n")],
            filters: [], routeKey: Route).Text;

        Assert.Equal("[main abc1234] save\n 1 file changed, 1 insertion(+)\nremote: https://example.org/pull/new/b\n"
            + "To example.org:r.git\n   1..2  main -> main\n", result);
    }

    [Fact]
    public void Apply_RoutedFailedChain_KeepsTheReason()
    {
        var result = FilterEngine.Apply(
            FullCommand, 1, false, [Out("[main abc1234] save\n"), Err("! [rejected] main -> main (fetch first)\n")],
            filters: [], routeKey: Route).Text;

        Assert.Equal("[main abc1234] save\n! [rejected] main -> main (fetch first)\n", result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown.route")]
    public void Apply_WithoutEligibleRoute_IsUnchanged(string? routeKey) =>
        Assert.Equal("Enumerating objects: 4\npushed\n",
            FilterEngine.Apply(FullCommand, 0, false, [Out("Enumerating objects: 4\n"), Out("pushed\n")], filters: [], routeKey: routeKey).Text);

    private static OutputFrame Out(string text) => new(StreamTag.Stdout, text);
    private static OutputFrame Err(string text) => new(StreamTag.Stderr, text);
}
