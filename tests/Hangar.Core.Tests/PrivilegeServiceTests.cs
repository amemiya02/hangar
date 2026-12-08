using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

public sealed class PrivilegeServiceTests
{
    [Fact]
    public void BuildRelaunchArguments_IncludesRootPageLangAndAutoUpgradeFlag()
    {
        string args = PrivilegeService.BuildRelaunchArguments(
            pageTag: "updates",
            autoUpgradeWinGet: true,
            hangarRoot: @"C:\Users\Alice Smith\AppData\Local\Hangar",
            explicitLanguage: "zh-CN");

        Assert.Equal(
            @"--root ""C:\Users\Alice Smith\AppData\Local\Hangar"" --page updates --lang zh-CN --auto-upgrade-winget",
            args);
    }

    [Fact]
    public void QuoteWindowsArgument_EscapesTrailingBackslashesAndEmbeddedQuotes()
    {
        Assert.Equal(@"C:\Tools\Hangar", PrivilegeService.QuoteWindowsArgument(@"C:\Tools\Hangar"));
        Assert.Equal(@"""C:\My Tools\Hangar\\""", PrivilegeService.QuoteWindowsArgument(@"C:\My Tools\Hangar\"));
        Assert.Equal(@"""say \""hi\""""", PrivilegeService.QuoteWindowsArgument(@"say ""hi"""));
        Assert.Equal("\"\"", PrivilegeService.QuoteWindowsArgument(string.Empty));
    }

    [Fact]
    public void ParseCommandLineOption_AndFlag_AreCaseInsensitiveAndSafe()
    {
        string[] args =
        [
            "Hangar.App.exe",
            "--ROOT", @"E:\Tools\Hangar\data",
            "--Page", "updates",
            "--AUTO-UPGRADE-WINGET"
        ];

        Assert.Equal(@"E:\Tools\Hangar\data", PrivilegeService.ParseCommandLineOption(args, PrivilegeService.RootArgName));
        Assert.Equal("updates", PrivilegeService.ParseCommandLineOption(args, PrivilegeService.PageArgName));
        Assert.Null(PrivilegeService.ParseCommandLineOption(args, PrivilegeService.LangArgName));
        Assert.True(PrivilegeService.HasCommandLineFlag(args, PrivilegeService.AutoUpgradeWinGetFlag));
        Assert.False(PrivilegeService.HasCommandLineFlag(args, "--unknown-flag"));
    }

    [Fact]
    public void IsCurrentProcessElevated_ReturnsDeterministicBooleanWithoutThrowing()
    {
        bool first = PrivilegeService.IsCurrentProcessElevated();
        bool second = PrivilegeService.IsCurrentProcessElevated();
        Assert.Equal(first, second);
    }
}
