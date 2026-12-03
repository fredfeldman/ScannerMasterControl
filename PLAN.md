# ScannerMasterControl: Plan

A Windows desktop "master control" for Uniden SDS100 and SDS200 scanners: live status, remote keypad and navigation, hold and avoid, audio, logging, and list browsing. It should be able to replace the ProScan / Sentinel remote-control use case for one or more scanners.

> Status: Phase 0 probe built (`src/ScannerMaster.Probe`). On 2026-12-01 it was run against an SDS200 (firmware 1.23.01) over USB. MDL, VER, GSI, GLT, STS, GLG, PWR, VOL, SQL, DTM and LCR all answered, BAV returned ERR, and the multi-line XML framing was confirmed.
>
> **Phase 1 is code-complete:** `Uniden.Protocol` and `Uniden.Session` are built, with 32 tests in `tests/Uniden.Tests`. A 90-second `smc-probe soak` on the SDS200 gave 165 pushes, 0 parse errors and 5 calls logged. Still open: a multi-hour soak, a real USB unplug/replug test (the reconnect logic is only covered by the fake-scanner tests so far), and the UDP path on hardware.
>
> **Phase 2 MVP UI is built** (`src/ScannerMaster.App`, WPF on .NET 10 with the Fluent dark theme). On the SDS200 it was checked for: connect and identify, the live display, the recent-calls list, the console (`GLT,FL`), and a clean close that sends `PSI,0` and frees the port.
> Also confirmed on hardware:
> - `VOL,n` and `SQL,n` reply `OK`.
> - `KEY,F,P` replies `KEY,OK`.
>
> Not yet tried from the app:
> - The other key codes, which come from the BCDx36HP spec (System `A`, Department `B`, Channel `C`, Menu `M`, Avoid `L`, Replay `Y`, knob `<` `>` `^`).
> - Long presses.
> - Moving the sliders.
>
> `CallTracker` moved into `Uniden.Session` and is shared by the app and `smc-probe soak`.
>
> **Phase 3 is built**: an SQLite call log with filtering and CSV export, network RTSP and line-in audio sources, per-call WAV recording, a Listen option and in-app playback. There are 49 tests. Results from 2026-12-01:
> - **Confirmed on hardware:**
>   - The call log in the app over USB: 9 real calls logged, still there after a restart, and the filter works.
>   - SDS200 UDP control: `MDL` and the multi-datagram `GSI` XML reply both work over the network.
>   - The SDS200 MAC prefix is `00-E0-11`.
> - **Not confirmed:**
>   - The SDS200 RTSP server answered TCP once and then refused port 554, even after a power cycle. It isn't yet known whether it needs a menu setting or allows only one client, or whether a bare OPTIONS request upset it. The client always sends TEARDOWN and explains a refused connection.
>   - Line-in recording on real scanner audio.
>   - The two-pass `discover` fix: the first sweep missed the scanner, probably because the ARP entry wasn't resolved yet.
> - **Open question:** several long "calls" (e.g. DFD Station, 106 s) may be open-squelch station alerts rather than voice. Worth checking against audio once it's available.
>
> **Phase 4 is built**: an Overview tab with scanner tiles and a combined call log, one tab per scanner with its own profile, the Lists tab (lazy GLT tree) and favorites quick keys. There are 60 tests. Results from 2026-12-01:
> - **Confirmed on hardware:**
>   - GLT `FL`, `SYS,<fl>`, `DEPT,<sys>`, `SITE,<sys>`, `TGID,<dept>` and `CFREQ,<dept>`.
>   - One request streams all pages by itself, `No` 1 to n with `EOT="1"` on the last.
>   - In the app's tree: 12 lists → systems → departments + Sites → 14 talkgroups, and 15 GMRS frequencies from 3 pages.
>   - `FQK` returns 100 values, all 0 when no list has a quick key.
>   - Side by side: the SDS200 over USB and the simulator over UDP, connected at the same time, with calls from both in the combined log.
> - **Not confirmed:**
>   - Whether FQK values 1/2 mean on/off, and the `FQK,s0..s99` set command. The scanner here has no quick keys assigned, and the toggle buttons aren't exposed to UI Automation, so the toggle was never clicked.
>   - `SQK`/`DQK`: these return `ERR` with no arguments.
>   - Hold/avoid/jump from the list browser: not built, because HLD/AVD/JNT syntax is unverified and they change scanner state.
>   - A real SDS100 as the second scanner.
>
> **Phase 5 (release 1.0.0) is built**:
> - Shared `Directory.Build.props` (version 1.0.0), an app icon, and the exe renamed to `ScannerMasterControl.exe`.
> - `AppPaths` with portable mode (`portable.txt`), and window placement memory.
> - `AppLog`: daily logs and crash reports; UI exceptions are caught and the app keeps running.
> - `build/publish.ps1`: self-contained single-file exes, zipped to about 112 MB.
> - README rewritten as a user guide; DESIGN.md and CHANGELOG.md added. There are 62 tests.
>
> The published exe was verified on 2026-12-01 from an unzipped copy in portable mode:
> - It connected to the SDS200 over USB and logged 7 calls.
> - `data\` held settings, `calls.db` and logs, and the AppData settings were untouched.
> - It closed cleanly.
> - The published `smc-probe.exe` also works.
>
> Not done: a git repository and the v1.0.0 tag, which wait for the owner's go-ahead. Items marked **[verify]** come from community knowledge or the leaked spec. Confirm them against real hardware and current firmware before code depends on them.

---

## 1. Goals and non-goals

**Goals (v1)**
- Connect to an SDS100 over USB serial, and to an SDS200 over USB serial or Ethernet.
- Show a live mirror of the scanner: system, department, channel, frequency or TGID, mode, RSSI, squelch, volume, hold and avoid state, UID, and GPS location.
- Remote-control the scanner: virtual keypad, knob, hold, avoid, scan, quick keys, volume, squelch, and jump to a frequency or channel.
- Log every hit to a call log (SQLite) and export it to CSV.
- Play live audio from an SDS200 over the network, and record calls per transmission.
- Support several scanners at once, each in its own tab or panel.

**Non-goals (v1)**
- Full favorites-list editing or programming. That is Sentinel's job; read-only browsing comes first.
- Firmware updates.
- Cross-platform UI. Windows comes first, but the core library stays platform-neutral.

---

## 2. Device facts the design relies on

| Topic | SDS100 | SDS200 |
|---|---|---|
| USB | CDC virtual COM. Select **"Serial Port"** in the scanner's USB prompt; Mass Storage mode has no remote commands | Same |
| Serial settings | 115200 8N1 **[verify]** (USB CDC ignores baud in practice) | Same |
| Ethernet | none | UDP remote commands on port **50536** (confirmed, fw 1.23.01); audio over **RTSP** on port 554 **[verify: refused after first connect]** |
| Audio to PC | none over USB, so line-out capture only | RTSP stream over the network |
| microSD | `BCDx36HP\` tree: `HPDB\` (s_*.hpd), `favorites_lists\` (f_list.cfg, f_*.hpd), tab-separated text | Same |

**Command protocol:** ASCII lines in the form `CMD[,arg...]\r`, with the reply `CMD,payload\r`. The commands that matter:

| Command | Purpose |
|---|---|
| `MDL`, `VER` | Model and firmware, used to identify SDS100 vs SDS200 |
| `GSI` | Get Scanner Info: one **XML** snapshot of the full display and reception state |
| `PSI,<ms>` | Push Scanner Info: the scanner sends GSI-style XML on an interval. This is the main status feed |
| `GLT,<type>[,...]` | Get List as XML: FL, SYS, DEPT, SITE, CFREQ, TGID, … (used by the list browser) |
| `KEY,<code>,<P\|L\|H\|R>` | Virtual key press, long press, hold, or release, plus the knob (`<`, `>`, push) |
| `HLD`, `AVD`, `JPM`, `JNT`, `QSH` | Hold, avoid, jump mode, jump to number tag, quick-search hold |
| `FQK` / `SQK` / `DQK` | Favorites, system, and department quick-key states |
| `VOL`, `SQL` | Volume and squelch |
| `PWR` | RSSI and frequency |
| `DTM`, `LCR` | Date/time, and location/range |
| `MNU`, `MSI`, `MSV`, `MSB` | Menu navigation for remote menu access |
| `URC` | Start and stop user recording |
| `POF` | Power off |

**Confirmed on an SDS200 (firmware 1.23.01) on 2026-12-01:**
- `PSI,500` replies `PSI,OK`. Pushes then arrive with the header `PSI,<XML>,` (not `GSI`) every ~540 ms, and `PSI,0` stops them.
- In a 2-minute capture, all 220 pushed XML documents parsed with no truncation over USB.
- An `Index="4294967295"` (0xFFFFFFFF) value means "none", for example no department or TGID while scanning.
- Start and end of a call: `Property/@Mute` switches from `Mute` to `Unmute`. While audio is open, `UnitID/@U_Id`, `TGID/@TGID` (e.g. `TGID:502`), `TGID/@SvcType`, `Property/@Rssi` and `P25Status` (`PT1`, or `Data` while idle) are filled in.

The published spec (v0.01 from April 2018, close to v1.05) is incomplete. A RadioReference thread found dozens of valid commands that it does not document. **Phase 0 therefore includes a probe tool** that records what the user's firmware actually answers.

---

## 3. Architecture

Stack: **C# / .NET 10**, with **WPF** for the UI. This matches the existing BlindScanPro and IQDecoder projects. Builds as a single-file portable Windows exe.

```
ScannerMasterControl.sln
├─ src/
│  ├─ Uniden.Protocol/        # pure, no I/O: command builders, reply parsers, GSI XML model
│  ├─ Uniden.Transport/       # ITransport: SerialTransport, UdpTransport (+ ReplayTransport for tests)
│  ├─ Uniden.Session/         # ScannerSession: request/response queue, PSI push stream, reconnect
│  ├─ Uniden.Audio/           # RTSP client -> PCM -> NAudio playback + per-call WAV/OGG recording
│  ├─ ScannerMaster.Core/     # multi-scanner manager, call logger (SQLite), settings
│  ├─ ScannerMaster.App/      # WPF UI (MVVM, CommunityToolkit.Mvvm)
│  └─ ScannerMaster.Probe/    # console: command discovery and traffic capture
└─ tests/
   └─ Uniden.Tests/           # one project: real SDS200 captures (TestData/) + FakeScanner-driven session tests
