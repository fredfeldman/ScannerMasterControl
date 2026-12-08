using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScannerMaster.Core;
using ScannerMaster.Sdr;
using ScannerMaster.Sdr.Classify;
using Uniden.Simulator;

namespace ScannerMaster.App.ViewModels;

/// <summary>
/// Classify: records a second and a half of IQ on each chosen signal with the sweep's own SDR and works out what it
/// is (analog FM with its CTCSS tone, AM, P25 with its NAC, DMR with its colour code, NXDN, other FSK), without a
/// scanner. A running sweep pauses while the SDR records, and carries on afterwards.
/// </summary>
public sealed partial class SignalFinderViewModel
{
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ClassifyCommand), nameof(ClassifySelectedCommand), nameof(StopClassifyingCommand), nameof(ListenSdrCommand), nameof(ScanSdrCommand))]
    private bool _isClassifying;

    /// <summary>Some signal has been classified, so the Classified column shows.</summary>
    [ObservableProperty] private bool _hasClassified;

    private CancellationTokenSource? _classifyCts;
    private volatile SweepPause? _pause;
    private volatile CancellationTokenSource? _passCts;

    /// <summary>A request to the sweep loop to let go of the SDR (<see cref="Released"/>) until <see cref="Resume"/>.</summary>
    private sealed class SweepPause
    {
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private bool CanClassify() => !IsClassifying && !IsSdrListening;

    /// <summary>
    /// Classifies the selected signals (or, with none selected, every signal shown), one after another, with the
    /// SDR chosen as the source. Fills in tones and NACs that are still empty and marks the signals digital or not.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanClassify))]
    private Task ClassifyAsync(System.Collections.IList? selected) => RunClassifyAsync(selected, onlySelected: false);

    /// <summary>Classifies just the selected signals (the grid's right-click menu); never all of them.</summary>
    [RelayCommand(CanExecute = nameof(CanClassify))]
    private Task ClassifySelectedAsync(System.Collections.IList? selected) => RunClassifyAsync(selected, onlySelected: true);

    private async Task RunClassifyAsync(System.Collections.IList? selected, bool onlySelected)
    {
        var rows = Rows(selected).Where(r => !r.IsGhost).ToList();
        if (onlySelected && rows.Count == 0)
        {
            Status = Rows(selected).Count > 0
                ? "The selected signals aren't in this sweep (greyed out), so they can't be classified."
                : "Select the signals to classify first.";
            return;
        }
        var everything = rows.Count == 0;
        if (everything) rows = Candidates.Where(r => !r.IsGhost).ToList();
        if (rows.Count == 0)
        {
            Status = "No signals to classify yet.";
            return;
        }
        if (everything && rows.Count > 20 && System.Windows.MessageBox.Show(
                $"No signals are selected. Classify all {rows.Count:N0} signals shown?\n\nIt listens to each for a moment, about " +
                $"{Math.Ceiling(rows.Count * 1.5 / 60):0} minute(s) in all, and pauses the sweep meanwhile. To classify just some, " +
                "select them first.", "Classify signals", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes) return;
        IIqSource iq;
        try
        {
            iq = CreateIqSource();
        }
        catch (IOException ex)
        {
            Status = ex.Message;
            return;
        }
        if (!TryBuildSweep(out var gains, out _)) gains = new SweepSettings(rows[0].ChannelHz, rows[0].ChannelHz + 1, 10_000, LnaDb, VgaDb, Amp, IsRtl ? Ppm : 0);

        using var cts = new CancellationTokenSource();
        _classifyCts = cts;
        IsClassifying = true;
        var counts = new Dictionary<string, int>();
        int done = 0, tones = 0;
        string? stopped = null;
        SweepPause? pause = null;
        try
        {
            pause = await PauseSweepAsync(cts.Token);
            foreach (var row in rows)
            {
                Status = $"Classifying {row.Frequency} MHz with {iq.Name} ({done + 1} of {rows.Count}){(pause is null ? "" : "; the sweep is paused")}…";
                row.Classified = "Recording…";
                var result = await ClassifyRowAsync(iq, row, gains, cts.Token);
                done++;
                var kind = Kind(result.Mode);
                counts[kind] = counts.GetValueOrDefault(kind) + 1;
                if (result.Tone is not null) tones++;
                if (rows.Count == 1)
                    Status = $"{row.Frequency} MHz: {result.Summary}.";
            }
        }
        catch (OperationCanceledException)
        {
            stopped = "Stopped.";
        }
        catch (Exception ex) when (ex is IOException or FileNotFoundException or ArgumentException)
        {
            stopped = $"Classify failed: {ex.Message}";
            AppLog.Warn($"Signal finder: classify: {ex.Message}");
        }
        finally
        {
            foreach (var r in rows.Where(r => r.Classified == "Recording…")) r.Classified = "";
            if (pause is not null) ResumeSweep(pause);
            _classifyCts = null;
            IsClassifying = false;
            HasClassified = _all.Any(r => r.Classified.Length > 0);
            SaveRows(null);
        }
        if (rows.Count == 1 && stopped is null) return;
        var parts = counts.OrderByDescending(p => p.Value).Select(p => $"{p.Value} {p.Key}").ToList();
        Status = $"{(stopped is null ? "Done. " : stopped + " ")}Classified {done} signal{(done == 1 ? "" : "s")} with {iq.Name}" +
                 (parts.Count > 0 ? $": {string.Join(", ", parts)}" : "") +
                 (tones > 0 ? $"; {tones} tone{(tones == 1 ? "" : "s")} or NAC{(tones == 1 ? "" : "s")} read" : "") + ".";
    }

    [RelayCommand(CanExecute = nameof(IsClassifying))]
    private void StopClassifying() => _classifyCts?.Cancel();

    /// <summary>Records and classifies one signal, and fills in the row. A busy SDR (just let go by the sweep) gets one more try.</summary>
    private async Task<SignalClass> ClassifyRowAsync(IIqSource iq, CandidateRow row, SweepSettings gains, CancellationToken ct)
    {
        IqCapture capture;
        try
        {
            capture = await iq.CaptureAsync(row.ChannelHz, gains, ct);
        }
        catch (IOException)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            capture = await iq.CaptureAsync(row.ChannelHz, gains, ct);
        }
        var result = await Task.Run(() => SignalClassifier.Classify(capture, row.ChannelHz), ct);
        Apply(row, result);
        return result;
    }

    /// <summary>Puts a classification on a row: the label, a tone or NAC if the row has none, and digital or not.</summary>
    internal static void Apply(CandidateRow row, SignalClass result)
    {
        row.Classified = result.Mode == SignalMode.NothingHeard ? "Nothing on the air" : Brief(result);
        if (result.Tone is { } tone && row.Tone.Length == 0) row.Tone = tone.ToString();
        if (result.Digital is { } digital) row.Digital = digital;
    }

    /// <summary>The label with what was read from it: "P25 control channel · NAC 293", "DMR repeater · colour code 1".</summary>
    internal static string Brief(SignalClass c)
    {
        var parts = new List<string> { c.Label };
        if (c.Tone is { } t) parts.Add(t.ToString());
        if (c.Note.Length > 0) parts.Add(c.Note);
        return string.Join(" · ", parts);
    }

    private static string Kind(SignalMode mode) => mode switch
    {
        SignalMode.P25 or SignalMode.P25Phase2 => "P25",
        SignalMode.Dmr => "DMR",
        SignalMode.Nxdn => "NXDN",
        SignalMode.Fsk2 or SignalMode.Fsk4 => "other digital",
        SignalMode.AnalogFm => "analog FM",
        SignalMode.WideFm => "broadcast FM",
        SignalMode.Am => "AM",
        SignalMode.Carrier => "bare carrier",
        _ => "nothing on the air",
    };

    /// <summary>The IQ recorder for the chosen source.</summary>
    private IIqSource CreateIqSource() => Source.Key switch
    {
        "hackrf-native" => new HackRfIqSource(Device?.Serial, NullIfEmpty(ToolsFolder)),
        "hackrf" => new ToolIqSource(SweepTool.HackrfSweep, NullIfEmpty(ToolsFolder)),
        "bladerf" => new BladeRfIqSource(Device?.Serial, NullIfEmpty(ToolsFolder)),
        "rtl" => new ToolIqSource(SweepTool.RtlPower, NullIfEmpty(ToolsFolder)),
        "rtl-native" => new ScannerMaster.Sdr.RtlSdr.RtlSdrIqSource(Device?.Serial, NullIfEmpty(ToolsFolder)),
        "sim" => new SimulatedIqSource(_simulated ?? NewSimulatedScanner(), TryBuildSweep(out var s, out _) ? s : null),
        _ => throw new IOException("Classify records from the SDR, so choose a HackRF, bladeRF or RTL-SDR (or Simulated) as the source. A recorded sweep or soapy_power can't record samples."),
    };

    private static SimulatedScanner NewSimulatedScanner()
    {
        var clock = Stopwatch.StartNew();
        return new SimulatedScanner(SimulatedScanner.Sds200, () => clock.Elapsed);
    }

    /// <summary>Asks a running sweep to let go of the SDR and waits until it has. Null when no sweep is running.</summary>
    private async Task<SweepPause?> PauseSweepAsync(CancellationToken ct)
    {
        if (!IsRunning) return null;
        var pause = new SweepPause();
        _pause = pause;
        try
        {
            _passCts?.Cancel();
        }
        catch (ObjectDisposedException) { }
        try
        {
            await pause.Released.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        catch (TimeoutException)
        {
            ResumeSweep(pause);
            throw new IOException("The sweep didn't let go of the SDR. Stop the sweep and try again.");
        }
        catch (OperationCanceledException)
        {
            ResumeSweep(pause);
            throw;
        }
        return pause;
    }

    private void ResumeSweep(SweepPause pause)
    {
        if (_pause == pause) _pause = null;
        pause.Resume.TrySetResult();
    }
}
