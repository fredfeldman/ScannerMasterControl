using Uniden.Protocol;
using System.Diagnostics;
using System.Globalization;
using System.Security;

namespace Uniden.Simulator;

/// <summary>A channel in the simulated favorites: a conventional frequency or a trunked talkgroup.</summary>
/// <param name="Tone">The CTCSS tone, DCS code or NAC on the channel, as <c>SubAudio</c> writes it ("CTCSS 156.7").</param>
/// <param name="Digital">P25 voice or data (shown while the scanner is held on the frequency).</param>
public sealed record SimChannel(string Name, string Service, long FrequencyHz, string Modulation = "NFM", int? Tgid = null, bool Aprs = false,
    string? Tone = null, bool Digital = false)
{
    public uint Index { get; internal set; }
    public bool IsTalkgroup => Tgid is not null;
}

public sealed record SimDepartment(string Name, IReadOnlyList<SimChannel> Channels)
{
    public uint Index { get; internal set; }
}

public sealed record SimSystem(string Name, IReadOnlyList<SimDepartment> Departments, string? SiteName = null, long SiteFrequencyHz = 0)
{
    public uint Index { get; internal set; }
    public uint SiteIndex { get; internal set; }
    public bool IsTrunked => SiteName is not null;
}

public sealed record SimList(string Name, bool Monitor, IReadOnlyList<SimSystem> Systems)
{
    public uint Index { get; internal set; }
}

/// <summary>What the simulated scanner is doing at a moment.</summary>
/// <param name="Held">The scanner is held on one frequency (QSH, or a radio tuned by the PC) rather than scanning.</param>
/// <param name="Hang">Between the two key-ups of a voice call: the squelch is closed but the scanner's delay keeps it on the channel.</param>
/// <param name="KeyedFor">How long the current key-up has been on the air (zero when not receiving).</param>
public sealed record SimActivity(SimSystem System, SimDepartment Department, SimChannel Channel, bool Receiving, string? UnitId, TimeSpan CallStart, TimeSpan CallLength,
    bool Held = false, bool Hang = false, TimeSpan KeyedFor = default);

/// <summary>
/// A made-up scanner for trying the app without hardware: an SDS100 or SDS200 itself, or the call
/// timetable behind the other simulated models (see <see cref="SimModels"/>). It answers the commands the app
/// uses (MDL, VER, GSI, PSI, GLT, FQK, VOL, SQL, KEY…) in the scanner's own reply formats, and "receives" a
/// call on a different favorites channel every few seconds: conventional, P25 trunked (with unit IDs) and APRS.
/// The scene is invented (no real systems); the reply shapes follow captures from a real SDS200.
/// Thread-safe.
/// </summary>
public sealed class SimulatedScanner
{
    public const string Sds100 = "SDS100";
    public const string Sds200 = "SDS200";

    /// <summary>The models that can be simulated.</summary>
    public static IReadOnlyList<string> Models { get; } = SimModels.All.Select(m => m.Model).ToList();

    private static readonly HashSet<string> NeedsArgs = ["KEY", "HLD", "AVD", "JNT", "JPM", "QSH", "URC"];
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(3);

    private readonly object _lock = new();
    private readonly Func<TimeSpan> _clock;
    private readonly (SimSystem Sys, SimDepartment Dept, SimChannel Ch)[] _rotation;
    private readonly string[] _quickKeys;
    private int _volume = 10, _squelch = 3;

