using Hangar.App.ViewModels;
using Hangar.Core.Localization;
using Hangar.Core.Runtime;

namespace Hangar.App.Services;

/// <summary>The commands outside the pages that end the app. They wait for no operation, but never cut one off.</summary>
/// <param name="restart">Starts Hangar as administrator and, if that worked, ends this process.</param>
internal sealed class ExitCommands(PackageOperations operations, Func<ElevationLaunchResult> restart, Action exit)
{
    /// <param name="tell">Shows a title and a message where the user gave the command.</param>
    public Task ExitAsync(Func<string, string, Task> tell)
    {
        if (!operations.TryBegin())
        {
            return tell(HangarLocalizer.Get("Tray.Exit"), HangarLocalizer.Get("Common.OperationRunning"));
        }

        exit();
        return Task.CompletedTask;
    }

    /// <param name="tell">Shows a title and a message where the user gave the command.</param>
    public async Task RestartAsAdministratorAsync(Func<string, string, Task> tell)
    {
        string title = HangarLocalizer.Get("Privilege.RestartAsAdmin");
        if (!operations.TryBegin())
        {
            await tell(title, HangarLocalizer.Get("Common.OperationRunning"));
            return;
        }

        var result = restart();
        if (result.Outcome == ElevationLaunchOutcome.Launched)
        {
            // Nothing may start before this process has ended.
            return;
        }

        operations.End();
        if (result.Outcome == ElevationLaunchOutcome.Failed)
        {
            await tell(title, ElevationText.ForFailure(result)!);
        }
    }
}
