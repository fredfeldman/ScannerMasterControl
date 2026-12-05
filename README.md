<img src="docs/icon.png" width="64" align="right" alt="" />

# Scanner Master Control

A Windows app to control, monitor, log and record **Uniden SDS100, SDS150 and SDS200** scanners from your PC, including several scanners at once. It also works with other Uniden models (including the HomePatrol-1), with Icom, AOR, Whistler, GRE/RadioShack and Alinco receivers, with Kenwood and Yaesu radios used as receivers, and with any radio or SDR program reachable through hamlib's rigctl protocol (see [Supported scanners](#supported-scanners)).

![Overview with two scanners side by side](docs/app-phase4-overview.jpg)

## Features

- **Live display:** mirrors the scanner's screen (system, department, channel, talkgroup, unit ID, frequency, site, signal and RSSI) with an RX light while audio is open.
- **Remote control:** keypad, soft keys, knob, volume and squelch, plus a raw command console.
- **Call log:** every transmission is saved to a local database with talkgroup, unit, duration and signal. You can search it and export it to CSV.
- **Audio:** the SDS200 network stream or any PC line-in. Recordings are saved one WAV per call and can be played back from the log.
- **Favorites browser:** explore the scanner's favorites lists, systems, departments, sites, talkgroups and frequencies, read live from the scanner, and hold, avoid or jump to them.
- **Talkgroup and unit names:** name talkgroup and unit IDs, and get a Windows alert when a watched one is heard.
- **Uploads:** send recorded trunked calls to rdio-scanner, OpenMHz or Broadcastify Calls.
- **Multiple scanners:** an Overview tab with a live tile for each scanner and a combined call log.
- **Web remote access:** control, monitor and listen live from a phone, tablet or another PC on your network, in any browser.
- **Frequency lists:** keep your own lists, import and export CSV, copy favorites lists from the scanner, and write lists to its microSD card.
- **Signal finder:** sweep a band with an SDR (HackRF, RTL-SDR, or SoapySDR radios such as a bladeRF), see the spectrum and waterfall, find the frequencies in use, and add them to a frequency list for the scanner.
- **APRS decoder:** decodes APRS / 1200-baud packet from the scanner's audio, live or from recordings, with a packet log, a list and map of stations heard, and an optional receive-only iGate to APRS-IS.
- **Card backup and restore:** save and restore the scanner's favorites and settings, and export or import the app's scanner profiles.
- **Robust connection:** it reconnects automatically after a USB unplug or network drop, and releases the scanner cleanly when you close it.

## Getting started

1. Download the latest `ScannerMasterControl-<version>-win-x64.zip` from Releases and unzip it anywhere. Nothing needs installing (64-bit Windows 10/11).
2. Connect the scanner by USB. On the scanner's USB prompt, choose **Serial Port** (not *Mass Storage*).
   - For an SDS200 on your network, choose **Network** and press **Find**, or type its IP address.
3. Run `ScannerMasterControl.exe`. The Uniden COM port is picked automatically. Press **Connect**.

### Scanner tabs

| Area | What it does |
|---|---|
| Connection bar | Name, USB or Network, COM port, SDS200 IP (**Find** searches your LAN), **Options**. Beside it, what's switched on (e.g. "Recording · Sticky calls") |
| Options | Opened with the **Options** button. **Audio:** **Record calls**, recordings folder, **Listen** through the PC speakers, **Decode APRS**. **Call log:** **Sticky calls within [2] s**. **Display:** **Sticky display**. **Connection:** status update interval (change it while disconnected) |
| Audio bar | Audio source and its status |
| Display | Live mirror of the scanner. Badges show HOLD, AVOID, REC, ATT and KEY LOCK. **Sticky display** keeps the last call shown between calls, marked **SCANNING · last call** with its time, until the next call |
| Keys | Click = press, right-click = long press |
| Call log | This scanner's calls. Filter by channel, department, system, TGID, unit or service. **Export CSV…** writes everything that matches. ▶ plays a recording. **Sticky calls** (under **Options**) keeps a conversation on one line and one recording: see below |
| Lists | **Load favorites lists**, then expand nodes to load systems, departments, sites, talkgroups and frequencies. Right-click a system, department or channel to **Hold here**, **Avoid** or **Stop avoiding**, or a channel to **Jump here and scan on**. Shows favorites quick keys |
| Console | Send any command (e.g. `MDL`, `GLT,SYS,14`) and see every reply |

