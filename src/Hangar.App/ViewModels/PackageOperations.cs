using CommunityToolkit.Mvvm.ComponentModel;
using Hangar.Core.Domain;

namespace Hangar.App.ViewModels;

/// <param name="InstalledVersion">The version that is active now; null when the package was removed.</param>
public sealed record PackageChange(PackageProviderKind Provider, string PackageId, string? InstalledVersion);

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

    /// <summary>Raised within an operation; null when the change is not about one known package version.</summary>
    public event Action<PackageChange?>? PackagesChanged;

    public void ReportChange(PackageChange? change) => PackagesChanged?.Invoke(change);
}
