# Design

This document covers how Scanner Master Control is built and what has been learned about the Uniden SDS protocol. [PLAN.md](PLAN.md) has the original plan and the history of each phase.

## Projects

```
Uniden.Transport   net10.0           bytes in/out: SerialTransport, UdpTransport, UnidenFramer, UnidenLink, discovery
Uniden.Protocol    net10.0           pure: ScannerInfo, GltReply, PlainReply/Replies, UnidenCommands, ScannerKeys
Uniden.Session     net10.0           ScannerSession (lifecycle, reconnect, watchdog), CallTracker
Uniden.Audio       net10.0-windows   RtspAudioSource, LineInAudioSource, AudioMonitor, CallAudioRecorder, ClipPlayer (NAudio)
ScannerMaster.Core net10.0           CallLog (SQLite), CsvExport, AppPaths, AppLog
ScannerMaster.Remote net10.0         embedded Kestrel web server: auth, JSON API, SSE, the browser UI (wwwroot, embedded)
ScannerMaster.Drivers net10.0        BridgeTransport + IReceiverDriver: UnidenLegacyDriver, IcomCivDriver, AorDriver, WhistlerDriver, KenwoodDriver, YaesuCatDriver, YaesuBinaryDriver, HomePatrolDriver, AlincoDriver, RigctlDriver; StatusXml, PortReader, SemicolonCat
ScannerMaster.Sdr  net10.0           signal finder: SweepCsv, SweepToolSource (hackrf_sweep/rtl_power/soapy_power), HackRfSweepSource (libhackrf), BladeRfSweepSource (libbladeRF), SteppingSweeper, QuarterBandTransform, Fft, SdrNative, CsvFileSource, SimulatedSpectrumSource, SpectrumGrid, SignalFinder, OverloadMonitor, BandPlan (+ JSON), SignalStore (signals.db), FrequencyWindow, ActivityRecorder/ActivityProfile
Uniden.Simulator   net10.0           SimulatedScanner (made-up SDS100/SDS200: lists, calls, MDL/VER/GSI/PSI/GLT/KEY...) + SimulatorTransport (in-process ITransport)
ScannerMaster.App  net10.0-windows   WPF + CommunityToolkit.Mvvm: MainViewModel → OverviewViewModel + ScannerViewModel per scanner
ScannerMaster.Probe net10.0-windows  smc-probe CLI: capture, scan, soak, audio, discover, simulate
Uniden.Tests       net10.0-windows   xUnit: real SDS200 captures + FakeScanner + FakeRtspServer
```

