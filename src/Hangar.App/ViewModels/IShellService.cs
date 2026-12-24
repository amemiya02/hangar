using Hangar.Core.Runtime;

namespace Hangar.App.ViewModels;

/// <summary>What view models need from the running app and the user's Windows session.</summary>
public interface IShellService
{
    bool IsElevated { get; }

    /// <summary>Null when there is no main window to restart from.</summary>
    ElevationLaunchResult? RestartAsAdministrator(string pageTag, bool autoUpgradeWinGet);

    void RestartForSelfUpdate();

    /// <summary>Returns false when the user PATH already had the entry.</summary>
    bool EnsureShimsInUserPath();
}