    public SimulatedScanner(string model = Sds200, Func<TimeSpan>? clock = null)
    {
        Info = SimModels.Find(model)
               ?? throw new ArgumentException($"Unknown model '{model}'. Use {string.Join(", ", Models)}.", nameof(model));
        Model = Info.Model;
        var sw = Stopwatch.StartNew();
        _clock = clock ?? (() => sw.Elapsed);
        Lists = Info.Handheld ? HandheldScene() : BaseStationScene();
        if (!Info.Trunking) Lists = ConventionalOnly(Lists, Info.Handheld);
        AssignIndexes(Lists);
        _rotation = Lists.Where(l => l.Monitor)
            .SelectMany(l => l.Systems.SelectMany(s => s.Departments.SelectMany(d => d.Channels.Select(c => (s, d, c)))))
            .ToArray();
        // Quick key 1 on (the scanned list), 2 off (the spare list), the rest unassigned.
        _quickKeys = Enumerable.Range(0, 100).Select(i => i switch { 1 => "1", 2 => "2", _ => "0" }).ToArray();
    }

    public string Model { get; }

    public SimModel Info { get; }

    public string Version => Info.Version;

    public IReadOnlyList<SimList> Lists { get; }

    public int Volume { get { lock (_lock) return _volume; } }

    public int Squelch { get { lock (_lock) return _squelch; } }

    /// <summary>Volume on the SDS scale (0-29).</summary>
    public void SetVolume(int level) { lock (_lock) _volume = Math.Clamp(level, 0, 29); }

    /// <summary>Squelch on the SDS scale (0-19).</summary>
    public void SetSquelch(int level) { lock (_lock) _squelch = Math.Clamp(level, 0, 19); }

    // ------------------------------------------------------------------ the scene

    private static List<SimList> BaseStationScene() =>
    [
        new("Sim Base Station", true,
        [
            new("Sim County",
            [
                new("Fire", [new("Fire Dispatch", "Fire Dispatch", 154_430_000, Tone: "CTCSS 156.7"), new("Fireground", "Fire-Tac", 154_280_000, Tone: "CTCSS 156.7")]),
                new("EMS", [new("EMS Dispatch", "EMS Dispatch", 155_340_000, Tone: "DCS 023")]),
            ]),
            new("Sim Regional P25",
            [
                new("Police", [new("PD Dispatch", "Law Dispatch", 0, Tgid: 1001), new("PD Tac 1", "Law Tac", 0, Tgid: 1002)]),
                new("Public Works", [new("Streets", "Public Works", 0, Tgid: 1101)]),
            ], SiteName: "Sim Simulcast", SiteFrequencyHz: 851_012_500),
            new("Ham Radio", [new("APRS", [new("APRS 144.390", "Ham", 144_390_000, "FM", Aprs: true)])]),
        ]),
        new("Sim Spare", false,
        [
            new("Sim Airport", [new("Tower", [new("Tower", "Aircraft", 119_100_000, "AM")])]),
        ]),
    ];

    private static List<SimList> HandheldScene() =>
    [
        new("Sim Handheld", true,
        [
            new("Sim City P25",
            [
                new("City PD", [new("PD Main", "Law Dispatch", 0, Tgid: 2001), new("PD Car-to-Car", "Law Talk", 0, Tgid: 2002)]),
                new("City Fire", [new("Fire Main", "Fire Dispatch", 0, Tgid: 2101)]),
            ], SiteName: "Sim City Site", SiteFrequencyHz: 770_506_250),
            new("Sim Marine", [new("Marine", [new("Ch 16", "Marine", 156_800_000, "FM"), new("Ch 22A", "Marine", 157_100_000, "FM")])]),
            new("Ham Radio", [new("APRS", [new("APRS 144.390", "Ham", 144_390_000, "FM", Aprs: true)])]),
        ]),
        new("Sim Spare", false,
        [
            new("Sim Weather", [new("NOAA", [new("WX 162.550", "Weather", 162_550_000, "FM")])]),
        ]),
    ];

