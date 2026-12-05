using System.Windows;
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
        if (_app.Cleanup.MaxDays == value) return;
        _app.Cleanup.MaxDays = value;
        LimitsChanged();
    }

    partial void OnMaxGbChanged(double value)
    {
        if (!double.IsFinite(value) || value < 0) { MaxGb = 0; return; }
        if (_app.Cleanup.MaxGb == value) return;
        _app.Cleanup.MaxGb = value;
        LimitsChanged();
    }

    /// <summary>
    /// New limits aren't applied by the hourly clean-up until confirmed with Clean up now, so a mistyped number
    /// can't delete recordings unseen. Shows what they would delete.
    /// </summary>
    private async void LimitsChanged()
    {
        _app.Cleanup.Confirmed = false;
        _app.Save();
        if (!IsOn) { UpdateStatus(); return; }
        var (root, days, gb) = (_app.RecordingFolder, MaxDays, MaxGb);
        try
        {
            var plan = await Task.Run(() => RecordingCleanup.Preview(root, days, gb));
            if (days != MaxDays || gb != MaxGb) return;   // changed again meanwhile
            Status = plan.Deleted == 0
                ? "Nothing to delete yet. Press Clean up now to turn the hourly clean-up on."
                : $"Would delete {plan.Deleted:N0} recording(s), {RecordingCleanup.Size(plan.BytesFreed)}. Press Clean up now to confirm.";
        }
        catch (Exception ex)
        {
            Status = $"Can't look at the recordings: {ex.Message}";
        }
    }

    private void UpdateStatus() =>
        Status = !IsOn ? "Off: recordings are kept until you delete them."
            : _app.Cleanup.Confirmed ? "Checked every hour."
            : "Not running: press Clean up now to confirm these limits.";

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
        if (!manual && !_app.Cleanup.Confirmed) return;
        _running = true;
        try
        {
            var root = _app.RecordingFolder;
            int days = MaxDays;
            var gb = MaxGb;
            if (manual)
            {
                var plan = await Task.Run(() => RecordingCleanup.Preview(root, days, gb));
                if (plan.Deleted > 0 && MessageBox.Show(
                        $"Delete {plan.Deleted:N0} recording(s), {RecordingCleanup.Size(plan.BytesFreed)}, from {root}?\n\n" +
                        $"They are deleted for good (not to the Recycle Bin). {plan.Kept:N0} newer recording(s) are kept, and from now on " +
                        "the same limits are applied every hour.",
                        "Delete old recordings", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    Status = "Nothing deleted.";
                    return;
                }
                _app.Cleanup.Confirmed = true;
                _app.Save();
            }
            var result = await Task.Run(() => RecordingCleanup.Run(root, days, gb));
            Status = $"{DateTime.Now:HH:mm}: {result.Describe()}{(manual ? " Checked every hour from now on." : "")}";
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
