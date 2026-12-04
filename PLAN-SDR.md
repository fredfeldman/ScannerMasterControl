# Signal finder: plan

Use an SDR (HackRF One, bladeRF 2.0, and cheaply an RTL-SDR) to sweep a band, find frequencies that are in use, work out what each one is, and turn the good ones into scanner channels.

> Status (2026-12-04): **phase 1** (`ScannerMaster.Sdr` and the Signal finder tab, released in 1.8.0) **phase 2** (native HackRF through libhackrf, released in 1.9.0) **phase 3** (native bladeRF through libbladeRF, released in 1.10.0) and **phase 4** (Listen on scanner: tuning a connected scanner to a found signal and reading its tone, NAC and mode) are built. They are tested with simulated sweeps, the tools' CSV format, synthetic HackRF blocks and a simulated bladeRF timeline, and checked against an installed libbladeRF 2.6.0 with no board attached. They are not yet tried with real hardware: the bladeRF settle time and real sweep rate still need measuring (the Signal finder shows MHz/s). Phase 4 is tested against the simulated scanners only; the SDS's QSH frequency format and its SAD tone format still need checking on an SDS. Phase 5 is built in part: tones are written to the SD-card favorites (the `TONE=`/`NAC=` format confirmed from lists the scanner wrote) and lists export as CHIRP CSV. Remote channel programming of older Uniden scanners (CIN in program mode) is not done: it would overwrite memory channels on the scanner with commands not checked on hardware, and SD-card writing already covers the SDS/HomePatrol models. **Phase 6** (saved sweeps in `signals.db`, spectrum zoom with the user's channels on the axis, JSON band plans and an overload warning), **phase 7** (activity history: when each signal is on the air, a busy-by-hour chart, kept with the saved sweep), **phase 8** (Identify all new: the scanner listens to every new signal in turn, with retries, optionally for as long as the sweep runs) **phase 9** (comparing a sweep with an earlier saved one: new, gone and changed signals) **phase 10** (Repeat: unattended sweeps on a schedule, each compared with the run before) **phase 11** (likely control channels and possible trunked systems among the signals on all the time) **phase 12** (alerts: a Windows notification for new signals and for continuous ones that go quiet) **phase 13** (a found trunked system to a frequency list, or to the SD card as a trunked system with ID Search on), **phase 14** (a sweep report as one self-contained web page) and **phase 15** (RadioReference lookups: names and tones for found signals, found systems matched to real systems and sites, talkgroups to the card) and **phase 16** (classifying a signal from 1.5 s of IQ recorded by the SDR: P25 with its NAC, DMR with its colour code, NXDN, other FSK, analog FM with its CTCSS tone, AM) **phase 17** (listening to a found signal through the PC's speakers with the SDR: FM, AM and broadcast FM with a squelch, and WAV recordings per transmission) and **phase 18** (scanning the found signals with the SDR: several channels checked at once per tuning, hold, skip, lockout, priority and a log) are built and tested with the simulated sweep (phase 15 against a local stand-in for the RadioReference service, until an API key is issued; phases 16-18 with made-up signals, until they're tried with a real SDR); the overload clipping level for hackrf_sweep and rtl_power output still needs checking on hardware. Items marked **[verify]** come from documentation, not from hardware.

---

## 1. What the user gets

1. **Sweep.** Pick a device and a band (presets such as "VHF high 136-174", "UHF 400-512", "800 MHz", "Air 118-137", or a custom range). The app shows a live spectrum and waterfall.
2. **Find.** While it sweeps, the app builds a list of **candidate signals**. Each one shows its frequency snapped to the band's channel raster, peak and average level, SNR, estimated bandwidth, how often and how long it was on (duty cycle), and first and last seen times.
3. **Sort out what's new.** Each candidate is checked against the app's frequency lists, the connected scanners' favorites and an ignore list. It's marked **Known**, **New** or **Ignored** (birdies, local FM broadcast, the PC's own noise).
4. **Identify (optional).** Send a candidate to a connected scanner, which tunes to it and listens. The scanner reports what an SDR sweep can't: CTCSS/DCS tone, P25 NAC, digital or analog, and the audio itself. The SDR finds signals; the scanner identifies them.
5. **Map into scanners.** Select candidates, name them (a guessed service from the band plan, e.g. "Marine Ch 16" or "GMRS 20", which can be edited) and **Add to list**. That creates a normal frequency list, so everything that exists already works from there:
   - **Write to SD card** (`ScannerCard.WriteConventionalList`) creates a new favorites list on an SDS/HomePatrol card.
   - CSV/JSON export for other tools.

---

## 2. What the app already has

| Piece | Where | How the signal finder uses it |
|---|---|---|
| Frequency lists (JSON/CSV, CHIRP/RadioReference CSV import) | `ScannerMaster.Core/FrequencyList.cs`, Frequency lists tab | Where found signals land. Needs a **Tone** field (CTCSS/DCS/NAC); the model has none today |
| SD-card favorites writer | `ScannerCard.WriteConventionalList` | The only path that programs a scanner today. It writes conventional channels into a new list, copying an existing list's record layout. It clears the tone field, so writing tones needs the field format **[verify]** |
| Reading a scanner's favorites | `LiveListReader` (GLT), `ScannerCard.ReadFavoritesList` | The "already known" check |
| Tuning a scanner | `QSH` (SDS quick search hold) and `JNT` pass through the bridge but aren't used. Syntax **[verify]** | Phase 4: "listen on scanner" |
| Driver per scanner family | `IReceiverDriver` | Phase 4 adds `TuneAsync(hz, mode)`. The commands exist: Icom 05/06, AOR RF, Kenwood/Yaesu FA, rigctl F, Whistler/GRE T |
| Simulator timetable | `SimulatedScanner` | Drives a simulated spectrum, so the whole feature can be tested without hardware |

Nothing touches spectrum, FFT or SDR hardware today. The rigctl driver only remote-controls gqrx and SDR++; it receives no samples.

---

## 3. Getting samples or sweeps from the hardware

| Device | Range / bandwidth | How | License | Notes |
|---|---|---|---|---|
| **HackRF One** | 1 MHz-6 GHz, 20 MHz | **libhackrf sweep API** (`hackrf_init_sweep` + `hackrf_start_rx_sweep`) by P/Invoke. The firmware does the fast sweep, and the callback delivers FFT-ready blocks | libhackrf: BSD-style (the tools are GPL-2+) | Sweep needs USB API 0x0104+, so a recent firmware. Bin width 2445 Hz-5 MHz. Windows driver setup isn't covered by the official docs **[verify]**. Can transmit |
| **bladeRF 2.0 micro** | RX 70 MHz-6 GHz, up to 61.44 MS/s | **libbladeRF** by P/Invoke: retune, capture a block, FFT, step on. Quick tune (`bladerf_get_quick_tune`, `bladerf_schedule_retune`) speeds stepping | libbladeRF: LGPL-2.1 (bladeRF-cli is GPL-2) | No built-in sweep, so the app does the stepping. Retune time **[verify]**. Nuand ships a Windows installer. Can transmit |
| **RTL-SDR** (optional, cheap) | ~24-1766 MHz, ~2.4 MHz | Run `rtl_power` and read its CSV | GPL-2+ (separate program) | Same CSV columns as hackrf_sweep, but no header line and `-f` in Hz |
| **Anything SoapySDR supports** (optional) | per device | Run `soapy_power` (MIT), whose default output is rtl_power-style CSV | — | Covers Airspy, SDRplay, LimeSDR, USRP… when the user has the Soapy modules installed |
| **CSV file** | — | Import a saved hackrf_sweep / rtl_power / soapy_power file | — | Lets the user sweep on another PC, or overnight with the tools alone |

**Recommendation:** start with the external-tool CSV path (`hackrf_sweep`, `rtl_power`, `soapy_power`) plus CSV import and a simulator. That works end to end with all three device types without touching native USB code. Then add native HackRF sweep (more control, no extra program), then native bladeRF. The app's GPL-3 license is compatible with BSD and LGPL libraries loaded at run time. Don't bundle the DLLs at first: the user installs the device's own software, and the app finds the DLL or tool and says what's missing.

**Receive only.** Both HackRF and bladeRF can transmit. The P/Invoke layer declares no TX functions at all (`hackrf_start_tx`, bladeRF TX channels or `bladerf_sync_tx`), and a unit test fails the build if one appears. HackRF's RF amplifier stays off by default (it's easy to overload with strong local signals), with a warning when the user turns it on.

---

## 4. Architecture

New project **`ScannerMaster.Sdr`** (net10.0, no UI):

```
ISpectrumSource            StartAsync(range, binHz, gains) → IAsyncEnumerable<SpectrumRow>
  ├─ SweepToolSource       runs hackrf_sweep / rtl_power / soapy_power, parses CSV rows
  ├─ CsvFileSource         replays a saved file (optionally at real-time speed)
  ├─ HackRfSweepSource     libhackrf sweep API (phase 2)
  ├─ BladeRfSource         libbladeRF retune + capture + FFT (phase 3)
  └─ SimulatedSpectrumSource   from a SimulatedScanner timetable + noise + a birdie + FM broadcast
SpectrumRow                time, startHz, binHz, float[] dB
SpectrumAccumulator        per-bin average, max-hold, noise floor (rolling median per MHz)
SignalDetector             bins above floor + threshold → clusters → centre, bandwidth, peak
ActivityTracker            per candidate: hits, on-time, duty cycle, first/last seen, level history
BandPlan                   ranges → channel raster, default mode, service name ("Marine", "GMRS", "Air")
CandidateMatcher           Known / New / Ignored against frequency lists, scanner favorites, ignore list
Fft                        radix-2 with Hann window, for the bladeRF path (no new dependency)
```

**Detection rules (first version):**
- Noise floor: rolling median of each 1 MHz slice, so a busy band doesn't raise it much.
- A bin is "on" when it is more than *T* dB above the floor (default 10 dB, adjustable).
- Adjacent "on" bins merge into one signal. The -6 dB width estimates bandwidth: ~6-12 kHz suggests NFM or digital, ~25 kHz wide FM or AM air, ~200 kHz broadcast FM.
- Centre frequency snaps to the band plan's raster (e.g. 6.25 kHz in UHF, 25 kHz/8.33 kHz in the air band), keeping the measured offset to flag odd ones.
- Hints, not facts: 100 % duty with a flat-top shape → "continuous: possible P25 control channel or data"; short repeating bursts → "bursty: possible DMR/trunked voice"; a match to a known channel table (marine, FRS/GMRS, MURS, NOAA, rail) → that name.
- A candidate needs at least *N* hits (default 2) before it's listed, which drops one-off spikes.

**Storage:** candidates and their history go in a small SQLite table (`signals.db`, next to `calls.db`), one row per candidate per band, so a sweep can run for hours and be reviewed later.

**Band plans:** start with a US plan (the user's scanners are US models). It's data-driven (JSON in the app folder), so other regions can be added.

---

## 5. UI: a "Signal finder" tab

- **Top bar:** device (HackRF / bladeRF / RTL-SDR / SoapySDR / CSV file / Simulated), band preset or start/stop MHz, bin width, gains (LNA/VGA; HackRF amp off), threshold, Start/Stop. It shows what's missing ("hackrf_sweep.exe not found: install HackRF tools, or set its folder").
- **Spectrum + waterfall:** a `WriteableBitmap` drawn at a fixed frame rate whatever the sweep rate. Click a point to zoom, and drag to set a range. Known channels are marked on the axis.
- **Candidates grid:** frequency, band/service guess, status, peak/avg dB, SNR, bandwidth, hits, duty, last seen, and a mini activity bar. Filter by New only, sort by any column.
- **Actions:** Ignore (adds to the ignore list), **Listen on scanner** (phase 4), **Add to list…** (pick or create a frequency list; names from the band plan), Export CSV.

---

## 6. Phases

| Phase | Deliverable | Done when |
|---|---|---|
| **1. Sweep, detect, review** | `ScannerMaster.Sdr` with SweepToolSource (hackrf_sweep, rtl_power, soapy_power), CsvFileSource, SimulatedSpectrumSource, accumulator, detector, activity tracker, US band plan; Signal finder tab with spectrum, waterfall, candidates and **Add to list** | A simulated sweep and a real `hackrf_sweep` on VHF/UHF produce a candidate list that matches what a scanner hears, and the chosen ones reach an SD card through the existing **Write to SD card** |
| **2. Native HackRF** | `HackRfSweepSource` (P/Invoke, sweep API) with device pick by serial, gains, amp warning; receive-only test | Same results as phase 1 without hackrf_sweep.exe; unplugging the HackRF stops cleanly |
| **3. Native bladeRF** | `BladeRfSource`: retune/capture/FFT stepping with quick tune, then `Fft` | VHF/UHF sweeps comparable to the HackRF's; measured sweep speed documented |
| **4. Scanner-assisted identify** | `IReceiverDriver.TuneAsync` for every family, plus `QSH` for SDS (syntax [verify]); **Listen on scanner** holds the scanner on the candidate and records tone, NAC, mode and a short audio clip into the candidate | Tones/NACs read from an SDS200 fill in the candidate, and the **Tone** field reaches the frequency list |
| **5. Programming beyond SD card (optional)** | Tone written to the SD-card favorites record (format [verify]); CHIRP-format CSV export for other radios; remote channel programming for older Uniden (CIN in program mode) **[verify]** | A found channel with its tone plays on the scanner with no hand editing |
| **6. Review and comfort** | `SignalStore` (signals.db: sweeps and their signals, reopened later); spectrum zoom (wheel, double-click, drag) with the user's channels ticked on the axis and **Sweep this range**; band plans as JSON files; overload warning | A long sweep can be closed and reopened with its names and tones; a regional plan loads from a file; turning the gain up too far shows the warning |
| **7. Activity history** | On-air periods per signal (`ActivityRecorder`), the **Activity** column, the selected signal's timeline and busy-by-hour chart (`ActivityProfile`), kept in signals.db | An overnight sweep shows which channels are used at which hours, and still does when reopened |
| **8. Unattended identify** | `IdentifyQueue` and **Identify all new**: on-air and busiest first, up to 3 tries where nothing was heard, the selected signals only when several are selected, **Keep going** while the sweep runs | An unattended run ends with the tones and NACs of every signal that was active while it ran |
| **9. Compare sweeps** | `SweepComparison`: new, gone (greyed rows) and changed (busier/quieter, stronger/weaker by SNR, tone) over the range both covered; **Compare with**, the **Change** column and **Changes only** | Two sweeps of a band a week apart show which channels appeared, went quiet or changed |
| **10. Scheduled sweeps** | `SweepSchedule` (run length, start-to-start interval, optional daily window); **Repeat** saves each run and compares it with the one before, with a log of what each run found | A band swept for 15 minutes every hour overnight leaves a saved sweep per run and a log of what appeared and went |
| **11. Control channels** | `ContinuousSignals`: continuous signals sorted into likely control channel, carrier, data or broadcast by width, level spread and band; possible trunked systems (control channels plus nearby signals that come and go); the **System** column and **Show** filter | A sweep of an 800 MHz site picks out its control channel and groups its voice channels with it, and the receiver's birdie is called a carrier |
| **12. Alerts** | `SignalAlerts` (new signals once each, continuous signals gone quiet and back, by SNR and band); notifications through a tray icon, taskbar flash, optional sound, an alert log; Repeat runs alert on what changed | Leaving a band sweeping with alerts on brings up a notification for a new signal and for a control channel that stops |
| **13. System to scanner** | **Add system to list** (conventional channels, control channel avoided); `ScannerCard.WriteTrunkedSystem` (one site, ID Search on, layout copied from the card, backup first) behind **Write system to card…** | A system found on 800 MHz is on the scanner's card as a trunked system the scanner follows **[verify on hardware]** |
| **14. Sweep report** | `SweepReport`: one self-contained HTML page with the spectrum or a signal map, activity by hour, systems, comparison, Repeat log and the signal table with activity bars; **Report…** | A night's sweep can be saved as a page that opens in a browser, prints and can be sent to someone |
| **15. RadioReference lookup** | `RadioReferenceClient` (SOAP2, rpc/encoded, hand-built requests), `RadioReferenceCache` (two weeks, on disk), `RadioReferenceLookup` (county then state frequency search; systems matched by site frequencies); **Look up**, **Account…**, a RadioReference column; Write system to card uses the real system, site and talkgroups | Found signals get their real names and tones, and a found trunked system goes to the scanner complete, without typing anything in |
| **16. Classify with the SDR** | `IIqSource` (libhackrf, libbladeRF, hackrf_transfer, rtl_sdr, simulated) records 1.5 s of IQ; `SignalClassifier` finds the signal, its bandwidth and symbol rate, and reads P25 NAC and data unit, DMR colour code, NXDN sync and CTCSS tones; **Classify** and an SDR heard column; a running sweep pauses meanwhile | A found signal says what it is, digital or analog, with its tone or NAC, without a scanner |
| **17. Listen with the SDR** | `IIqSource.StreamAsync` (the same five sources, continuous); `Demodulator` (FM with CTCSS removed, AM, broadcast FM; squelch on signal over noise in the channel); `TransmissionRecorder` (a WAV per transmission); **Listen**, mode, squelch, volume, **Record** and a level meter; a running sweep pauses meanwhile | A found analog signal can be heard on the PC and saved, without a scanner |
| **18. Scan with the SDR** | `IqTuning` (streams retune while running: libhackrf and libbladeRF in place, the tools by restarting); `SdrScanner` (channels grouped into stretches the SDR hears at once, all measured from one spectrum, stop on the strongest over the squelch, hang, hold, skip, lockout, priority); **Scan** with a log; the tools under the spectrum in tabs | The SDR scans a band's found signals like a scanner, stopping on each call, with nothing but the SDR |

Phases 1-3 need no scanner. Phase 4 needs one connected. Each phase can ship on its own.

---

## 7. Testing

- **Simulated spectrum** from the `SimulatedScanner` timetable: calls show as signals of the right width at the right times, plus a noise floor, a fixed birdie and a wide FM broadcast carrier. Tests check that the detector finds every simulated channel, snaps it to the right raster, ignores the birdie once ignored, and marks channels already in a list as Known.
- **Recorded fixtures:** once hardware is available, save short `hackrf_sweep` and `rtl_power` CSV files (with nothing private in them) as test data for the parser and detector.
- **Parser tests** for both CSV styles: hackrf_sweep's MHz `-f` with microsecond timestamps, and rtl_power's Hz with no header.
- **Receive-only test:** reflection over the P/Invoke classes fails if any TX entry point is declared.
- **Hardware checklist** (manual): HackRF One and bladeRF 2.0 on VHF high and UHF against an SDS200 listening to the same band.

---

## 8. Risks and open questions

1. **Drivers on Windows.** HackRF and bladeRF each need their USB driver installed. The app can only detect "not found" and point to the install steps. How HackRF's Windows driver is installed isn't in its official docs **[verify]**.
2. **Bursty traffic.** A sweep visits each frequency only now and then, so short transmissions (trunked voice, DMR) can be missed. Mitigations: narrower ranges, longer runs, max-hold, and the scanner-assisted step.
3. **Strong local signals** overload a wide-open SDR (HackRF especially), causing false signals. Gains default low, and an overload hint shows when many strong peaks appear at once.
4. **Digital vs analog** can't be told reliably from a power sweep. The app says "possible" and leaves the decision to the user or to the scanner (phase 4).
5. **Tone field on the SD card.** `WriteConventionalList` clears the audio option field today; its format must be confirmed from a list the scanner itself wrote.

**Decisions for you:**
- Which hardware do you have to test with: HackRF One, bladeRF (which model), an RTL-SDR?
- Is the US band plan enough to start?
- Is it OK to rely on the device makers' installed software (tools and DLLs) instead of bundling them?
- Do you want phase 4 (identifying with a connected scanner) early, before the native drivers?

---

## Sources
- HackRF: [hackrf_sweep docs](https://hackrf.readthedocs.io/en/latest/hackrf_tools.html), [hackrf_sweep.c](https://github.com/greatscottgadgets/hackrf/blob/master/host/hackrf-tools/src/hackrf_sweep.c), [hackrf.h](https://github.com/greatscottgadgets/hackrf/blob/master/host/libhackrf/src/hackrf.h), [HackRF One](https://hackrf.readthedocs.io/en/latest/hackrf_one.html)
- bladeRF: [COPYING](https://github.com/Nuand/bladeRF/blob/master/COPYING), [libbladeRF.h](https://github.com/Nuand/bladeRF/blob/master/host/libraries/libbladeRF/include/libbladeRF.h), [bladeRF 2.0 micro](https://www.nuand.com/bladerf-2-0-micro/)
- RTL-SDR: [rtl_power.c](https://github.com/osmocom/rtl-sdr/blob/master/src/rtl_power.c), [about RTL-SDR](https://www.rtl-sdr.com/about-rtl-sdr/)
- SoapySDR: [SoapySDR](https://github.com/pothosware/SoapySDR), [soapy_power](https://github.com/xmikos/soapy_power), [radioconda](https://github.com/radioconda/radioconda-installer)