    /// <summary>For models without trunking: the conventional systems, plus some extra conventional traffic.</summary>
    private static List<SimList> ConventionalOnly(IReadOnlyList<SimList> lists, bool handheld)
    {
        var extra = handheld
            ? new SimSystem("Sim FRS", [new("FRS", [new("FRS 1", "Business", 462_562_500, "FM"), new("FRS 3", "Business", 462_612_500, "FM", Tone: "CTCSS 88.5")])])
            : new SimSystem("Sim Rail", [new("Railroad", [new("Road Channel", "Railroad", 160_800_000, "FM", Tone: "CTCSS 100.0"), new("Yard", "Railroad", 161_100_000, "FM")])]);
        return lists.Select((l, i) =>
        {
            var systems = l.Systems.Where(s => !s.IsTrunked).ToList();
            if (i == 0) systems.Insert(Math.Max(0, systems.Count - 1), extra);
            return l with { Systems = systems };
        }).ToList();
    }

    private static void AssignIndexes(IReadOnlyList<SimList> lists)
    {
        uint next = 10;
        for (var i = 0; i < lists.Count; i++)
        {
            lists[i].Index = (uint)(i * 2);
            foreach (var s in lists[i].Systems)
            {
                s.Index = next++;
                if (s.IsTrunked) s.SiteIndex = next++;
                foreach (var d in s.Departments)
                {
                    d.Index = next++;
                    foreach (var c in d.Channels) c.Index = next++;
                }
            }
        }
    }

    // ------------------------------------------------------------------ timing

    private static TimeSpan CallLength(SimChannel c) => c.Aprs ? TimeSpan.FromSeconds(1.5) : TimeSpan.FromSeconds(5);

    /// <summary>
    /// When set, a voice call is a short exchange: two key-ups with a gap between them (<see cref="KeyUpGapStart"/>
    /// to <see cref="KeyUpGapEnd"/>), shorter than a scanner's usual 2 s delay time, so the scanner stays on the
    /// channel and the sticky call log keeps one line. Off by default: one continuous key-up per call.
    /// </summary>
    public bool KeyUpGaps { get; init; }

    public static readonly TimeSpan KeyUpGapStart = TimeSpan.FromSeconds(2.2);

    public static readonly TimeSpan KeyUpGapEnd = TimeSpan.FromSeconds(3.0);

    /// <summary>An analog channel's tone is reported this long after the carrier, as a real scanner decodes it.</summary>
    public static readonly TimeSpan ToneDecodeTime = TimeSpan.FromSeconds(0.6);

    /// <summary>The NAC of every simulated P25 system.</summary>
    public const string SimNac = "NAC 293";

    private static readonly SimSystem SearchSystem = new("Quick Search", [new SimDepartment("Search", [])]);
    private long? _heldHz;
    private string? _heldModulation;

    /// <summary>The frequency the scanner is held on (QSH or a PC tune), or null while it scans.</summary>
    public long? HeldHz { get { lock (_lock) return _heldHz; } }

    /// <summary>Stops scanning and stays on <paramref name="hz"/>, as QSH does on a real scanner.</summary>
    public void Hold(long hz, string? modulation = null)
    {
        lock (_lock)
        {
            _heldHz = hz;
            _heldModulation = string.IsNullOrWhiteSpace(modulation) ? null : modulation.Trim().ToUpperInvariant();
        }
    }

    /// <summary>Back to scanning the favorites.</summary>
    public void Resume() { lock (_lock) _heldHz = null; }

    /// <summary>A key press: Scan ("S") resumes scanning after a hold.</summary>
    public void Key(string code)
    {
        if (code.Trim().Equals("S", StringComparison.OrdinalIgnoreCase)) Resume();
    }

    /// <summary>The voice channel a talkgroup call uses: 50, 100 or 150 kHz above the system's control channel.</summary>
    public static long VoiceHz(SimSystem system, SimChannel channel) => system.SiteFrequencyHz + 50_000 * (1 + (channel.Tgid ?? 0) % 3);

    /// <summary>
    /// What the scanner shows now: the favorites call on the air, or, while held (<see cref="Hold"/>), the
    /// held frequency, receiving when something on the timetable is on the air there.
    /// </summary>
    public SimActivity Now()
    {
        long? held;
        string? mod;
        lock (_lock) (held, mod) = (_heldHz, _heldModulation);
        return held is { } hz ? HeldActivity(hz, mod) : OnAir();
    }