**Sticky call log:** normally every transmission is a line of its own. With **Sticky calls within** ticked under **Options**, a transmission on the same system and the same talkgroup or channel, starting before the scanner's delay time has run out, updates the last line instead: end time, length (first key-up to last), strongest RSSI, and all the unit IDs that talked. A different talkgroup or channel always starts a new line. Set the box to your scanner's delay time (the scanner doesn't report it). On analog channels with a CTCSS/DCS tone, a key-up first seen before the tone is decoded still counts as the same channel. The line has one recording, with the gaps between key-ups left out, and is saved to the call log when it closes.

**Overview** shows every scanner at a glance and all calls combined. **Add scanner** creates another tab, and the × on a tab removes that scanner. Its logged calls are kept.

**Simulated scanners:** on the Overview tab, pick a model beside **Add simulator** and press it to add a made-up scanner that needs no hardware. Every supported family has one (SDS100, SDS200, BCD436HP, BCD536HP, BCD996P2, BCD325P2, BC125AT, SDS150, HomePatrol-1, IC-R8600, IC-R30, AR-DV1, TRX-1, TRX-2, PSR-500, PSR-600, TS-590SG, TH-D74, FT-991A, FT-817, VR-5000, DJ-X100, DX-R8, rigctld, gqrx, SDR++), and each speaks its own model's protocol. Press **Connect** on its tab. Its systems, calls, unit IDs and audio (including APRS packets) are invented, so you can try the display, call log, lists, recording and the APRS decoder. Simulated calls are logged like real ones; remove the tab when you're done.

### Frequency lists

The **Frequency lists** tab keeps your own channel lists, saved automatically.

| Task | How |
|---|---|
| New list / edit | **New**, then **Add channel** and type in the grid (frequency in MHz). Rename it in the box above the grid. |
| Import a CSV | **Import file…**. Columns are matched by header: Frequency (or Freq), Name (or Alpha Tag), System, Department, Type, TGID, Modulation (or Mode), Service (or Tag), Avoid, Notes. RadioReference CSV exports work. |
| Export | **Export…** to CSV (opens in Excel) or `.smclist.json` |
| Copy from the scanner | Connect the scanner, then **Load favorites lists**, pick one, and **Copy to My lists** |
| Scanner card | Set the scanner's USB mode to **Mass Storage** (or put the card in a reader), then **Find card** |
| Back up / restore the scanner | **Back up…** saves favorites lists and settings (`profile.cfg`) to a .zip. **Restore…** puts them back after backing up the current state. The database and recordings are left alone. |
| Write a list to the scanner | Select a list, then **Write selected list to card…**. It's added as a new favorites list (conventional channels only) and the card is backed up first. Switch the scanner back out of Mass Storage mode afterwards. |

**Writing to the card:** the app copies the file layout from a conventional favorites list already on your card, such as an FRS/GMRS list. It changes only names, frequencies, modulation, avoid and tone (CTCSS, DCS or P25 NAC, written as the scanner writes them), and clears location limits. If the card has no conventional list to copy from, it refuses. Backups are kept in `%LocalAppData%\ScannerMasterControl\card-backups`.

**Scanner profiles:** on the Overview tab, **Export profiles…** saves the app's scanner setups (connection, audio and recording options) to a `.smcprofiles.json` file, and **Import profiles…** adds them on another PC.

### Signal finder

The **Signal finder** tab sweeps a band with a software-defined radio and lists the frequencies in use, so you can put them in the scanner.

1. Choose a **Source**:
   - **HackRF**: sweeps 1 MHz-6 GHz very quickly through libhackrf. Needs `hackrf.dll`, which comes with the [HackRF tools](https://github.com/greatscottgadgets/hackrf/releases), PothosSDR or radioconda, and the HackRF's USB driver. With several HackRFs plugged in, press **Refresh** and choose one under **Device**. Its firmware must be recent enough to sweep (USB API 1.04 or later).
   - **HackRF (hackrf_sweep)**: runs `hackrf_sweep` from the HackRF tools instead.
   - **bladeRF**: a bladeRF 2.0 micro (about 63 MHz-6 GHz) or an original bladeRF (about 293 MHz-3.8 GHz) through libbladeRF. Needs `bladeRF.dll`, which comes with the [bladeRF software](https://www.nuand.com/win_installers/) (installed to `C:\Program Files\bladeRF\x64`), PothosSDR or radioconda, and the FPGA image loaded (the Nuand installer sets that up). Use **Gain** (about -15 to 60 dB; start near 30). **Device** and **Refresh** pick one when several are plugged in.
   - **RTL-SDR**: needs `rtl_power` from the rtl-sdr tools. About 24-1766 MHz, slower.
   - **SoapySDR**: needs `soapy_power` (from the PothosSDR or radioconda installs). Works with any SoapySDR radio, such as a bladeRF, Airspy or SDRplay.
   - **Recorded sweep (CSV file)**: replays a `hackrf_sweep` or `rtl_power` CSV.
   - **Simulated**: a made-up sweep that follows the simulated SDS200, for trying the tab without hardware.

   The app looks for the DLL or program in **Tools folder** if you set one, then on PATH, then in the usual install folders.
2. Pick a **Band** (or type the range in MHz) and a bin width. Bins of 5 kHz or less separate neighbouring channels; wider bins sweep faster.
3. Press **Start**. The summary line under the list shows the sweep rate. The top pane shows the latest sweep (blue), the average (green) and the max hold (orange), with a waterfall below. Marks along the top are the found signals: green new, blue already in one of your lists, grey ignored. Click one to select it.
4. **Found signals** lists each signal on its channel, with a suggested name, band, mode, bandwidth, peak, SNR, hits, how busy it is and time on air. Hints say if it looks like broadcast, a control channel or carrier, or voice traffic. Let it run for a while: busy channels show up quickly, quiet ones need minutes.
5. The **Activity** column shows when each signal was on the air over the time the sweep watched, on the same scale for every row. Select a signal to see its timeline, how many times it came on and for how long, and a **busy by hour** chart. Leave a sweep running overnight to see which channels are used at which times of day.

**On the spectrum:** turn the mouse wheel, double-click, or drag across a range to zoom in, and right-click to see the whole sweep again. The dashed pink line is the **threshold**: a signal must rise above it to be found. Drag it up or down, use the **Threshold** slider, or press **Auto** to set it from the noise. The list follows straight away. **Sweep this range** makes the zoomed part the new range. Ticks along the frequency axis are the channels already in your frequency lists. If an orange bar warns of overload, lower the gain (and turn the HackRF amp off): an overloaded receiver shows signals that aren't really there.

**Band plans** decide how found signals are snapped to channels and named, and which bands are offered. United States, Canada, United Kingdom, Europe (CEPT) and Australia are built in. To add your own, press **Edit…** beside **Band plan**: it opens the band plan folder, and the first time it puts `My band plan.json` there, a copy of the chosen plan to change. Frequencies are in MHz and channel spacing in kHz:

```json
{
  "name": "My band plan",
  "segments": [ { "name": "Marine VHF", "lowMHz": 156.0, "highMHz": 157.45, "rasterKHz": 25, "offsetMHz": 156.0, "modulation": "FM", "service": "Marine" } ],
  "presets":  [ { "name": "Marine and weather 156-163 MHz", "startMHz": 156, "stopMHz": 163 } ],
  "channels": [ { "mhz": 156.8, "name": "Marine 16" } ]
}
```

Where segments overlap, the narrowest one wins. Plans are also read from a `bandplans` folder next to the exe.

| Task | How |
|---|---|
| Put signals on the scanner | Select them (edit the name if you like), choose a list in **Add to**, press **Add to list**. Then, on **Frequency lists**, use **Write to SD card**. |
| Hide birdies and broadcast | Select them and press **Ignore**. They stay ignored in later sweeps; untick **Hide ignored** to see them. |
| Only see what you don't have | Tick **New only** |
| Save the results | **Export CSV…**. Every sweep that finds something is also kept: choose it under **Saved sweeps** and press **Open** |
| Program another radio | On **Frequency lists**, **Export…** and choose **CHIRP CSV**. Open the file in CHIRP and copy the channels into your radio. Tones go in as TSQL (CTCSS) or DTCS (DCS). |
| Find out what a signal is | Connect a scanner, select the signal, choose the scanner under **Identify with** and press **Listen on scanner** (see below) |

**Compare with an earlier sweep:** run a sweep (or open a saved one), choose an earlier sweep of the same band under **Compare with**, and press **Compare**. The **Change** column marks each signal **New**, **Gone** (greyed), busier, quieter, stronger, weaker, or with a different tone, and the line under the grid counts them. Tick **Changes only** to see just those. This is a quick way to spot new users of a band from one week to the next.

**Report:** **Report…** saves the sweep you're looking at as a single web page with the spectrum (or, for a saved sweep, a map of the signals), activity by hour, systems, changes and the full signal table with when each signal was on. It opens in your browser, and you can print it or send it to someone.

**Put a found system on the scanner:** choose a possible trunked system under **Show**. **Add system to list** puts its channels in a frequency list as conventional channels, with the control channel set to avoid. **Write system to card…** writes it to the scanner's SD card as a trunked system with ID Search on, so the scanner follows the control channel and finds the talkgroups itself. Pick P25 or Motorola in the dialog; P25 is suggested when the scanner heard it as digital. The card is backed up first, and it needs one trunked system already on it to copy the file layout from.

**Classify signals with the SDR:** press **Classify** (beside **Report…**) to have the SDR record 1.5 seconds of the selected signals, or every signal shown, and work out what each is: P25 with its NAC (and whether it's a control channel), DMR with its colour code, NXDN, other FSK by baud rate, analog FM with its CTCSS tone, AM, broadcast FM or a bare carrier. The answer goes in the **SDR heard** column, and tones and NACs fill in an empty Tone. No scanner is needed. It works with a HackRF, bladeRF or RTL-SDR source (and Simulated); a running sweep pauses while the SDR records.

**Listen with the SDR:** select a signal and press **Listen** on the **Listen with SDR** row to hear it through the PC's speakers, with no scanner. **Auto** picks AM, FM or wide FM from the band and from what Classify heard, or you can choose one. The **Squelch** slider sets how far over the noise a signal must be to be heard (0 leaves it open). Tick **Record** to save each transmission as a WAV file in the SDR folder inside your recordings folder; the newest one plays with **Play clip**. A running sweep pauses while you listen. Digital voice (P25, DMR, NXDN) can't be decoded and sounds like noise.

**Scan with the SDR:** on the **Listen and scan with SDR** tab, press **Scan** to have the SDR scan the selected signals (two or more) or every signal shown. It stops on each one in use, plays it and carries on after 2 seconds of quiet, as a scanner does. **Skip** moves on, **Hold** stays, **Lock out** leaves a signal out until **Unlock all**, and **Priority** makes the selected signal the priority channel. A log lists what it stopped on, and with **Record** ticked each stop is saved. Continuous signals such as broadcast stations and control channels would hold the scan, so lock them out or ignore them first.

**Look signals up in RadioReference:** with a RadioReference Premium subscription, press **Account…** beside **Look up** and enter your RadioReference username and password, the program's API key and your ZIP code (**Test** checks them). The password and key are stored encrypted for your Windows account. **Look up** searches your county (then the state) for the selected signals, or every signal shown, and puts what it finds in a **RadioReference** column. It also fills in names and tones you haven't changed. A possible trunked system is matched to the real system and site whose frequencies hold its control channel. **Write system to card…** then writes the real name and type, all the site's frequencies and the system's talkgroups (encrypted ones set to avoid, or left out). Lookups are kept for two weeks; tick **Ask again** to refresh them. The API key comes from RadioReference for this program: apply at https://www.radioreference.com/account/api/apply.

**Alerts:** tick **New signals** to get a Windows notification when a sweep finds a signal that isn't in your lists, and **Gone quiet** to hear when a signal that's on all the time (such as a control channel) stops for 2 minutes. **SNR at least** and **bands** (for example "800 MHz, UHF") keep them to what matters, and **Sound** adds a beep. Each frequency alerts once until **Reset**. Together with **Repeat** this watches a band unattended and tells you when something changes. Clicking a notification brings the program back.

**Find control channels and trunked systems:** signals on almost all the time get a hint saying what they probably are: a likely trunking control channel (steady, 6-30 kHz wide, in a land-mobile band), a birdie or carrier, data, or a broadcast. Each likely control channel is grouped with the signals that come and go near it as a possible trunked system. The **System** column and the line under the grid show the groups, and **Show** narrows the grid to the continuous signals, the likely control channels or one system. Confirm a control channel with **Listen on scanner**: it's digital and never stops. Narrow bins (2.5 kHz) tell a carrier from a control channel best.

**Repeat on a schedule:** to watch a band unattended, set **Repeat: sweep for** (minutes per run), **starting every** (minutes from one run's start to the next; the same number runs them back to back) and, if you like, **between** two times of day such as 22:00 and 06:00, then press **Repeat**. Each run is saved as its own sweep and compared with the run before, so new, gone and changed signals are marked as they show up, and the log beside the button lists every run with what changed. **Stop** ends the current run and the schedule. The program has to stay open (the computer mustn't sleep), and the last 500 sweeps are kept.

**Identify everything at once:** **Identify all new** listens to every new signal not yet identified, one after another, starting with those on the air now and then the busiest. Where nothing is heard it comes back later, up to 3 tries. With several signals selected it does just those. Tick **Keep going** to leave it running with the sweep, for example overnight: it identifies new signals as they're found, until you press **Stop**.

**Identify with a scanner:** an SDR sweep shows where the signals are, but not their tone or whether they're digital. **Listen on scanner** holds a connected scanner on the selected signal (quick search hold on Uniden scanners) for up to the time set beside it, and fills in **Tone** (CTCSS, DCS or P25 NAC) and **Scanner heard** (how long the squelch was open, digital or not, mode, signal strength). It stops early once the tone is clear. The scanner stays on the frequency afterwards so you can keep listening; set it scanning again when you're done. If the scanner's tab has **Record calls** on, **Play clip** plays the recording. **Add to list** takes the tone into the frequency list. For the tone to be detected, the scanner's own search settings may need CTCSS/DCS search turned on.

| Scanner | Listen on scanner |
|---|---|
| SDS100/150/200, BCD436HP/536HP | Tunes (QSH) and reads tone or NAC |
| BCD996XT/P2, BCD396XT, BCD325P2 and other older Uniden models with quick search | Tunes (QSH) and reads tone or NAC |
| Icom, AOR, Kenwood TS, Yaesu CAT, FT-817/857/897, rigctld, gqrx, SDR++ | Tunes; reports frequency, mode and signal, not tones |
| BC125AT and other models without quick search, HomePatrol-1, Whistler, GRE/PSR, Alinco, VR-5000, Kenwood TH | Can't be tuned from the PC |

**Gain:** for the HackRF, LNA 16 dB and VGA 20 dB are a good start. Leave **Amp** off near strong transmitters: too much signal can damage the receiver. **Threshold** is how far above the noise floor a signal must be to count (10 dB by default).

### APRS

The **APRS** tab decodes APRS (1200-baud AFSK packet radio) from scanner audio.

1. On a scanner's tab, choose an audio source and tick **Decode APRS**. The audio bar shows how many packets have come in.
2. Hold the scanner on the APRS frequency (**144.390 MHz** in North America, 144.800 MHz in Europe). If the scanner keeps scanning, packets get cut off.
3. Packets appear in the **APRS** tab: positions (including Mic-E and compressed), weather, objects and items, messages and status. **Stations heard** shows the latest from each station.

| Task | How |
|---|---|
| Decode a recording | **Decode audio files…** (WAV or MP3, such as the app's call recordings) |
| See where a station is | Select it, then **Show on map** (OpenStreetMap) or **aprs.fi** |
| Search | Type a callsign, path or text in the filter box |
| Save | **Export CSV…**, or **Export KML…** for the stations and their tracks (Google Earth). Packets are kept in `aprs.db` beside the call log. |
| See every station at once | The **Map** tab beside **Stations heard**: wheel to zoom, drag to move, double-click to fit |

**iGate:** tick **iGate to APRS-IS** and enter your amateur radio callsign to pass the packets you hear to the APRS-IS network, so they show on aprs.fi. The passcode is worked out from the callsign. Give a position (latitude, longitude) and the iGate beacons it every 30 minutes. It only receives; nothing is transmitted. Only licensed amateurs may run an iGate.

**Audio quality:** both audio sources work. The SDS200 network stream is 8 kHz; the decoder upsamples it to 16 kHz internally. Line in is captured at 16 kHz. Set the scanner's volume so the audio doesn't clip. Only 1200-baud packet is decoded; 9600-baud packet needs unfiltered receiver audio, which the SDS doesn't provide.

### Web remote access (phone, tablet, PC)

<img src="docs/remote-phone.jpg" width="220" alt="Remote on a phone" /> <img src="docs/remote-tablet.jpg" width="330" alt="Remote on a tablet" />

1. In the **Overview** tab, tick **Web remote access › On**. The panel shows the address (e.g. `http://192.168.1.20:8088/`), an access code and a QR code.
2. On your phone, **scan the QR code**. It opens the page and signs in. On other devices, open the address and type the access code.
3. The first time, **Windows Firewall asks whether to allow the app**. Allow it on **Private networks**, or other devices can't connect.

The page shows the live display (or tiles for every scanner), with keys, volume and squelch, and the call log with search and playback of recorded calls:
- **Keys:** tap = press, hold = long press.
- **On a PC:** number keys for the keypad, ← → for the knob, Space for knob push.
- **Listen live:** press **Listen live** to hear the scanner in the browser, about a quarter of a second behind. It needs an audio source on the scanner's tab.
- **Tune:** type a frequency in MHz (and a mode, if you like) to hold the scanner there.
- **Home screen:** add it to your phone's home screen for a full-screen app.

**Security:**
- Remote access is off until you turn it on.
- Each browser signs in with the code and stays signed in for 30 days. **New code** signs everyone out.
- Five wrong codes lock that device out for a minute.
- The page has no raw command console.
- It's meant for your **local network**: don't forward the port to the internet. To reach it from outside, use a VPN (such as WireGuard or Tailscale).
- A second, **listen-only code** (Overview tab) lets people watch and listen without pressing keys, changing volume or tuning.

### Audio

- **SDS200 network stream (RTSP):** `rtsp://<ip>:554/au:scanner.au`. It needs the SDS200 on your network and nothing else streaming from it (such as ProScan or VLC).
- **Line in:** any Windows recording device. Cable the scanner's speaker/line out to the PC. This works for the SDS100 too.
- **Record calls** writes `yyyy-MM-dd\HHmmss_<channel>_TG<tgid>.wav`, including 0.75 s of audio from just before the call was detected.

### Where your data lives

| | Normal | Portable mode |
|---|---|---|
| Settings | `%AppData%\ScannerMasterControl\settings.json` | `data\settings.json` |
| Call log | `%LocalAppData%\ScannerMasterControl\calls.db` | `data\calls.db` |
| APRS packets | `%LocalAppData%\ScannerMasterControl\aprs.db` | `data\aprs.db` |
| Saved sweeps (Signal finder) | `%LocalAppData%\ScannerMasterControl\signals.db` | `data\signals.db` |
| Band plans (Signal finder) | `%LocalAppData%\ScannerMasterControl\bandplans\` | `data\bandplans\` |
| Talkgroup and unit names | `%LocalAppData%\ScannerMasterControl\ids.json` | `data\ids.json` |
| Logs | `%LocalAppData%\ScannerMasterControl\logs\` | `data\logs\` |
| Recordings | `Music\ScannerMasterControl\` | `data\recordings\` |

**Portable mode:** rename `portable.txt.example` to `portable.txt` next to the exe. Everything is then kept in a `data` folder beside it, which suits a USB stick.

## Supported scanners

Choose the **scanner type** at the left of a tab's connection bar, then the COM port (and, except for Uniden SDS, the baud rate). For **Hamlib rigctld / SDR**, enter the server's address instead.

| Scanner type | Models | What works |
|---|---|---|
| Uniden SDS / HomePatrol | SDS100, SDS150, SDS200, BCD436HP, BCD536HP | Everything: display, keys, volume and squelch, favorites browser, network control and audio (SDS200) |
| Uniden HomePatrol-1 | HomePatrol-1 (firmware 2.02 or later with the Extreme upgrade) | System, department, channel, frequency or talkgroup, unit ID, signal, volume and squelch (0-15). Keys: **H** holds the channel, **<**/**>** step channels, **L** avoids, **S** goes back to scanning. |
| Uniden (older models) | BCD996P2/XT, BCD396XT, BCD325P2, BC125AT, UBC125XLT, UBC126AT, BC75XLT and similar | Display (system, group, channel, frequency or talkgroup, signal), keys, volume and squelch, call log, recording |
| Icom (CI-V) | IC-R8600, IC-R30, IC-R9500, IC-R75, IC-R20 and others | Frequency, mode, S-meter, squelch state, volume (AF gain) and squelch, **S** starts and **H** stops a scan. The receiver's CI-V address is found automatically; set the baud rate to match its CI-V setting. |
| AOR | AR-DV1, AR5001D, AR5700D, AR8200, AR8600 | Frequency, mode (including digital modes on the AR-DV1), memory channel names, signal and squelch state. Volume and squelch on the AR-DV1 and AR5001D/AR5700D. The receiver's front panel is locked while connected and released on disconnect. AR8200/AR8600: 9600 baud (the app uses the 8N2 line setting they need). |
| Whistler | TRX-1, TRX-2, WS1080, WS1088, WS1095, WS1098, RadioShack Pro-18 and Pro-668 | Scan list, object, talkgroup and radio ID from the screen, frequency, signal, keys. The protocol has no volume or squelch commands. |
| GRE / RadioShack PSR | GRE PSR-500 and PSR-600, RadioShack Pro-106, Pro-197, Pro-651, Pro-652, Whistler WS1040 and WS1065 | The scanner's 4-line screen (system, group, channel, frequency or talkgroup), frequency, signal, keys (scan, pause, function, lockout, enter, program, digits). Handheld or mobile is told apart automatically. No volume or squelch commands. |
| Kenwood | TS-480, TS-590S/SG, TS-890S, TS-990S, TS-2000 (CAT); TH-D74, TH-D75 (TH-D72, TH-F6A partly) | Frequency, mode, S-meter, squelch open (BUSY), volume (AF gain) and squelch. On the TS models the **<** and **>** knob keys step the VFO. Set the baud rate to the radio's COM/USB setting (9600 on the handhelds). |
| Yaesu (CAT) | FT-991/991A, FT-710, FT-891, FT-450D, FTDX10, FTDX101D/MP, FTDX3000 and others | Frequency, mode (including C4FM), S-meter, squelch open (BUSY where the radio has it, otherwise from the S-meter), volume (AF gain) and squelch; **<** and **>** step the VFO. Set the baud rate to the radio's CAT RATE menu. |
| Yaesu (5-byte CAT) | FT-817/818, FT-857, FT-897, VR-5000 | FT-817/857/897: frequency, mode, S-meter and squelch state (no volume or squelch commands; the three models are reported as one). VR-5000: signal and squelch state only, because its CAT has no frequency read. |
| Alinco | DJ-X100, DX-R8 | Frequency (and mode on the DX-R8) only: Alinco's commands have no signal or squelch read, so calls aren't detected or logged. Volume and squelch can be set on a DJ-X100 with firmware 1.00. DJ-X100: 115200 baud. The DJ-X11's commands aren't published. |
| Hamlib rigctld / SDR (network) | Any radio hamlib supports, through `rigctld` (port 4532); gqrx (port 7356); SDR++'s rigctl server (port 4532) | rigctld: frequency, mode, signal, squelch open (DCD) where the radio has it, volume and squelch. gqrx: frequency, mode, signal in dBFS, squelch open when the signal is above gqrx's squelch level, volume and squelch. SDR++: frequency and mode only, so calls aren't detected. Enter `host:port` as the server, e.g. `127.0.0.1:4532`. |

The Kenwood and Yaesu drivers only read the radio and change receive settings: they send nothing that transmits, and DTR is held off on their port. Still leave the radio's "PC keying"/"PTT via DTR/RTS" options off.

For every type, calls are logged and recorded, and APRS can be decoded, from line-in audio. The favorites browser and **Copy to My lists** need a Uniden SDS or HomePatrol.

**Not yet tested on hardware:** every type except the SDS200. The drivers follow the makers' published command lists (and hamlib for AOR, Kenwood and Yaesu; the PSR-500 manual for GRE; HPe-rc for the HomePatrol-1), and each one is tested against a simulator of that protocol.

## Troubleshooting

| Problem | Fix |
|---|---|
| No COM port / "no reply to MDL" | On the scanner's USB prompt choose **Serial Port**. Mass Storage mode has no remote control. |
| "COM6 is in use by another program" | Close ProScan, Sentinel or any terminal using the port. Only one program can open it at a time. |
| Network: Find shows nothing | The PC and the SDS200 must be on the same subnet. Check the IP on the scanner (Menu › Settings › Network). |
| Stuck on "Connecting…" / "not accepting data" / "did not open within 5 s" | The scanner's USB connection has hung. Unplug and reconnect the USB cable, or restart the scanner. |
| Phone can't open the web remote | Allow ScannerMasterControl in Windows Firewall for Private networks. The phone must be on the same Wi-Fi/LAN. Try the other addresses listed under the QR code. |
| "refused the RTSP connection" | Another client may be streaming, or the scanner's audio server is stuck. Close other clients, or unplug the scanner's power for a few seconds. |
| Icom, AOR, Kenwood, Yaesu, older Uniden or Whistler: "no reply" | Check the scanner type and baud rate. Icom: the CI-V baud rate is in the receiver's settings, and CI-V Transceive can stay on. Whistler: the scanner must not be in a menu. Yaesu FT-817/857/897: CAT rate is a menu setting (4800, 9600 or 38400). HomePatrol-1: choose **Serial Port** on the scanner's USB prompt; it needs the Extreme upgrade. |
| rigctld / gqrx / SDR++: "no answer" or "actively refused" | Start the server first: `rigctld -m <model> -r COM5` for a radio, **Tools › Remote control** in gqrx (it only allows 127.0.0.1 unless you add your PC under its settings), or the **Rigctl Server** module in SDR++ (press Start). Check the port, and allow it in the firewall if the server is on another PC. |
| Something went wrong | The app keeps running and saves a `crash-*.log` in the logs folder. Daily `app-*.log` files record connections and errors (14 days are kept). |

## smc-probe (diagnostics)

`smc-probe.exe` is a command-line tool for testing and capturing scanner traffic. Run `smc-probe help` for every option.

| Command | Purpose |
|---|---|
| `smc-probe ports` | List COM ports and mark the Uniden ones |
| `smc-probe discover` | Find SDS200s on the network |
| `smc-probe info --port COM6` | Snapshot of read-only queries, saved to `captures\` |
| `smc-probe monitor --port COM6 --duration 120` | Record the live status stream |
| `smc-probe soak --port COM6` | Long-running connection test with a call log; try unplugging USB |
| `smc-probe audio --host <ip>` | Record 10 s of the SDS200 network audio to a WAV |
| `smc-probe send --port COM6 MDL "GLT,FL" --listen 5` | Send commands and print replies |
| `smc-probe simulate --model SDS100` | A simulated SDS100, SDS150, SDS200 (the default), BCD436HP or BCD536HP on `udp://127.0.0.1:50536`, for testing over the network path |

`--host <ip>` works in place of `--port` for the SDS200 over the network. The `captures\` output includes GPS position and your list names, so keep it private.

## Status and known limits

The app was tested on an **SDS200, firmware 1.23.01**, over USB and the network. The following are **not yet confirmed on hardware**:
- SDS200 network audio. The scanner tested refused RTSP after its first connection; the client is tested against a simulated server.
- Line-in recording on real scanner audio.
- The Signal finder with real SDR hardware (HackRF, bladeRF, RTL-SDR, SoapySDR). It is tested with simulated sweeps, the tools' CSV format, synthetic HackRF sweep data, and a simulated bladeRF timeline. The overload warning's clipping level comes from the app's own FFT scaling and still needs checking with real radios.
- **Listen on scanner** on a real scanner: the SDS's QSH frequency format and how it reports a detected tone come from Uniden's documentation for the BCDx36HP and older models, and the other radios' tune commands from their published command sets and hamlib.
- APRS decoding on real scanner audio. The decoder is tested with generated signals, including noise, de-emphasis and 8 kHz audio.
- An SDS100, and every non-SDS scanner type (see [Supported scanners](#supported-scanners)).
- Key codes other than Func.
- Switching favorites quick keys from the app.

- Hold, avoid and jump in the favorites browser (HLD, AVD and JPM, from Uniden's specification).
- The native RTL-SDR source, uploads to the live call services, and the iGate on the live APRS-IS network.

See [CHANGELOG.md](CHANGELOG.md) and [DESIGN.md](DESIGN.md).

## Building from source

Requires the .NET 10 SDK on Windows.

```powershell
dotnet build
```
```powershell
dotnet test
```
```powershell
.\build\publish.ps1
```

`publish.ps1` runs the tests, then builds both programs as self-contained single-file executables and writes `dist\ScannerMasterControl-<version>-win-x64.zip`. The version is set in `Directory.Build.props`.
