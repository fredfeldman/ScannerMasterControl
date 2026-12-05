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