**Identify with a scanner (signal finder phase 4):** `FrequencyListener.ListenAsync` (Uniden.Session) sends `QSH,<FRQ>` (eight digits of 100 Hz, as the older Uniden models and the BCDx36HP spec's `QSH,[FRQ]` [verify] on an SDS), then feeds every `ScannerInfo` the session publishes (PSI pushes, or a GSI when none has come for a second) to a `ListenObserver`. It keeps only reports on the right frequency (±3 kHz), times the open squelch from report timestamps (gaps capped at 2 s), counts each `SubAudio` seen and keeps the commonest, marks digital on a NAC or a P25 status, and stops early once one tone has been seen three times after 3 s. `ScannerInfo.DetectedSubAudio` reads the SAD attribute of ConvFrequency, SrchFrequency (Quick Search Hold), SiteFrequency or CcHitsChannel. `SubAudio` (Uniden.Protocol) is a CTCSS tone, DCS code or NAC; it parses the spellings scanners, RadioReference and CHIRP use, and maps Uniden's tone codes (64-113 CTCSS, 128-231 DCS). For bridged scanners the app adds the modulation (`QSH,FRQ,,MOD`, the older field order); the bridge turns QSH into `IReceiverDriver.TuneAsync(hz, mod)`, a default interface method returning false, implemented by the drivers that can tune (QSH on older Uniden, CI-V 05/06, AOR RF, TS FA/MD, Yaesu FA/MD0, FT-817 opcodes 01/07, rigctl F/M; the CAT ones read the frequency back). `ReceiverStatus.SubAudio` (older Uniden GLG tone code and NAC, HomePatrol-1 RMT STATUS) goes out as SAD in `StatusXml`. A refused QSH (QSH,NG) surfaces as `ScannerCommandException`. `SimulatedScanner.Hold` makes `Now()` show the held frequency, receiving while the timetable has a call there (a talkgroup call on its voice channel reports NAC 293), while `OnAir()` keeps the timetable for the simulated spectrum. The Signal finder links a call logged while the scanner was held there (`ScannerViewModel.CallLogged`) to the row as its clip. `FrequencyEntry.Tone` stores the normalised text; the SD-card writer turns it into the audio option, `LiveListReader` reads it from GLT's SAS, and `FrequencyList.WriteChirpCsv` writes CHIRP's generic CSV (TSQL/DTCS with the tone on both encode and decode, NAC in the comment, step 5/6.25/2.5/12.5 kHz by what divides the frequency, avoided → skip, power 1 W).

**Other scanner families (bridge):** the app only speaks the SDS protocol. For any other family, `ScannerFamily.CreateBridge` wraps the serial port in a `BridgeTransport`, an `ITransport` that takes the SDS commands the session writes (MDL, VER, GSI, PSI, VOL, SQL, KEY, GLT), carries them out through that family's `IReceiverDriver`, and answers in SDS reply formats. `StatusXml` builds a ScannerInfo document from each poll in the same shapes a real SDS200 sends. PSI,n makes the bridge poll the driver on a timer and push the results. Driver calls are serialised. If a driver throws, the stream closes and the session reconnects as it would after a cable pull. So session, call tracking, recording, APRS, Overview and the web remote need no changes. Volume and squelch use the SDS scale (0-29 and 0-19) on the bridge side, and each driver converts to its own range. `PortReader` keeps one background read going, because serial reads on Windows can't be cancelled once started, and drivers take lines or frames from its buffer with timeouts.

| Driver | Wire format | Status from | Notes |
|---|---|---|---|
| UnidenLegacyDriver | text, CR | GLG (frequency or TGID, names, squelch) + STS (display lines, signal) | VOL/SQL fall back to PRG…EPG when refused (BC125AT) |
| IcomCivDriver | binary CI-V `FE FE to E0 … FD` | 03 frequency, 04 mode, 15 01 squelch, 15 02 S-meter | address from 19 00 on broadcast, then known defaults; echoes ignored |
| AorDriver | text, CR / CR LF, `?` = error | RX (+ LM) | AR-DV1, AR5001D/5700D and AR8x00 dialects detected from RX/VR; EX on close |
| WhistlerDriver | binary RCIP `STX code data ETX sum`, known lengths | A (status) + L (screen text, icons) | name/number screen flip remembered per talkgroup; missed replies retried |
| KenwoodDriver | TS: text `;` (`SemicolonCat`); TH: text CR, `CMD band,value` | TS: FA, MD (OM0 on TS-990S), SM, BY; TH: FQ 0, MD 0, BY 0, SM 0 | dialect from which ID form answers; AI turned off and restored; S-meter scale per model; TS-890S AG form probed |
| YaesuCatDriver | text `;` (`SemicolonCat`) | FA, MD0, SM0, BY | no BY → open when SM0 > 20; squelch 0-100 except FT-450/FTDX3000 (0-255); AI off and restored |
| YaesuBinaryDriver | 5 bytes `P1 P2 P3 P4 op`, 8N2, no framing | 03 (BCD frequency, mode) + E7 (status) | 03 unanswered → VR-5000: CAT on (00), E7 only, CAT off (80) on close; 00 is never sent first because it locks an FT-817 |
| WhistlerDriver (psr) | GRE PSR-500 protocol: as RCIP, no V | A + L (4 × 16 lines, 2 icon bytes) | model from A's sq bit 5 (PSR-600 = mobile); own key codes; screen read as system / group / channel / frequency or TGID |
| HomePatrolDriver | text, tab-separated, `RMT⇥CMD⇥…⇥sum` CR, sum = decimal sum of chars | RMT STATUS (fields 2-15) | VOL/SQL 0-15; keys → CHOLD, CNEXT, CPREV, CAVOID, JPM SCN_MODE |
| AlincoDriver | text `AL~…` CR LF, echoed line then answer | DJ-X100: FREQ; DX-R8: RR_RXF + RR_RFM | no signal/busy read, so Receiving is always false |
| RigctlDriver | rigctl text over TCP (`TcpTransport`), value lines or `RPRT n` | f, m, l STRENGTH, \get_dcd (rigctld) / l SQL (gqrx) | server told apart by \chk_vfo (`CHKVFO` = SDR++ or old rigctld) and `_` (`Gqrx …`); `currVFO` added when rigctld runs with --vfo; gqrx levels are dB/dBFS |

`ScannerFamily.OpenSerial` opens the port with each family's line settings: 8N2 for AOR and the Yaesu 5-byte CAT, and DTR off for transceivers (Kenwood, Yaesu) so a radio set to key on DTR can't be keyed. Families with a `TcpPort` (rigctl) have no serial port: the tab shows a **Server** field instead, and `ScannerFamily.OpenTcp` connects to it.

**Simulators:** a simulated scanner is a `SimulatedScanner` behind a `SimulatorTransport`, so the app's normal `ScannerSession`, call tracking, lists browser and live list reader all run unchanged. Calls rotate through the monitored favorites lists on a fixed timetable (5 s per voice call, 1.5 s on APRS, 3 s idle), and `SimulatedAudioSource` (App) reads the same timetable to play silence, voice-like noise, or real AFSK packets made with `AfskModulator`. smc-probe `simulate` serves the same simulator over UDP (SDS-protocol models only). For the other families, `Uniden.Simulator.Devices` has a device simulator per protocol (`UnidenLegacyDevice`, `IcomDevice` with CI-V echo, `AorDevice`, `WhistlerDevice`, `KenwoodDevice` for TS and TH, `YaesuCatDevice`, `YaesuBinaryDevice` for FT-817 and VR-5000, `WhistlerDevice` also as PSR-500/600, `HomePatrolDevice`, `AlincoDevice` for DJ-X100 and DX-R8, `RigctlDevice` as rigctld, gqrx or SDR++). Each is driven by a `SimulatedScanner` timetable, and `SimModels` lists every simulated model with its family, scene and trunking ability. In the app, a simulated non-SDS model runs as SimulatedDevice → driver → bridge → session, which is the hardware path minus the serial port.

**Signal finder (SDR):** every source yields `SpectrumRow`s (start Hz, bin width, dB per bin), the `hackrf_sweep`/`rtl_power` CSV row. `SweepToolSource` runs the tool and parses its stdout (`soapy_power` with `-F rtl_power`); when it ends without a row, the last stderr line becomes the error. `SignalFinder.Process` (locked; rows arrive on a worker thread) updates a `SpectrumGrid` (latest, running average, max hold; noise floor = median of the average per 1 MHz slice), then finds bins more than the threshold above the floor, groups them (one-bin gap allowed), measures the -6 dB width and power-weighted centre, snaps to `BandPlan` (named channels within 3 kHz first, else the segment raster; ≥150 kHz wide → 100 kHz), and matches an existing candidate within max(0.75 × max(bin, raster), min(bw/2, 100 kHz)). Every candidate inside each row's range counts a visit, on or off, giving duty cycle, hits (off→on) and on-time. Known/Ignored are callbacks evaluated at `Snapshot()`. The tab's `SpectrumDisplay` copies the grid under the lock at 10 fps and draws the traces and a `WriteableBitmap` waterfall; the candidates grid refreshes once a second, updating rows in place so selection survives. `SimulatedSpectrumSource` makes rows from a `SimulatedScanner` timetable (control channels always on, the active call on its channel, three FM broadcast stations and a birdie).

**Signal finder phase 6:** `SignalStore` keeps sweeps in SQLite (`signals.db`): a `sweeps` row per sweep (range, bin, source, band plan, signal count, start/end) and a `signals` row per candidate per sweep (the `CandidateInfo` plus the user's name, tone, scanner result, digital flag and clip path; replaced as a set on each save; `ON DELETE CASCADE`). Sweeps beyond the newest 100 are dropped when one starts. The tab saves every 10 s while sweeping and at the end, and drops a sweep that found nothing; an opened sweep's rows are re-marked Known/New/Ignored against the current lists, and edits are saved back when another sweep is opened or started. `BandPlan` is an instance (segments, presets, named channels, looked up by binary search); `UnitedStates` is built in and `FromJson`/`ToJson`/`Load` read and write plans in MHz/kHz, with comments and trailing commas allowed and a `FormatException` naming the bad segment or preset. The tab lists the built-in plan plus `*.json` from the exe's and the data folder's `bandplans`. `OverloadMonitor` (inside `SignalFinder.Process`) flags a row as clipped when any bin is at or above -10 dB [verify for hackrf_sweep/rtl_power], or crowded when it has at least 8 narrow (<150 kHz) peaks 20 dB over the floor per MHz (rows ≥0.5 MHz); it warns when a quarter of the last 40 rows are flagged and clears below one in ten. `SpectrumDisplay` draws a `FrequencyWindow` (zoom about the cursor, clamped to the sweep and at least 40 bins wide) and keeps a 300-line waterfall history of the whole sweep (up to 8192 columns per line), repainting the bitmap from it when the view changes; the user's channels (`FrequencyListsViewModel.KnownChannels`) are ticked on the axis.

**Signal finder phase 7 (activity history):** each candidate's `ActivityRecorder` turns visits into `OnPeriod`s (start, end): an on visit extends the open period, or reopens the last one if it ended no more than 3 s before; at most 10,000 periods are kept, dropping the oldest. `CandidateInfo` carries them (`Periods`, init-only) with `Revisit`, the mean time between the candidate's visits, used as the least length of a period when drawing or counting, since a single sighting stands for one sweep pass. `SignalFinder` records the first and latest row time (the time watched). `ActivityProfile.Timeline` splits the watched time into cells and gives the share on air in each; `ActivityProfile.ByHour` gives, per local hour of day, on-time over watched time (NaN where not watched) and how many periods began then. Row times are local (`DateTime.Now`, or the CSV's own times). `SignalStore` keeps periods as a blob (per period: start ticks, 8 bytes; length in ms, 4 bytes) plus `revisit_s` in `signals`, and the time watched as `first_row`/`last_row` in `sweeps`; the columns are added with `ALTER TABLE` when missing, so a 1.13 file upgrades in place. The tab's `ActivityBar` (small in the grid, with a time axis for the selected signal) and `HourChart` draw them; all rows share the sweep's watched range.

**Signal finder phase 8 (identify queue):** `IdentifyQueue` (App) picks the next row for **Identify all new**: wanted rows (New, or the selected ones; never Ignored or ≥150 kHz wide) not yet heard (a tone, digital, or a "Heard …" result) with fewer than 3 tries, ordered by tries, then on-air now, then duty, then frequency. The tab's loop holds the scanner on each with the same `ListenRowAsync` as **Listen on scanner** (`FrequencyListener` through `ScannerViewModel.ListenAsync`), saves the rows after each, and with **Keep going** polls every 5 s for new rows while a sweep runs. A refused QSH, a timeout or a lost connection ends the queue; **Stop** cancels the listen in progress. Both listen commands are disabled while either runs.

**Signal finder phase 16 (classify with the SDR):** `IIqSource` records 1.5 s of IQ tuned 250 kHz below the signal (out of the way of the DC spike): `HackRfIqSource` (libhackrf `hackrf_set_freq` and `hackrf_start_rx`, 2 MS/s, 8-bit), `BladeRfIqSource` (libbladeRF, SC16 Q11 without metadata, 1 MS/s), `ToolIqSource` (hackrf_transfer or rtl_sdr into a temporary file) and `SimulatedIqSource` (made-up signals matching the simulated sweep: P25 control channels with a NAC made from the system name, the call on the air, broadcast FM, the birdie). The first 0.1 s is thrown away while the tuning settles. `SignalClassifier` (Sdr.Classify) then: averages a ~250 Hz-bin spectrum to find the signal within 15 kHz of the frequency asked for, its noise floor, SNR, occupied bandwidth (within 26 dB of the peak) and the SDR's tuning error; calls over 60 kHz wide broadcast FM; mixes the signal's middle to 0 Hz, filters it to a little over its bandwidth (4-12.5 kHz) and decimates to about 48 kHz; keeps the 5 ms blocks within 10 dB of the usual level; and FM-demodulates. A spectral line at 512-9600 baud in the squared slope of the demodulated signal (13 dB over its surroundings; the lowest rate within 8 dB of the strongest, so harmonics don't win) means FSK, but only if the symbols sampled at the best timing (re-timed every 240 symbols) have an eye (spread at least 1.25 times their spread between symbols) and a low kurtosis (2.3 or less), since speech can show a line too. Symbols are clustered into 2 or 4 levels (k-means; four levels when the middle gap is like the outer ones). Four-level symbols are sliced and searched for the P25 frame sync (both senses, up to 3 wrong symbols), after which the NAC and DUID are read from the NID, each symbol voted on across frames; the DMR syncs (normal sense only, as an inverted DMR sync is another valid sync), with the colour code from the slot type before a data sync; and the NXDN frame sync word, which must come back a frame later. Without a line the signal is AM if its envelope varies more than the noise explains while its frequency barely moves, a bare carrier if neither moves, otherwise FM, with a CTCSS tone found by Goertzel filters on the 50 standard tones (20 times the median and at least 150 Hz of deviation). In the App, **Classify** works through the chosen rows; a running sweep is paused by cancelling its source (closing the radio) and starting it again with the same finder afterwards. The result is kept in signals.db (`classified` column).

**Signal finder phase 17 (listen with the SDR):** `IIqSource.StreamAsync` receives continuously at the classify tuning (250 kHz below the signal). libhackrf's callback converts each transfer and puts it in a bounded channel that drops the oldest blocks. libbladeRF runs `NativeBladeRf.Receive` (8192-sample blocks; `Capture` now uses it too) on its own thread into the same kind of channel. hackrf_transfer (`-r -`) and rtl_sdr (`-`) write to standard output, which is read in 64 KB pieces. The simulated SDR makes a second at a time with `SyntheticIq`, looking up what is on the frequency each second, and hands it out in 50 ms blocks at real-time pace. Any source that is silent for 2-4 s fails with an "unplugged?" message. `Demodulator` (Sdr.Listen) keeps its state across blocks, so cutting the input differently gives the same audio:
- It mixes the signal to 0 Hz with a complex rotator and runs a decimating FIR (`DecimatingFir`, a SIMD dot product, carrying the tail between blocks) to an IF of about 50 kHz. The channel filter is ±8 kHz for FM and ±5 kHz for AM. Broadcast FM uses about 250 kHz and ±100 kHz.
- FM is the phase step between samples, scaled so 4 kHz of deviation is full scale. Broadcast FM uses 75 kHz and a 75 µs de-emphasis.
- AM is the envelope divided by its quarter-second average, which acts as both the AGC and the DC removal.
- The audio is filtered to 3.4 kHz (7 kHz for broadcast FM, which is decimated to about 50 kHz first) and high-passed. FM gets two 300 Hz biquads, which take out CTCSS and DCS; the other modes use 80 Hz. It is then resampled by linear interpolation to 16 kHz.
- The squelch compares the channel power with the noise in the channel. The noise is the median bin of a 4096-point Hann spectrum of the raw block (a noise bin's median is ln 2 of its mean), scaled by the channel's share of the sample rate. Other signals and the DC spike don't move a median, so the estimate (signal plus noise over noise) is about 0 dB with nothing there and agrees with the synthetic SNR within a dB at every rate. It opens at once and closes after 0.25 s below the threshold less 2 dB.

`TransmissionRecorder` writes 16 kHz 16-bit WAV files, one per transmission. It cuts a file after 2 s of squelch, keeps 0.25 s after the last sound, and deletes files under 0.5 s. In the App, **Listen** runs the stream, demodulator, recorder and `PcmPlayer` (Uniden.Audio, NAudio `WaveOutEvent` with a 2 s buffer) on a background task. It borrows the SDR from a running sweep with the same `PauseSweepAsync` as Classify, keeps the pause while moving between signals or modes, and resumes the sweep when listening stops. The meter is updated five times a second.

**Signal finder phase 18 (scan with the SDR):** `IIqSource.StreamAsync` now takes an `IqTuning` whose `CenterHz` the listener may change while the stream runs, and `SampleRate` says how wide a stretch the source hears. Each source retunes differently:
- libhackrf calls `hackrf_set_freq` between blocks and drops the next two transfers.
- libbladeRF sets the frequency between `sync_rx` calls in `Receive` and drops three blocks.
- hackrf_transfer and rtl_sdr restart at the new frequency. That stream also now keeps an odd byte from one pipe read for the next, where it used to drop it and swap I and Q.
- The simulated SDR makes a quarter second at a time of every simulated signal within ±450 kHz (`SyntheticIq.MakeMany`, signals at their own SNR over one noise floor).

Every block carries its centre, and the stream drops blocks from an older one. The extension `StreamAsync(targetHz)` keeps the listen tuning.

`SdrScanner` (Sdr.Listen) works like this:
- `Plan` groups the channels into windows of ±40% of the sample rate. Each window starts at the lowest channel left, and channels within 25 kHz (plus their half width) of the centre move to a later window, away from the DC spike. A channel too wide to share gets the listen tuning.
- While scanning, `ChannelMeter` averages up to four 4096-point Hann spectra per block for 0.1 s. Each channel's power across its width (±6 kHz FM, ±4 kHz AM, ±90 kHz broadcast) is compared with the median-bin noise floor over the same width.
- It stops on the strongest unlocked channel at or over the squelch, the priority channel first, and demodulates it with a `Demodulator`. It leaves after `HangSeconds` (2) with the squelch closed, after 0.4 s if the squelch never opened, or on `Skip` or lockout. Leaving raises `Heard`, if the squelch opened, and moves to the next window.
- `Hold` keeps it on the channel or window.
- The priority channel's window is visited after every other window. While another channel in the same window plays, the priority channel is measured too, and it takes over when it is active.
- Times come from a clock function, and windows from sample counts, so tests feed recorded blocks faster than real time.

In the App, **Scan** shares the listen state (`IsSdrListening`, the sweep pause, Stop, mode, squelch, volume and Record) and runs one `TransmissionRecorder` per channel. A 200 ms timer shows the scanner's state. The log keeps the last 200 stops, and lockouts last until **Unlock all** or the program closes. The tools under the spectrum moved into a `TabControl` (`ToolsTab`, saved), and the spectrum:list split went from 5:4 to 2:3, because the SDR rows had squeezed the signal list out of a full-screen window.

**Signal finder phase 15 (RadioReference lookup):** `RadioReferenceClient` (Core) talks to the RadioReference Database Web Service (SOAP2 at api.radioreference.com/soap2, version 18, rpc/encoded) with requests built by hand and replies read with LINQ to XML by local name, arrays being any child elements; a SOAP fault becomes a `RadioReferenceException` with its fault code ("AUTH" is a login problem). Every call carries authInfo: the member's username and password and the program's app key, which the API checks against the member's Premium subscription. Only the calls used are wrapped: getUserData, getZipcodeInfo, getCountyInfo, getStateInfo, searchCountyFreq/searchStateFreq, getTrsDetails, getTrsSites, getTrsTalkgroupCats, getTrsTalkgroups and getTrsType. `RadioReferenceCache` keeps replies as JSON in radioreference-cache.json in the data folder (ZIP, county, state and types 30 days; searches, sites and talkgroups 14 days; nothing about the login). `RadioReferenceLookup.LookUpAsync` searches the home county, then the state, keeps listings within 1.5 kHz, and prefers the one whose tone matches, then the county's own; the department is the county's category / subcategory. `MatchSystemAsync` scores each site of the county's (then the state's) systems: 10 per found control channel on the site, 5 more if the site lists it as a control channel ("d"/"a"), 1 per other found channel; the best site with a control channel wins, and its frequencies are written control channels first. `CardType` maps Project 25 to P25Standard and Motorola to Motorola, and other types to a type on the card with the same keyword. Talkgroups get the card's audio type from the mode letter and the function tag from RadioReference's tag number, which Uniden's function tags follow **[verify]**. `ScannerCard.WriteTrunkedSystem` takes optional talkgroups: one T-Group per category and a TGID per talkgroup, copied from the first TGID on the card (fields: 5 TGID, 6 audio type, 7 function tag, 10 alert tone, 14 number tag, 15 priority), encrypted ones Avoid; without a TGID to copy it writes the empty group as before. In the App, `Secret` encrypts the password and key with DPAPI for the Windows user (settings.json holds only the encrypted text), `RadioReferenceDialog` edits the account with a Test button, and the tab's **Look up** fills names and tones the user hasn't changed and keeps `SystemMatch`es by first control channel for the System column, the summary, Add system to list and Write system to card. `SMC_RR_ENDPOINT` points the client at a stand-in service for testing; only loopback addresses are accepted.

**Signal finder phase 14 (sweep report):** `SweepReport.ToHtml` (Sdr) turns a `SweepReportData` (sweep facts, the watched span, `ReportSignal` rows, and optionally a `ReportSpectrum`, the systems, the comparison summary and the Repeat log) into one HTML page with inline CSS and SVG and no scripts. The spectrum is downsampled to at most 956 columns (mean of the average, max of the max hold) on a dB scale from the 2nd percentile less 5 dB, with the signals marked along the top. Without a spectrum (saved sweeps keep only their signals) each signal is a line as tall as its SNR. Activity by hour sums `ActivityProfile.ByHour` calls over the signals that aren't continuous, leaving unwatched hours blank. Each table row has a 120-cell `ActivityProfile.Timeline` bar. All text goes through `WebUtility.HtmlEncode`. The tab's **Report…** copies the grid's average and max hold under the finder's lock when a sweep is loaded, writes UTF-8 without a BOM and opens the file with the shell.

**Signal finder phase 13 (a found system to the scanner):** **Add system to list** turns a `TrunkedSystem`'s rows into conventional `FrequencyEntry`s (department "System N (band)", control channels Avoid, modulation AUTO) through `FrequencyListsViewModel.AddEntries`. **Write system to card** calls `ScannerCard.WriteTrunkedSystem`, which copies the layout of the first Trunk / Site / T-Freq (and T-Group) records on the card (scanner-written files with blank ids preferred) like `WriteConventionalList` does. It writes Trunk with the chosen type in field 6, ID Search (field 7) On, the date in field 5, and the quick key and number tag (fields 12-13) cleared. Site gets the location fields cleared. Each frequency becomes a T-Freq with LCN 0. One empty T-Group "Found talkgroups" follows. The list is registered in f_list.cfg through the shared `Register`, after a card backup. `TrunkTypesOnCard` lists the types found in Trunk records, and `WriteSystemDialog` (built in code) offers them with P25Standard and Motorola. The field positions come from Sentinel-made and scanner-written files; whether the scanner accepts a system with no talkgroups is **[verify]**.

**Signal finder phase 12 (alerts):** `SignalAlerts` (Sdr) checks each snapshot against `AlertRules` (new and/or gone, minimum SNR, band names, at least 3 on-visits for a new signal, gone after 2 minutes). New signals are status New (not known, not ignored), and each frequency is announced once until `Forget`. A new sweep keeps that memory, so repeated runs don't re-announce. A signal that has once been continuous (`ContinuousSignals.IsContinuous`) raises Gone when it has been off for `GoneAfter` by the latest row's time, and Back when it returns. The tab checks on its one-second refresh while a sweep runs, gathers alerts into at most one notification per 15 seconds (`SignalAlerts.Describe`), and after a Repeat run alerts on the comparison's New and Gone changes that pass the rules. `AlertNotifier` (App) shows them through `Shell_NotifyIcon` (NIF_INFO, a message-only `HwndSource` for clicks; the icon is added only while alerts are on), flashes the taskbar with `FlashWindowEx` and plays `SystemSounds.Exclamation`. Windows Forms' `NotifyIcon` was not used: `UseWindowsForms` with implicit usings makes `Application`, `Brush` and others ambiguous across the WPF code.

**Signal finder phase 11 (control channels and trunked systems):** each candidate keeps a running mean and spread (Welford) of the peak level of its detections, exposed as `CandidateInfo.LevelSpreadDb` (-1 when unknown) and stored in `signals.level_spread_db`. `ContinuousSignals.Classify` (Sdr) applies only to signals with at least 10 visits and 90% duty. 150 kHz or wider, or a weather or broadcast service, is Broadcast. Narrower than max(1.5 bins, 4 kHz) is Carrier. Steady (spread of 3 dB or less, or unknown), 30 kHz or narrower, at or above 136 MHz and not an aviation, amateur, marine, CB or FRS/GMRS service is ControlChannel. Anything else is Data. `FindSystems` chains control channels of one band within `SystemSpanHz` (1, 2 or 5 MHz by frequency) into a system, then gives each non-continuous, non-ignored signal of 30 kHz or less to the nearest system of its band within that span. The tab recomputes this in `ApplyFilter`, sets `CandidateRow.System`, fills the **Show** choices (rebuilt only when the systems change) and the summary line. Opened saved sweeps get their hint reclassified with the sweep's bin width.

**Signal finder phase 10 (repeat on a schedule):** `SweepSchedule` (Sdr) holds the run length, the start-to-start interval and an optional daily window (`From`/`To`, wrapping midnight when `From` > `To`). `NextStart(lastStart, now)` is one interval after the last start, or now if that has passed, moved to the window's next opening when it falls outside. The tab drives it with a one-second `DispatcherTimer`: it starts a run through the ordinary `Start()`, cancels it at `StopAt`, and after the sweep ends (saved by the usual `FinishSweep`) logs the run and works out the next start. A run is compared live with the previous run's saved sweep (the first with the newest saved sweep of exactly the same range), and the log line takes its counts from the last `SweepComparisonResult`. While repeating, `IsIdle` is false so the sweep settings are locked; **Stop** ends both the run and the schedule. Nothing runs while the program is closed. `SignalStore.Keep` went from 100 to 500 sweeps.

**Signal finder phase 9 (compare sweeps):** `SweepComparison.Compare` (Sdr) pairs the two sweeps' signals closest-first within max(3 kHz, either bin width), each used once, over the overlap of the two ranges. Unpaired current signals are New (or NotCovered outside the overlap), and unpaired earlier ones inside the overlap are Gone. A pair is Changed when `Differences` finds an SNR change of 6 dB or more, a busyness change (both sides with at least 10 visits) of 0.2 or more that is also at least double or half, or two different non-empty tones. The tab loads the chosen sweep's `SavedSignal`s once and recomputes in `ApplyFilter` (each refresh, so a live sweep stays current). It sets `CandidateRow.Change`, and adds Gone signals as ghost `CandidateRow`s (`IsGhost`; greyed and italic; never saved with the sweep). An opened sweep compared with a later one gets reversed wording. Starting a sweep, opening or closing one, or deleting the compared sweep ends the comparison. 

**Native HackRF:** `HackRfNative` P/Invokes the receive-side libhackrf functions only (a test lists every DllImport in the assembly against an allow-list and rejects any TX name). The DLL is resolved through `SdrSoftware.Folders` (the user's tools folder, PATH, HackRF/PothosSDR/radioconda folders) and loaded by full path, so its own folder supplies libusb. `HackRfSweepSource` configures the radio as hackrf_sweep does (20 MS/s, 15 MHz filter, VGA then LNA gain, `hackrf_init_sweep` over whole 20 MHz steps with a 7.5 MHz offset, interleaved, 16 KiB blocks, then `hackrf_start_rx_sweep` and the amp set explicitly on or off). The `[UnmanagedCallersOnly]` callback runs on libhackrf's transfer thread, gets its state through a `GCHandle` in `rx_ctx`, and decodes there, as hackrf_sweep does (Release build: about 4000 blocks/s at 5 kHz bins, 1800 at 2445 Hz, against roughly 800 blocks/s from a full-speed sweep). Rows go into a bounded drop-oldest channel. Exceptions never cross into native code; they are stored and reported. A watchdog every 250 ms ends the read with an error when `hackrf_is_streaming` stops returning true (unplug) or no bytes arrive for 2 s. Shutdown: stop, close (which joins the transfer thread), exit, then free the handle. `HackRfSweepDecoder` is pure and tested with synthetic blocks: Hann window, `Fft` (radix-2, or Bluestein for hackrf_sweep's sizes, which are odd multiples of four such as 4004), power scaled by 1/N, and the bins 1+5N/8 and 1+N/8 (N/4 each) become the rows [f, f+5 MHz] and [f+10, f+15 MHz]. Blocks before the first sweep starts are dropped.

**bladeRF:** the bladeRF has no sweep mode, so `SteppingSweeper` steps it through `ISteppingRadio` (implemented by `NativeBladeRf`; tests use a fake on a sample timeline). It uses the HackRF's scheme through the shared `QuarterBandTransform`: 20 MS/s, tune to f + 7.5 MHz for each block f (f and f+5 MHz per 20 MHz step), and keep the two quarter-bands either side of the LO. Both radios give identical rows, and the LO's DC spike is never in a row. Setup: 20 MS/s, 18 MHz bandwidth, manual gain, `bladerf_sync_config(RX_X1, SC16_Q11_META, 16 × 8192, 8 transfers)`, RX enabled, then `bladerf_set_frequency` + `bladerf_get_quick_tune` once per LO. Sweeping: from max(now + lead, end of the last queued retune), schedule a batch of 8 retunes (`bladerf_schedule_retune` with the quick-tune values) one period apart. A period is a 10,000-sample settle (0.5 ms, [verify] on hardware) + N + 64 guard samples. Then read each block with a timestamped `bladerf_sync_rx` at retune + settle; libbladeRF skips the samples before it. The lead starts at 10 ms (time to queue a batch over USB) and doubles up to 200 ms on `BLADERF_ERR_TIME_PAST`. An overrun (or short read) drops the block, and it is retried, never skipped. A full retune queue backs off. Timeouts and other errors end the read with "Was it unplugged?". The worker runs on its own long-running thread and owns the device, closing it there. Expected rate with 5 kHz bins: about 14,000 samples (0.7 ms) per block, 8 blocks per ~16 ms batch, so roughly 500 blocks/s ≈ 5 GHz/s at best. USB control calls (timestamp read, 8 schedules) will lower this; the summary line shows the measured MHz/s. A test that reads without the settle time is caught by the fake radio (contaminated blocks).

**Native libraries:** `SdrNative` registers the assembly's single `DllImport` resolver. It maps `hackrf` and `bladeRF` to their file names, searches `SdrSoftware.Folders`, and loads by full path.

See [PLAN-SDR.md](PLAN-SDR.md).

Dependencies only point downward: Transport ← Protocol ← Session ← Audio/Core ← App/Probe. Only the protocol and session layers know the command set, and the App contains no protocol code.

## Data flow

```
SerialPort/UDP ──bytes──▶ UnidenLink ──frames──▶ UnidenFramer
                              │ matches replies to the pending query (by 3-letter echo)
                              │ everything else ─▶ Unsolicited channel
                              ▼
                        ScannerSession ── PSI pushes ─▶ ScannerInfo ─▶ StatusReceived
                              │                                  │
                              │                                  ▼
                              │                            CallTracker ─▶ CallStarted/Ended
                              ▼                                  │
                     ScannerViewModel (UI thread) ◀──────────────┘
                     ├─ display properties
                     ├─ AudioController ─▶ CallAudioRecorder (WAV per call)
                     └─ CallLog.Add (SQLite) ─▶ MainViewModel/Overview
```

### Threading

- `UnidenLink` runs one read loop per connection, and one query is outstanding at a time (`SemaphoreSlim`).
- `ScannerSession` raises its events on background threads. `ScannerViewModel.Post` moves everything onto the WPF dispatcher, so the CallTracker, CallLog writes and recorder Begin/End all run on the UI thread.
- NAudio callbacks (`DataAvailable`) arrive on audio threads. `CallAudioRecorder` and `AudioMonitor` lock their own state.

## Protocol facts

Confirmed on an **SDS200, firmware 1.23.01**, over USB serial and UDP:

| Topic | Finding |
|---|---|
| USB | CDC serial, `VID_1965&PID_001A` "Uniden Serial Port". Only in the scanner's *Serial Port* USB mode. |
| Network | UDP port **50536**. The same commands work over UDP, and large XML replies arrive in several datagrams. MAC prefix `00-E0-11`. |
| Framing | Plain replies are `CMD,fields\r`. XML replies start `CMD,<XML>,\r` and run until the root element closes. |
| Errors | `ERR` = unknown command. `CMD,NG` = rejected arguments or state. |
| Status push | `PSI,<ms>` replies `PSI,OK`, then pushes arrive with the header **`PSI,<XML>,`** (not `GSI`) about every interval + 40 ms. `PSI,0` stops them. |
| ScannerInfo | `Index="4294967295"` means none. `Rssi="-999"` means no reading. Audio is open when `Property/@Mute="Unmute"`. |
| Calls | `UnitID/@U_Id` (`UID:7555209`), `TGID/@TGID` (`TGID:502`), `TGID/@SvcType` and `P25Status` (`PT1` voice, `Data` idle) |
| GLT | `FL`, `SYS,<fl>`, `DEPT,<sys>`, `SITE,<sys>`, `TGID,<dept>` and `CFREQ,<dept>` all work. **One request streams every page by itself**: `<Footer No="1..n" EOT="0/1"/>`. There is no "next page" command. |
| Stale data | Pages and pushes from an earlier program can still be queued on the USB port when it is reopened (18 frames were seen once). |
| FQK | Returns 100 values. 0 = not assigned. 1/2 are unverified. `SQK`/`DQK` return `ERR` without arguments. |
| Set commands | `VOL,n` → `VOL,OK`, `SQL,n` → `SQL,OK`, `KEY,F,P` → `KEY,OK` |
| Other replies | `STS`, `GLG`, `PWR` (RSSI + frequency in 100 Hz units), `DTM` and `LCR` answer. `BAV` → `ERR`. |
| RTSP | Port 554 accepted one TCP connection, then refused every connection, even after a power cycle. **Unresolved.** |

What the code does about it:
- `ScannerSession.ClassifyGltPage` skips pages until `No="1"` and stops at `EOT="1"`.
- `UnidenLink.IsPush` keeps PSI pushes from ever being taken as a query's reply.
- Parsers keep unknown elements and attributes (`ScannerElement.Attributes`), so new firmware fields aren't lost.

## Session behaviour

- **Start:** `MDL` and `VER` must answer before the session counts as `Connected`. The push interval is then (re)applied.
- **Dead link:** if the read loop ends (USB unplugged), or nothing arrives for max(5 s, 4 × push interval), the session probes with `MDL`. No answer means a reconnect with backoff (0.5, 1, 2, 5, 10 s). If the scanner answers but pushes have stopped, it re-sends `PSI`.
- **Stop:** sends `PSI,0` so the scanner is quiet for the next program.

## Calls

`CallTracker` turns snapshots into calls:
- A call starts when audio opens.
- It ends when audio closes, the channel or system changes, or a different unit ID keys up.
- A unit ID that arrives late, and stronger RSSI readings, update the current call.

The status-push delay (≈ the interval) is why the recorder keeps 0.75 s of audio from before the call was detected.

`CallRecord.Tone` is the sub-audio from `ScannerInfo.DetectedSubAudio`, filled in when it arrives during the call. It is not stored in `calls.db`.

**Sticky call log (`StickyCalls`, Uniden.Session, off by default):** sits between `CallTracker` and the log. `Start` decides at once whether a new transmission continues the open line, so the UI updates that row instead of inserting one and the recorder resumes. It continues when the option is on, the gap since the line's last end is within the hang time, and `SameLine` holds: same system; for trunked, the same TGID (or the same name while the number isn't known yet); for conventional, frequencies within 1 kHz, and either the same name with no conflicting tones, or one side with no tone yet (the carrier before the tone, possibly matched to an untoned favorites entry on that frequency). Two different tones never match. `Merge` keeps the first start, takes the last end, the max RSSI, the unit IDs joined in order without repeats, and the toned side's channel, department and service. `End` leaves the line open; `Expire(now, status)` closes it on each status snapshot once `now - End ≥ HangTime`, or as soon as the squelch is closed and the scanner shows another system or a channel that isn't `SameLine`. A different transmission's `Start` returns the line it closed; disconnect, reconnect and switching the option off call `Close`. No Uniden status (GSI/PSI, RMT STATUS, GLG) reports the delay time, so `HangTime` is the per-scanner `StickyHangSeconds` (default 2 s, 0.5-30). Unit IDs joined as "7001, 7002" still match the call-log filter by substring.

Choices: a line is written to `calls.db` once, when it closes, rather than inserted and updated, so `CallLogged` subscribers (Overview, web remote, Signal finder) see each line exactly once and the schema is unchanged. The cost is that a line reaches them up to the hang time late. The line keeps one WAV (`CallAudioRecorder.Pause`/`Resume`): the file stays open across the gap without writing it, and `Resume` writes the newest pre-roll bytes received since the pause (at most 0.75 s), so a short gap is kept whole and a long one is cut to 0.75 s. One file per line matches the single `audio_path` column and plays the exchange in one go, where several linked files would need a new table. If the audio source restarts mid-line, the line keeps its first part. `RecentCall.IsHanging` hides ▶ and adds "…" to the length while the file is still open.

**Sticky display (off by default):** `ScannerViewModel.ApplyStatus` keeps the last snapshot that was receiving. With the option on, while the squelch is closed and the scanner no longer shows that channel (its delay time is over), the call fields (system, department, channel, TGID, UID, service, frequency, site) come from that snapshot. Mode, signal, RSSI, P25 status, overlay text and the hold, avoid and status badges stay live. `DisplayHeldText` ("SCANNING · last call HH:mm:ss") drives a green badge and dims the channel name. `RemoteBridge` puts it in front of the overlay text for the web remote.

`SimulatedScanner.KeyUpGaps` (set by the scanner tabs, off for tests and the Signal finder's spectrum) splits each voice call into two key-ups, with the squelch closed from 2.2 s to 3.0 s (`SimActivity.Hang`: the SDS status keeps showing the channel, as during a delay). The second key-up is another unit. The SDS status reports an analog channel's SAD 0.6 s into each key-up.

## Storage

- **Call log:** SQLite in WAL mode. Table `calls(id, scanner, start_utc, end_utc, duration_s, system, department, channel, tgid, unit_id, service, freq_hz, max_rssi, audio_path)`, with indexes on `start_utc` and `(scanner, start_utc)`. Times are stored as ISO-8601 UTC strings. `scanner` is the profile name.
- **Settings:** `settings.json` with a `Scanners[]` list of profiles plus global recording folder and window placement. The old single-scanner fields are migrated into a profile named "SDS200".
- **AppPaths:** decides normal vs portable locations. Portable mode is turned on by `portable.txt` next to the exe.

## Audio

- `RtspAudioSource` uses one TCP connection for DESCRIBE/SETUP/PLAY. It tries RTP interleaved over that connection first and falls back to UDP (even/odd port pair). It decodes PCMU/PCMA/L16, sends GET_PARAMETER keep-alives and **always sends TEARDOWN**, because the SDS200 server looked fragile.
- `AudioController` (App) retries a failed or dropped source every 10 s and attaches the recorder and speaker monitor on demand.
- NAudio is pinned to **2.2.1**: 3.x renamed `WaveInEvent`/`WaveOutEvent` and changed `BufferedWaveProvider`.

## Web remote access

- **Server:** `RemoteServer` hosts a slim ASP.NET Core app on Kestrel. It listens on any IPv4/IPv6 address on the configured port (default 8088), or loopback only in tests.
  - The UI (`index.html`, `app.css`, `app.js`, a manifest and an icon) is embedded in the assembly, so the single-file exe needs no extra files. It is plain JS with no build step.
  - The CSP is `default-src 'self'` with no inline script or style, and the page writes data only with `textContent`.
- **Backend:** `IRemoteBackend` is the only thing the server knows about. `RemoteBridge` (App) implements it on the view models, running every read and command on the UI thread. Property changes are coalesced into at most one SSE `scanners` push per 150 ms; finished calls are pushed as `call` events.
- **API:**

  | Route | Purpose |
  |---|---|
  | `POST /api/login` | Sign in with the access code |
  | `POST /api/logout` | End the session |
  | `GET /api/scanners` | All scanners and their live state |
  | `GET /api/calls?scanner&filter&limit` | Logged calls |
  | `GET /api/calls/{id}/audio` | The call's WAV, with range support (needed by iOS Safari) |
  | `POST /api/scanners/{id}/key` | Press a key (allowlist only, so no `POF`) |
  | `POST /api/scanners/{id}/level` | Set volume or squelch, 0–29 |
  | `GET /api/events` | SSE stream: `retry`, `scanners`, `call`, `: ping` every 15 s |

- **Auth:**
  - `RemoteAuth` uses an 8-character code from a 31-character alphabet with no 0/O/1/I/L. It is compared in constant time, ignoring case, spaces and dashes.
  - A good code creates a random 256-bit session token in an `HttpOnly; SameSite=Strict` cookie that lasts 30 days. Sessions live in memory, so restarting the app signs everyone out.
  - Five failures in five minutes lock that address out for a minute.
  - Non-GET requests must carry `X-SMC: 1`, which blocks cross-site forms and scripts, since no CORS is ever allowed.
- **QR code:** `http://<lan-ip>:<port>/#code=<code>`. The fragment never reaches the server; the page signs in with it, then removes it from the address bar.
- **Scanner IDs:** scanners are identified by `ScannerSettings.Id`, a stable random ID, so renaming a scanner doesn't break open pages.

## Frequency lists and the microSD card

- **`FrequencyList`** (Core): entries with system, department, name, kind (conventional or talkgroup), Hz or TGID, modulation, service, avoid and notes.
  - Saved as JSON (`lists\*.smclist.json` in the data folder) or CSV.
  - The CSV reader matches columns by header aliases, accepts MHz/kHz/Hz, and skips bad rows with warnings.
- **`LiveListReader`:** reads a favorites list over GLT, walking SYS → DEPT → TGID or CFREQ. Pseudo-lists (index ≥ 0xF0000000) aren't offered.
- **`ScannerCard`:** works on `<drive>\BCDx36HP`, with `profile.cfg` and `favorites_lists\` (or Sentinel's `FavoriteLists\`) holding `f_list.cfg` and `f_NNNNNN.hpd`. Files are ASCII and tab-separated, and every record has the same first five fields: type, own id, parent id, name, avoid. The id fields are often blank: files the scanner writes itself leave them empty, and Sentinel's ids don't link systems to groups anyway. A record belongs to the system or group above it in the file. Each system line is followed by a `DQKs_Status` line (department quick keys).
  - **Reading:** `C-Freq` gives name, avoid, Hz and modulation; `TGID` gives name, avoid and TGID. System and department come from the nearest `Conventional`/`Trunk` and `C-Group`/`T-Group` line above. Checked on a real SDS200 card: all 10 lists (about 5,200 talkgroups and 470 frequencies) read with matching record counts.
  - **Writing:** a new conventional list copies the header and the `Conventional`, `DQKs_Status`, `C-Group` and `C-Freq` lines from an existing conventional list on the card, preferring one the scanner wrote itself (blank ids). It sanity-checks that layout (On/Off avoid, Hz in range), then blanks the ids, sets names, avoid, Hz, modulation and the audio option (`SubAudio.UnidenAudioOption`: `TONE=C151.4`, `TONE=D023`, `NAC=293` hex, empty for none, the forms found in scanner-written lists; reading parses them back into `FrequencyEntry.Tone`), and clears the system's quick key and number tag and the group's location (lat/lon/range = 0). It appends an `F-List` line copied from an existing one with location control off, monitor on, and no list, startup or system quick keys. Names are limited to 32 printable ASCII characters. Restore refuses zip entries that would land outside the favorites folder.
  - **Safety:** every write and restore takes a zip backup first. Files are written to `.tmp` and then renamed.
  - **Status:** these layouts were verified against Uniden `.hpd` files found on this PC (HomePatrol/BCDx36HP formats), **not yet against an SDS200 card**.

## Serial robustness

A wedged SDS200 USB endpoint was seen on 2026-12-01: the COM port enumerated fine, but writes never completed. `SerialPort.Open` can block indefinitely, and `BaseStream.WriteAsync` ignores `WriteTimeout`. So `SerialTransport`:
- opens on a worker thread with a 5 s deadline, and closes a late open in the background;
- writes with the synchronous `Write`, which honours the 2 s `WriteTimeout`, and turns a timeout into a clear `IOException`;
- never touches the port in `DisposeAsync` while an abandoned open is still stuck in the driver.

`ScannerSession.ConnectionFailed` reports every failed attempt, so the UI and log show the reason even when the state doesn't change.

## UI notes

- **APRS (`ScannerMaster.Aprs`, no dependencies):**
  - `AfskDemodulator`, per sample: a DC blocker, a band-pass FIR (800-2600 Hz), and quadrature correlators for 1200 and 2200 Hz summed over one bit. Then optional per-tone AGC (peak/valley tracking, which cancels de-emphasis "twist"), a slicer, a 32-bit DPLL (nudged ×0.7 on each transition), NRZI decoding and `HdlcReceiver` (flags, bit unstuffing, CRC-16/X.25 check).
  - `AprsDecoder` runs five demodulators: AGC with and without the band-pass, and fixed space/mark weights 1, 1.25 and 0.8. It keeps the first copy of each frame within 2 s. Below 16 kHz it upsamples first (polyphase windowed sinc), which took noisy 8 kHz test audio from 15-36 to 33-40 packets out of 40.
  - `AprsPacket.Parse` never throws; unreadable packets come back as `Other`. `AprsLog` stores source, destination, path and info, and re-parses on read.
  - In the app, `AprsAudioTap` copies audio chunks into a bounded channel (drop oldest) and decodes on a worker task. `AudioController` attaches it with the recorder and monitor.
- The WPF Fluent theme is enabled with `ThemeMode="Dark"`. Its `ListViewItem` style breaks `GridView` rows, so the grids use `DataGrid`.
- The tabs are a `TabControl` bound to `MainViewModel.Tabs`: the Overview plus one entry per scanner, each templated by type.
- View models override `ToString()` to give tabs and tree items sensible UI Automation names. The ToggleButtons inside `ItemsControl` are not exposed to UIA.
- Unhandled UI exceptions are logged to `crash-*.log` and the app keeps running. Background-thread crashes are logged before the process ends.

- **Scanner tab options:** per-scanner settings live in an Options panel (a `Border` docked under the audio bar, shown while `ScannerViewModel.ShowOptions` is set by the **Options** `ToggleButton`), grouped in a `WrapPanel` so it reflows on narrow windows. It is inline rather than a `Popup`, so it stays reachable through UI Automation and doesn't fight `StaysOpen`. `ShowOptions` isn't saved. `OptionsSummary` lists what's on beside the button. The update interval stays disabled while connected (`CanEditConnection`), as before.

## Testing

- `dotnet test` runs 62 tests in about 2 s.
- **Real captures:** in `tests/Uniden.Tests/TestData`, from the SDS200 (no GPS data). They include a 2-minute PSI byte stream, GLT pages for every list level and a 9-page GLT byte stream.
- **FakeScanner:** an in-memory scanner for session tests. It can unplug, freeze, interleave pushes with replies and queue stale GLT pages.
- **FakeRtspServer:** for the RTSP client, over TCP interleaved and with a forced UDP fallback.
- **On hardware:** `smc-probe soak` and the app's own logs.

## Release

`build/publish.ps1` runs the tests and publishes both executables self-contained and single-file. The native SQLite library is embedded, the files are compressed, and the PDBs are embedded. It then zips them with the docs into `dist/`. The version comes from `Directory.Build.props`.
