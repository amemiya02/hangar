using Hangar.Core.Domain;

namespace Hangar.App.ViewModels;

/// <param name="CanActivate">The version is kept on disk next to the active one.</param>
public sealed record VersionHistoryItem(PackageVersionRecord Record, bool CanActivate)
{
    /// <summary>A screen reader reads this for the row.</summary>
    public override string ToString() => Record.Version;
}
