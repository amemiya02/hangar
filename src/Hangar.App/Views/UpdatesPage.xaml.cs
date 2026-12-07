using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hangar.App.Views;

public sealed partial class UpdatesPage : Page
{
    public UpdatesViewModel ViewModel { get; }

    public UpdatesPage()
    {
        ViewModel = App.Services.GetRequiredService<UpdatesViewModel>();
        InitializeComponent();
    }

    private void UpgradeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PackageUpdateInfo item })
        {
            ViewModel.UpgradeSingleCommand.Execute(item);
        }
    }
}
