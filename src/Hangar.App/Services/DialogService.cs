using Hangar.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hangar.App.Services;

public enum BatchElevationChoice
{
    RestartAsAdmin,
    ContinueStandard,
    Cancel
}

public sealed class DialogService
{
    public XamlRoot? XamlRoot { get; set; }

    public async Task<bool> ConfirmMotwRemovalAsync(string packageName, string? sourceDescription = null)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        string fromSuffix = string.IsNullOrWhiteSpace(sourceDescription)
            ? string.Empty
            : HangarLocalizer.Format("Dialog.MotwFromSuffix", sourceDescription);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = HangarLocalizer.Get("Dialog.MotwTitle"),
            Content = HangarLocalizer.Format("Dialog.MotwContent", packageName, fromSuffix),
            PrimaryButtonText = HangarLocalizer.Get("Dialog.MotwPrimary"),
            CloseButtonText = HangarLocalizer.Get("Dialog.Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public async Task<bool> ConfirmCloseLockingProcessesAsync(string appName, IReadOnlyList<string> processes)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = HangarLocalizer.Format("Dialog.LockTitle", appName),
            Content = HangarLocalizer.Format("Dialog.LockContent", string.Join("\n• ", processes)),
            PrimaryButtonText = HangarLocalizer.Get("Dialog.LockPrimary"),
            CloseButtonText = HangarLocalizer.Get("Dialog.LockClose"),
            DefaultButton = ContentDialogButton.Close
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public async Task<BatchElevationChoice> ConfirmElevateForWinGetUpdatesAsync(int winGetUpdateCount)
    {
        if (XamlRoot is null)
        {
            return BatchElevationChoice.ContinueStandard;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = HangarLocalizer.Get("Privilege.DialogElevateTitle"),
            Content = HangarLocalizer.Format("Privilege.DialogElevateContent", winGetUpdateCount),
            PrimaryButtonText = HangarLocalizer.Get("Privilege.DialogElevatePrimary"),
            SecondaryButtonText = HangarLocalizer.Get("Privilege.DialogElevateSecondary"),
            CloseButtonText = HangarLocalizer.Get("Dialog.Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        return await dialog.ShowAsync() switch
        {
            ContentDialogResult.Primary => BatchElevationChoice.RestartAsAdmin,
            ContentDialogResult.Secondary => BatchElevationChoice.ContinueStandard,
            _ => BatchElevationChoice.Cancel
        };
    }

    public async Task<bool> ConfirmInteractiveWinGetRetryAsync(string packageName, string errorDetails)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = HangarLocalizer.Get("Dialog.WinGetInteractiveRetryTitle"),
            Content = HangarLocalizer.Format("Dialog.WinGetInteractiveRetryContent", packageName, errorDetails),
            PrimaryButtonText = HangarLocalizer.Get("Dialog.WinGetInteractiveRetryPrimary"),
            CloseButtonText = HangarLocalizer.Get("Dialog.Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = message,
            CloseButtonText = HangarLocalizer.Get("Dialog.Ok")
        };

        await dialog.ShowAsync();
    }
}
