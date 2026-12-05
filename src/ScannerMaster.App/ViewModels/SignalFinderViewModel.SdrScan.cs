using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScannerMaster.Core;
using ScannerMaster.Sdr;
using ScannerMaster.Sdr.Classify;
using ScannerMaster.Sdr.Listen;
using Uniden.Audio;

namespace ScannerMaster.App.ViewModels;

/// <summary>
/// Scan with the SDR: the SDR scans the found signals as a scanner would, stopping on each one in use, playing it
/// (and with Record on, saving it) and carrying on once it has been quiet for 2 seconds. Hold, Skip, Lock out and a
/// priority channel work as on a scanner, and a log lists what was heard. It shares the SDR, the mode, squelch,
/// volume and Record with Listen, and Stop ends either.
/// </summary>
public sealed partial class SignalFinderViewModel
{
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SkipSdrCommand), nameof(LockOutSdrCommand))]
    private bool _isSdrScanning;

    [ObservableProperty] private bool _sdrHold;

    /// <summary>The group of tools shown under the spectrum (0 saved sweeps, 1 SDR, 2 identify).</summary>
    [ObservableProperty] private int _toolsTab;

    partial void OnToolsTabChanged(int value)
    {
        _s.ToolsTab = value;
        _app.Save();
    }

    /// <summary>The priority channel, shown beside the buttons.</summary>
    [ObservableProperty] private string _sdrPriority = "";

    [ObservableProperty] private bool _hasScanLog;

    /// <summary>What the scan stopped on, newest first.</summary>
    public ObservableCollection<string> ScanLog { get; } = [];

    private SdrScanner? _scanner;
    private List<CandidateRow> _scanRows = [];
    private DispatcherTimer? _scanMeter;
    private long? _priorityHz;
    private readonly HashSet<long> _lockedOut = [];

    partial void OnSdrHoldChanged(bool value)
    {
        if (_scanner is { } s) s.Hold = value;
    }

    /// <summary>
    /// Scans the selected signals (when two or more are selected) or every signal shown, leaving out ignored ones.
    /// Pressing it again while scanning starts over with the signals now chosen.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanListenWithSdr))]
    private async Task ScanSdrAsync(System.Collections.IList? selected)
    {
        var chosen = Rows(selected).Where(r => !r.IsGhost).ToList();
        var rows = (chosen.Count >= 2 ? chosen : Candidates.Where(r => !r.IsGhost).ToList())
            .Where(r => r.Info.Status != CandidateStatus.Ignored)
            .ToList();
        if (rows.Count == 0)
        {
            Status = "No signals to scan yet.";
            return;
        }
        await ScanWithSdrAsync(rows);
    }

    private async Task ScanWithSdrAsync(List<CandidateRow> rows)
    {
        await _sdrGate.WaitAsync();
        try { await StartScanningAsync(rows); }
        finally { _sdrGate.Release(); }
    }

    private async Task StartScanningAsync(List<CandidateRow> rows)
    {
        await EndSdrListeningAsync(resume: false);
        IIqSource iq;
        try
        {
            iq = CreateIqSource();
        }
        catch (IOException ex)
        {
            Status = ex.Message.Replace("Classify records", "Scanning uses", StringComparison.Ordinal);
            ResumeHeldSweep();
            return;
        }
        if (!TryBuildSweep(out var gains, out _)) gains = new SweepSettings(rows[0].ChannelHz, rows[0].ChannelHz + 1, 10_000, LnaDb, VgaDb, Amp, IsRtl ? Ppm : 0);

        var channels = rows.Select(r => new ScanChannel(r.ChannelHz, ModeFor(SdrMode, r), r.Name.Length > 0 ? r.Name : "")).ToList();
        var scanner = new SdrScanner(channels, iq.SampleRate) { SquelchDb = Math.Max(SdrSquelchDb, 3), Hold = SdrHold, PriorityHz = _priorityHz };
        foreach (var hz in _lockedOut) scanner.LockOut(hz);
        var cts = new CancellationTokenSource();
        _sdrCts = cts;
        _scanner = scanner;
        _scanRows = rows;
        IsSdrListening = true;
        IsSdrScanning = true;
        SdrMeter = "Starting…";
        try
        {
            _sdrPause ??= await PauseSweepAsync(cts.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            _scanner = null;
            IsSdrScanning = false;
            IsSdrListening = false;
            SdrMeter = "";
            if (ex is IOException) Status = ex.Message;
            return;
        }
        Status = $"Scanning {channels.Count} signal{(channels.Count == 1 ? "" : "s")} with {iq.Name}, " +
                 $"{scanner.Windows.Count} stretch{(scanner.Windows.Count == 1 ? "" : "es")} of the band at a time{(_sdrPause is null ? "" : "; the sweep is paused")}.";
        var byHz = rows.GroupBy(r => r.ChannelHz).ToDictionary(g => g.Key, g => g.First());
        var folder = Path.Combine(_app.RecordingFolder, "SDR");
        var ui = Dispatcher.CurrentDispatcher;
        _scanMeter = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => ShowScanMeter(scanner), ui);
        _scanMeter.Start();
        _sdrTask = Task.Run(() => ScanLoopAsync(iq, scanner, byHz, gains, folder, ui, cts.Token));
    }

    private void ShowScanMeter(SdrScanner scanner)
    {
        if (_scanner != scanner) return;
        scanner.SquelchDb = Math.Max(_sdrSquelch, 3);
        if (scanner.Phase == ScanPhase.Receiving && scanner.Current is { } c)
        {
            SdrSnrDb = Math.Clamp(scanner.CurrentSnrDb, 0, 40);
            SdrOpen = scanner.IsOpen;
            SdrMeter = $"{c.Hz / 1e6:0.00000} MHz{(c.Label.Length > 0 ? " " + c.Label : "")} · {ModeName(c.Mode)} · {scanner.CurrentSnrDb:0} dB · " +
                       $"{(scanner.IsOpen ? "open" : "squelched")}{(scanner.Hold ? " · held" : "")}{(_sdrRecording ? " · recording" : "")}";
        }
        else
        {
            SdrSnrDb = 0;
            SdrOpen = false;
            var count = scanner.Windows.Sum(w => w.Channels.Count) - _lockedOut.Count(hz => scanner.Windows.Any(w => w.Channels.Any(ch => ch.Hz == hz)));
            SdrMeter = $"Scanning {count} signal{(count == 1 ? "" : "s")}{(scanner.Hold ? " (held on one stretch)" : "")} · pass {scanner.Passes + 1}";
        }
    }

    private async Task ScanLoopAsync(IIqSource iq, SdrScanner scanner, Dictionary<long, CandidateRow> rows, SweepSettings gains, string folder,
        Dispatcher ui, CancellationToken ct)
    {
        string? failure = null;
        PcmPlayer? player = null;
        TransmissionRecorder? recorder = null;
        var saved = 0;
        string? EndRecording()
        {
            if (recorder is null) return null;
            recorder.End();
            var file = recorder.Saved.LastOrDefault();
            saved += recorder.Saved.Count;
            recorder = null;
            return file;
        }
        try
        {
            player = new PcmPlayer(Demodulator.AudioRate);
            scanner.Audio += (channel, audio, open) =>
            {
                player.Volume = _sdrGain;
                player.Add(audio);
                if (_sdrRecording)
                {
                    if (recorder is not null && recorder.FrequencyHz != channel.Hz) EndRecording();
                    (recorder ??= new TransmissionRecorder(folder, channel.Hz)).Add(audio, open);
                }
                else EndRecording();
            };
            scanner.Heard += hit =>
            {
                var file = recorder?.FrequencyHz == hit.Channel.Hz ? EndRecording() : null;
                _ = ui.BeginInvoke(() =>
                {
                    var row = rows.GetValueOrDefault(hit.Channel.Hz);
                    if (row is not null && file is not null) row.ClipPath = file;
                    var name = hit.Channel.Label.Length > 0 ? " " + hit.Channel.Label : "";
                    var length = hit.Length.TotalSeconds < 60 ? $"{hit.Length.TotalSeconds:0} s" : hit.Length.ToString(@"m\:ss");
                    ScanLog.Insert(0, $"{hit.Start:HH:mm:ss}  {hit.Channel.Hz / 1e6:0.00000} MHz{name} · {length} · {hit.PeakSnrDb:0} dB{(file is null ? "" : " · saved")}");
                    while (ScanLog.Count > 200) ScanLog.RemoveAt(ScanLog.Count - 1);
                    HasScanLog = true;
                });
            };
            await scanner.RunAsync(iq, gains, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            failure = ex.Message;
            AppLog.Warn($"Signal finder: scan with SDR: {ex}");
        }
        finally
        {
            EndRecording();
            player?.Dispose();
        }
        await ui.InvokeAsync(() =>
        {
            if (failure is not null)
            {
                Status = $"Scanning stopped: {failure}";
                _ = StopIfCurrentAsync(ct);
            }
            else if (saved > 0)
                Status = $"Scanning stopped. Saved {saved} recording{(saved == 1 ? "" : "s")} in {folder}.";
        });
    }

    [RelayCommand(CanExecute = nameof(IsSdrScanning))]
    private void SkipSdr() => _scanner?.Skip();

    /// <summary>Locks out the channel being heard (or, while scanning, the selected signal) until Unlock all.</summary>
    [RelayCommand(CanExecute = nameof(IsSdrScanning))]
    private void LockOutSdr()
    {
        var hz = _scanner?.Current?.Hz ?? SelectedCandidate?.ChannelHz;
        if (hz is not { } f) return;
        _lockedOut.Add(f);
        _scanner?.LockOut(f);
        Status = $"Locked out {f / 1e6:0.00000} MHz from the scan ({_lockedOut.Count} locked out).";
    }

    [RelayCommand]
    private void UnlockAllSdr()
    {
        foreach (var hz in _lockedOut) _scanner?.Unlock(hz);
        var count = _lockedOut.Count;
        _lockedOut.Clear();
        Status = count == 0 ? "Nothing is locked out." : $"Unlocked {count} signal{(count == 1 ? "" : "s")}.";
    }

    /// <summary>Makes the selected signal the priority channel (or, if it already is, clears it).</summary>
    [RelayCommand]
    private void PrioritySdr()
    {
        var row = SelectedCandidate;
        if (row is null || row.IsGhost || row.ChannelHz == _priorityHz)
        {
            _priorityHz = null;
            SdrPriority = "";
        }
        else
        {
            _priorityHz = row.ChannelHz;
            SdrPriority = $"Priority {row.Frequency} MHz";
        }
        if (_scanner is { } s) s.PriorityHz = _priorityHz;
    }

    [RelayCommand]
    private void ClearScanLog()
    {
        ScanLog.Clear();
        HasScanLog = false;
    }

    /// <summary>Called when listening or scanning ends.</summary>
    private void EndScanning()
    {
        _scanMeter?.Stop();
        _scanMeter = null;
        _scanner = null;
        IsSdrScanning = false;
    }
}
