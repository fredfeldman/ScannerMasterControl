using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using ScannerMaster.Core;

namespace ScannerMaster.App;

public partial class App : Application
{
    private bool _showingError;

    protected override void OnStartup(StartupEventArgs e)
    {
        // UI-thread exceptions: log, tell the user, keep running.
        DispatcherUnhandledException += OnDispatcherException;
        // Background-thread exceptions: the process is going down; record why.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) AppLog.Crash("background thread", ex);
        };
        // Forgotten tasks: log only; .NET no longer crashes on these.
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        AppLog.Prune();
        AppLog.Info($"Scanner Master Control {AppLog.Version} starting{(AppPaths.IsPortable ? " (portable)" : "")}; data in {AppPaths.DataFolder}");
        // A settings backup chosen with Restore settings… goes in before anything reads the settings.
        if (SettingsBackup.ApplyPending(e.Args) is { } restored)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                () => MessageBox.Show(MainWindow, restored, "Restore settings", MessageBoxButton.OK, MessageBoxImage.Information));
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Info($"Exiting (code {e.ApplicationExitCode})");
        base.OnExit(e);
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var report = AppLog.Crash("UI thread", e.Exception);
        e.Handled = true; // keep the app (and the scanner connections) alive

        if (_showingError) return; // don't stack dialogs if errors repeat
        _showingError = true;
        try
        {
            var text = $"Something went wrong:\n\n{e.Exception.GetBaseException().Message}\n\n" +
                       "Scanner Master Control will keep running." +
                       (report is null ? "" : $"\n\nA report was saved to:\n{report}\n\nOpen the logs folder?");
            var answer = MessageBox.Show(text, "Scanner Master Control", report is null ? MessageBoxButton.OK : MessageBoxButton.YesNo,
                MessageBoxImage.Error);
            if (answer == MessageBoxResult.Yes)
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppLog.Folder}\"") { UseShellExecute = true });
        }
        finally
        {
            _showingError = false;
        }
    }
}