    private SimActivity HeldActivity(long hz, string? modulation)
    {
        var on = OnAir();
        var search = SearchSystem.Departments[0];
        SimActivity Held(SimChannel channel, bool receiving, string? unit = null) =>
            new(SearchSystem, search, channel, receiving, unit, on.CallStart, on.CallLength, Held: true);
        static bool Near(long a, long b) => Math.Abs(a - b) <= 3_000;

        if (on.Receiving && !on.Channel.IsTalkgroup && Near(on.Channel.FrequencyHz, hz)) return Held(on.Channel, true);
        if (on.Receiving && on.Channel.IsTalkgroup && Near(VoiceHz(on.System, on.Channel), hz))
            return Held(new SimChannel("", on.Channel.Service, hz, "NFM", Tone: SimNac, Digital: true), true, on.UnitId);
        var all = Lists.SelectMany(l => l.Systems).ToList();
        if (all.FirstOrDefault(s => s.IsTrunked && Near(s.SiteFrequencyHz, hz)) is { } site)
            return Held(new SimChannel("", "", site.SiteFrequencyHz, "NFM", Tone: SimNac, Digital: true), false);
        var known = all.SelectMany(s => s.Departments).SelectMany(d => d.Channels).FirstOrDefault(c => !c.IsTalkgroup && Near(c.FrequencyHz, hz));
        return Held(known ?? new SimChannel("", "", hz, modulation ?? "NFM"), false);
    }

    /// <summary>What is on the air now (whatever the scanner is doing): each favorites channel in turn gets a call, then a short idle gap.</summary>
    public SimActivity OnAir()
    {
        var cycle = _rotation.Sum(r => (CallLength(r.Ch) + Idle).Ticks);
        var t = _clock().Ticks;
        var round = t / cycle;
        var pos = t % cycle;
        var start = round * cycle;
        for (var i = 0; i < _rotation.Length; i++)
        {
            var (sys, dept, ch) = _rotation[i];
            var len = CallLength(ch).Ticks;
            if (pos < len + Idle.Ticks)
            {
                var inCall = pos < len;
                var gaps = KeyUpGaps && !ch.Aprs;
                var hang = inCall && gaps && pos >= KeyUpGapStart.Ticks && pos < KeyUpGapEnd.Ticks;
                var second = gaps && pos >= KeyUpGapEnd.Ticks;
                var receiving = inCall && !hang;
                var keyed = receiving ? TimeSpan.FromTicks(second ? pos - KeyUpGapEnd.Ticks : pos) : TimeSpan.Zero;
                // A different (but repeatable) talking unit for each trunked call; the second key-up is the reply.
                var unit = ch.IsTalkgroup ? (7_000_000 + ch.Tgid!.Value * 10 + (int)((round + i + (second ? 1 : 0)) % 7)).ToString(CultureInfo.InvariantCulture) : null;
                return new SimActivity(sys, dept, ch, receiving, unit, TimeSpan.FromTicks(start), TimeSpan.FromTicks(len), Hang: hang, KeyedFor: keyed);
            }
            pos -= len + Idle.Ticks;
            start += len + Idle.Ticks;
        }
        throw new InvalidOperationException("unreachable");
    }

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// Replies to one command line (without its CR), each reply exactly as the scanner sends it
    /// (plain "CMD,..\r" or "CMD,&lt;XML&gt;,\r&lt;xml…&gt;"). GLT can produce several pages.
    /// </summary>
    public IReadOnlyList<string> Handle(string command)
    {
        var parts = command.Split(',');
        var name = parts[0].Trim().ToUpperInvariant();
        lock (_lock)
        {
            switch (name)
            {
                case "MDL": return [$"MDL,{Model}\r"];
                case "VER": return [$"VER,Version {Version}\r"];
                case "VOL":
                    if (parts.Length > 1 && int.TryParse(parts[1], out var v)) { _volume = Math.Clamp(v, 0, 29); return ["VOL,OK\r"]; }
                    return [$"VOL,{_volume}\r"];
                case "SQL":
                    if (parts.Length > 1 && int.TryParse(parts[1], out var q)) { _squelch = Math.Clamp(q, 0, 19); return ["SQL,OK\r"]; }
                    return [$"SQL,{_squelch}\r"];
                case "GSI": return [Xml("GSI", StatusXml())];
                case "PSI": return ["PSI,OK\r"];
                case "GLT": return GltPages(parts).Select(p => Xml("GLT", p)).ToList();
                case "FQK":
                    if (parts.Length > 1)
                    {
                        for (var i = 0; i < Math.Min(100, parts.Length - 1); i++) _quickKeys[i] = parts[i + 1];
                        return ["FQK,OK\r"];
                    }
                    return ["FQK," + string.Join(',', _quickKeys) + "\r"];
                case "QSH" when parts.Length > 1 && UnidenCommands.ParseQuickSearchFrequency(parts[1]) is { } qsh:
                    _heldHz = qsh;
                    _heldModulation = null;
                    return ["QSH,OK\r"];
                case "KEY" when parts.Length > 1:
                    if (parts[1].Trim().Equals("S", StringComparison.OrdinalIgnoreCase)) _heldHz = null;
                    return ["KEY,OK\r"];
                case "KEY" or "HLD" or "AVD" or "JNT" or "JPM" or "QSH" or "URC" when parts.Length > 1:
                    return [$"{name},OK\r"];
                default:
                    return [NeedsArgs.Contains(name) ? $"{name},NG\r" : "ERR\r"];
            }
        }
    }