```

**Key design points**
- **One writer per scanner.** `ScannerSession` owns a single command queue. Each reply is matched to its request by the command echo (`CMD,`). Pushed PSI frames, which are unsolicited `GSI`-style XML, go to a separate channel. This avoids the classic problem of a PSI frame arriving between a request and its reply.
- **Framing.** Replies end at `\r`, but GSI and GLT XML can span many lines. Buffer until the closing tag (`</ScannerInfo>`, `</GLT>`). UDP replies can split XML across datagrams, so reassemble by tag, not by datagram **[verify]**.
- **State model.** `ScannerState` is an immutable record built from the latest GSI. The UI binds to an observable wrapper, and the logger diffs consecutive states to find the start and end of each transmission.
- **Model capabilities.** `IScannerCapabilities` is chosen from the `MDL` reply. For example, the SDS100 has no network or audio stream. The UI hides what a model can't do.
- **Transports.** Serial uses `System.IO.Ports`, with COM-port discovery by USB VID/PID. Confirmed: an SDS200 shows as `VID_1965&PID_001A`, "Uniden Serial Port". UDP takes the IP from user settings, sends a periodic keep-alive, and expects packet loss, so requests time out and retry.
- **Audio (SDS200).** The RTSP stream is consumed with a small RTSP/RTP client or an FFmpeg-based reader (decision in Phase 3). Audio is decoded to PCM and played through NAudio. Call recording is cut using the state-diff transmission markers, so each file maps to one log row.

---

## 4. UI sketch (WPF)

- **Scanner panel** (one per connected device): a large display clone (system, department, channel, frequency or TGID, UID, mode, signal bars), a status strip (hold, avoid, priority, record, battery or power), and a virtual keypad with a knob.
- **Quick keys bar:** favorites, system, and department quick keys as toggle buttons from `FQK`, `SQK`, and `DQK`.
- **Call log:** a live grid with time, system, channel, TGID, UID, duration, and RSSI. It supports filtering, playback of the recorded audio, and right-click actions to hold or avoid the hit or jump to it.
- **List browser:** a tree of favorites lists, systems, departments, and channels from `GLT`, with "jump to" and "avoid".
- **Console:** a raw command line with a traffic log, which helps power users and debugging.
- **Settings:** connections (COM or IP), audio device, recording folder, and log retention.

---

## 5. Phased delivery

| Phase | Deliverable | Done when |
|---|---|---|
| **0. Discovery** | `ScannerMaster.Probe`: connects over serial or UDP, sends MDL/VER/GSI/GLT, brute-probes 3-letter commands, saves raw captures | We have golden GSI and GLT captures from both an SDS100 and an SDS200, plus a list of supported commands on current firmware |
| **1. Protocol core** | `Uniden.Protocol` + `Uniden.Transport` + `Uniden.Session` with unit tests on the captures | Session holds a PSI stream for hours, survives a USB unplug and replug or network drop, and has no reply mismatches |
| **2. MVP UI** | WPF app: connect, live display, keypad, hold/avoid, volume/squelch, console | The scanner can be driven from the PC with no hands on the device |
| **3. Logging + audio** | SQLite call log, CSV export, SDS200 RTSP audio, per-call recording | Each logged call has a matching audio clip on the SDS200 |
| **4. Lists + multi-scanner** | GLT list browser, quick keys, multiple sessions side by side | An SDS100 and an SDS200 run together in one window |
| **5. Polish / release** | Portable single-file exe, README, DESIGN.md, settings persistence, crash logging | Tagged v1.0 release |

**Later ideas:** read and write favorites on the SD card in Mass Storage mode, a waterfall or spectrum view if the firmware exposes it **[verify]** (an SDR-based signal finder is planned separately in [PLAN-SDR.md](PLAN-SDR.md)), a web or remote UI, alert rules (for example, notify on a given TGID or UID), and streaming to Broadcastify or Icecast.

---

## 6. Risks and open questions

1. **Spec drift:** the firmware has commands the spec doesn't document. Mitigation: build the Phase 0 probe first and parse XML tolerantly, ignoring unknown elements.
2. **USB mode:** the user must pick "Serial Port" on the scanner's USB prompt. The app should detect a device that is present without a COM port and explain this to the user.
3. **Sharing with other tools:** a COM port can be opened by only one program, such as ProScan or Sentinel. The UI must show a clear "port in use" error.
4. **UDP reliability and RTSP details** for the SDS200 must be confirmed on hardware.
5. **Decisions needed from you:** WPF or Avalonia, whether an SDS100 is available for Phase 0 captures, and whether SDS100 line-in audio capture is wanted in v1.

---

## Sources
- [RadioReference: SDS100 Protocol Docs thread](https://forums.radioreference.com/threads/sds100-protocol-docs.373083)
- [RadioReference: Uniden Remote Command Specification thread](https://forums.radioreference.com/threads/uniden-remote-command-specification.451429/)
- [Uniden BCDx36HP Remote Command Specification v1.03 (predecessor protocol)](https://info.uniden.com/twiki/pub/UnidenMan4/BCD536HPFirmwareUpdate/BCDx36HP_RemoteCommand_Specification_V1_03.pdf)
- [RadioReference wiki: SDS100](https://wiki.radioreference.com/index.php/SDS100), [SDS200](https://wiki.radioreference.com/index.php/SDS200)
