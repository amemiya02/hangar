using Hangar.App.Services;
using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Hangar.App.Views;

public sealed partial class CatalogPage : Page
{
    public CatalogViewModel ViewModel { get; }
    public LocalizationProvider Loc { get; } = LocalizationProvider.Instance;

    public CatalogPage()
    {
        ViewModel = App.Services.GetRequiredService<CatalogViewModel>();
        InitializeComponent();
        Loaded += (_, _) => ViewModel.OnShown();
        Unloaded += (_, _) => ViewModel.OnHidden();
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.SearchCommand.CanExecute(null))
        {
            ViewModel.SearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PackageSearchResult item } && ViewModel.InstallPackageCommand.CanExecute(item))
        {
            ViewModel.InstallPackageCommand.Execute(item);
        }
    }
}
