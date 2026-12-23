using PsBash.Cmdlets;
using PsBash.Core.Platform;
using PsBash.Testing;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Which home folders rm never removes: the one <c>~</c> names now, and the account's own, whatever HOME says. Asked in
/// words only; no command runs here. Runs alone: HOME and the account's home folder are the process's.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public class RmProtectedHomesTests : IDisposable
{
    private readonly ProcessEnv _env = ProcessEnv.Set();
    private static readonly string Here = OperatingSystem.IsWindows() ? @"C:\psb-homes\" : "/psb-homes/";

    public void Dispose()
    {
        AccountNames.HomeFolderForTests = null;
        _env.Dispose();
    }

    private static string? Said(string folder, string? shellHome)
        => RmRootPolicyResolver.Refusal("x", Path.GetFullPath(folder), RmRootPolicyResolver.ProtectedHomes(shellHome), true,
            RmRootPolicy.None, OperatingSystem.IsWindows());

    [Fact]
    public void TheAccountsHome_IsProtected_WhateverHomeSays()
    {
        AccountNames.HomeFolderForTests = () => Here + "account";
        _env.Change("HOME", Here + "other");
        Assert.NotNull(Said(Here + "account", Here + "other"));
    }

    [Fact]
    public void TheHomeATildeNames_IsProtected_HoweverItIsSpelled()
    {
        AccountNames.HomeFolderForTests = () => Here + "account";
        _env.Change("HOME", Here + "account");
        var home = Here + "shell";
        foreach (var spelling in new[] { home, home + "/", Here + "a/../shell", home.Replace('\\', '/') })
            Assert.NotNull(Said(home, spelling));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("other")]   // no whole path: it names another folder in every folder
    public void WithoutAHome_NothingElseIsProtected(string? shellHome)
    {
        AccountNames.HomeFolderForTests = () => null;
        Assert.Null(Said(Here + "other", shellHome));
        Assert.Null(Said("other", shellHome));
    }
}
