using System.Collections;
using System.Globalization;
using System.Resources;
using System.Runtime.Loader;
using Hangar.Core.Localization;

namespace Hangar.Core.Tests;

public sealed class HangarLocalizerTests
{
    [Fact]
    public void ResolvesEnglishAndSimplifiedChineseFromResxSatellites()
    {
        var en = CultureInfo.GetCultureInfo("en-US");
        var zhCn = CultureInfo.GetCultureInfo("zh-CN");
        var zhHans = CultureInfo.GetCultureInfo("zh-Hans");
        var zhSg = CultureInfo.GetCultureInfo("zh-SG");

        Assert.Equal("Catalog", HangarLocalizer.GetForCulture("Nav.Catalog", en));
        Assert.Equal("软件目录", HangarLocalizer.GetForCulture("Nav.Catalog", zhCn));
        Assert.Equal("软件目录", HangarLocalizer.GetForCulture("Nav.Catalog", zhHans));
        Assert.Equal("软件目录", HangarLocalizer.GetForCulture("Nav.Catalog", zhSg));

        Assert.Equal("Rejected", HangarLocalizer.GetForCulture("AssetScore.Rejected", en));
        Assert.Equal("已排除", HangarLocalizer.GetForCulture("AssetScore.Rejected", zhCn));
    }

    [Fact]
    public void SetLanguageSwitchesActiveCultureAndRaisesEvent()
    {
        string previous = HangarLocalizer.CurrentLanguagePreference;
        int raised = 0;
        void OnChanged() => raised++;
        HangarLocalizer.LanguageChanged += OnChanged;

        try
        {
            HangarLocalizer.SetLanguage("en-US");
            Assert.False(HangarLocalizer.IsChinese);
            Assert.Equal("Installed Software", HangarLocalizer.Get("Installed.Title"));

            raised = 0;
            bool changed = HangarLocalizer.SetLanguage("zh-CN");
            Assert.True(changed);
            Assert.Equal(1, raised);
            Assert.True(HangarLocalizer.IsChinese);
            Assert.Equal("已安装软件", HangarLocalizer.Get("Installed.Title"));

            // Auto mode respects system culture override
            HangarLocalizer.SetLanguage("auto", CultureInfo.GetCultureInfo("zh-CN"));
            Assert.True(HangarLocalizer.IsChinese);

            HangarLocalizer.SetLanguage("auto", CultureInfo.GetCultureInfo("en-US"));
            Assert.False(HangarLocalizer.IsChinese);
        }
        finally
        {
            HangarLocalizer.LanguageChanged -= OnChanged;
            HangarLocalizer.SetLanguage(previous);
        }
    }

    /// <summary>The culture is captured once per process, so each case loads a fresh copy of Hangar.Core.</summary>
    [Theory]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("en-US", "en-US")]
    [InlineData("de-DE", "en-US")]
    public void AutomaticLanguageFollowsTheDisplayLanguageOfTheUser(string displayLanguage, string expected)
    {
        var context = new AssemblyLoadContext(displayLanguage, isCollectible: true);
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo? previousDefault = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            Type localizer = context.LoadFromAssemblyPath(typeof(HangarLocalizer).Assembly.Location).GetType(typeof(HangarLocalizer).FullName!, throwOnError: true)!;
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(displayLanguage);
            var setLanguage = localizer.GetMethod(nameof(HangarLocalizer.SetLanguage))!;
            var effective = localizer.GetProperty(nameof(HangarLocalizer.EffectiveCulture))!;

            setLanguage.Invoke(null, ["auto", null]);
            Assert.Equal(expected, ((CultureInfo)effective.GetValue(null)!).Name);

            // Switching away and back must not lose the original culture.
            setLanguage.Invoke(null, ["zh-CN", null]);
            setLanguage.Invoke(null, ["en-US", null]);
            setLanguage.Invoke(null, ["auto", null]);
            Assert.Equal(expected, ((CultureInfo)effective.GetValue(null)!).Name);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            CultureInfo.DefaultThreadCurrentUICulture = previousDefault;
            context.Unload();
        }
    }

    [Theory]
    [InlineData("auto", "auto")]
    [InlineData("system", "auto")]
    [InlineData("en", "en-US")]
    [InlineData("en-US", "en-US")]
    [InlineData("zh", "zh-CN")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-Hans", "zh-CN")]
    [InlineData("fr-FR", null)]
    public void NormalizesSupportedLanguagePreferences(string input, string? expected)
    {
        Assert.Equal(expected, HangarLocalizer.TryNormalizeLanguagePreference(input));
    }

    [Fact]
    public void EveryEnglishResourceKeyHasANonEmptyChineseTranslation()
    {
        var rm = new ResourceManager("Hangar.Core.Localization.Strings", typeof(HangarLocalizer).Assembly);
        var enSet = rm.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);
        var zhSet = rm.GetResourceSet(CultureInfo.GetCultureInfo("zh"), createIfNotExists: true, tryParents: false);

        Assert.NotNull(enSet);
        Assert.NotNull(zhSet);

        var missing = new List<string>();
        foreach (DictionaryEntry entry in enSet!)
        {
            string key = (string)entry.Key;
            string? zhValue = zhSet!.GetString(key);
            if (string.IsNullOrWhiteSpace(zhValue))
            {
                missing.Add(key);
            }
        }

        Assert.Empty(missing);
    }
}
