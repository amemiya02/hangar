using System.Globalization;
using System.Resources;

namespace Hangar.Core.Localization;

/// <summary>
/// Centralized i18n resource manager supporting automatic OS locale detection,
/// runtime switching between English (en-US) and Simplified Chinese (zh-CN),
/// and persistence via SQLite provider_settings (app / language).
/// </summary>
public static class HangarLocalizer
{
    public const string SettingsProviderKey = "app";
    public const string SettingsLanguageKey = "language";

    public const string AutoLanguage = "auto";
    public const string EnglishLanguage = "en-US";
    public const string ChineseSimplifiedLanguage = "zh-CN";

    private static readonly ResourceManager ResourceManager =
        new("Hangar.Core.Localization.Strings", typeof(HangarLocalizer).Assembly);

    private static readonly object SyncLock = new();

    // The user's display language, read before SetLanguage replaces it. InstalledUICulture is the language of the Windows setup.
    private static readonly CultureInfo InitialSystemCulture = CultureInfo.CurrentUICulture;

    private static string _languagePreference = AutoLanguage;
    private static CultureInfo _effectiveCulture = ResolveCulture(AutoLanguage, InitialSystemCulture);

    public static event Action? LanguageChanged;

    public static string CurrentLanguagePreference
    {
        get { lock (SyncLock) { return _languagePreference; } }
    }

    public static CultureInfo EffectiveCulture
    {
        get { lock (SyncLock) { return _effectiveCulture; } }
    }

    public static bool IsChinese =>
        EffectiveCulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes a user/CLI/config language code into one of "auto", "en-US", or "zh-CN".
    /// Returns null if the input is not a recognized value.
    /// </summary>
    public static string? TryNormalizeLanguagePreference(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return AutoLanguage;
        }

        string trimmed = raw.Trim();
        if (trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("system", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return AutoLanguage;
        }

        if (trimmed.Equals("en", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("en-US", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("en-GB", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("english", StringComparison.OrdinalIgnoreCase))
        {
            return EnglishLanguage;
        }

        if (trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("zh-SG", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("chinese", StringComparison.OrdinalIgnoreCase))
        {
            return ChineseSimplifiedLanguage;
        }

        return null;
    }

    /// <summary>
    /// Applies a language preference ("auto", "en-US", or "zh-CN"), updates thread UI cultures,
    /// and notifies subscribers so UI surfaces refresh immediately.
    /// </summary>
    public static bool SetLanguage(string? languagePreference, CultureInfo? systemCultureOverride = null)
    {
        string normalized = TryNormalizeLanguagePreference(languagePreference) ?? AutoLanguage;
        CultureInfo resolved = ResolveCulture(normalized, systemCultureOverride ?? InitialSystemCulture);

        bool changed;
        lock (SyncLock)
        {
            changed = !string.Equals(_languagePreference, normalized, StringComparison.OrdinalIgnoreCase) ||
                      !string.Equals(_effectiveCulture.Name, resolved.Name, StringComparison.OrdinalIgnoreCase);
            _languagePreference = normalized;
            _effectiveCulture = resolved;
        }

        CultureInfo.CurrentUICulture = resolved;
        CultureInfo.DefaultThreadCurrentUICulture = resolved;

        if (changed)
        {
            LanguageChanged?.Invoke();
        }

        return changed;
    }

    /// <summary>
    /// Resolves effective language following priority: explicit override -> HANGAR_LANG env -> persisted DB setting -> system culture.
    /// </summary>
    public static void InitializeFromEnvironmentAndSetting(
        string? explicitOverride = null,
        string? persistedSetting = null,
        CultureInfo? systemCultureOverride = null)
    {
        string? chosen = !string.IsNullOrWhiteSpace(explicitOverride)
            ? explicitOverride
            : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HANGAR_LANG"))
                ? Environment.GetEnvironmentVariable("HANGAR_LANG")
                : persistedSetting;

        SetLanguage(chosen, systemCultureOverride);
    }

    public static string Get(string key)
    {
        return GetForCulture(key, EffectiveCulture);
    }

    public static string GetForCulture(string key, CultureInfo culture)
    {
        return ResourceManager.GetString(key, culture)
               ?? ResourceManager.GetString(key, CultureInfo.InvariantCulture)
               ?? key;
    }

    public static string Format(string key, params object?[] args)
    {
        CultureInfo culture = EffectiveCulture;
        string template = GetForCulture(key, culture);
        return string.Format(culture, template, args);
    }

    private static CultureInfo ResolveCulture(string normalizedPreference, CultureInfo systemCulture)
    {
        if (string.Equals(normalizedPreference, ChineseSimplifiedLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return CultureInfo.GetCultureInfo(ChineseSimplifiedLanguage);
        }

        if (string.Equals(normalizedPreference, EnglishLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return CultureInfo.GetCultureInfo(EnglishLanguage);
        }

        // Auto: follow OS UI culture (any Chinese locale maps to zh-CN; others map to en-US)
        if (systemCulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase))
        {
            return CultureInfo.GetCultureInfo(ChineseSimplifiedLanguage);
        }

        return CultureInfo.GetCultureInfo(EnglishLanguage);
    }
}
