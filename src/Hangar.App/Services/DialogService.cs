using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hangar.App.Services;

public sealed class DialogService
{
    public XamlRoot? XamlRoot { get; set; }

    public async Task<bool> ConfirmMotwRemovalAsync(string packageName, string? sourceDescription = null)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Confirm Supply-Chain & MOTW Unblock",
            Content = $"Install '{packageName}'{(string.IsNullOrWhiteSpace(sourceDescription) ? "" : $" from {sourceDescription}")}?\n\n" +
                      "Hangar will verify SHA-256 checksums before extraction and inspect Authenticode signatures. " +
                      "Mark of the Web (Zone.Identifier ADS) will ONLY be cleared after verification succeeds.",
            PrimaryButtonText = "Verify & Install",
            CloseButtonText = "Cancel",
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
            Title = $"Running Processes Locking '{appName}'",
            Content = "Windows Restart Manager detected open file locks in current:\\n\n• " +
                      string.Join("\n• ", processes) +
                      "\n\nClose these processes now to complete the atomic junction swap, or defer the swap until they exit?",
            PrimaryButtonText = "Close & Swap Now",
            CloseButtonText = "Defer Swap",
            DefaultButton = ContentDialogButton.Close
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
            CloseButtonText = "OK"
        };

        await dialog.ShowAsync();
    }
}
