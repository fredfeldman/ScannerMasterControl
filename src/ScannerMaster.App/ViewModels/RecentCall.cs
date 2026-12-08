using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ScannerMaster.Core;
using Uniden.Session;

namespace ScannerMaster.App.ViewModels;

/// <summary>One row in the call log. Updated in place while the call is live (and, with the sticky call log, while its line is open).</summary>
public sealed partial class RecentCall : ObservableObject
{
    public RecentCall(CallRecord call, string? audioPath = null)
    {
        var local = call.Start.ToLocalTime();
        Time = local.Date == DateTime.Today ? local.ToString("HH:mm:ss") : local.ToString("MM-dd HH:mm:ss");
        Apply(call, audioPath);
    }

    public string Time { get; }

    [ObservableProperty] private string _system = "";
    [ObservableProperty] private string _department = "";
    [ObservableProperty] private string _channel = "";
    [ObservableProperty] private string _talkgroup = "";
    [ObservableProperty] private string _service = "";
    [ObservableProperty] private string _unit = "";
    [ObservableProperty] private string _duration = "";
    [ObservableProperty] private string _rssi = "";
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private bool _isPlaying;

    /// <summary>The call's row in calls.db (0 until it is logged).</summary>
    public long Id { get; set; }

    /// <summary>The scanner it came from (shown in the Overview's combined list).</summary>
    public string Scanner { get; init; } = "";

    /// <summary>What happened at each upload service, one line ("OpenMHz: sent  ·  …"); empty when none was tried.</summary>
    [ObservableProperty] private string _upload = "";

    /// <summary>What speech-to-text heard in the recording.</summary>
    [ObservableProperty] private string _transcript = "";

    /// <summary>A row read back from the call log, with its upload results and transcript.</summary>
    public static RecentCall FromLog(LoggedCall lc) => new(lc.Call, lc.AudioPath)
    {
        Id = lc.Id,
        Scanner = lc.Scanner,
        Upload = UploadText.Describe(lc.Upload),
        Transcript = lc.Transcript ?? "",
    };

    /// <summary>Sticky call log: between transmissions, while the scanner's delay time may still continue this line.</summary>
    [ObservableProperty] private bool _isHanging;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAudio))]
    private string? _audioPath;

    /// <summary>A finished recording exists on disk (not while its line is still open).</summary>
    public bool HasAudio => !IsLive && !IsHanging && AudioPath is not null && File.Exists(AudioPath);

    partial void OnIsLiveChanged(bool value) => OnPropertyChanged(nameof(HasAudio));

    partial void OnIsHangingChanged(bool value) => OnPropertyChanged(nameof(HasAudio));

    /// <summary>The call as last applied.</summary>
    public CallRecord Call { get; private set; } = null!;

    public void Apply(CallRecord call, string? audioPath = null, bool hanging = false)
    {
        Call = call;
        System = call.System ?? "";
        Department = call.Department ?? "";
        Channel = call.Channel ?? "(unknown)";
        Talkgroup = IdBook.Default.Label(IdKind.Talkgroup, call.TalkgroupId, call.System);
        Service = call.ServiceType ?? "";
        Unit = IdBook.Default.Label(IdKind.Unit, call.UnitId, call.System);
        Rssi = call.MaxRssi is { } r ? $"{r} dBm" : "";
        if (audioPath is not null) AudioPath = audioPath;
        IsLive = call.End is null;
        IsHanging = hanging;
        Duration = call.Duration is { } d ? $"{d.TotalSeconds:F1}s{(hanging ? "…" : "")}" : "live";
    }
}
