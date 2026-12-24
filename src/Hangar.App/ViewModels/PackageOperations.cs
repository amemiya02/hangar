using CommunityToolkit.Mvvm.ComponentModel;

namespace Hangar.App.ViewModels;

/// <summary>Lets one operation that changes packages run at a time, whichever page started it. UI thread only.</summary>
public sealed partial class PackageOperations : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsRunning { get; private set; }

    public bool IsIdle => !IsRunning;

    public bool TryBegin()
    {
        if (IsRunning)
        {
            return false;
        }

        IsRunning = true;
        return true;
    }

    public void End() => IsRunning = false;
}
