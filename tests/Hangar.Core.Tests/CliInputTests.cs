using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

public sealed class CliInputTests
{
    [Theory]
    [InlineData("rg=rg.exe", "rg", "rg.exe", ShimSubsystem.Cli)]
    [InlineData(" rg = bin\\rg.exe ", "rg", "bin\\rg.exe", ShimSubsystem.Cli)]
    [InlineData("app=app.exe:GUI", "app", "app.exe", ShimSubsystem.Gui)]
    [InlineData("app=app.exe:cli", "app", "app.exe", ShimSubsystem.Cli)]
    public void ValidShimSpecIsParsed(string spec, string name, string target, ShimSubsystem subsystem)
    {
        Assert.True(PortableSpecParser.TryParseShim(spec, out var shim));
        Assert.Equal(new ShimDefinition(name, target, null, subsystem), shim);
    }

    [Theory]
    [InlineData("foo")]
    [InlineData("=foo.exe")]
    [InlineData("foo=")]
    [InlineData("foo=:gui")]
    [InlineData("a\\b=foo.exe")]
    [InlineData("")]
    public void InvalidShimSpecIsRejected(string spec) => Assert.False(PortableSpecParser.TryParseShim(spec, out _));

    [Theory]
    [InlineData(null, AssetMatchMode.Regex, AssetMatchMode.Heuristic)]
    [InlineData(" ", AssetMatchMode.Glob, AssetMatchMode.Heuristic)]
    [InlineData("x64", AssetMatchMode.Heuristic, AssetMatchMode.Regex)]
    [InlineData("*x64*", AssetMatchMode.Glob, AssetMatchMode.Glob)]
    public void RuleWithoutAModeIsARegularExpression(string? rule, AssetMatchMode requested, AssetMatchMode expected) =>
        Assert.Equal(expected, PortableSpecParser.ResolveMatchMode(rule, requested));

    [Fact]
    public void ShimsFolderIsFoundOnPathInEveryForm()
    {
        string expanded = Environment.ExpandEnvironmentVariables(UserPathManager.CanonicalShimsToken);

        Assert.True(UserPathManager.IsShimsDirectoryInPath($@"C:\Windows;{UserPathManager.CanonicalShimsToken}", expanded));
        Assert.True(UserPathManager.IsShimsDirectoryInPath($@"C:\Windows;{expanded.ToUpperInvariant()}\", expanded));
        Assert.False(UserPathManager.IsShimsDirectoryInPath($@"C:\Windows;{expanded}2", expanded));
        Assert.False(UserPathManager.IsShimsDirectoryInPath(null, expanded));
        Assert.False(UserPathManager.IsShimsDirectoryInPath(UserPathManager.CanonicalShimsToken, @"D:\Portable\shims"));
    }
}
