# Changelog

## 1.0.0 (2026-12-01)

First release. Tested on an SDS200 (firmware 1.23.01).

### App
- **Scanners:** one tab per scanner over USB serial or network (SDS200), with an Overview of live tiles and a combined call log.
- **Display:** live mirror of the scanner display (system, department, channel, TGID, unit ID, frequency, site, signal/RSSI, HOLD/AVOID/REC/ATT/KEY LOCK).
- **Remote control:** keys (press and long press), knob, keypad, volume, squelch, and a raw command console.
- **Call log:** stored in SQLite, with a filter, CSV export (formula-safe) and per-scanner views.
- **Audio:** SDS200 network stream (RTSP) or a PC line-in. One WAV is recorded per call, including 0.75 s of audio from before the call was detected; recordings can be played back in the app, or heard live through the PC speakers.
- **Favorites browser:** lists, systems, departments, sites, talkgroups and conventional frequencies, plus favorites quick keys.
- **Connection handling:** automatic reconnect after a USB unplug, network drop or stalled status pushes. Closing the app releases the scanner cleanly (`PSI,0`).
- **Setup:** finds the Uniden COM port automatically and finds SDS200s on the LAN.
- **Portable mode** (`portable.txt`), window position memory, daily app logs and crash reports.
- **Distribution:** self-contained single-file `ScannerMasterControl.exe`; no .NET install needed.

### smc-probe
- `ports`, `discover`, `info`, `send` (`--listen`), `monitor`, `repl`, `scan`, `soak`, `audio` and `simulate`.

### Known limits
- SDS200 network audio is not confirmed on hardware (the test unit refused RTSP after its first connection).
- Not tested yet:
  - An SDS100.
  - Line-in recording of real scanner audio.
  - Key codes other than Func.
  - Switching favorites quick keys.
- No hold, avoid or jump actions in the favorites browser.
