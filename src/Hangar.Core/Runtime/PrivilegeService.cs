using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace Hangar.Core.Runtime;

public enum ElevationLaunchOutcome
{
    AlreadyElevated,
    Launched,
    CancelledByUser,
    Failed
}

public sealed record ElevationLaunchResult(
    ElevationLaunchOutcome Outcome,
    string? ErrorMessage = null);

/// <summary>
/// Inspects current Windows UAC token elevation (via Win32 OpenProcessToken + GetTokenInformation)
/// and performs sanctioned on-demand UAC relaunch via ShellExecute ("runas") while preserving
/// user root directory (--root), active page (--page), language (--lang), and optional batch-update resume.
/// </summary>
public static class PrivilegeService
{
    private const int ErrorCancelled = 1223;
    private static readonly Lazy<bool> CachedIsElevated = new(QueryCurrentProcessElevation);

    public const string PageArgName = "--page";
    public const string RootArgName = "--root";
    public const string LangArgName = "--lang";
    public const string AutoUpgradeWinGetFlag = "--auto-upgrade-winget";

    /// <summary>
    /// Returns true if the current process token is UAC-elevated (Administrator / High Integrity).
    /// Cached because a Windows process token's elevation state cannot change after creation.
    /// </summary>
    public static bool IsCurrentProcessElevated() => CachedIsElevated.Value;

    private static unsafe bool QueryCurrentProcessElevation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        HANDLE process = PInvoke.GetCurrentProcess();
        HANDLE tokenHandle = default;
        if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_QUERY, &tokenHandle))
        {
            return false;
        }

        try
        {
            TOKEN_ELEVATION elevation = default;
            uint returnedLength = 0;
            bool ok = PInvoke.GetTokenInformation(
                tokenHandle,
                TOKEN_INFORMATION_CLASS.TokenElevation,
                &elevation,
                (uint)sizeof(TOKEN_ELEVATION),
                &returnedLength);

            return ok && elevation.TokenIsElevated != 0;
        }
        finally
        {
            _ = PInvoke.CloseHandle(tokenHandle);
        }
    }

    public static string? ParseCommandLineOption(IReadOnlyList<string> args, string optionName)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(optionName);

        for (int i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], optionName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    public static bool HasCommandLineFlag(IReadOnlyList<string> args, string flagName)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(flagName);

        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], flagName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds properly escaped Windows command-line arguments for relaunching Hangar elevated
    /// while preserving the initiating user's Hangar data root, active page, and optional language/resume intent.
    /// </summary>
    public static string BuildRelaunchArguments(
        string? pageTag = null,
        bool autoUpgradeWinGet = false,
        string? hangarRoot = null,
        string? explicitLanguage = null)
    {
        var parts = new List<string>(8);

        if (!string.IsNullOrWhiteSpace(hangarRoot))
        {
            parts.Add(RootArgName);
            parts.Add(QuoteWindowsArgument(hangarRoot.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(pageTag))
        {
            parts.Add(PageArgName);
            parts.Add(QuoteWindowsArgument(pageTag.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(explicitLanguage))
        {
            parts.Add(LangArgName);
            parts.Add(QuoteWindowsArgument(explicitLanguage.Trim()));
        }

        if (autoUpgradeWinGet)
        {
            parts.Add(AutoUpgradeWinGetFlag);
        }

        return string.Join(' ', parts);
    }

    /// <summary>
    /// Escapes a single argument according to Windows CommandLineToArgvW / CRT parsing rules.
    /// </summary>
    public static string QuoteWindowsArgument(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (value.Length > 0 && value.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');

        int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// Launches an elevated copy of the specified executable using the standard Windows UAC ("runas") verb.
    /// Returns <see cref="ElevationLaunchOutcome.CancelledByUser"/> when the user declines the UAC prompt.
    /// </summary>
    public static ElevationLaunchResult TryRelaunchElevated(
        string executablePath,
        string arguments,
        string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        if (IsCurrentProcessElevated())
        {
            return new ElevationLaunchResult(ElevationLaunchOutcome.AlreadyElevated);
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = arguments ?? string.Empty,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                    ? Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory
                    : workingDirectory,
                UseShellExecute = true,
                Verb = "runas"
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return new ElevationLaunchResult(ElevationLaunchOutcome.Failed, "Process.Start returned null.");
            }

            return new ElevationLaunchResult(ElevationLaunchOutcome.Launched);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ElevationLaunchResult(ElevationLaunchOutcome.CancelledByUser);
        }
        catch (Exception ex)
        {
            return new ElevationLaunchResult(ElevationLaunchOutcome.Failed, ex.Message);
        }
    }
}
