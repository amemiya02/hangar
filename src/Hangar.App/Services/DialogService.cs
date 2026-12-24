using Hangar.App.ViewModels;
using Hangar.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hangar.App.Services;

public sealed class DialogService : IDialogService, IDisposable
{
    // WinUI throws when a second dialog opens while one is shown.
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public XamlRoot? XamlRoot { get; set; }

    public void Dispose() => _oneAtATime.Dispose();

    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await _oneAtATime.WaitAsync();
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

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

        return await ShowAsync(dialog) == ContentDialogResult.Primary;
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

        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    public async Task<bool> ConfirmUninstallAsync(string packageName, string consequence)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = HangarLocalizer.Format("Dialog.UninstallTitle", packageName),
            Content = consequence,
            PrimaryButtonText = HangarLocalizer.Get("Common.Uninstall"),
            CloseButtonText = HangarLocalizer.Get("Dialog.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    public async Task<bool> ConfirmApplyPlanAsync(string changes, int removalCount)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = HangarLocalizer.Get("Dialog.ApplyTitle"),
            Content = changes,
            PrimaryButtonText = removalCount > 0
                ? HangarLocalizer.Format("Dialog.ApplyPrimaryRemove", removalCount)
                : HangarLocalizer.Get("Dialog.ApplyPrimary"),
            CloseButtonText = HangarLocalizer.Get("Dialog.Cancel"),
            DefaultButton = removalCount > 0 ? ContentDialogButton.Close : ContentDialogButton.Primary
        };

        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    public async Task<bool> ConfirmOverwriteAsync(string path, string consequence)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = HangarLocalizer.Format("Dialog.OverwriteTitle", path),
            Content = consequence,
            PrimaryButtonText = HangarLocalizer.Get("Dialog.OverwritePrimary"),
            CloseButtonText = HangarLocalizer.Get("Dialog.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        return await ShowAsync(dialog) == ContentDialogResult.Primary;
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

        return await ShowAsync(dialog) switch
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

        return await ShowAsync(dialog) == ContentDialogResult.Primary;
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

        await ShowAsync(dialog);
    }
}
