using Hangar.App.Services;
using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hangar.App.Views;

public sealed partial class CatalogPage : Page
{
    public CatalogViewModel ViewModel { get; }
    public LocalizationProvider Loc { get; } = LocalizationProvider.Instance;

    public CatalogPage()
    {
        ViewModel = App.Services.GetRequiredService<CatalogViewModel>();
        InitializeComponent();
    }

    private void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PackageSearchResult item })
        {
            ViewModel.InstallPackageCommand.Execute(item);
        }
    }
}
