using System.Runtime.InteropServices;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Runtime;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Hangar.App.Services;

/// <summary>
/// Native Win32 system tray icon (Shell_NotifyIconW) and background periodic update monitor.
/// Allows Hangar to monitor WinGet/Scoop/ETag-cached GitHub releases quietly in the background.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint TrayCallbackMessage = PInvoke.WM_APP + 101;
    private const uint TrayIconId = 0x4847; // "HG"
    private const nuint SubclassId = 0x484701;

    private const uint CmdOpenHangar = 1001;
    private const uint CmdCheckUpdates = 1002;
    private const uint CmdCheckAppUpdate = 1004;
    private const uint CmdRestartAsAdmin = 1005;
    private const uint CmdExitHangar = 1003;

    private readonly PackageUpdateMonitor _packageUpdates;
    private HWND _hwnd;
    private uint _taskbarCreatedMessage;
    private string? _balloonPage;
    private HICON _trayIcon;
    private HICON _customIcon;
    private SUBCLASSPROC? _subclassProc;
    private bool _iconAdded;
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;

    public event Action? ShowWindowRequested;
    public event Action? ExitRequested;
    public event Action? CheckAppUpdateRequested;
    public event Action? RestartAsAdminRequested;

    /// <summary>Raised with the page that the notification was about, if any.</summary>
    public event Action<string?>? BalloonClicked;

    /// <summary>Raised on any thread after every check for package updates that the tray made.</summary>
    public event Action<ProviderResults<PackageUpdateInfo>>? UpdatesDiscovered;

    public SystemTrayService(PackageOrchestrator orchestrator)
    {
        _packageUpdates = new PackageUpdateMonitor(orchestrator, found => UpdatesDiscovered?.Invoke(found), (title, message) => ShowBalloonNotification(title, message, "updates"));
    }

    public unsafe void Initialize(nint windowHandle)
    {
        if (!_hwnd.IsNull || windowHandle == nint.Zero)
        {
            return;
        }

        _hwnd = new HWND(windowHandle);
        _subclassProc = WindowSubclassCallback;
        PInvoke.SetWindowSubclass(_hwnd, _subclassProc, SubclassId, 0);

        // Explorer broadcasts this after it has started again; an elevated window has to let it in.
        _taskbarCreatedMessage = PInvoke.RegisterWindowMessage("TaskbarCreated");
        PInvoke.ChangeWindowMessageFilterEx(_hwnd, _taskbarCreatedMessage, WINDOW_MESSAGE_FILTER_ACTION.MSGFLT_ALLOW, null);

        _trayIcon = LoadCustomTrayIcon();
        AddIcon();
        StartBackgroundUpdateMonitor(TimeSpan.FromHours(1));
    }

    private unsafe void AddIcon()
    {
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE | NOTIFY_ICON_DATA_FLAGS.NIF_ICON | NOTIFY_ICON_DATA_FLAGS.NIF_TIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _trayIcon
        };
        CopyFixedString(HangarLocalizer.Get("Tray.Tooltip"), nid.szTip.AsSpan());

        // Adding fails while the icon is still there: the taskbar also announces itself after a change of scaling.
        _iconAdded = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, in nid)
            || PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in nid);
    }

    public unsafe void RefreshLocalizedTooltip()
    {
        if (!_iconAdded)
        {
            return;
        }

        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_TIP
        };
        CopyFixedString(HangarLocalizer.Get("Tray.Tooltip"), nid.szTip.AsSpan());
        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in nid);
    }

    /// <param name="page">The page that a click on the notification opens.</param>
    public unsafe void ShowBalloonNotification(string title, string message, string? page = null)
    {
        if (!_iconAdded)
        {
            return;
        }

        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_INFO,
            dwInfoFlags = NOTIFY_ICON_INFOTIP_FLAGS.NIIF_INFO
        };

        _balloonPage = page;
        CopyFixedString(title, nid.szInfoTitle.AsSpan());
        CopyFixedString(message, nid.szInfo.AsSpan());
        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in nid);
    }

    private void StartBackgroundUpdateMonitor(TimeSpan interval)
    {
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = new CancellationTokenSource();
        var ct = _monitorCts.Token;

        _monitorTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    await _packageUpdates.CheckAsync(userInitiated: false, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Clean shutdown
            }
        }, ct);
    }

    private LRESULT WindowSubclassCallback(HWND hWnd, uint uMsg, WPARAM wParam, LPARAM lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == TrayCallbackMessage)
        {
            uint mouseMsg = (uint)((long)lParam.Value & 0xFFFF);
            if (mouseMsg == PInvoke.WM_LBUTTONDBLCLK)
            {
                ShowWindowRequested?.Invoke();
            }
            else if (mouseMsg is PInvoke.WM_RBUTTONUP or PInvoke.WM_CONTEXTMENU)
            {
                ShowContextMenu();
            }
            else if (mouseMsg == PInvoke.NIN_BALLOONUSERCLICK)
            {
                BalloonClicked?.Invoke(_balloonPage);
            }

            return new LRESULT(0);
        }

        if (uMsg == _taskbarCreatedMessage)
        {
            AddIcon();
        }

        if (uMsg == PInvoke.WM_COMMAND)
        {
            uint cmdId = (uint)((ulong)wParam.Value & 0xFFFF);
            switch (cmdId)
            {
                case CmdOpenHangar:
                    ShowWindowRequested?.Invoke();
                    return new LRESULT(0);
                case CmdCheckUpdates:
                    _ = _packageUpdates.CheckAsync(userInitiated: true);
                    return new LRESULT(0);
                case CmdCheckAppUpdate:
                    CheckAppUpdateRequested?.Invoke();
                    return new LRESULT(0);
                case CmdRestartAsAdmin:
                    RestartAsAdminRequested?.Invoke();
                    return new LRESULT(0);
                case CmdExitHangar:
                    ExitRequested?.Invoke();
                    return new LRESULT(0);
            }
        }

        return PInvoke.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private unsafe void ShowContextMenu()
    {
        HMENU menu = PInvoke.CreatePopupMenu();
        if (menu.IsNull)
        {
            return;
        }

        try
        {
            AppendMenuText(menu, CmdOpenHangar, HangarLocalizer.Get("Tray.OpenHangar"));
            AppendMenuText(menu, CmdCheckUpdates, HangarLocalizer.Get("Tray.CheckPackageUpdates"));
            AppendMenuText(menu, CmdCheckAppUpdate, HangarLocalizer.Get("Tray.CheckAppUpdate"));
            if (!PrivilegeService.IsCurrentProcessElevated())
            {
                AppendMenuText(menu, CmdRestartAsAdmin, HangarLocalizer.Get("Tray.RestartAsAdmin"));
            }

            PInvoke.AppendMenu(menu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default(PCWSTR));
            AppendMenuText(menu, CmdExitHangar, HangarLocalizer.Get("Tray.Exit"));

            PInvoke.GetCursorPos(out var pt);
            PInvoke.SetForegroundWindow(_hwnd);
            PInvoke.TrackPopupMenu(
                menu,
                TRACK_POPUP_MENU_FLAGS.TPM_RIGHTBUTTON | TRACK_POPUP_MENU_FLAGS.TPM_BOTTOMALIGN,
                pt.X,
                pt.Y,
                0,
                _hwnd,
                null);
            PInvoke.PostMessage(_hwnd, 0, default, default);
        }
        finally
        {
            PInvoke.DestroyMenu(menu);
        }
    }

    private static unsafe void AppendMenuText(HMENU menu, uint commandId, string text)
    {
        fixed (char* pText = text)
        {
            PInvoke.AppendMenu(menu, MENU_ITEM_FLAGS.MF_STRING, commandId, new PCWSTR(pText));
        }
    }

    private static void CopyFixedString(string source, Span<char> destination)
    {
        destination.Clear();
        int len = Math.Min(source.Length, destination.Length - 1);
        source.AsSpan(0, len).CopyTo(destination);
    }

    public unsafe void Dispose()
    {
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = null;

        if (_iconAdded)
        {
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)sizeof(NOTIFYICONDATAW),
                hWnd = _hwnd,
                uID = TrayIconId
            };
            PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_DELETE, in nid);
            _iconAdded = false;
        }

        if (!_customIcon.IsNull)
        {
            PInvoke.DestroyIcon(_customIcon);
            _customIcon = HICON.Null;
        }

        if (_subclassProc is not null && !_hwnd.IsNull)
        {
            PInvoke.RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
            _subclassProc = null;
        }
    }

    private unsafe HICON LoadCustomTrayIcon()
    {
        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Hangar.ico");
        if (File.Exists(iconPath))
        {
            // The notification area shows small icons; any other size would be scaled again and blur.
            int width = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXSMICON);
            int height = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYSMICON);
            fixed (char* pPath = iconPath)
            {
                HANDLE raw = PInvoke.LoadImage(
                    HINSTANCE.Null,
                    new PCWSTR(pPath),
                    GDI_IMAGE_TYPE.IMAGE_ICON,
                    width,
                    height,
                    IMAGE_FLAGS.LR_LOADFROMFILE);
                if (!raw.IsNull)
                {
                    _customIcon = new HICON(raw.Value);
                    return _customIcon;
                }
            }
        }

        return PInvoke.LoadIcon(HINSTANCE.Null, PInvoke.IDI_APPLICATION);
    }
}
