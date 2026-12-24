using Hangar.Core.Localization;
using Hangar.Core.Runtime;

namespace Hangar.App.ViewModels;

internal static class ElevationText
{
    /// <summary>What to tell the user when Hangar was not restarted as administrator; null when it was.</summary>
    public static string? ForFailure(ElevationLaunchResult? result) => result?.Outcome switch
    {
        ElevationLaunchOutcome.CancelledByUser => HangarLocalizer.Get("Privilege.Cancelled"),
        ElevationLaunchOutcome.Failed => HangarLocalizer.Format("Privilege.Failed", result.ErrorMessage ?? "Unknown error"),
        _ => null
    };
}
