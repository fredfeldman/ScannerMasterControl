# Changelog

## 1.31.2 (2026-12-10)

### Fixes
- **Restore settings says when it's done.** After the restart, the app now shows what was restored and what to enter again; before, it restored quietly.
- **The simulated scanners no longer drop recordings.** One of their sample APRS packets stopped their audio for 10 seconds each time it came round, so calls in that time weren't recorded.

## 1.31.1 (2026-12-07)

### Fixes
- **Speech to text works in the downloaded app.** In 1.31.0 it stopped with "Native Library not found", because Whisper's DLLs were packed inside the exe; they now come in a runtimes folder next to it. Keep that folder with ScannerMasterControl.exe.
- The speech to text status shows the calls still waiting when you transcribe earlier calls with it switched off, and the call filter says "1 call matches".

## 1.31.0 (2026-12-07)

### New
- **Speech to text on this PC (Whisper).** Tick "Turn recorded calls into text" at the bottom of the Overview, and download a model once (75–466 MB, you choose). Each recorded call's words show in a Said column, in the web remote, and the call filters search them. Nothing is sent anywhere. "Transcribe earlier calls" catches up on the latest 200.
- **Upload status on each call.** The call logs and the web remote show what happened to each call for each service: waiting, sent, trying again or failed (and why).
- **Send test** on each upload service sends your latest matching call right away and says what the service answered.
- **Uploads for conventional calls.** List the channels for each service, e.g. "154.430=1, 155.1=2" (frequency = the service's talkgroup or slot ID). Other conventional calls aren't sent.
- **Back up and restore all settings in one file** (Overview, "Backup and profiles"): every setting, talkgroup and unit names and band plans. API keys and passwords aren't included; restoring on the same PC keeps the ones you have. The app restarts to restore, and keeps the old settings as settings.json.before-restore.
- **Play buttons and a filter on the Overview's All calls list.**
- **APRS messages to your callsign** (any SSID) get their own tab, and a Windows notification if you want one.
- **Alerts on the web remote.** Alerts show there too, with a sound (the bell button) and a phone notification if you allow it.

### Changes
- The Overview's clean-up and speech to text settings fold away at the bottom, so the call list keeps its room on small screens. Export and import of scanner profiles moved into the "Backup and profiles" menu.

### Fixes
- **The signal finder shows your saved radio as "(not plugged in)"** rather than quietly switching to another.
- **Look up asks first** when it would look up more than 20 signals, and Look up and Classify say when the selected rows aren't in the current sweep.
- "Classify selected" in the signal finder's right-click menu classifies only the selected rows.

## 1.30.1 (2026-12-05)

### Fixes
- **Typing a bad port for remote access no longer signs phones out.** Putting the old port back used to restart the remote server.
- **The signal finder remembers your radio when it's unplugged.** Clicking Refresh with no radio found used to forget the one you picked.
- **Talkgroup ranges with spaces work for uploads.** "1200 - 1299" used to stop every upload for that target.
- **Renaming a scanner to the name of one removed earlier asks first,** because the old scanner's calls would show in its log.
- **Import from card waits for a backup, restore or write to finish.**
- **Look up in RadioReference no longer asks every time.** The button looks up every signal shown (or the ones selected, when you pick several); right-click a row for "Look up selected" or "Classify selected".
- **Call and APRS packet totals stay right** when a call or packet arrives while a search is being read.
- **Clear waits during a Repeat run,** because each run is compared with the last one as a whole.

## 1.30.0 (2026-12-05)

### Safer
- **Renaming a scanner keeps its call history.** Its logged calls move to the new name (before, its call log went empty), and a name another scanner already has is refused.
- **Clear in the signal finder no longer loses work.** During a sweep, what was found so far (names, tones, lookups, classifications) is kept under Saved sweeps, and the rest of the sweep is saved as a new one.
- **Upload talkgroup lists the app can't read now send nothing, not everything.** "Fire dispatch" or "TG1200" in the Talkgroups box used to upload every talkgroup; now the target says which part it can't read, and waits.
- **Asks before:**
  - removing a scanner (and the × is disabled for the last one);
  - deleting recordings with Clean up now, showing how many and how big. New clean-up limits wait until you confirm them this way before the hourly clean-up uses them;
  - deleting a talkgroup or unit name, removing channels from a frequency list, removing an upload target with its API key, and making a new web remote access code.
- The Delete key in the IDs and frequency-list grids asks first, like the buttons.

### Easier
- **Settings are kept as soon as you change them**: the scanner's type, port, IP, server, baud rate and update interval, and the signal finder's source, range, bins and gains. Before, they were only saved on Connect or Start.
- **A number the app can't read is no longer ignored**: Start and Repeat say which box is wrong instead of sweeping the old values. A web remote port outside 1024-65535 or an update interval outside 100-5000 ms is reported and put back.
- **Look up** with one signal selected asks whether you meant just it or all of them; **Classify** with none selected asks before working through more than 20.
- **Fits smaller screens and 150% scaling:** the window can be made smaller (960 × 560), the scanner's connection bar and the Overview rows wrap instead of clipping, scanner tiles scroll, and the signal finder's Repeat and alerts fold away under one line.
- **Stays responsive:** the call log and APRS searches, call log export, and SD card back up, restore and write run in the background.
- **Keyboard and screen readers:**
  - The spectrum can be used from the keyboard: click it, then + and − zoom, Left and Right pan, Home or Esc show the whole sweep, Up and Down move the threshold.
  - Shift+Enter on a scanner key is a long press, like right-click.
  - The favorites tree's menu opens with the Menu key or Shift+F10.
  - Buttons say what they stop ("Stop sweep", "Stop classifying"…), the knob and filter boxes have names, and the tab's connection dot has a tooltip and grows while receiving.
- **Clearer messages:**
  - Scanner replies read "done" or "the scanner refused it" instead of "KEY,OK" or "NG".
  - The opening hint suits the scanner type.
  - Favorites commands say when the scanner isn't connected.
  - Copy confirms.
  - The signal finder shows a banner if sweeps can't be saved.
  - The IDs export counts what it really wrote.

### Web remote
- When the connection drops, a banner says "Reconnecting…" and the controls are greyed out; calls heard meanwhile appear when it's back.
- Live audio paused by the phone (locked or switched away) says so, and resumes when you come back or tap the page.
- New calls keep arriving while the list is filtered, and the play button you were on keeps its focus as the list updates.

### Fixes
- **Uploads:** when the upload queue was full (500 calls, for example during a long outage of the service), calls were dropped but still counted as waiting, so the count never went back to 0. They are now counted as failed, with a line in the log.
- **RTL-SDR:** if processing the received samples failed, listening went silent with no error and the dongle kept streaming until Stop. It now stops and shows the error.
- **Signal finder:** if another window or a notification took the mouse while you were dragging the threshold line, the line kept following the mouse after you let go.

## 1.29.0 (2026-12-05)

### Signal finder
- **Military air 225-400 MHz** and **6 m amateur** are now in the **Band** list for every built-in band plan (50-54 MHz in the Americas and Australia, 50-52 MHz in Europe and the UK). Signals found from 50.0 to 50.3 MHz are taken as SSB/CW on a 1 kHz raster, and the rest of 6 m as FM.
- **The threshold is easier to set:**
  - It is drawn on the spectrum as a dashed pink line along the noise floor, so you can see which peaks clear it. Drag the line up or down to change it.
  - The list follows at once, both ways. Raising it hides signals already found whose peak is under it, and the count shows beside the slider; lowering it brings them back. Before, a change only applied to new sweeps.
  - **Auto** sets it from the noise seen so far: about four times how far the noise wanders, 6 dB at least. Smoothed sources get a low threshold, jumpy ones a higher one.
  - The slider now goes from 3 to 40 dB, and the setting is saved as soon as it changes.

## 1.28.0 (2026-12-05)

### Talkgroup and unit names, and alerts
- A new **Talkgroups & units** tab names talkgroup and unit IDs. Names show on the display mirror, in the call logs and in the web remote. An ID can be a range (1000..1099), and an entry can be limited to one system.
- Tick **Alert** on an entry to get a Windows notification (and a sound, if you like) when it's heard. The same ID doesn't alert again for the number of minutes you set. Every hit is listed in the tab.
- Right-click a call in a scanner's call log to name or watch its unit or talkgroup.
- **Import CSV…** reads RadioReference and other exports (ID or TGID or DEC, Name or Alpha Tag, Type, System). **Export CSV…** saves the list. The names are kept in ids.json.

### Recording clean-up
- On the Overview tab, recordings can be deleted automatically when they're older than a number of days or when they use more than a set size, oldest first. **Clean up now** runs it at once. Only the app's own dated WAV folders are touched, and nothing under 10 minutes old.

### RTL-SDR without extra programs
- A new **RTL-SDR** source in the Signal finder drives the dongle through librtlsdr directly, for sweeps, Listen, Scan and Classify, with no rtl_power or rtl_sdr. It retunes without restarting, so sweeps and scans are faster. Pick the dongle by serial number, and set its **PPM** correction (also passed to rtl_power and rtl_sdr now).
- Below 24 MHz it uses direct sampling.
- Not yet tried with a real dongle [verify].

### Listening with the SDR
- New **USB**, **LSB** and **CW** modes, with automatic gain.
- **Filter** sets the receive bandwidth (Auto is the mode's usual width). **Fine tune** nudges the frequency in 10 Hz steps (500 Hz with Shift) for SSB and off-frequency signals.
- **Tone squelch** opens only for a CTCSS tone or DCS code ("CTCSS 156.7", "DCS 023"), and the tone or code heard is shown beside it.
- **De-emphasis** can be 75 µs (the Americas) or 50 µs (Europe, Australia).
- DCS decoding was checked against generated signals only, not a real radio [verify].

### Web remote: listen live, tune, listen-only code
- **Listen live** plays the scanner's audio in the browser while it scans, about a quarter of a second behind. It needs an audio source set on the scanner's tab.
- **Tune** holds the scanner on a frequency typed in MHz, with an optional mode.
- A second, **listen-only** access code (Overview tab, **New** beside Listen-only code) lets people watch and listen without pressing keys, changing volume or tuning. **Clear** turns it off and signs those browsers out.

### Uploads
- A new **Uploads** tab sends recorded trunked calls to **rdio-scanner**, **OpenMHz** and **Broadcastify Calls** as they end. Each destination can be limited to some systems or talkgroups. OpenMHz and Broadcastify get AAC (M4A) made with Windows' own encoder.
- Use your own API keys from each service; they're stored encrypted for your Windows account. Failed uploads are retried three times, and a wrong key or address isn't retried.
- Conventional channels aren't uploaded, since these services file calls by talkgroup.
- Checked against stand-ins for the three services, not the live ones [verify].

### APRS map and iGate
- The APRS tab's station list has a **Map** beside it: each station's position, its recent track and its name, over a latitude/longitude grid. It works offline. Wheel to zoom, drag to move, click to select, double-click to fit.
- **Export KML…** saves the stations and tracks for Google Earth and other map programs.
- **iGate to APRS-IS** passes the packets heard on the air to the APRS-IS network (aprs.fi and others). Enter your amateur callsign; the passcode is worked out from it. Add a position and the iGate beacons it every 30 minutes. It only receives: nothing is transmitted. Third-party packets, queries, packets marked NOGATE, RFONLY, TCPIP or TCPXX, and repeats within 30 seconds aren't passed on.
- Checked against a stand-in server, not the live APRS-IS network [verify].

### Favorites browser: hold, avoid, jump
- Right-click a system, department or channel in the favorites browser to **Hold here**, **Avoid** (for good or until power-off) or **Stop avoiding**. On a channel, **Jump here and scan on** carries on scanning from there.
- The commands follow Uniden's BCDx36HP/SDS specification (HLD, AVD, JPM) and are not yet tried on a scanner [verify].

### Band plans for other regions
- **Canada**, **United Kingdom**, **Europe (CEPT)** and **Australia** are now built in beside the United States. They have each region's rasters and named channels: international marine channels (with coast frequencies), PMR446, LPD433, UK CB, Australian UHF CB 1–80, Weatheradio Canada and the AAR railroad channels.
- **Edit…** now starts a new plan file from the plan you have chosen.

## 1.27.0 (2026-12-04)

### Fixes
- **Settings and lists survive a crash or power cut.** settings.json and saved frequency lists are now written to a temporary file and swapped in, keeping the copy before as .bak. A file that can't be read is kept as .bad-<time>, and the copy before it is used, with a message saying so. Before, a damaged settings.json was silently replaced by default settings, losing every scanner profile.
- Frequency list edits are saved a moment after each change, not only when you switch lists or close the app.
- **Card restore no longer leaves a half-empty card.** The backup is unpacked beside the favorites folder first and the folders are swapped only once it has all unpacked. A damaged backup or a card pulled out part-way leaves the card as it was.
- **Typing a frequency the grid can't read no longer blanks it.** The old frequency stays and the cell shows the error. A decimal comma (154,4300) is accepted.
- **Recording errors no longer stop calls being logged.** A full disk, a removed drive or a protected folder ends that recording with a message. Listening, APRS decoding and the call log carry on.
- **Key presses are no longer sent twice.** When a scanner was slow to answer, commands were resent, so a Hold press could cancel itself. Now only reads and settings that set a value are resent.
- **A late reply is no longer taken as the answer to the next command.** After an unanswered command the app resyncs with the scanner before the next one. Before, replies could stay one behind, and the favorites browser could show the wrong system's departments.
- **Listen and Scan with the SDR:**
  - Changing the mode quickly twice can no longer leave a second, unstoppable player running.
  - Any error now stops listening cleanly with a message. Before, some errors left it stuck on, and Stop then failed.
- **hackrf_sweep, rtl_power, hackrf_transfer and rtl_sdr are now given time to let go of the SDR** before the next program opens it, so Listen after a sweep no longer fails with "device busy". A sweep program that fails part-way is now reported, instead of looking like a normal end.

## 1.26.0 (2026-12-04)

### Fixes
- The HackRF source now works with radioconda and other conda installs. It finds libhackrf under its conda name, hackrf-0.dll, and the Tools folder can be the top of the install (for example C:\HackRF): its Library\bin and bin folders are searched too.

## 1.25.0 (2026-12-04)

### Signal finder: scan with the SDR
- **Scan** makes the SDR a scanner over the found signals, with no scanner needed. It uses the selected signals (two or more) or every signal shown, leaving out ignored ones. It stops on each one in use, plays it and carries on after 2 seconds of quiet.
- It checks every signal within the SDR's bandwidth at once, so a band's signals are covered in a few hops. The HackRF and bladeRF retune without stopping. hackrf_transfer and rtl_sdr restart at each hop, which is slower.
- **Skip** moves on. **Hold** stays on the signal being heard. **Lock out** leaves a signal out until **Unlock all**.
- **Priority** makes the selected signal the priority channel. It is checked after every other stretch of the band, and takes over as soon as it is in use.
- It shares the mode, squelch, volume and **Record** with Listen, and **Stop** ends either. With Record on, each stop is saved as a WAV file and becomes the signal's clip.
- A log lists each stop: when, which signal, how long and how strong.
- The tools under the spectrum are now grouped in three tabs so the signal list keeps its room: **Saved sweeps and compare**, **Listen and scan with SDR**, and **Identify with scanner, RadioReference**. The spectrum also takes a little less of the height; drag the bar between them to change it.
- hackrf_transfer and rtl_sdr: a read that ended halfway through a sample swapped I and Q for the rest of the recording. Fixed.
- Tested with made-up signals and the simulation; not yet tried with a real SDR [verify].

## 1.24.0 (2026-12-04)

### Signal finder: listen with the SDR
- A new **Listen with SDR** row plays the selected signal through the PC's speakers with the sweep's own SDR, without a scanner. Press **Listen** on another signal to move to it, and **Stop** when done.
- **Auto** picks AM for aircraft and CB, wide FM for broadcast stations, and FM otherwise, or follows what **Classify** heard. You can also choose **FM**, **AM** or **Wide FM** yourself.
- FM leaves out CTCSS tones and DCS, so only the voice is heard.
- The **squelch** mutes the sound until the signal is that many dB over the noise (0 leaves it open). The noise is measured beside the signal, so the squelch works the same with any SDR and gain. A bar and a line show the signal's level and whether the squelch is open.
- **Record** saves each transmission as a WAV file in an SDR folder inside the recordings folder. A transmission ends after 2 seconds of quiet, and clicks under half a second aren't kept. The newest file becomes the signal's clip, so **Play clip** plays it.
- It works with a HackRF or bladeRF (through their libraries), hackrf_transfer or rtl_sdr, and the simulation.
- A running sweep pauses while you listen and carries on when you stop. Classify and Start wait until listening stops; a scheduled Repeat run stops listening and starts.
- Digital signals (P25, DMR, NXDN) only sound like data noise: the SDR can't decode digital voice.
- Tested with made-up signals and the simulation; not yet tried with a real SDR [verify].

## 1.23.0 (2026-12-04)

### Signal finder: classify signals with the SDR
- A new **Classify** button beside **Report…** records 1.5 seconds of the selected signals (or, with none selected, every signal shown) with the sweep's own SDR and works out what each one is, without a scanner. The answer goes in a new **SDR heard** column:
  - **P25**, with its NAC, and whether it's a control channel, voice or data;
  - **DMR**, with its colour code, and whether it's a repeater, a radio or direct mode;
  - **NXDN48** or **NXDN96**;
  - other FSK by its baud rate (3600 baud is likely a Motorola control channel, 9600 EDACS or data);
  - **analog FM** with its CTCSS tone, **AM**, **wide FM** (broadcast), or a **bare carrier** (often a birdie);
  - **nothing on the air** when it was quiet during the recording.
- Tones and NACs it reads fill in the Tone column where it's still empty, and the signal is marked digital or not, so **Add to list** and **Write system to card…** use it. A system whose control channel was classified as Motorola is offered as Motorola.
- It works with a HackRF or bladeRF (through their libraries), hackrf_transfer or rtl_sdr (with those sources), and the simulation. A running sweep pauses while the SDR records, then carries on.
- What it heard is kept with the saved sweep, and goes in the **Report** and **Export CSV**.
- Tested with made-up signals and the simulation; not yet tried with a real SDR [verify].

## 1.22.0 (2026-12-04)

### Signal finder: RadioReference lookup
- **Look up** asks the RadioReference database about the selected signals, or every signal shown, and puts what it lists in a new **RadioReference** column: description, category, mode, tone and whether it's encrypted. It searches your county first, then the whole state. Names and tones you haven't changed are filled in.
- Possible trunked systems are matched to the real system and site whose frequencies hold the found control channel. The System column and the summary show the real name, type and site.
- **Write system to card…** then writes that system under its real name and type with all the site's frequencies. It can also write the system's talkgroups, grouped by category, with names, audio type and function tag. Encrypted talkgroups are set to avoid, or left out. The talkgroup layout is copied from a talkgroup already on the card.
- **Account…** holds your RadioReference username and password, the program's API key and your ZIP code, with a **Test** button. The password and key are stored encrypted for your Windows account, never as plain text.
- You need a RadioReference Premium subscription. The API key is issued by RadioReference (apply at https://www.radioreference.com/account/api/apply).
- Lookups are kept for two weeks, so the same signals aren't asked for again. **Ask again** refreshes them.
- The **Report** and **Export CSV** include the RadioReference column.
- Tested against a stand-in for the RadioReference service; not yet tried against the live service or on a scanner [verify].

### Signal finder: sweep report
- A new **Report…** button beside **Export CSV…** saves the sweep shown as one web page to keep, print or share, and opens it in your browser. It works for a running sweep, one just ended, or a saved sweep that's open.
- The page shows:
  - what was swept: range, bins, source, band plan and how long it watched, with counts of new, known and always-on signals;
  - the spectrum (average and max hold) with the signals marked. A saved sweep doesn't keep its spectrum, so it gets a map of the signals by frequency, as tall as their SNR;
  - transmissions by hour of the day;
  - the possible trunked systems, the comparison with an earlier sweep and the Repeat log, when there are any;
  - a table of the signals with names, tones, systems, changes, levels, how busy they were, an activity bar of when each was on, and what the scanner heard.
- The page is self-contained (no scripts or outside files), prints cleanly, and follows the browser's light or dark setting. Ignored signals are left out when **Hide ignored** is ticked, as in the grid.

## 1.21.0 (2026-12-03)

### Signal finder: a found trunked system to the scanner
- Two new buttons beside **Show** work on the possible trunked system chosen there, or on the selected signal's system.
- **Add system to list** adds it to the list under **Add to** as conventional channels. The control channel is set to avoid (it's data) and the other channels are kept, so a scanner without trunking can still hear the traffic.
- **Write system to card…** adds it to the scanner's SD card as a new favorites list holding one trunked system with one site. The site's frequencies are the control channel first, then the other channels. The system is written with **ID Search** on and one empty talkgroup group, so the scanner follows the control channel and finds the talkgroups itself.
- The dialog asks for the card, the system type (P25 or Motorola, plus any type already on the card), the list name and the system name. A sweep can't tell the type, so P25 is suggested when the scanner heard the system as digital, and Motorola for an analog 800/900 MHz system.
- As with conventional lists, the record layout is copied from a trunked system already on the card, and the card is backed up first. A Motorola system below 800 MHz also needs a band plan, which isn't written. Not yet tried on a scanner [verify].

## 1.20.0 (2026-12-03)

### Signal finder: alerts
- A new **Alerts** row. **New signals** shows a Windows notification when a sweep finds a signal that isn't in your lists and isn't ignored. **Gone quiet** shows one when a signal that was on all the time (a control channel, a link) has been off for 2 minutes, and again when it's back. Both are off by default.
- **SNR at least** (default 15 dB) and **bands** (band names from the Band column, separated by commas, such as "800 MHz, UHF"; empty for all) keep the alerts down to what matters. A signal has to be seen 3 times before it counts as new.
- Each frequency alerts once, even across repeated sweeps, until **Reset**. Alerts within 15 seconds are gathered into one notification ("3 new signals: 851.0625, 851.1625, 851.2125 MHz").
- With **Repeat**, each run also alerts on what's new or gone since the run before.
- The notification comes from a tray icon that's there only while alerts are on. Clicking it brings the window back on the Signal finder tab. The taskbar button flashes, and **Sound** plays the Windows exclamation sound. A log beside the row keeps every alert, newest first.

## 1.19.0 (2026-12-03)

### Signal finder: control channels and possible trunked systems
- Signals that are on almost all the time are now sorted out in the **Hint** column. **Likely a trunking control channel** means steady in level, 6-30 kHz wide and in a land-mobile band. **A birdie or a carrier?** means narrower than a voice channel. **Data, paging or a repeater carrier?** covers the rest, and weather radio counts as a continuous broadcast.
- Each likely control channel is grouped with the signals that come and go near it in the same band (within 1 MHz below 300 MHz, 2 MHz up to 600 MHz, 5 MHz above) as a **possible trunked system**. Control channels close together in one band count as one system. A new **System** column says which system a signal is in ("System 1 control", "System 1"), and a blue line under the grid lists the systems.
- A new **Show** list narrows the grid to **Continuous only**, **Likely control channels** or one system, ready to select and add to a list. The CSV export has a System column.
- How much each signal's level varies is now measured and kept with saved sweeps. Sweeps saved before this get their hints worked out again when opened.
- With bins of 5 kHz or more, a carrier that falls across two bins can look as wide as a control channel. **Listen on scanner** tells them apart: a control channel is digital and never stops.

## 1.18.0 (2026-12-03)

### Signal finder: repeat sweeps on a schedule
- A new **Repeat** row: **sweep for [15] min, starting every [60] min**, optionally only **between** two times of day (such as 22:00 and 06:00, across midnight). Press **Repeat** and the range is swept on that schedule until you press **Stop**. The program has to stay open.
- Each run is saved as its own sweep and compared with the run before it (the first run with the latest saved sweep of the same range), so the **Change** column marks new, gone and changed signals as they appear.
- A log beside the button keeps one line per run, newest first: when it ran, how many signals it found, and how many were new, gone or changed ("21:00-21:15 run 3: 18 signals · 2 new, 0 gone, 1 changed since 20:00"). The blue text says when the current run ends or the next one starts.
- While repeating, the source, range and other sweep settings are locked. **Identify all new** with **Keep going** still works during each run.
- Up to 500 saved sweeps are now kept (was 100), so a schedule doesn't push older sweeps out within a day.

## 1.17.0 (2026-12-03)

### Signal finder: compare sweeps
- **Compare with** offers the saved sweeps that cover some of the same range. **Compare** marks each signal against the chosen one in a new **Change** column: **New**; **Gone** (shown as a greyed row, so it can still be added to a list or listened to); or what changed: busier or quieter, stronger or weaker, or a different tone. Unchanged signals are left blank.
- Levels are compared by SNR rather than raw level, so a different gain or receiver doesn't make every signal look changed. Busyness is compared only when both sweeps visited the signal enough to tell.
- Only the range both sweeps covered is compared. Signals outside it are marked as outside the other sweep rather than new or gone.
- A line under the grid sums it up ("Against 2026-12-01 21:00: 3 new, 1 gone, 2 changed, 14 the same"). **Changes only** hides the signals that are the same.
- It works for a running sweep, updating as the sweep goes on, and for a saved sweep that's opened. Compared with a later sweep, signals are marked "only in the later sweep" or "not in the later sweep" instead of gone or new.

## 1.16.0 (2026-12-03)

### Scanner tab: an Options panel to keep the screen tidy
- A new **Options** button beside **Disconnect** opens a panel with the scanner's settings grouped as **Audio** (Record calls, recordings folder, Listen, Decode APRS), **Call log** (Sticky calls), **Display** (Sticky display) and **Connection** (update interval). Press it again to close the panel.
- The connection bar, audio bar, call log toolbar and the space under the display no longer hold these, so nothing runs off the edge of a smaller window. Next to the button, a short line such as "Recording · Sticky calls" shows what's switched on while the panel is closed.
- The call log's Unit column is wider, so a sticky line's unit IDs fit.

### Scanner tab: sticky call log and sticky display (both off by default)
- **Sticky calls within [2] s** (under **Options**): while the scanner's delay time is still running, a new transmission on the same system and the same talkgroup or conventional channel updates the last line instead of adding one: its end, length, strongest RSSI, and every unit ID that talked ("7001, 7002"). A different talkgroup or channel always starts a new line. The scanners don't report their delay time, so set it here (default 2 s); the line also closes as soon as the scanner shows another system or channel.
- On an analog channel the scanner often reports the carrier a moment before it decodes the CTCSS/DCS tone. A transmission first seen without a tone, or under an untoned entry for the same frequency, still continues the line; two different tones on one frequency stay separate. The line keeps the toned channel's name.
- **Recordings:** a sticky line has one WAV. Between transmissions the recording pauses, and each new transmission starts with up to 0.75 s of pre-roll, so the file holds the whole exchange without the silent gaps. The line is written to `calls.db` once, when it closes, with its total length from the first key-up to the last. While it can still grow, its length shows with "…" and the ▶ button appears when it closes. Lines go to the Overview, the web remote and the Signal finder when they close.
- **Sticky display: keep the last call shown while scanning** (under **Options**): between calls the display keeps the last call instead of the systems the scanner passes, dimmed, with a green **SCANNING · last call 12:03:05** mark. The next call replaces it. Signal, mode and the HOLD badges stay live. The web remote shows the mark in its overlay line.
- The simulated scanners now split each voice call into two key-ups with a short gap (the reply), and the simulated SDS reports an analog channel's tone a moment after the carrier, so both options can be tried without hardware.

## 1.15.0 (2026-12-03)

### Signal finder: identify every new signal unattended
- **Identify all new** has the scanner under **Identify with** listen to every new signal not yet identified, one after another, for the time set beside it. Signals on the air right now go first, since the scanner hears them at once, then the busiest. Each result fills in **Tone** and **Scanner heard** as **Listen on scanner** does.
- Where nothing was heard (a quiet channel between calls), the signal goes to the back of the queue and is tried again, up to 3 times. Signals already identified, known ones, ignored ones and broadcast stations are skipped.
- With several signals selected, it works through just those, including ones already in your lists.
- Tick **Keep going** to let it run with the sweep: when the queue is empty it waits for new signals and identifies them as they're found, until you press **Stop**.
- Results are saved with the sweep after each signal. At the end, the status line sums up how many were heard, with how many tones, NACs and other digital signals, and how many were tried 3 times with nothing heard. The scanner stays on the last frequency until you set it scanning again.
- Listening to a single signal now saves its result with the sweep straight away too.

## 1.14.0 (2026-12-03)

### Signal finder: when each signal is on the air
- Each found signal now records when it was on the air. Sightings a few seconds apart count as one time on, so a call is one entry, not one per sweep pass.
- A new **Activity** column shows that across the time the sweep watched, brighter where the signal was on more. Every row uses the same time scale, so you can see which channels are busy together.
- Select a signal to see its timeline with times underneath, a line such as "on 14 times, 3:20 in all, longest 0:45, last 14:47:30 · busiest 14:00-15:00", and a **busy by hour** chart: how much of each hour of the day it was on, scaled to its busiest hour. Hours the sweep didn't watch are left empty, so an overnight run shows the night's pattern.
- The history is saved with the sweep in `signals.db`, so a saved sweep shows it again when opened. For a replayed CSV, the times are the recording's own. Sweeps saved by 1.13 open as before, without a history.
- **Export CSV…** has a new **Times on** column.

## 1.13.0 (2026-12-03)

### Signal finder: saved sweeps, zoom, band plans and an overload warning
- **Saved sweeps:** every sweep that finds something is kept in `signals.db` (next to `calls.db`), with the names, tones and scanner results you added, and saved every 10 seconds while it runs. Choose one under **Saved sweeps** and press **Open** to see its signals again: add them to a list, export them, or listen to them on a scanner. Names and tones changed there are kept with it. **Delete** removes a sweep (after asking), and the newest 100 are kept. **Clear** closes a saved sweep without deleting it.
- **Zoom:** on the spectrum, turn the mouse wheel, double-click, or drag across a range to zoom in; right-click to see the whole sweep again. The waterfall keeps its history while you zoom. **Sweep this range** makes the zoomed part the new sweep range, and restarts a running sweep.
- **Your channels on the spectrum:** frequencies in your frequency lists are ticked along the frequency axis and named when there's room. Pointing at one shows its name.
- **Band plans:** the United States plan is still built in, and other plans can be added as JSON files (segments with their channel spacing, mode and service; band presets; channels with well-known names). Choose one under **Band plan**. **Edit…** opens the band plan folder, and the first time it puts a copy of the United States plan there to start from. A file that can't be read is named in the status line, with the reason.
- **Overload warning:** a bar warns when the sweep looks like an overloaded receiver: levels at the top of its range, or many strong signals packed close together (mixing products of strong local signals). It says to lower the gain and turn the HackRF amp off. The clipping level is set from the app's own FFT scaling; with hackrf_sweep and rtl_power it still needs checking on hardware.

## 1.12.0 (2026-12-03)

### Tones go to the scanner and to other radios
- **Write to SD card** now writes each channel's tone in the scanner's own format (`TONE=C156.7`, `TONE=D023`, `NAC=293`, as found in lists the scanner wrote), so a signal found and identified with the Signal finder plays on the scanner with its tone squelch set, with no editing by hand. Channels without a tone stay open (no tone squelch), as before.
- Reading a favorites list from the SD card, or live from the scanner, now brings its tones into the frequency list too.
- **Export…** on Frequency lists can save a **CHIRP CSV**, for programming other radios (handhelds, mobiles, other scanners) with CHIRP. CTCSS goes in as TSQL and DCS as DTCS, so the radio opens only for that channel; avoided channels are marked to skip; a P25 NAC goes in the comment (CHIRP has no NAC field); talkgroups are left out.

## 1.11.0 (2026-12-03)

### Signal finder: identify with a scanner
- **Listen on scanner:** select a found signal, pick a connected scanner under **Identify with**, and press **Listen on scanner**. The scanner stops scanning and holds on that frequency (quick search hold on Uniden scanners; the radio's own tune command on the others). For up to the set time (20 s by default) the app reads what the scanner reports: whether the squelch opens and for how long, the CTCSS tone, DCS code or P25 NAC, whether it's digital, the mode and the signal strength. It stops early once the same tone has been seen a few times. The scanner stays on the frequency afterwards so you can keep listening; set it scanning again when you're done.
- The result fills the signal's **Tone** and **Scanner heard** columns. **Tone** can also be typed in. If the scanner records calls, the recording of a call on that frequency is linked, and **Play clip** plays it.
- **Add to list** carries the tone into the frequency list, and digital signals go in with AUTO modulation so the scanner detects them. **Export CSV…** includes Tone and Scanner heard.
- Frequency lists have a new **Tone** column ("CTCSS 156.7", "DCS 023", "NAC 293"), saved in the list files and the CSV. CSV import reads tones from RadioReference exports ("156.7 PL", "023 DPL", "293 NAC") and from CHIRP's tone columns. Writing to the SD card still leaves the tone off (that's the next step).
- Which scanners can be tuned: SDS100/150/200 and BCD436HP/536HP, older Uniden models with quick search (BCD996XT/P2, BCD396XT, BCD325P2…), Icom CI-V, AOR, Kenwood TS, Yaesu CAT, FT-817/857/897, and rigctld, gqrx and SDR++. Tones and NACs are read back from Uniden scanners; the others report frequency, mode and signal. HomePatrol-1, Whistler, GRE/PSR, Alinco, VR-5000 and the Kenwood TH handhelds can't be tuned from the PC.
- Not yet tried on real scanners. The SDS's QSH frequency format and the way it reports a detected tone are taken from Uniden's BCDx36HP specification and the older models; the tests run against the simulated scanners, which now hold on a frequency and carry tones on their channels.

## 1.10.0 (2026-12-03)

### Signal finder: bladeRF
- New source **bladeRF** (2.0 micro, or the original bladeRF): sweeps through libbladeRF (`bladeRF.dll`, from the bladeRF software, PothosSDR or radioconda). The bladeRF has no sweep mode, so the app steps it: quick-tune values are worked out once per frequency, retunes are scheduled at sample timestamps in batches, and each capture starts after a settle time, so no block mixes two tunings.
- It uses the HackRF's band scheme (20 MS/s, the two 5 MHz bands either side of the tuned frequency), so both radios give the same rows, and the tuned frequency's DC spike never shows as a signal.
- **Device** and **Refresh** now work for both the HackRF and the bladeRF.
- The summary line shows the sweep rate (MHz/s or GHz/s).
- If the bladeRF is unplugged or stops sending, the sweep stops with a message. A missing DLL, no device, the FPGA not loaded, firmware or FPGA too old for timed sweeps, and a frequency range the board can't tune each get their own message.
- Receive only: only the receive channel is used, no libbladeRF transmit function is declared, and the test that guards the HackRF now covers the bladeRF too.
- Not yet tried with a real bladeRF. It was checked against the installed libbladeRF 2.6.0 with no board plugged in.

## 1.9.0 (2026-12-03)

### Signal finder: HackRF without hackrf_sweep
- New source **HackRF**: sweeps through libhackrf directly, so `hackrf_sweep.exe` isn't needed (just `hackrf.dll`, from the HackRF tools, PothosSDR or radioconda). The results match hackrf_sweep's, as it uses the same FFT sizes, window and bands.
- Choose which HackRF to use when several are plugged in (**Device**, **Refresh**).
- If the HackRF is unplugged or stops sending, the sweep stops with a message instead of hanging. Firmware too old for sweeping (USB API before 1.04), a busy device and a missing driver or DLL each get their own message.
- Receive only: the app declares no libhackrf transmit function, and a test fails if one is added. The RF amplifier is set off at every start unless **Amp** is ticked.
- The old **HackRF (hackrf_sweep)** source is still there.
- Not yet tried with a real HackRF.

## 1.8.0 (2026-12-03)

### Signal finder (SDR)
- New **Signal finder** tab: sweep a range with an SDR, see the spectrum and a waterfall, and get a list of the signals in use, ready to add to a frequency list and from there to the scanner's SD card.
- Sources: **HackRF** (`hackrf_sweep`), **RTL-SDR** (`rtl_power`), **SoapySDR** (`soapy_power`, for a bladeRF, Airspy, SDRplay and others), a **recorded sweep CSV**, or a **simulated** sweep that follows the simulated SDS200, so it can be tried without hardware. The tools are found in a chosen folder, on PATH or in their usual install folders.
- Each found signal is snapped to the US band plan's channel raster, named where it's a known channel (marine, NOAA weather, MURS, FRS/GMRS, AAR railroad), and measured: peak, SNR, bandwidth, hits, how busy it is and time on air. Hints point out wideband (broadcast), continuous (control channel or carrier) and come-and-go (voice) signals.
- Signals already in one of your frequency lists show as **Known**; **Ignore** hides birdies and other unwanted signals in later sweeps too.
- **Add to list** adds the selected signals to a frequency list or a new one, with a note of what was measured. **Export CSV…** saves the found list.
- Not yet tried with real SDR hardware.

## 1.7.0 (2026-12-03)

### More scanners
- **Uniden SDS150:** it was already supported under the Uniden SDS type (same protocol as the SDS100/200); it now has its own simulator and is named in the docs.
- **Uniden HomePatrol-1** (new type): system, department, channel, frequency or talkgroup, unit ID, signal, volume and squelch, plus hold, step, avoid and scan keys. Needs firmware 2.02 or later with the Extreme upgrade.
- **GRE / RadioShack PSR** (new type): PSR-500, PSR-600, Pro-106, Pro-197, Pro-651, Pro-652, Whistler WS1040/WS1065. Reads the 4-line screen and sends keys with the PSR key codes; handheld or mobile is detected automatically. The Whistler type no longer claims the WS1040/WS1065, and now names the Pro-18 and Pro-668.
- **Alinco** (new type): DJ-X100 and DX-R8 frequency (and mode on the DX-R8). Alinco's commands have no signal or squelch read, so calls aren't detected.
- **Hamlib rigctld / SDR (network)** (new type): connects over TCP to hamlib's `rigctld` (any radio hamlib supports), gqrx, or SDR++'s rigctl server. The tab shows a **Server** field (`host:port`) instead of a COM port. rigctld and gqrx give frequency, mode, signal, squelch state, volume and squelch; SDR++ gives frequency and mode.
- Simulators for the SDS150, HomePatrol-1, PSR-500, PSR-600, DJ-X100, DX-R8, rigctld, gqrx and SDR++.
- None of the new types has been tested on hardware or against the real servers yet.

## 1.6.0 (2026-12-03)

### Kenwood and Yaesu
- New scanner types **Kenwood**, **Yaesu (CAT)** and **Yaesu (5-byte CAT)**, for using these radios as receivers.
  - **Kenwood TS-480, TS-590S/SG, TS-890S, TS-990S, TS-2000:** frequency, mode, S-meter, squelch open, volume and squelch; the knob keys step the VFO.
  - **Kenwood TH-D74/TH-D75** (TH-D72 and TH-F6A partly): frequency, mode, S-meter, squelch open, volume and squelch.
  - **Yaesu FT-991/991A, FT-710, FT-891, FT-450D, FTDX10, FTDX101, FTDX3000:** frequency, mode (including C4FM), S-meter, squelch open, volume and squelch; the knob keys step the VFO.
  - **Yaesu FT-817/818, FT-857, FT-897:** frequency, mode, S-meter and squelch state. **VR-5000:** signal and squelch state only (its CAT can't report the frequency).
- The drivers send nothing that transmits, and hold DTR off on transceivers.
- Simulators for the TS-590SG, TH-D74, FT-991A, FT-817 and VR-5000.
- None of these has been tested on hardware yet; the drivers follow hamlib and the makers' CAT manuals.

### Fixes
- AR8200/AR8600: the serial line now uses 8N2, as these receivers expect.

## 1.5.0 (2026-12-02)

### More scanners
- **Scanner type** picker on each tab's connection bar, with a baud rate setting for the new types.
  - **Uniden HomePatrol-2 (BCD436HP, BCD536HP) and SDS150:** they use the SDS protocol, so everything works as on an SDS.
  - **Older Uniden models** (BCD996P2/XT, BCD396XT, BCD325P2, BC125AT, UBC125XLT, UBC126AT, BC75XLT…): display, keys, volume and squelch. Program mode is used for volume and squelch on models that need it.
  - **Icom receivers over CI-V** (IC-R8600, IC-R30, IC-R9500, IC-R75, IC-R20…): frequency, mode, S-meter, squelch state, volume, squelch, and scan start/stop. The CI-V address is found automatically, and echoed frames are ignored.
  - **AOR** (AR-DV1, AR5001D, AR5700D, AR8200, AR8600): frequency, mode (including AR-DV1 digital modes), memory tags, signal and squelch state, plus volume and squelch where the receiver has the commands.
  - **Whistler** (TRX-1, TRX-2, WS1080/1088/1095/1098; WS1040/WS1065 partly), using the RCIP binary protocol: screen text, talkgroup and radio ID, frequency, signal and keys.
- Call logging, recording, Listen, the APRS decoder, the Overview and the web remote work with every type.
- **Simulators for every type:** pick a model beside **Add simulator** on the Overview tab. This replaces the Sim SDS100 and Sim SDS200 buttons. Each simulator speaks its own model's protocol, so the drivers can be tried without hardware.
- None of the new types has been tested on hardware yet. The drivers follow the makers' published command lists (and hamlib for AOR).

### Fixes
- The call log fills in a talkgroup ID that appears partway through a call.

## 1.4.0 (2026-12-02)

### Simulated scanners
- **Sim SDS100** and **Sim SDS200** buttons on the Overview tab add a made-up scanner that runs inside the app, for trying features without hardware.
  - SDS200 (base station): conventional fire and EMS, a P25 trunked system with talkgroups and unit IDs, APRS, and a spare list that isn't monitored.
  - SDS100 (handheld): a P25 trunked city system, marine channels, APRS and a NOAA weather spare list.
  - Calls rotate through the channels; the display, call log, favorites browser, **Copy to My lists**, keys, volume and squelch all work.
  - **Simulated audio:** voice-like sound during calls and real 1200-baud APRS packets from invented stations on 144.390, so recording, Listen and **Decode APRS** can be tried too.
- `smc-probe simulate` takes `--model SDS100|SDS200` and uses the same simulator.

## 1.3.0 (2026-12-02)

### APRS decoder (new tab)
- **Decodes APRS / 1200-baud AFSK packet** from each scanner's audio (network stream or line in). Tick **Decode APRS** on a scanner's tab; the audio bar shows a packet count.
  - Several demodulators run side by side for audio with or without de-emphasis, and 8 kHz audio is upsampled to 16 kHz first. On generated test signals with noise, nearly every packet decodes at 8 kHz and all of them at 16 kHz and above.
  - Frames are checked with the AX.25 checksum, and duplicates are dropped.
  - Decoding runs on its own thread, so it never holds up recording or listening.
- **Reads** positions (plain, compressed and Mic-E, with course, speed and altitude), weather, objects, items, messages, status, NMEA and third-party packets.
- **APRS tab:** a packet log with a filter, a list of stations heard, full packet details, **Show on map** (OpenStreetMap) and **aprs.fi** links, and **Export CSV…**.
- **Decode audio files…** finds packets in recordings (WAV or MP3).
- Packets are stored in `aprs.db` beside the call log.

## 1.2.0 (2026-12-01)

### Frequency lists (new tab)
- **My lists:** create, rename, duplicate and delete lists, and edit channels in a grid (system, department, name, conventional or talkgroup, frequency, TGID, modulation, service, avoid, notes). Lists are saved automatically, and deleting one sends it to the Recycle Bin.
- **Import and export CSV or JSON.**
  - CSV columns are matched by header name, including RadioReference-style exports ("Alpha Tag", "Mode", "Tag").
  - Frequencies can be given in MHz, kHz or Hz.
  - Bad rows are skipped and reported.
- **Read a favorites list from a connected scanner** (USB or network) into My lists, with all its systems, departments, talkgroups and frequencies.

### Scanner microSD card (Mass Storage mode or a card reader)
Tested on an SDS200 card: all 10 favorites lists read correctly, and a list written by the app shows up and scans on the scanner.
- **Find card** detects the scanner's `BCDx36HP` folder on any drive.
- **Back up / Restore** the favorites lists and settings (`profile.cfg`) as a .zip. The HPDB database and recordings are left alone. Restore backs the card up automatically first.
- **Copy a card favorites list** into My lists.
- **Write a list to the card** as a new favorites list. Conventional channels only; talkgroups need trunked sites.
  - The record layout is copied from a conventional list already on the card, so it matches your scanner's firmware.
  - Tone squelch and location limits are cleared.
  - The card is backed up first.
  - If there's no conventional list to copy from, it refuses rather than guessing.

### Scanner profiles
- **Export profiles… / Import profiles…** on the Overview tab: save the app's scanner setups (connection, audio and recording options) to a `.smcprofiles.json` file and load them on another PC. Imported profiles get new IDs and unique names.

### Fixes
- Icon-only buttons and the volume/squelch sliders now have accessible names (screen readers, UI Automation).
- The browser's favorites-list pickers skip pseudo-lists ("Full Database", "Search with Scan").
- Restore refuses a backup with a file path that would land outside the favorites folder.

## 1.1.0 (2026-12-01)

### Web remote access
- **Control from a phone, tablet or another PC** on your network. It's a web page served by the app, so there's nothing to install on the device.
  - The layout adapts: one column on phones, two on tablets, and a wide call list on PCs.
  - It can be added to a phone's home screen.
- **What the page has:** a live display, a scanner picker or overview tiles, keys (tap = press, hold = long press), volume and squelch, and the call log with search and recording playback. Updates are live (Server-Sent Events).
  - PC keyboard shortcuts: digits for the keypad, ← → for the knob, Space for knob push.
- **Off by default.** Turn it on in the Overview tab, which shows the address, an 8-character access code and a QR code; scanning the QR code signs a phone straight in.
- **Security:**
  - Sign-in uses cookie sessions, and **New code** signs every browser out.
  - Five wrong codes lock that address out for a minute.
  - Cross-site requests are blocked, and strict security headers are sent.
  - The raw command console is not available remotely.

### Fixes
- **A stuck USB serial port no longer hangs the app** in "Connecting…". Opening and writing to the port now time out (5 s and 2 s), with a clear message to reconnect the USB cable or restart the scanner. Before this, `SerialPort.Open` and `BaseStream.WriteAsync` could block forever.
- **Every failed connection attempt is now shown and logged** with its reason, not only changes of state.
- The "no reply" hint for SDS200 network connections now talks about the IP address and network instead of USB mode.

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
