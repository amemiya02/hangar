using Hangar.App.Services;
using Hangar.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace Hangar.App.Views;

public sealed partial class PortablePage : Page
{
    public PortableViewModel ViewModel { get; }
    public LocalizationProvider Loc { get; } = LocalizationProvider.Instance;

    public PortablePage()
    {
        ViewModel = App.Services.GetRequiredService<PortableViewModel>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ViewModel.LoadPortableAppsCommand.Execute(null);
            if (Environment.GetCommandLineArgs().Contains("--auto-inspect", StringComparer.OrdinalIgnoreCase))
            {
                ViewModel.InspectReleaseCommand.Execute(null);
            }
        };
    }
}
