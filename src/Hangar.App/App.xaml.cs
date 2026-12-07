using Hangar.App.Services;
using Hangar.Core.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace Hangar.App;

public partial class App : Application
{
    public static ServiceProvider Services { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
        Services = AppHost.BuildServices();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        await Services.GetRequiredService<HangarDatabase>().InitializeAsync();

        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
    }
}