    /// <summary>A status push (what PSI sends every interval).</summary>
    public string Push()
    {
        lock (_lock) return Xml("PSI", StatusXml());
    }

    private static string Xml(string cmd, string xml) => $"{cmd},<XML>,\r{xml}";

    private static string A(string s) => SecurityElement.Escape(s);

    private static string Mhz(long hz) => $" {(hz / 1e6).ToString("F6", CultureInfo.InvariantCulture)}MHz";

    private string StatusXml()
    {
        var a = Now();
        if (a.Held) return HeldStatusXml(a);
        var list = Lists.First(l => l.Monitor);
        var rx = a.Receiving;
        var shown = rx || a.Hang; // during the delay time the scanner still shows the channel
        var sys = a.System;
        var lines = new List<string>
        {
            """<?xml version="1.0" encoding="utf-8"?>""",
            $"""<ScannerInfo Mode="{(sys.IsTrunked ? "Trunk Scan" : "Conventional Scan")}" V_Screen="{(sys.IsTrunked ? "trunk_scan" : "conventional_scan")}">""",
            $"""<MonitorList Name="{A(list.Name)}" Index="{list.Index}" ListType="FL" Q_Key="1" N_Tag="None" />""",
            $"""<System Name="{A(sys.Name)}" Index="{sys.Index}" Avoid="Off" SystemType="{(sys.IsTrunked ? "P25 Trunk" : "Conventional")}" Q_Key="0" N_Tag="None" Hold="Off" />""",
            shown ? $"""<Department Name="{A(a.Department.Name)}" Index="{a.Department.Index}" Avoid="Off" Q_Key="0" Hold="Off" />"""
               : """<Department Index="4294967295" Avoid="Off" Q_Key="0" Hold="Off" />""",
        };
        if (sys.IsTrunked)
        {
            lines.Add(shown
                ? $"""<TGID Name="{A(a.Channel.Name)}" Index="{a.Channel.Index}" Avoid="Off" TGID="TGID:{a.Channel.Tgid}" SetSlot="Slot Any" RecSlot="Slot None" N_Tag="None" Hold="Off" SvcType="{A(a.Channel.Service)}" P_Ch="Off" LVL="0" />"""
                : """<TGID Index="4294967295" Avoid="Off" TGID="TGID: ---" SetSlot="Slot Any" RecSlot="Slot None" N_Tag="None" Hold="Off" P_Ch="Off" LVL="0" />""");
            lines.Add(rx && a.UnitId is { } uid ? $"""<UnitID U_Id="UID:{uid}" />""" : "<UnitID />");
            lines.Add($"""<Site Name="{A(sys.SiteName!)}" Index="{sys.SiteIndex}" Avoid="Off" Q_Key="None" Hold="Off" Mod="NFM" />""");
            lines.Add($"""<SiteFrequency Freq="{Mhz(sys.SiteFrequencyHz)}" IFX="Off" SAS="NAC 293h" SAD="NAC 293h" />""");
        }
        else
        {
            // The tone shows once decoded, a moment after the carrier.
            var sad = rx && a.KeyedFor >= ToneDecodeTime ? Sad(a.Channel.Tone) : "None";
            lines.Add(shown
                ? $"""<ConvFrequency Name="{A(a.Channel.Name)}" Index="{a.Channel.Index}" Avoid="Off" Freq="{Mhz(a.Channel.FrequencyHz)}" Mod="{a.Channel.Modulation}" N_Tag="None" Hold="Off" SvcType="{A(a.Channel.Service)}" P_Ch="Off" SAS="All" SAD="{sad}" LVL="0" IFX="Off" />"""
                : """<ConvFrequency Index="4294967295" Avoid="Off" />""");
        }
        var t = _clock();
        var rssi = rx ? -55 - (int)(t.TotalSeconds * 7 % 30) : -999;
        var sig = rx ? 5 - (-55 - rssi) / 8 : 0;
        var p25 = sys.IsTrunked ? (rx ? "PT1" : "Data") : "None";
        lines.Add($"""<Property F="Off" VOL="{_volume}" SQL="{_squelch}" Sig="{sig}" Att="Off" Rec="Off" KeyLock="Off" P25Status="{p25}" Mute="{(rx ? "Unmute" : "Mute")}" Backlight="100" A_Led="Off" Dir="Up" Rssi="{rssi}" />""");
        lines.Add("<ViewDescription>");
        if (!shown && sys.IsTrunked) lines.Add("""<OverWrite Text="ID Scanning..." />""");
        lines.Add("</ViewDescription>");
        lines.Add("</ScannerInfo>");
        return string.Join("\r", lines) + "\r";
    }

