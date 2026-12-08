[Русский](CHANGELOG.md) | **English**

# Changelog

Versions follow [Semantic Versioning](https://semver.org/). While the project is in alpha
(`0.x.y-alpha`), settings, the library and the protocol are not guaranteed to be compatible between
versions: install the same version on the PC and on the Switch.

## [0.3.0-alpha] — 2026-12-08

### Keyboard

- Added: on-screen keyboard (protocol 1.2). When a text field on the PC gets focus (a text caret or an open IME), the Switch shows a semi-transparent keyboard over the stream; L + R + Plus toggles it manually. EN/RU letters, Android/iOS-style "?123" and "#+=" symbol pages, Shift/Caps, space, backspace, Enter and arrows; navigation with the D-pad/left stick + A/B/X/Y/Plus/Minus, and touch.
- Added: two brand themes — dark for bright scenes and warm light for dark scenes — picked automatically from the average brightness of the frame under the keyboard (smoothed, with hysteresis); SolarNX gold accents.
- Added: the PC injects typed characters with SendInput (Unicode by default, so any Windows layout works; hardware scan codes as a config option for games that ignore injected Unicode). New config: KeyboardEnabled, KeyboardAutoShow, KeyboardUnicodeInput.
- Changed: the gamepad is suspended while the keyboard is open — as with the debug menu, the Switch keeps sending a controller at rest, and the keyboard consumes the presses and touches.

### Connection

- Added: the Switch lists the PCs on the local network and you pick one (a single PC is picked automatically) — no need to type the Switch's IP on the PC (UDP 19005).
- Added: the PC learns the Switch's IP address by itself and follows it when the router assigns a new one; typing it by hand still works.
- Added: the installer adds a Windows Firewall rule "SolarNX" for private and domain networks (removed on uninstall).
- Added: Auto connection mode (default for new installs) — plain Wi-Fi at home, Internet away from home, with no switching or restart; the PC shows which path is in use. Existing installs keep their mode.
- Improved: in Auto mode an idle Internet connection drops back to Wi-Fi once the PC is found at home, but never in the middle of a game.

### Internet mode

- Added: pairing over the local network without typing an address.
- Added: after pairing the Switch receives the rendezvous server, key and PC ID from the PC automatically.
- Improved: the Switch looks for the paired PC on the local network before asking the server.
- Fixed: the server relay did not work when the PC runs a VPN/proxy in TUN mode (datagrams arriving from port 0).
- Fixed: with a VPN up on the PC, the tunnel's address was registered on the server as the PC's home network address.
- Fixed: no video over the Internet (the session settings were lost when picking a game).
- Fixed: closing the Switch app now ends the session and closes the library game, even if the PC had already given the session up; a real connection dropout still keeps the game running for 90 s.

### Streaming quality and audio

- Fixed: audio dropouts, on Wi-Fi too — after a network stall the Switch's audio socket overflowed with the backlog; the client now drains it and skips old sound to stay live.
- Added: audio redundancy — each audio frame is sent again together with the next one, so single losses are recovered (about 166 kbit/s of extra traffic); the Switch silently drops the duplicates.
- Added: new audio counters in the Switch log, and the PC logs concealed (lost) audio frames.
- Improved: Internet video with NVENC uses intra refresh with a full keyframe every 2 s — after a lost frame the Switch keeps decoding instead of freezing for up to 0.5 s.
- Improved: the Switch keeps its video decoder when the PC restarts the encoder at the same resolution, so there is less of a hitch.
- Improved: adaptive bitrate — audio losses alone never push it below 50% of the ceiling, steps are 15%, and it rises at most every 20 s after 4 clean windows.
- Improved: Internet sessions with adaptive bitrate start at no more than 4000 kbps and no more than the last good Internet bitrate; Wi-Fi sessions start at the ceiling as before.
- Improved: fewer encoder restarts — changes under 8% add up first, restarts are at least 15 s apart, and a drop of more than 25% applies at once.
- Improved: settings changed in the debug menu are applied together, 2 s after the last change, and keep the current adaptive bitrate; traffic priority no longer restarts the video.

### Switch client

- Added: the Switch log is forwarded to the PC into `logs\switch-YYYY-MM-DD.log` next to SolarNX.log (including the end of the previous run) — no FTP needed.
- Added: the Switch log records the app losing and regaining focus, resuming and exit requests, and why networking failed to start.

### PC

- Improved: the previous run's log is kept as SolarNX.prev.log.
- Fixed: a partly uploaded Switch update is now deleted and sent again instead of being skipped forever.

### Protocol and compatibility

- Changed: protocol 1.1 → 1.3 — keyboard messages, InternetProfile (Internet type 23), the client log (Internet type 24 / control 8), KeyframeRequest (control 7), video header flag bit 2 (intra refresh) and the "app closing" flag in Bye. Install the same version on the PC and the Switch.
- Note for server operators: the rendezvous server is unchanged in this release — no redeploy needed.

## [0.2.15-alpha] — 2026-12-04

- Fixed: in-game audio crackle. The Switch client's audout-queue "drift" controller treated a completely full 4-slot queue (80 ms) as overflow and dropped a whole frame every 500 ms — about 4% of the audio — which was audible as constant crackle. The controller was removed; genuine overflow is already covered by the bounded 25 ms submit wait and the backlog counter.
- Improved: Opus audio 128 → 160 kbps; the sender prebuffers 60 ms and waits up to 10 ms for a complete 20 ms frame, so a frame is never half-filled with silence in the middle (those seams were audible as crackle); the capture buffer level is now logged.
- Fixed: AudioDebugRecordToFile no longer disables audio streaming — the diagnostic WAV is written alongside the real stream.
- Fixed: video stalls and artifacts on the client after packet loss — time-based reassembly expiry, a decoder watchdog (flush → request keyframe → reopen), decoder reopen on resolution change, a bounded frame size and throttled hot-path logging.
- Fixed: audio robustness on the client — Opus PLC for short gaps, decoder reset on long gaps, late/duplicate datagram drop, RTP SSRC/timestamp validation, a 3 s stream watchdog and a larger receive buffer.
- Fixed: client input — sixaxis cache, JoyLeft/JoyRight, SL/SR mapped to L/R, per-style vibration init, Minus-hold/Plus and touch suppression in the debug menu.
- Fixed: HID reconnect loop — dead-connection detection via MSG_PEEK, poll-based config reads, non-blocking sends, one 232-byte HID datagram and no HID listener in Internet mode.
- Added: SD-card logging on the Switch (sdmc:/switch/SolarNX/orbitnx.log) with a 16 KB in-memory ring buffer behind the LOGTAIL command.
- Added: management channel on TCP 19004 (PING, STATS, LOGTAIL, LOGCLEAR, UPDATE_BEGIN/CHUNK/END, GET_VERSION).
- Added: automatic Switch updates — the PC stages SolarNX-Switch.nro.new over TCP, verifies SHA-256 and, once the app is closed, applies it over FTP with a rename chain and rollback (it takes effect on the next launch); a 60-second check applies a staged update.
- Improved: PC host robustness — atomic config and paired-device saves, global exception handlers with a synchronous log flush, optional ViGEm, force-disconnect on launch failure, a shadPS4 watchdog, safe shutdown and an asynchronous logger.
- Improved: PC input — batched Xbox360 reports, precise stick range/rounding, DS4 center, an async touch queue with Release on stop, Guide-button chords and a thread-safe hub.
- Improved: streaming quality — adaptive bitrate v2 (EWMA, 10 s minimum between changes, last-good rollback), adaptive FEC parity 10–35% instead of a fixed 20%, NVENC multipass quarter-res and clock-paced continuous audio with silence padding.
- Changed: the Switch app no longer restarts itself — self-restart/chainloading could reboot the console and was removed; updates are applied on the next launch.

## [0.2.14-alpha] — 2026-12-04

- Added: automatic Switch updates. While the app is running the PC stages the new NRO over the
  management channel (port 19004); once the app is closed the PC applies it over FTP with a rename
  chain and rollback, and it takes effect on the next launch. A periodic 60-second check applies a
  staged update automatically.
- Fixed: the PC no longer re-pushes an already staged update every 60 seconds while it is waiting for
  that update to be applied.

## [0.2.13-alpha] — 2026-12-04

- Changed: updates are staged safely only - the app writes SolarNX-Switch.nro.new, verifies its
  SHA-256 and answers a RESTART request with "not supported". Self-restart/chainloading was removed
  because it could reboot the console.

## [0.2.7-alpha] — 2026-12-04

- Added: LOGTAIL over the management channel, backed by a 16 KB in-memory ring buffer (the SD log
  file is held open for writing and cannot be read directly).

## [0.2.6-alpha] — 2026-12-04

- Fixed: the Switch app no longer loses its connection to the PC while the selection menu is open -
  the PC used to reconnect about every 16 seconds, and in some cases the Switch app stopped
  accepting connections until it was restarted.
- Fixed: building the Switch app from source on Windows (PROTOCOL and VERSION files with Windows
  line endings broke the build).
- Fixed: reading session settings on the Switch can no longer hang forever if the PC drops the
  connection halfway.
- Improved: adaptive bitrate smooths the connection statistics and changes the bitrate in proportion
  to the amount of loss (drops faster when there are problems, raises more cautiously).
- Improved: in Wi-Fi mode the FEC redundancy (packet loss protection) adapts to the actual channel
  loss: from 10% to 35% instead of a fixed 20%.
- Improved: the NVIDIA encoder uses a more precise bitrate distribution (multipass quarter-res)
  without a noticeable latency increase.
- Improved: the PC log no longer slows down the video and audio threads (file writing moved to the
  background) and honestly says who closed the connection - the PC by timeout or the Switch.
- Test builds: `make -C Client EMBEDDED_FONTS=1 TEST_AUTOPIICK=1` - builds the client with the
  embedded font and target auto-selection for testing in an emulator without flashing the console.
- Improved: input from the PC is applied in one update per packet instead of 22 separate ones -
  less load and no torn in-between states of buttons and sticks.
- Fixed: more precise sticks (full range, correct rounding) and a symmetric center on the
  DualShock 4.
- Fixed: the touchscreen no longer gets stuck after a game ends or the window changes, and
  handling it no longer delays the rest of the input.
- Fixed: the gyroscope no longer drops to zeros between samples; the gyroscope and rumble work on
  single Joy-Cons (including SL/SR as L/R).
- Fixed: rumble is initialized independently for each controller type - one failing type no longer
  turns it off for all of them.
- Fixed: the "hold − to return to the menu" gesture no longer triggers falsely in multiplayer, and
  "− + +" no longer turns into the Steam button after "−" has already gone to the game.
- Fixed: the PC now sends a continuous audio stream even during silence - the Switch app no longer
  reopens the audio on every quiet moment, and adaptive bitrate no longer mistakes silence for
  connection problems.
- Reliability: the app no longer closes silently on an unexpected error - a failure always ends up
  in the log, and settings and the Switch pairing are saved atomically and are not lost if a write
  fails.
- The app starts even without the ViGEmBus driver - instead of crashing, Settings shows a hint to
  install the driver.
- If a game or Steam fails to start (not installed, the window never appeared), streaming ends with
  a clear reason and the Switch returns to the menu instead of staying on a black screen.
- If shadPS4 hangs or closes, SolarNX ends the session itself instead of an endless black screen.
- Audio: latency no longer grows in long sessions - the playback queue is bounded, loss concealment
  is no longer than 60 ms, there is clock drift compensation, and audio correctly survives an audio
  stream restart and no longer jumps on duplicates and late packets.
- Video: the picture recovers by itself if the decoder hangs; it correctly survives a resolution
  change (dock/handheld) and comes back faster after frame loss; less memory use.
- Log: on session start and stop a single clear summary line is written, and there is less service
  spam in the log.
- PC control: the Switch app now has a service channel (port 19004) - the PC can
  request the version and statistics (fps, audio loss and concealment, drift), fetch the latest
  log lines and restart the app.
- Auto-update: if a new Switch app version is next to SolarNX, the PC uploads it to the
  console itself, verifies the checksum, and the app restarts on the new version.
  Enabled in "Settings" → "Updates"; there is an "Update Switch" item in the tray.
- The Switch app now always writes a log to the SD card (`sdmc:/switch/SolarNX/orbitnx.log`) -
  this helps troubleshoot problems without connecting to a PC.
- Audio: short dropouts on real hardware are fixed - the playback queue no longer
  drops frames at the slightest delay, the synthetic insertion is removed, and loss smoothing
  is up to 200 ms.

## [0.2.5-alpha] - 2026-11-03

- Rumble: the game's rumble reaches the Joy-Cons or the Pro Controller. Turn it off on the PC in
  Settings → "Rumble on the Switch", or on the Switch itself in the X menu → "Rumble" (all motors,
  no small motor, or off).
- Update check: on start and once a day SolarNX looks for a new version and says whether the Switch
  app needs updating too. Nothing is downloaded automatically. Turn it off in Settings → Updates,
  which also has a "Check now" button.
- The PC and the Switch tell each other their versions. If the Switch app is incompatible with the PC
  app, streaming doesn't start and the home screen says what to update. Small differences don't get
  in the way: the 0.2.4 Switch app keeps working with the 0.2.5 PC app, just without the new
  features.
- "Traffic priority" (on by default): video, audio and input are marked as urgent, and a router with
  WMM support lets them ahead of other traffic. If Wi-Fi got worse, turn it off in Settings.
- The NVENC preset is adaptive by default: streaming starts at the best quality (p7, hq) and the
  preset steps down if the graphics card can't keep up.
- Debug mode (Settings → Debug): the Switch shows statistics over the video - bitrate, losses,
  latency. The Switch's debug menu (Minus + Plus + ZL + ZR together) changes the bitrate, codec,
  resolution, frame rate and NVENC preset on the fly.
- Playing over the internet is steadier: more redundancy (about 40%), frames are sent evenly instead
  of in bursts, the Switch copes with packets arriving out of order, and the sound no longer falls
  behind after the connection hiccups.
- Fixed: in internet mode, after a game exited or crashed SolarNX stopped launching games until it
  was restarted.

## [0.2.4-alpha] - 2026-11-03

- Video is now H.265 (HEVC): at the same bitrate the picture is cleaner than with H.264. If the
  graphics card can't encode H.265, SolarNX falls back to H.264 by itself. The codec can be chosen in
  Settings -> Codec. Encoding on the CPU is always H.264.
- By default the resolution follows the Switch screen: 1280×720 handheld, 1920×1080 docked. If you
  put the Switch in the dock or take it out mid-game, the picture freezes for about a second and goes
  on at the new resolution. For 1080p raise the bitrate, about twice as much. A fixed resolution can
  be chosen in Settings -> Resolution.
- The video format changed: install 0.2.4 on both the PC and the Switch.

## [0.2.3-alpha] - 2026-11-02

- Video is now protected against packet loss: each frame gets extra packets (a Reed–Solomon code,
  about 20%), and the Switch rebuilds lost ones without asking the PC again. On Wi-Fi with random
  losses of up to a few percent the picture stays clean.
- If a frame still can't be rebuilt, instead of smeared artifacts ("water on glass") the last whole
  frame stays on screen for a moment - until the next keyframe, at most half a second.
- Video connects faster: the Switch no longer analyzes the stream before it starts showing it.
- Lower input lag: the Switch sends the buttons and sticks about 120 times per second instead of 43.
- Every 10 seconds the PC log shows how many packets the Switch rebuilt and how many frames it lost;
  frequent frame losses now count towards adaptive bitrate.
- The video format changed: install 0.2.3 on both the PC and the Switch.

## [0.2.2-alpha] - 2026-11-02

No new features: on GitHub, versions 0.2.0-alpha and 0.2.1-alpha came out without files. This version
contains everything from 0.2.0 and 0.2.1 (details in [CHANGELOG.en.md](https://github.com/HaDoKit/SolarNX/blob/master/CHANGELOG.en.md)): the installer, the Switch app and the rendezvous
server.

## [0.2.1-alpha] - 2026-11-02

- The PC app now speaks two languages, Russian and English: Settings → Language. By default it follows
  Windows; it changes at once, no restart needed.
- The installer is bilingual too.
- The Switch app now also speaks Russian: the language comes from the console's settings and can be
  changed in the main menu, X → Language. The Switch now shows Cyrillic, including in game names
  from the library.
- The X screen on the Switch is renamed Settings: it now holds the language choice too.

## [0.2.0-alpha] - 2026-11-02

- The project is renamed: **OrbitNX → SolarNX**. The PC app is `SolarNX.exe`, the Switch app is
  `/switch/SolarNX/SolarNX-Switch.nro`.
- **Experimental:** Internet mode - the Switch connects to the PC over the internet on a single UDP port,
  19010: through your own rendezvous server or with the port forwarded by hand. Only a paired Switch can connect:
  pairing is done once, comparing a 6-digit code on both screens. All traffic is encrypted (X25519,
  AES-256, HMAC-SHA256). Wi-Fi mode is unchanged.
- **Experimental:** the SolarNX Rendezvous server for your own VPS (Linux, Windows, Docker): the PC and
  the Switch find each other by ID and connect directly without port forwarding; if needed, the server
  relays the encrypted traffic itself.
- Removed the old unused shadPS4 game-picker channel.
- Library games now start as an ordinary user rather than with SolarNX's own administrator rights. Games
  that need administrator rights have a «Запускать от имени администратора» (Run as administrator)
  checkbox in the game editor.
- The A/B and X/Y layout can be switched on the Switch itself, with Y in the main menu. The setting
  syncs with the PC; the last change wins.
- **Experimental:** hardware video encoding on AMD (AMF) and Intel (Quick Sync) graphics cards, and through Media
  Foundation on any graphics card - previously NVIDIA only. The encoder is picked automatically from the
  detected graphics card; the settings show the card and the chosen encoder, which can be changed by hand.
  Not tested on real AMD and Intel graphics cards yet.
- New "eclipse" style: icon, background and the glowing SOLARNX wordmark on the PC and the Switch,
  gold accent in the PC interface. The version number on the Switch moved to the bottom-left corner.
- The installer puts SolarNX in its own folder, carries over the settings, library and covers from
  OrbitNX, and removes the old version.

## [0.1.0-alpha] - 2026-10-24

First public alpha.

**PC (OrbitNX)**
- Streams the primary monitor or a game window: Windows.Graphics.Capture, H.264 via NVENC
  (on the CPU without NVIDIA).
- Audio from the default output device, in Opus.
- Modes: Steam Big Picture, shadPS4, your own game library (exe, Steam, emulator, cmd script) with
  covers and cover framing.
- Up to 4 virtual Xbox 360 / DualShock 4 gamepads (ViGEmBus), touch, gyro.
- Adaptive bitrate, automatic reconnection.
- Installer with the ViGEmBus driver.

**Switch (OrbitNX for Switch)**
- Hardware decoding, always showing the newest frame.
- Mode menu and the My games cover grid.
- Steam button with − and +, back to the menu by holding − for 3 seconds.
- HOME menu tile (forwarder, built yourself).

[0.2.3-alpha]: https://github.com/HaDoKit/SolarNX/releases/tag/v0.2.3-alpha
[0.2.2-alpha]: https://github.com/HaDoKit/SolarNX/releases/tag/v0.2.2-alpha
[0.2.1-alpha]: https://github.com/HaDoKit/SolarNX/releases/tag/v0.2.1-alpha
[0.2.0-alpha]: https://github.com/HaDoKit/SolarNX/releases/tag/v0.2.0-alpha
[0.1.0-alpha]: https://github.com/HaDoKit/SolarNX/releases/tag/v0.1.0-alpha
