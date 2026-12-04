using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ScannerMaster.App;

/// <summary>
/// Shows Signal finder alerts as Windows notifications through a tray icon (up only while alerts are on),
/// flashes the taskbar button and can play a sound. Clicking the notification or the icon brings the window back.
/// Uses Shell_NotifyIcon directly, so the app needn't take in Windows Forms.
/// </summary>
public sealed class AlertNotifier : IDisposable
{
    private const int CallbackMessage = 0x8000 + 17;   // WM_APP + 17
    private const int NIN_BALLOONUSERCLICK = 0x0405, WM_LBUTTONUP = 0x0202;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10;
    private const uint NIIF_INFO = 0x1, NIIF_NOSOUND = 0x10;

    private readonly Action _onClick;
    private HwndSource? _window;
    private IntPtr _hIcon;

    public AlertNotifier(Action onClick) => _onClick = onClick;

    /// <summary>Puts the tray icon up (needed for notifications) or takes it down.</summary>
    public bool Enabled
    {
        get => _window is not null;
        set
        {
            if (value == Enabled) return;
            if (value) Add();
            else Remove();
        }
    }

    private void Add()
    {
        // A hidden message-only window receives the icon's clicks.
        _window = new HwndSource(new HwndSourceParameters("ScannerMasterAlerts") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 });
        _window.AddHook(Hook);
        _hIcon = LoadIcon();
        var data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.szTip = "Scanner Master Control: Signal finder alerts";
        if (!Shell_NotifyIcon(NIM_ADD, ref data))
            ScannerMaster.Core.AppLog.Warn("Signal finder alerts: Windows didn't accept the tray icon, so notifications won't show (the taskbar still flashes).");
        data.uTimeoutOrVersion = 4;   // NOTIFYICON_VERSION_4
        Shell_NotifyIcon(NIM_SETVERSION, ref data);
    }

    private void Remove()
    {
        var data = Data(0);
        Shell_NotifyIcon(NIM_DELETE, ref data);
        _window?.Dispose();
        _window = null;
        if (_hIcon != IntPtr.Zero) DestroyIcon(_hIcon);
        _hIcon = IntPtr.Zero;
    }

    private NOTIFYICONDATA Data(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _window?.Handle ?? IntPtr.Zero,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _hIcon,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage && (lParam.ToInt64() & 0xFFFF) is NIN_BALLOONUSERCLICK or WM_LBUTTONUP)
        {
            handled = true;
            _onClick();
        }
        return IntPtr.Zero;
    }

    /// <summary>Shows a notification; <paramref name="sound"/> plays the Windows exclamation sound with it.</summary>
    public void Show(string title, string text, bool sound)
    {
        if (_window is not null)
        {
            var data = Data(NIF_INFO);
            data.szInfoTitle = title.Length > 63 ? title[..63] : title;
            // Windows keeps notification text short; the full list is in the tab's alert log.
            data.szInfo = text.Length > 255 ? text[..254] + "…" : text;
            data.dwInfoFlags = NIIF_INFO | NIIF_NOSOUND;
            if (!Shell_NotifyIcon(NIM_MODIFY, ref data)) ScannerMaster.Core.AppLog.Warn("Signal finder alerts: Windows didn't show the notification.");
        }
        if (sound) SystemSounds.Exclamation.Play();
        Flash();
    }

    private static IntPtr LoadIcon()
    {
        var exe = Environment.ProcessPath;
        if (exe is not null && ExtractIconEx(exe, 0, out var large, out var small, 1) > 0 && small != IntPtr.Zero)
        {
            if (large != IntPtr.Zero) DestroyIcon(large);
            return small;
        }
        return LoadIconW(IntPtr.Zero, new IntPtr(32516));   // IDI_INFORMATION
    }

    /// <summary>Flashes the taskbar button until the window is brought to the front.</summary>
    private static void Flash()
    {
        if (Application.Current?.MainWindow is not { } w || w.IsActive) return;
        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = new WindowInteropHelper(w).Handle,
            dwFlags = 0x3 | 0xC,   // FLASHW_ALL | FLASHW_TIMERNOFG
        };
        if (info.hwnd != IntPtr.Zero) FlashWindowEx(ref info);
    }

    public void Dispose() => Enabled = false;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint icons);

    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);
}
