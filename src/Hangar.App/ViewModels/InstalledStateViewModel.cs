using System.ComponentModel;
using Hangar.Core.Persistence;

namespace Hangar.App.ViewModels;

/// <summary>A page that shows installed packages. It reads them again after a change made on any page, once it is visible and nothing runs.</summary>
public abstract class InstalledStateViewModel : PageViewModel
{
    private bool _isShown;

    protected InstalledStateViewModel(PackageOperations operations, AuditLogger auditLogger)
        : base(operations, auditLogger)
    {
        operations.PackagesChanged += _ => IsStale = true;
        operations.PropertyChanged += (_, _) => CatchUp();
    }

    /// <summary>To be cleared before reading, so that a change made meanwhile is not lost.</summary>
    protected bool IsStale { get; set; }

    public void OnShown()
    {
        _isShown = true;
        CatchUp();
    }

    public void OnHidden() => _isShown = false;

    protected abstract Task CatchUpAsync();

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsBusy))
        {
            CatchUp();
        }
    }

    private void CatchUp()
    {
        if (_isShown && IsStale && !IsBusy && Operations.IsIdle)
        {
            _ = CatchUpAsync();
        }
    }
}
