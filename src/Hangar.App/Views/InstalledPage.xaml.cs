using Hangar.App.Services;
using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hangar.App.Views;

public sealed partial class InstalledPage : Page
{
    public InstalledViewModel ViewModel { get; }
    public LocalizationProvider Loc { get; } = LocalizationProvider.Instance;

    public InstalledPage()
    {
        ViewModel = App.Services.GetRequiredService<InstalledViewModel>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (ViewModel.FilteredPackages.Count == 0)
            {
                ViewModel.RefreshCommand.Execute(null);
            }
        };
    }

    private void UninstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InstalledPackageRecord pkg } && ViewModel.UninstallCommand.CanExecute(pkg))
        {
            ViewModel.UninstallCommand.Execute(pkg);
        }
    }

    private void RollbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PackageVersionRecord version } && ViewModel.RollbackVersionCommand.CanExecute(version))
        {
            ViewModel.RollbackVersionCommand.Execute(version);
        }
    }
}
