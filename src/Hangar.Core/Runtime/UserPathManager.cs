using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Hangar.Core.Runtime;

public enum ShimsPathState
{
    Missing,

    /// <summary>Saved in the user's PATH, but this process was started before that.</summary>
    NeedsNewTerminal,
    Active
}

/// <summary>
/// Token-level HKCU\Environment PATH manager enforcing Zero PATH Pollution:
/// ONLY %LocalAppData%\Hangar\shims is ever added to user PATH, preserving existing unexpanded tokens
/// and broadcasting WM_SETTINGCHANGE via SendMessageTimeoutW.
/// </summary>
public static class UserPathManager
{
    public const string CanonicalShimsToken = @"%LocalAppData%\Hangar\shims";

    /// <summary>Whether commands in <paramref name="shimsDirectory"/> can be started by name. Reads only.</summary>
    public static ShimsPathState GetShimsPathState(string shimsDirectory)
    {
        if (IsShimsDirectoryInPath(Environment.GetEnvironmentVariable("PATH"), shimsDirectory))
        {
            return ShimsPathState.Active;
        }

        using RegistryKey? envKey = Registry.CurrentUser.OpenSubKey("Environment");
        string? userPath = envKey?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        return IsShimsDirectoryInPath(userPath, shimsDirectory) ? ShimsPathState.NeedsNewTerminal : ShimsPathState.Missing;
    }

    /// <summary>Compares expanded paths, so it also finds <see cref="CanonicalShimsToken"/>.</summary>
    public static bool IsShimsDirectoryInPath(string? rawPath, string shimsDirectory)
    {
        AddPathToken(rawPath ?? string.Empty, shimsDirectory, out bool missing);
        return !missing;
    }

    public static bool EnsureShimsDirectoryInUserPath(string? customShimsPath = null)
    {
        string tokenToEnsure = string.IsNullOrWhiteSpace(customShimsPath)
            ? CanonicalShimsToken
            : customShimsPath.Trim().TrimEnd('\\');

        using RegistryKey? envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: true)
            ?? throw new InvalidOperationException(@"Unable to open HKCU\Environment for writing.");

        // Read unexpanded raw value so existing %USERPROFILE% / %LocalAppData% references are preserved intact.
        string currentRaw = envKey.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string
                            ?? string.Empty;

        string updated = AddPathToken(currentRaw, tokenToEnsure, out bool changed);
        if (!changed)
        {
            return false;
        }

        envKey.SetValue("Path", updated, RegistryValueKind.ExpandString);
        BroadcastEnvironmentChange();
        return true;
    }

    public static bool RemoveShimsDirectoryFromUserPath(string? customShimsPath = null)
    {
        string tokenToRemove = string.IsNullOrWhiteSpace(customShimsPath)
            ? CanonicalShimsToken
            : customShimsPath.Trim().TrimEnd('\\');

        using RegistryKey? envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
        if (envKey is null)
        {
            return false;
        }

        string currentRaw = envKey.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string
                            ?? string.Empty;

        string updated = RemovePathToken(currentRaw, tokenToRemove, out bool changed);
        if (!changed)
        {
            return false;
        }

        envKey.SetValue("Path", updated, RegistryValueKind.ExpandString);
        BroadcastEnvironmentChange();
        return true;
    }

    /// <summary>
    /// Pure token-level PATH insertion helper (also directly unit-testable without modifying user registry).
    /// </summary>
    public static string AddPathToken(string rawPath, string tokenToAdd, out bool changed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenToAdd);
        string normalizedTarget = NormalizeForComparison(tokenToAdd);
        string expandedTarget = NormalizeForComparison(Environment.ExpandEnvironmentVariables(tokenToAdd));

        var tokens = SplitTokens(rawPath);
        foreach (string existing in tokens)
        {
            string normExisting = NormalizeForComparison(existing);
            string expandedExisting = NormalizeForComparison(Environment.ExpandEnvironmentVariables(existing));
            if (string.Equals(normExisting, normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(expandedExisting, expandedTarget, StringComparison.OrdinalIgnoreCase))
            {
                changed = false;
                return rawPath;
            }
        }

        tokens.Add(tokenToAdd.Trim().TrimEnd('\\'));
        changed = true;
        return string.Join(';', tokens);
    }

    public static string RemovePathToken(string rawPath, string tokenToRemove, out bool changed)
    {
        string normalizedTarget = NormalizeForComparison(tokenToRemove);
        string expandedTarget = NormalizeForComparison(Environment.ExpandEnvironmentVariables(tokenToRemove));

        var tokens = SplitTokens(rawPath);
        int originalCount = tokens.Count;
        tokens.RemoveAll(existing =>
        {
            string normExisting = NormalizeForComparison(existing);
            string expandedExisting = NormalizeForComparison(Environment.ExpandEnvironmentVariables(existing));
            return string.Equals(normExisting, normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(expandedExisting, expandedTarget, StringComparison.OrdinalIgnoreCase);
        });

        changed = tokens.Count != originalCount;
        return string.Join(';', tokens);
    }

    public static unsafe void BroadcastEnvironmentChange()
    {
        fixed (char* pEnv = "Environment")
        {
            nuint result = 0;
            PInvoke.SendMessageTimeout(
                HWND.HWND_BROADCAST,
                PInvoke.WM_SETTINGCHANGE,
                new WPARAM(0),
                new LPARAM((nint)pEnv),
                SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG,
                5000,
                &result);
        }
    }

    private static List<string> SplitTokens(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return [];
        }

        return rawPath
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private static string NormalizeForComparison(string token) =>
        token.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
}
