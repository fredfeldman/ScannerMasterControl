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
/// Listen with the SDR: demodulates the selected signal (FM, AM or broadcast FM) with the sweep's own SDR and plays
/// it through the PC's speakers, with a squelch, and can save each transmission as a WAV file. No scanner needed.
/// A running sweep pauses meanwhile, as it does for Classify, and carries on when listening stops.
/// </summary>
public sealed partial class SignalFinderViewModel
{
    private static readonly string[] SdrModeNames = ["Auto", "FM", "AM", "Wide FM"];

    public IReadOnlyList<string> SdrModes => SdrModeNames;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ClassifyCommand), nameof(StopSdrListeningCommand), nameof(StartCommand), nameof(RepeatCommand))]
    private bool _isSdrListening;

    /// <summary>The signal being listened to.</summary>
    [ObservableProperty] private CandidateRow? _sdrRow;

    [ObservableProperty] private string _sdrMode = "Auto";
    [ObservableProperty] private double _sdrSquelchDb = 6;
    [ObservableProperty] private double _sdrVolume = 70;
    [ObservableProperty] private bool _sdrRecord;

    /// <summary>What is being heard: "153.89000 MHz · FM · 18 dB · open".</summary>
    [ObservableProperty] private string _sdrMeter = "";

    /// <summary>The signal's strength over the noise, 0-40 dB, for the meter bar.</summary>
    [ObservableProperty] private double _sdrSnrDb;

    [ObservableProperty] private bool _sdrOpen;

    private CancellationTokenSource? _sdrCts;
    private Task? _sdrTask;

    /// <summary>
    /// Starting and stopping listening or scanning take turns, so a second start (a quick change of mode or signal)
    /// waits until the first has finished starting, rather than leaving two loops on the SDR.
    /// </summary>
    private readonly SemaphoreSlim _sdrGate = new(1, 1);
    private volatile float _sdrSquelch = 6;
    private volatile float _sdrGain = 0.7f;
    private volatile bool _sdrRecording;

    partial void OnSdrSquelchDbChanged(double value)
    {
        _sdrSquelch = (float)value;
        _s.SdrSquelchDb = Math.Round(value, 1);
    }

    partial void OnSdrVolumeChanged(double value)
    {
        _sdrGain = (float)(value / 100);
        _s.SdrVolume = Math.Round(value);
    }

    partial void OnSdrRecordChanged(bool value)
    {
        _sdrRecording = value;
        _s.SdrRecord = value;
        _app.Save();
    }

    partial void OnSdrModeChanged(string value)
    {
        _s.SdrListenMode = value;
        _app.Save();
        // A different mode needs a new demodulator: start again on the same signal, or scan the same signals.
        if (IsSdrScanning) _ = ScanWithSdrAsync(_scanRows);
        else if (IsSdrListening && SdrRow is { } row) _ = ListenWithSdrAsync(row);
    }

    private bool CanListenWithSdr() => !IsClassifying;

    /// <summary>Listens to the selected signal (the first, if several are selected). Listening to another signal moves to it.</summary>
    [RelayCommand(CanExecute = nameof(CanListenWithSdr))]
    private async Task ListenSdrAsync(System.Collections.IList? selected)
    {
        var row = Rows(selected).FirstOrDefault(r => !r.IsGhost) ?? SelectedCandidate;
        if (row is null || row.IsGhost)
        {
            Status = "Select a signal to listen to.";
            return;
        }
        await ListenWithSdrAsync(row);
    }

    [RelayCommand(CanExecute = nameof(IsSdrListening))]
    private async Task StopSdrListeningAsync()
    {
        var before = Status;
        await _sdrGate.WaitAsync();
        try { await EndSdrListeningAsync(); }
        finally { _sdrGate.Release(); }
        // Keep the note of what was saved, if there was one.
        if (Status == before) Status = "Stopped listening.";
    }

    /// <summary>The demodulation for a row: the mode chosen, or with Auto what the SDR heard, the band plan or the width say.</summary>
    internal static ListenMode ModeFor(string choice, CandidateRow row) => choice switch
    {
        "FM" => ListenMode.Fm,
        "AM" => ListenMode.Am,
        "Wide FM" => ListenMode.WideFm,
        _ when row.Classified.StartsWith("AM", StringComparison.Ordinal) => ListenMode.Am,
        _ when row.Classified.StartsWith("Wide FM", StringComparison.Ordinal) => ListenMode.WideFm,
        _ when row.Classified.Length > 0 && !row.Classified.StartsWith("Nothing", StringComparison.Ordinal) => ListenMode.Fm,
        _ when row.Modulation == "AM" => ListenMode.Am,
        _ when row.Modulation == "WFM" || row.Info.BandwidthHz > 60_000 => ListenMode.WideFm,
        _ => ListenMode.Fm,
    };

    private static string ModeName(ListenMode mode) => mode switch { ListenMode.Am => "AM", ListenMode.WideFm => "Wide FM", _ => "FM" };

    private async Task ListenWithSdrAsync(CandidateRow row)
    {
        await _sdrGate.WaitAsync();
        try { await StartListeningAsync(row); }
        finally { _sdrGate.Release(); }
    }

    /// <summary>Stops the listening or scanning that <paramref name="ct"/> belongs to, if it is still the one running.</summary>
    private async Task StopIfCurrentAsync(CancellationToken ct)
    {
        await _sdrGate.WaitAsync();
        try
        {
            if (_sdrCts is { } cts && cts.Token == ct) await EndSdrListeningAsync();
        }
        finally { _sdrGate.Release(); }
    }

    private async Task StartListeningAsync(CandidateRow row)
    {
        await EndSdrListeningAsync(resume: false);
        IIqSource iq;
        try
        {
            iq = CreateIqSource();
        }
        catch (IOException ex)
        {
            Status = ex.Message.Replace("Classify records", "Listening uses", StringComparison.Ordinal);
            ResumeHeldSweep();
            return;
        }
        if (!TryBuildSweep(out var gains, out _)) gains = new SweepSettings(row.ChannelHz, row.ChannelHz + 1, 10_000, LnaDb, VgaDb, Amp);
        var mode = ModeFor(SdrMode, row);

        var cts = new CancellationTokenSource();
        _sdrCts = cts;
        SdrRow = row;
        IsSdrListening = true;
        SdrMeter = $"{row.Frequency} MHz · {ModeName(mode)} · starting…";
        try
        {
            _sdrPause ??= await PauseSweepAsync(cts.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            IsSdrListening = false;
            SdrRow = null;
            SdrMeter = "";
            if (ex is IOException) Status = ex.Message;
            return;
        }
        var digital = row.Digital || row.Classified.StartsWith("P25", StringComparison.Ordinal) || row.Classified.StartsWith("DMR", StringComparison.Ordinal) ||
                      row.Classified.StartsWith("NXDN", StringComparison.Ordinal) || row.Classified.StartsWith("FSK", StringComparison.Ordinal);
        Status = $"Listening to {row.Frequency} MHz ({ModeName(mode)}) with {iq.Name}{(_sdrPause is null ? "" : "; the sweep is paused")}." +
                 (digital ? " It is digital, so it will sound like data noise: the SDR can't decode digital voice." : "");
        var folder = Path.Combine(_app.RecordingFolder, "SDR");
        var ui = Dispatcher.CurrentDispatcher;
        _sdrTask = Task.Run(() => ListenLoopAsync(iq, row, gains, mode, folder, ui, cts.Token));
    }

    private SweepPause? _sdrPause;

    private async Task ListenLoopAsync(IIqSource iq, CandidateRow row, SweepSettings gains, ListenMode mode, string folder, Dispatcher ui, CancellationToken ct)
    {
        string? failure = null;
        var saved = new List<string>();
        PcmPlayer? player = null;
        TransmissionRecorder? recorder = null;
        try
        {
            player = new PcmPlayer(Demodulator.AudioRate);
            Demodulator? demod = null;
            var lastMeter = DateTime.MinValue;
            await foreach (var block in iq.StreamAsync(row.ChannelHz, gains, ct).ConfigureAwait(false))
            {
                demod ??= new Demodulator(mode, block.SampleRate, row.ChannelHz - block.CenterHz);
                demod.SquelchDb = _sdrSquelch;
                var audio = demod.Process(block);
                player.Volume = _sdrGain;
                player.Add(audio);
                if (_sdrRecording) (recorder ??= new TransmissionRecorder(folder, row.ChannelHz)).Add(audio, demod.IsOpen);
                else if (recorder is not null)
                {
                    recorder.End();
                    saved.AddRange(recorder.Saved);
                    recorder = null;
                }
                if (DateTime.UtcNow - lastMeter > TimeSpan.FromMilliseconds(200))
                {
                    lastMeter = DateTime.UtcNow;
                    var (snr, open, file) = (demod.SnrDb, demod.IsOpen, recorder?.Recording);
                    var files = saved.Count + (recorder?.Saved.Count ?? 0);
                    _ = ui.BeginInvoke(() =>
                    {
                        if (SdrRow != row || !IsSdrListening) return;
                        SdrSnrDb = Math.Clamp(snr, 0, 40);
                        SdrOpen = open;
                        SdrMeter = $"{row.Frequency} MHz · {ModeName(mode)} · {snr:0} dB · {(open ? "open" : "squelched")}" +
                                   (file is not null ? " · recording" : "") + (files > 0 ? $" · {files} saved" : "");
                    });
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Anything at all (a protected recording folder, a sound card gone): stop cleanly and say why.
            failure = ex.Message;
            AppLog.Warn($"Signal finder: listen with SDR: {ex}");
        }
        finally
        {
            recorder?.End();
            if (recorder is not null) saved.AddRange(recorder.Saved);
            player?.Dispose();
        }
        await ui.InvokeAsync(() =>
        {
            if (saved.Count > 0) row.ClipPath = saved[^1];
            if (failure is not null)
            {
                Status = $"Listening stopped: {failure}";
                _ = StopIfCurrentAsync(ct);
            }
            else if (saved.Count > 0)
                Status = $"Saved {saved.Count} recording{(saved.Count == 1 ? "" : "s")} of {row.Frequency} MHz in {folder}.";
        });
    }

    /// <summary>Stops listening, and (unless another signal is next) lets the paused sweep carry on.</summary>
    private async Task EndSdrListeningAsync(bool resume = true)
    {
        var cts = _sdrCts;
        var task = _sdrTask;
        _sdrCts = null;
        _sdrTask = null;
        cts?.Cancel();
        if (task is not null)
        {
            try { await task; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLog.Warn($"Signal finder: SDR loop ended with {ex}"); }
        }
        cts?.Dispose();
        EndScanning();
        IsSdrListening = false;
        SdrRow = null;
        SdrMeter = "";
        SdrSnrDb = 0;
        SdrOpen = false;
        if (resume) ResumeHeldSweep();
    }

    private void ResumeHeldSweep()
    {
        if (_sdrPause is { } pause)
        {
            _sdrPause = null;
            ResumeSweep(pause);
        }
    }
}
