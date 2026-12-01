using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Uniden.Session;

namespace ScannerMaster.App.ViewModels;

/// <summary>One row in the call log. Updated in place while the call is live.</summary>
public sealed partial class RecentCall : ObservableObject
{
    public RecentCall(CallRecord call, string? audioPath = null)
    {
        var local = call.Start.ToLocalTime();
        Time = local.Date == DateTime.Today ? local.ToString("HH:mm:ss") : local.ToString("MM-dd HH:mm:ss");
        System = call.System ?? "";
        Department = call.Department ?? "";
        Channel = call.Channel ?? "(unknown)";
        Talkgroup = call.TalkgroupId ?? "";
        Service = call.ServiceType ?? "";
        Apply(call, audioPath);
    }

    public string Time { get; }
    public string System { get; }
    public string Department { get; }
    public string Channel { get; }
    public string Talkgroup { get; }
    public string Service { get; }

    [ObservableProperty] private string _unit = "";
    [ObservableProperty] private string _duration = "";
    [ObservableProperty] private string _rssi = "";
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private bool _isPlaying;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAudio))]
    private string? _audioPath;

    /// <summary>A finished recording exists on disk.</summary>
    public bool HasAudio => !IsLive && AudioPath is not null && File.Exists(AudioPath);

    partial void OnIsLiveChanged(bool value) => OnPropertyChanged(nameof(HasAudio));

    public void Apply(CallRecord call, string? audioPath = null)
    {
        Unit = call.UnitId ?? "";
        Rssi = call.MaxRssi is { } r ? $"{r} dBm" : "";
        if (audioPath is not null) AudioPath = audioPath;
        IsLive = call.End is null;
        Duration = call.Duration is { } d ? $"{d.TotalSeconds:F1}s" : "live";
    }
}
