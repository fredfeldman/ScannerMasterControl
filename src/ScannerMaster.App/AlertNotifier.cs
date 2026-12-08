using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ScannerMaster.App;

/// <summary>
/// Shows alerts (Signal finder, talkgroup and unit watch) as Windows notifications through a tray icon, which is up
/// only while some alert is switched on, flashes the taskbar button and can play a sound. Clicking the notification or
/// the icon runs the click action of the last notification, which brings the window back on the right tab.
/// One is shared by the whole app.
/// Uses Shell_NotifyIcon directly, so the app needn't take in Windows Forms.
/// </summary>
public sealed class AlertNotifier : IDisposable
{
    private const int CallbackMessage = 0x8000 + 17;   // WM_APP + 17
    private const int NIN_BALLOONUSERCLICK = 0x0405, WM_LBUTTONUP = 0x0202;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10;
    private const uint NIIF_INFO = 0x1, NIIF_NOSOUND = 0x10;

    private readonly HashSet<string> _wanted = [];
    private Action? _onClick;
    private HwndSource? _window;
    private IntPtr _hIcon;

    /// <summary>Raised (UI thread) for every alert shown, with its title and text (the web remote passes them on).</summary>
    public event Action<string, string>? Shown;

    /// <summary>Whether the tray icon (needed for notifications) is up.</summary>
    public bool Enabled => _window is not null;

    /// <summary>Says whether <paramref name="who"/> has alerts on; the icon is up while anyone does.</summary>
    public void Want(string who, bool on)
    {
        if (on) _wanted.Add(who);
        else _wanted.Remove(who);
        if (_wanted.Count > 0 == Enabled) return;
        if (_wanted.Count > 0) Add();
        else Remove();
    }

    private void Add()
    {
        // A hidden message-only window receives the icon's clicks.
        _window = new HwndSource(new HwndSourceParameters("ScannerMasterAlerts") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 });
        _window.AddHook(Hook);
        _hIcon = LoadIcon();
        var data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.szTip = "Scanner Master Control alerts";
        if (!Shell_NotifyIcon(NIM_ADD, ref data))
            ScannerMaster.Core.AppLog.Warn("Alerts: Windows didn't accept the tray icon, so notifications won't show (the taskbar still flashes).");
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
            _onClick?.Invoke();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Shows a notification; <paramref name="sound"/> plays the Windows exclamation sound with it, and
    /// <paramref name="onClick"/> runs when it (or the icon) is clicked.
    /// </summary>
    public void Show(string title, string text, bool sound, Action? onClick = null)
    {
        _onClick = onClick;
        if (_window is not null)
        {
            var data = Data(NIF_INFO);
            data.szInfoTitle = title.Length > 63 ? title[..63] : title;
            // Windows keeps notification text short; the full list is in the tab's alert log.
            data.szInfo = text.Length > 255 ? text[..254] + "…" : text;
            data.dwInfoFlags = NIIF_INFO | NIIF_NOSOUND;
            if (!Shell_NotifyIcon(NIM_MODIFY, ref data)) ScannerMaster.Core.AppLog.Warn("Alerts: Windows didn't show the notification.");
        }
        if (sound) SystemSounds.Exclamation.Play();
        Flash();
        Shown?.Invoke(title, text);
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

    public void Dispose()
    {
        _wanted.Clear();
        if (Enabled) Remove();
    }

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
