using System.Globalization;
using System.Security;

namespace ScannerMaster.Drivers;

/// <summary>
/// Builds the SDS ScannerInfo XML (what GSI and PSI return) from a <see cref="ReceiverStatus"/>, in the
/// same shapes a real SDS200 sends, so the app's status parsing, call tracking and display work unchanged.
/// </summary>
public static class StatusXml
{
    private const string NoIndex = "4294967295";

    public static string Build(ReceiverStatus s, string model)
    {
        var trunked = s.Tgid is not null;
        var rx = s.Receiving;
        var channel = s.Channel ?? (trunked ? $"TG {s.Tgid}" : s.FrequencyHz is { } hz ? FormatMhz(hz) : null);
        var hold = s.Hold ? "On" : "Off";
        var lines = new List<string>
        {
            """<?xml version="1.0" encoding="utf-8"?>""",
            $"""<ScannerInfo Mode="{A(s.Mode)}" V_Screen="{(trunked ? "trunk_scan" : "conventional_scan")}">""",
            $"""<MonitorList Name="{A(model)}" Index="1" ListType="FL" Q_Key="None" N_Tag="None" />""",
            s.System is { Length: > 0 } sys
                ? $"""<System Name="{A(sys)}" Index="{Index(sys)}" Avoid="Off" SystemType="{(trunked ? "Trunk" : "Conventional")}" Q_Key="None" N_Tag="None" Hold="{hold}" />"""
                : $"""<System Index="{NoIndex}" Avoid="Off" Hold="{hold}" />""",
            s.Department is { Length: > 0 } dept
                ? $"""<Department Name="{A(dept)}" Index="{Index(dept)}" Avoid="Off" Q_Key="None" Hold="Off" />"""
                : $"""<Department Index="{NoIndex}" Avoid="Off" Hold="Off" />""",
        };
        if (trunked)
        {
            lines.Add(channel is not null
                ? $"""<TGID Name="{A(channel)}" Index="{Index(channel)}" Avoid="Off" TGID="TGID:{A(s.Tgid!)}" N_Tag="None" Hold="Off" SvcType="{A(s.Service ?? "")}" />"""
                : $"""<TGID Index="{NoIndex}" Avoid="Off" TGID="TGID: ---" />""");
            lines.Add(rx && s.UnitId is { } uid ? $"""<UnitID U_Id="UID:{A(uid)}" />""" : "<UnitID />");
            lines.Add($"""<Site Name="{A(s.System ?? "Site")}" Index="1" Avoid="Off" Q_Key="None" Hold="Off" Mod="{A(s.Modulation ?? "NFM")}" />""");
            if (s.FrequencyHz is { } siteHz)
                lines.Add(s.SubAudio is { } nac
                    ? $"""<SiteFrequency Freq="{Mhz(siteHz)}" SAD="{nac}" />"""
                    : $"""<SiteFrequency Freq="{Mhz(siteHz)}" />""");
        }
        else if (channel is not null && (rx || s.FrequencyHz is not null))
        {
            var freq = s.FrequencyHz is { } f ? $""" Freq="{Mhz(f)}" """ : " ";
            var sad = s.SubAudio is { } sub ? $""" SAD="{sub}" """ : " ";
            lines.Add($"""<ConvFrequency Name="{A(channel)}" Index="{Index(channel)}" Avoid="Off"{freq}Mod="{A(s.Modulation ?? "")}" N_Tag="None" Hold="{hold}" SvcType="{A(s.Service ?? "")}"{sad}/>""");
        }
        else
        {
            lines.Add($"""<ConvFrequency Index="{NoIndex}" Avoid="Off" />""");
        }
        var props = new List<string> { "F=\"Off\"" };
        if (s.Volume is { } v) props.Add($"VOL=\"{v}\"");
        if (s.Squelch is { } q) props.Add($"SQL=\"{q}\"");
        if (s.SignalBars is { } b) props.Add($"Sig=\"{Math.Clamp(b, 0, 5)}\"");
        props.Add("Att=\"Off\" Rec=\"Off\" KeyLock=\"Off\"");
        props.Add($"Mute=\"{(rx ? "Unmute" : "Mute")}\"");
        props.Add($"Rssi=\"{(s.RssiDbm is { } r ? r.ToString(CultureInfo.InvariantCulture) : "-999")}\"");
        lines.Add($"<Property {string.Join(' ', props)} />");
        lines.Add("<ViewDescription>");
        foreach (var text in s.Lines.Where(l => !string.IsNullOrWhiteSpace(l)))
            lines.Add($"""<InfoArea1 Text="{A(text.Trim())}" />""");
        lines.Add("</ViewDescription>");
        lines.Add("</ScannerInfo>");
        return string.Join("\r", lines) + "\r";
    }

    public static string FormatMhz(long hz) => (hz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);

    private static string Mhz(long hz) => $" {(hz / 1e6).ToString("F6", CultureInfo.InvariantCulture)}MHz";

    private static string A(string s) => SecurityElement.Escape(s) ?? "";

    /// <summary>A stable, valid index per name so the same channel is recognised from poll to poll.</summary>
    private static uint Index(string name)
    {
        var h = 2166136261u;
        foreach (var c in name) h = (h ^ c) * 16777619u;
        return h % 1_000_000 + 1;
    }
}
