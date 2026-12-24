using CommunityToolkit.Mvvm.ComponentModel;
using Hangar.Core.Domain;

namespace Hangar.App.ViewModels;

/// <summary>A row of the Updates page: the update and what came of the last attempt.</summary>
public sealed partial class UpdateItem(PackageUpdateInfo info) : ObservableObject
{
    public PackageUpdateInfo Info { get; } = info;

    /// <summary>Why the update is still in the list after an attempt.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    public partial string Note { get; set; } = string.Empty;

    public bool HasNote => Note.Length > 0;

    public bool HasFailed { get; set; }

    /// <summary>A screen reader reads this for the row.</summary>
    public override string ToString() => Info.DisplayName;
}
