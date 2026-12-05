using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScannerMaster.Core;

namespace ScannerMaster.App.ViewModels;

/// <summary>
/// Automatic deletion of old recordings (shown on the Overview tab): older than so many days, and/or the oldest ones
/// once the recording folder holds more than so many gigabytes. Runs a minute after start and then every hour.
/// </summary>
public sealed partial class RecordingCleanupViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _app;
    private readonly DispatcherTimer _timer;
    private bool _running;

    public RecordingCleanupViewModel(AppSettings app)
    {
        _app = app;
        _maxDays = Math.Max(0, app.Cleanup.MaxDays);
        _maxGb = Math.Max(0, app.Cleanup.MaxGb);
        _timer = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, async (_, _) =>
        {
            _timer!.Interval = TimeSpan.FromHours(1);
            if (IsOn) await RunAsync();
        }, Dispatcher.CurrentDispatcher);
        UpdateStatus();
    }

    /// <summary>Delete recordings older than this many days; 0 keeps them however old.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOn))]
    private int _maxDays;

    /// <summary>Keep the recordings under this many gigabytes, deleting the oldest; 0 for no limit.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOn))]
    private double _maxGb;

    public bool IsOn => MaxDays > 0 || MaxGb > 0;

    [ObservableProperty] private string _status = "";

    partial void OnMaxDaysChanged(int value)
    {
        if (value < 0) { MaxDays = 0; return; }
        _app.Cleanup.MaxDays = value;
        _app.Save();
        UpdateStatus();
    }

    partial void OnMaxGbChanged(double value)
    {
        if (!double.IsFinite(value) || value < 0) { MaxGb = 0; return; }
        _app.Cleanup.MaxGb = value;
        _app.Save();
        UpdateStatus();
    }

    private void UpdateStatus() =>
        Status = IsOn ? "Checked every hour." : "Off: recordings are kept until you delete them.";

    [RelayCommand]
    private Task CleanUpNowAsync() => RunAsync(manual: true);

    private async Task RunAsync(bool manual = false)
    {
        if (_running) return;
        if (!IsOn)
        {
            if (manual) Status = "Set a number of days or gigabytes first.";
            return;
        }
        _running = true;
        try
        {
            var root = _app.RecordingFolder;
            int days = MaxDays;
            var gb = MaxGb;
            var result = await Task.Run(() => RecordingCleanup.Run(root, days, gb));
            Status = $"{DateTime.Now:HH:mm}: {result.Describe()}";
        }
        catch (Exception ex)
        {
            Status = $"Clean-up failed: {ex.Message}";
            AppLog.Error("Recording clean-up failed", ex);
        }
        finally
        {
            _running = false;
        }
    }

    public void Dispose() => _timer.Stop();
}
