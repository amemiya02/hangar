using Hangar.App.Services;
using Hangar.App.ViewModels;
using Hangar.Core.Localization;
using Hangar.Core.Runtime;

namespace Hangar.App.Tests;

/// <summary>Restart as administrator and exit, as the title bar and the tray offer them.</summary>
public sealed class ExitCommandsTests
{
    private readonly PackageOperations _operations = new();
    private readonly List<string> _told = [];
    private ElevationLaunchResult _launch = new(ElevationLaunchOutcome.Launched);
    private int _restarts;
    private int _exits;

    public ExitCommandsTests() => HangarLocalizer.SetLanguage(HangarLocalizer.EnglishLanguage);

    private ExitCommands Commands => new(
        _operations,
        () =>
        {
            _restarts++;
            return _launch;
        },
        () => _exits++);

    private Task Tell(string title, string message)
    {
        _told.Add($"{title}: {message}");
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ARunningOperationIsNotCutOff()
    {
        Assert.True(_operations.TryBegin());

        await Commands.ExitAsync(Tell);
        await Commands.RestartAsAdministratorAsync(Tell);

        Assert.Equal(0, _exits);
        Assert.Equal(0, _restarts);
        string reason = HangarLocalizer.Get("Common.OperationRunning");
        Assert.Equal([$"Exit Hangar: {reason}", $"Restart as Admin: {reason}"], _told);
        Assert.True(_operations.IsRunning);
    }

    [Fact]
    public async Task NoOperationStartsOnceTheAppIsEnding()
    {
        await Commands.ExitAsync(Tell);
        Assert.Equal(1, _exits);
        Assert.False(_operations.TryBegin());
        _operations.End();

        await Commands.RestartAsAdministratorAsync(Tell);
        Assert.Equal(1, _restarts);
        Assert.False(_operations.TryBegin());
        Assert.Empty(_told);
    }

    [Fact]
    public async Task ARestartThatDidNotHappenLetsWorkGoOn()
    {
        _launch = new(ElevationLaunchOutcome.CancelledByUser);
        await Commands.RestartAsAdministratorAsync(Tell);
        Assert.Empty(_told);

        _launch = new(ElevationLaunchOutcome.Failed, "blocked by policy");
        await Commands.RestartAsAdministratorAsync(Tell);
        Assert.Contains("blocked by policy", Assert.Single(_told), StringComparison.Ordinal);
        Assert.True(_operations.IsIdle);
    }
}