    /// <summary>The sub-audio as the simulated SDS reports it in SAD ("C156.7Hz", "D023N", "NAC 293h"). The real format is [verify].</summary>
    public static string Sad(string? tone) => SubAudio.Parse(tone) switch
    {
        { Kind: SubAudioKind.Ctcss } t => $"C{t.Hz.ToString("0.0", CultureInfo.InvariantCulture)}Hz",
        { Kind: SubAudioKind.Dcs } t => $"D{t.Value:D3}N",
        { Kind: SubAudioKind.Nac } t => $"NAC {t.Value:X3}h",
        _ => "None",
    };

    /// <summary>Quick Search Hold, shaped after the BCDx36HP specification's SrchFrequency element.</summary>
    private string HeldStatusXml(SimActivity a)
    {
        var rx = a.Receiving;
        // The tone is decoded while the squelch is open; a control channel's NAC is always there.
        var sad = rx || a.Channel.Digital ? Sad(a.Channel.Tone) : "None";
        var rssi = rx ? -58 : a.Channel.Digital ? -62 : -999;
        var p25 = !a.Channel.Digital ? "None" : rx ? "PT1" : "Data";
        string[] lines =
        [
            """<?xml version="1.0" encoding="utf-8"?>""",
            """<ScannerInfo Mode="Quick Search Hold" V_Screen="quick_search">""",
            $"""<SrchFrequency Avoid="Off" Freq="{Mhz(a.Channel.FrequencyHz)}" Mod="{a.Channel.Modulation}" Hold="On" SAD="{sad}" IFX="Off" />""",
            $"""<Property F="Off" VOL="{_volume}" SQL="{_squelch}" Sig="{(rx ? 4 : 0)}" Att="Off" Rec="Off" KeyLock="Off" P25Status="{p25}" Mute="{(rx ? "Unmute" : "Mute")}" Backlight="100" A_Led="Off" Dir="Up" Rssi="{rssi}" />""",
            "<ViewDescription>",
            "</ViewDescription>",
            "</ScannerInfo>",
        ];
        return string.Join("\r", lines) + "\r";
    }

