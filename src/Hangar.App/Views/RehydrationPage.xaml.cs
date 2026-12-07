using Hangar.App.Services;
using Hangar.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace Hangar.App.Views;

public sealed partial class RehydrationPage : Page
{
    public RehydrationViewModel ViewModel { get; }
    public LocalizationProvider Loc { get; } = LocalizationProvider.Instance;

    public RehydrationPage()
    {
        ViewModel = App.Services.GetRequiredService<RehydrationViewModel>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            var args = Environment.GetCommandLineArgs();
            if (args.Contains("--auto-diff", StringComparer.OrdinalIgnoreCase))
            {
                ViewModel.ComputeDiffCommand.Execute(null);
            }
            else if (args.Contains("--auto-export", StringComparer.OrdinalIgnoreCase))
            {
                ViewModel.ExportCurrentMachineCommand.Execute(null);
            }
        };
    }
}
