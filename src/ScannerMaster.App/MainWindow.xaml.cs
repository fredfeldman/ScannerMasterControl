using System.ComponentModel;
using System.Windows;
using ScannerMaster.App.ViewModels;
using ScannerMaster.Core;

namespace ScannerMaster.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly CallLog _log;
    private readonly MainViewModel _vm;
    private bool _shutdownDone;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Scanner Master Control {AppLog.Version}{(AppPaths.IsPortable ? " (portable)" : "")}";
        _settings = AppSettings.Load();
        _log = new CallLog();
        _vm = new MainViewModel(_settings, _log, Dispatcher);
        DataContext = _vm;
        RestorePlacement();
        if (_settings.LoadProblem is { } problem)
            Loaded += (_, _) => MessageBox.Show(this, problem, "Scanner Master Control", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (App.RestoreMessage is { } restored)
        {
            App.RestoreMessage = null;
            Loaded += (_, _) => MessageBox.Show(this, restored, "Restore settings", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>Puts the window back where it was, if that spot is still on a connected screen.</summary>
    private void RestorePlacement()
    {
        if (_settings.Window is not { Width: > 200, Height: > 200 } w) return;
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        // Require the title bar area to be visible so the window can always be grabbed.
        if (!screen.IntersectsWith(new Rect(w.Left, w.Top, w.Width, 40))) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = w.Left;
        Top = w.Top;
        Width = Math.Max(MinWidth, w.Width);
        Height = Math.Max(MinHeight, w.Height);
        if (w.Maximized) WindowState = WindowState.Maximized;
    }

    private void SavePlacement()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _settings.Window = new WindowPlacement
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = WindowState == WindowState.Maximized,
        };
        _settings.Save();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_shutdownDone)
        {
            base.OnClosing(e);
            return;
        }
        // Stop every session first (each scanner gets PSI,0 and its port is released),
        // end any open recordings, then close the database.
        e.Cancel = true;
        _shutdownDone = true;
        SavePlacement();
        try
        {
            await _vm.DisposeAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Error while shutting down", ex);
        }
        finally
        {
            _log.Dispose();
            // Queue the real close: if nothing above was actually asynchronous (no scanner connected)
            // we are still inside OnClosing, where calling Close() throws.
            await Dispatcher.InvokeAsync(Close, System.Windows.Threading.DispatcherPriority.Background);
        }
    }
}