    private IEnumerable<string> GltPages(string[] parts)
    {
        static string Page(int no, bool eot, IEnumerable<string> items) =>
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r<GLT>\r" + string.Concat(items.Select(i => "  " + i + "\r")) +
            $"  <Footer No=\"{no}\" EOT=\"{(eot ? 1 : 0)}\"/>\r</GLT>\r";

        // Like the real scanner, a long list streams as several pages after one request (EOT="1" on the last).
        static IEnumerable<string> Pages(List<string> items, int perPage = 2)
        {
            if (items.Count == 0) { yield return Page(1, true, []); yield break; }
            var pages = (items.Count + perPage - 1) / perPage;
            for (var p = 0; p < pages; p++) yield return Page(p + 1, p == pages - 1, items.Skip(p * perPage).Take(perPage));
        }

        var type = parts.Length > 1 ? parts[1].Trim().ToUpperInvariant() : "";
        uint? arg = parts.Length > 2 && uint.TryParse(parts[2], out var x) ? x : null;
        var systems = Lists.SelectMany(l => l.Systems).ToList();
        var depts = systems.SelectMany(s => s.Departments.Select(d => (s, d))).ToList();

        var items = type switch
        {
            "FL" => Lists.Select((l, i) =>
                $"""<FL Index="{l.Index}" Name="{A(l.Name)}" Monitor="{(l.Monitor ? "On" : "Off")}" Q_Key="{i + 1}" N_Tag="None" />""").ToList(),
            "SYS" => Lists.Where(l => l.Index == arg).SelectMany(l => l.Systems).Select(s =>
                $"""<SYS Index="{s.Index}" Name="{A(s.Name)}" Avoid="Off" Type="{(s.IsTrunked ? "P25 Trunk" : "Conventional")}" Q_Key="None" N_Tag="None" />""").ToList(),
            "DEPT" => systems.Where(s => s.Index == arg).SelectMany(s => s.Departments).Select(d =>
                $"""<DEPT Index="{d.Index}" Name="{A(d.Name)}" Avoid="Off" Q_Key="None" />""").ToList(),
            "SITE" => systems.Where(s => s.Index == arg && s.IsTrunked).Select(s =>
                $"""<SITE Index="{s.SiteIndex}" Name="{A(s.SiteName!)}" Avoid="Off" Q_Key="None" />""").ToList(),
            "CFREQ" => depts.Where(p => p.d.Index == arg).SelectMany(p => p.d.Channels).Where(c => !c.IsTalkgroup).Select(c =>
                $"""<CFREQ Index="{c.Index}" Name="{A(c.Name)}" Avoid="Off" Freq="{Mhz(c.FrequencyHz)}" Mod="{c.Modulation}" SvcType="{A(c.Service)}" N_Tag="None" />""").ToList(),
            "TGID" => depts.Where(p => p.d.Index == arg).SelectMany(p => p.d.Channels).Where(c => c.IsTalkgroup).Select(c =>
                $"""<TGID Index="{c.Index}" Name="{A(c.Name)}" Avoid="Off" TGID="{c.Tgid}" AudioType="Digital" SvcType="{A(c.Service)}" N_Tag="None" />""").ToList(),
            _ => [],
        };
        return Pages(items);
    }
}
