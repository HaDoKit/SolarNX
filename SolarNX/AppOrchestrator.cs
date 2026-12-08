using System.Diagnostics;
using System.Runtime.Versioning;
using System.Windows.Threading;
using SolarNX.Audio;
using SolarNX.BigPicture;
using SolarNX.Capture;
using SolarNX.Input;
using SolarNX.Library;
using SolarNX.Native;
using SolarNX.Session;
using SolarNX.ShadPs4;

namespace SolarNX;

/// <summary>
/// Wires SessionController's start/stop signals to the capture/encode/input pipelines.
///
/// Steam and any games it launches run on the normal interactive desktop and are captured via
/// ffmpeg's own gfxcapture input, scoped to the real primary monitor. Big Picture/games are
/// visible on the real screen (the first user sees the same thing the second person does), so
/// Big Picture is exited (not just left running) whenever the client disconnects, giving the
/// first user their normal desktop back between sessions.
/// </summary>
[SupportedOSPlatform("windows8.0")]
public sealed class AppOrchestrator : IDisposable
{
    private readonly Config _config;
    private ISessionController _session;
    private readonly SteamLauncher _launcher = new();
    private readonly ShadPs4Launcher _shadLauncher = new();
    private readonly VirtualGamepadHub _gamepads = new();
    private readonly TouchInjector _touch = new();
    private readonly KeyboardInjector _keyboard = new();
    private readonly SwitchLog _switchLog = new();
    private KeyboardMonitor? _keyboardMonitor;
    private bool _keyboardOpen;
    private readonly object _keyboardLock = new();

    private VideoEncoder? _videoEncoder;
    private AudioCaptureSender? _audioEncoder;
    private AppTarget? _activeTarget;
    private bool _pipelineActive;
    private System.Threading.Timer? _contentWindowWatcher;
    private System.Threading.Timer? _shadWatcher;
    private int _shadDeadTicks;
    private readonly AdaptiveBitrateController _adaptiveBitrate;

    // Switch management/update channel (Session/SwitchConsole, Update/SwitchUpdater). Both are
    // per-call TCP clients - they need no session and exist for the whole process.
    private readonly SwitchConsole _switchConsole;
    private readonly Update.SwitchUpdater _switchUpdater;
    private int _switchAutoUpdateStarted; // 0/1 - the automatic update runs once per process
    private static readonly TimeSpan SwitchAutoUpdateDelay = TimeSpan.FromSeconds(5);

    // The Switch app can no longer restart itself, so when it is closed a staged .nro is applied
    // over FTP. Re-checked once a minute: the drop-in folder may appear long after start-up, and
    // the next launch is what actually picks the new build up. The handler is a no-op unless
    // Config.AutoUpdateSwitch is set.
    private readonly DispatcherTimer _switchUpdateTimer;
    private static readonly TimeSpan SwitchUpdatePollInterval = TimeSpan.FromSeconds(60);

    // Session lifetime for the summary lines (see OnSessionStarted/OnSessionStopped). Stopwatch,
    // not DateTime math: it is monotonic and unaffected by wall-clock changes.
    private readonly Stopwatch _sessionStopwatch = new();

    // Shutdown state. _shuttingDown is checked by the Task.Run restart blocks so a restart queued
    // just before Dispose does not touch encoders while they are being torn down. _disposed makes
    // Dispose idempotent (the tray exit + app.Exit both end up here).
    private volatile bool _shuttingDown;
    private bool _disposed;

    // Per-packet gamepad errors used to be logged on every single packet (hundreds of lines a
    // second while ViGEm was unhappy). Throttled to one line per 5s; the count of suppressed
    // repeats is folded into the next line.
    private DateTime _lastGamepadErrorLogUtc = DateTime.MinValue;
    private int _suppressedGamepadErrors;
    private static readonly TimeSpan GamepadErrorLogInterval = TimeSpan.FromSeconds(5);

    // What the Switch reports about the video link (HidPacket.VideoRecoveredPacketCount /
    // VideoLostFrameCount), logged when it changed - the only view this side has of the parity working.
    private static readonly TimeSpan VideoLinkLogInterval = TimeSpan.FromSeconds(10);
    private DateTime _lastVideoLinkLogUtc = DateTime.MinValue;
    private uint _loggedRecoveredPackets;
    private uint _loggedLostFrames;
    private uint _loggedConcealedFrames; // audio, logged on the same cadence

    // The Switch's screen height (720 handheld / 1080 docked) the stream size follows with
    // Config.AutoResolution. A change must hold for DisplayChangeSettle before the encoder restarts:
    // the dock reports the mode change once, but a console slid in and out quickly shouldn't restart
    // ffmpeg twice.
    private static readonly TimeSpan DisplayChangeSettle = TimeSpan.FromSeconds(1);
    private volatile uint _switchDisplayHeight;
    private uint _reportedDisplayHeight;
    private DateTime _displayReportedUtc;
    private volatile bool _resizePending;

    // Host-side game library (Library/): edited from the UI, mirrored to the Switch by
    // _libraryPusher while armed, launched when the Switch picks an entry (AppTarget.Library).
    private readonly GameLibrary _library = GameLibrary.Load();
    private readonly LibraryPusher _libraryPusher;
    private GameEntry? _libraryEntry;
    private TrackedProcess? _libraryGame;
    private System.Threading.Timer? _libraryWatcher;
    private IntPtr _libraryWindow; // the game's main window as last focused/captured
    private int _libraryDeadTicks;
    private DateTime _libraryWindowSinceUtc; // when _libraryWindow became the game's main window
    private static readonly TimeSpan CaptureWindowSettle = TimeSpan.FromSeconds(20);

    // Internet mode: a library game whose session ended because the link dropped (see
    // ISessionController.LastStopWasDropout) keeps running this long. Seen live over mobile data: a
    // 3s gap in input ended the session, the game (Valor Mortis, still loading) was closed, and the
    // Switch was back 0.05-0.3s later - asking for the same game, which then started from scratch.
    // If the same game is picked again in time, the new session continues it.
    private static readonly TimeSpan DropoutGameGrace = TimeSpan.FromSeconds(90);
    private TrackedProcess? _keptGame;
    private GameEntry? _keptEntry;
    private System.Threading.Timer? _keptGameTimer;

    // Adaptive bitrate restarts are merged: requests arriving close together make one restart, and
    // none comes sooner than AdaptiveRestartGap after the previous restart of any kind. Seen live in
    // 0.2.5: four encoder restarts within five seconds while Valor Mortis was starting (window
    // capture, adaptive bitrate and the adaptive NVENC preset - since removed, see Config.NvencPreset),
    // and the game then lost its D3D12 device.
    private static readonly TimeSpan AdaptiveRestartMerge = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AdaptiveRestartGap = TimeSpan.FromSeconds(15);
    private readonly object _adaptiveRestartLock = new();
    private string? _pendingAdaptiveRestart;
    private DateTime _lastVideoRestartUtc = DateTime.MinValue;
    // A drop deeper than this share of the running bitrate doesn't wait out AdaptiveRestartGap; a
    // change smaller than the other one isn't worth an encoder restart at all (the controller keeps
    // its value, so small steps add up until they are) - unless it lands on the ceiling or a floor.
    private const double UrgentAdaptiveDrop = 0.25;
    private const double MinAdaptiveRestartChange = 0.08;

    // Adaptive bitrate over the internet starts low: starting at the ceiling filled a mobile link's
    // buffers and lagged until the controller had stepped down. Wi-Fi sessions start at the ceiling
    // as before, so neither path inherits the other's bitrate.
    private const int InternetStartKbps = 4000;
    private bool _sessionOverInternet; // under _pipelineGate
    private int _lastInternetKbps;     // under _pipelineGate; 0 = no Internet session yet

    // Settings changes are merged the same way (see ApplyVideoSettingsNow): stepping through values
    // in the debug menu must not restart the encoder once per step. Counted from the latest change;
    // seen live, presses while scrolling through bitrates came 1.3-1.5s apart.
    private static readonly TimeSpan SettingsApplyMerge = TimeSpan.FromSeconds(2);
    private int _settingsApplyGeneration; // under _settingsApplyLock
    private readonly object _settingsApplyLock = new();
    private string? _pendingSettingsApply;

    // Rapid client reconnects fire SessionStarted (and SessionStopped) repeatedly - confirmed
    // live: a client that connects/disconnects several times in under a second caused 5 Steam
    // relaunches back to back (fixed by gating the Steam-launch part), and separately caused the
    // whole capture/encode pipeline to be torn down and rebuilt from scratch on every single
    // reconnect, with no serialization against OnSessionStopped running concurrently on another
    // thread. This one gate now serializes both handlers against each other, and _pipelineActive
    // skips rebuilding a pipeline that's already up.
    private readonly SemaphoreSlim _pipelineGate = new(1, 1);

    public AppOrchestrator(Config config)
    {
        _config = config;
        _gamepads.SwapAbxy = config.SwitchButtonLayout;
        // Per-tick content-window diagnostics only in DebugMode - see SteamLauncher.DebugLog.
        _launcher.DebugLog = config.DebugMode;
        // _libraryPusher before _session: CreateSession passes the library channel's liveness into
        // the Wi-Fi session controller (its pre-session idle-timeout hold-open reads
        // LastContactUtc), so the pusher must exist first. Its own "current session" lambda only
        // reads _session when it pushes, so the not-yet-assigned _session is fine there.
        _adaptiveBitrate = new AdaptiveBitrateController(config, ApplyAdaptiveBitrate);
        _libraryPusher = new LibraryPusher(config, _library, AdoptSwitchButtonLayout, () => InternetSessionOf(_session), () => EffectiveMode, Compatibility);
        _session = CreateSession();
        _gamepads.RumbleChanged += OnGameRumble;
        Native.QosMarking.Enabled = config.TrafficPriority;
        _switchConsole = new SwitchConsole(config, () => EffectiveMode);
        _switchUpdater = new Update.SwitchUpdater(config, _switchConsole, () => EffectiveMode);
        Updates = new Update.UpdateChecker(config, Compatibility);
        Updates.Start();

        // Auto-update the Switch app from update\ once per process, after a short delay so it does
        // not compete with the app's own start-up (Steam discovery, the first config save). Arm()
        // calls the same once-only gate if the app is armed before this fires.
        _ = Task.Delay(SwitchAutoUpdateDelay).ContinueWith(_ => StartAutoUpdateSwitch(), TaskScheduler.Default);

        // Periodic re-check (the start-up call above and Arm's call stay as they were): while the
        // Switch app is closed, TryUpdateAsync falls back to FTP and applies a staged .new. The
        // timer lives on the UI dispatcher, created here on the UI thread, and is stopped in Dispose.
        _switchUpdateTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = SwitchUpdatePollInterval,
        };
        _switchUpdateTimer.Tick += OnSwitchUpdateTimerTick;
        _switchUpdateTimer.Start();

        // LAN discovery runs for the whole process, not only while armed: in Wi-Fi mode the PC needs
        // the Switch's address before Start can be pressed. The id is generated here so an Announce
        // always carries one, even before Internet mode was ever used.
        if (string.IsNullOrWhiteSpace(config.HostId))
        {
            config.HostId = InternetSession.NewId();
            config.Save();
        }
        _discovery = new LanDiscovery(config, () => IsArmed);
        _discovery.ProbeReceived += OnSwitchProbe;
        _discovery.ClaimReceived += OnSwitchClaim;
        _discovery.Start();
    }

    private readonly LanDiscovery _discovery;
    // ClientIp and ClientDeviceId change together, from the discovery thread and the home screen.
    private readonly object _clientIpLock = new();
    private readonly HashSet<string> _ignoredSwitches = new(); // under _clientIpLock

    /// <summary>Fired on the thread pool when LAN discovery filled in or updated
    /// <see cref="Config.ClientIp"/>, so the home screen can show it.</summary>
    public event Action? ClientIpChanged;

    /// <summary>An address typed on the home screen. The device binding is dropped with it - the next
    /// probe coming from that address binds it again.</summary>
    public void SetClientIp(string ip)
    {
        lock (_clientIpLock)
        {
            if (ip == _config.ClientIp) return;
            _config.ClientIp = ip;
            _config.ClientDeviceId = "";
            _config.Save();
        }
    }

    // Auto mode: a paired Hello coming from the address typed by hand is that Switch.
    private void BindByAddress(System.Net.IPAddress address, string deviceId)
    {
        lock (_clientIpLock)
        {
            if (!string.IsNullOrEmpty(_config.ClientDeviceId)
                || !System.Net.IPAddress.TryParse(_config.ClientIp, out var typed) || !typed.Equals(address))
                return;
            _config.ClientDeviceId = deviceId;
            _config.Save();
        }
    }

    // A probe only keeps an existing choice current - it never picks a Switch: that is the Claim.
    private void OnSwitchProbe(System.Net.IPAddress address, string deviceId)
    {
        var ip = address.ToString();
        lock (_clientIpLock)
        {
            if (_config.ClientDeviceId == deviceId && _config.ClientIp != ip)
            {
                // The bound Switch got a new address (DHCP).
                Logger.Log("AppOrchestrator", $"the Switch moved on the LAN: {_config.ClientIp} -> {ip}");
                _config.ClientIp = ip;
                _config.Save();
            }
            else
            {
                // An address typed by hand gets bound to whichever Switch turns out to be there.
                if (string.IsNullOrEmpty(_config.ClientDeviceId) && _config.ClientIp == ip)
                {
                    _config.ClientDeviceId = deviceId;
                    _config.Save();
                }
                return; // the address didn't change
            }
        }
        ClientIpChanged?.Invoke();
    }

    // The user picked this PC on a Switch: stream to that one from now on - unless it would pull a
    // running Wi-Fi session away from the Switch it is bound to.
    private void OnSwitchClaim(System.Net.IPAddress address, string deviceId)
    {
        var ip = address.ToString();
        bool moved;
        lock (_clientIpLock)
        {
            if (IsConnected && EffectiveMode == ConnectionMode.Wifi
                && !string.IsNullOrEmpty(_config.ClientDeviceId) && _config.ClientDeviceId != deviceId)
            {
                if (_ignoredSwitches.Add(deviceId))
                    Logger.Log("AppOrchestrator", $"claim from another Switch {deviceId[..8]} ignored - a session is running");
                return;
            }
            if (_config.ClientIp == ip && _config.ClientDeviceId == deviceId) return;
            moved = _config.ClientIp != ip;
            _config.ClientIp = ip;
            _config.ClientDeviceId = deviceId;
            _config.Save();
            Logger.Log("AppOrchestrator", $"Switch {deviceId[..8]} picked this PC - streaming to {ip}");
        }
        // A HID connection to the previous address may be held open before any session (that Switch
        // in its menu) - and the library channel, now talking to the new one, would keep vouching
        // for it. Drop it so the session controller redials; it stays armed. Needs no pipeline gate:
        // in Wi-Fi mode this only closes the socket, and the read loop does the rest on its own.
        var wifi = _session as SessionController ?? (_session as AutoSession)?.Wifi;
        if (moved && !IsConnected) wifi?.ForceDisconnect();
        ClientIpChanged?.Invoke();
    }

    /// <summary>Newer releases on GitHub - the home screen and the settings show them.</summary>
    public Update.UpdateChecker Updates { get; }

    /// <summary>Acquires <see cref="_pipelineGate"/> for a fire-and-forget block, never throwing.
    /// Returns false when the orchestrator is shutting down or the gate is already gone
    /// (ObjectDisposedException) - the caller simply returns instead of letting an exception escape
    /// an unobserved Task.Run. <paramref name="duringShutdown"/> is true only for the teardown
    /// itself, which still has to run while _shuttingDown is set.</summary>
    private async Task<bool> TryEnterPipelineGateAsync(bool duringShutdown = false)
    {
        if (!duringShutdown && _shuttingDown) return false;
        try
        {
            await _pipelineGate.WaitAsync().ConfigureAwait(false);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false; // Dispose raced this block - nothing left to do
        }
    }

    /// <summary>Asks for an encoder restart that picks up the adaptive bitrate - merged with
    /// other such requests and spaced out from the previous restart (see AdaptiveRestartGap). Any
    /// restart in between (window capture, watchdog) already applies the new settings and cancels
    /// the request.</summary>
    private void RequestAdaptiveRestart(string reason)
    {
        lock (_adaptiveRestartLock)
        {
            var first = _pendingAdaptiveRestart is null;
            _pendingAdaptiveRestart = first ? reason : $"{_pendingAdaptiveRestart}; {reason}";
            if (!first) return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(AdaptiveRestartMerge);
                // Polled: a deeper drop can arrive while this one is still waiting.
                while (DateTime.UtcNow < _lastVideoRestartUtc + AdaptiveRestartGap
                    && !(_videoEncoder?.ActiveBitrateKbps is { } running && _adaptiveBitrate.CurrentKbps < running * (1 - UrgentAdaptiveDrop)))
                {
                    await Task.Delay(500);
                }
                if (!await TryEnterPipelineGateAsync()) return;
                try
                {
                    string? reasons;
                    lock (_adaptiveRestartLock)
                    {
                        reasons = _pendingAdaptiveRestart;
                        _pendingAdaptiveRestart = null;
                    }
                    if (reasons is null || !_pipelineActive) return;
                    var target = _adaptiveBitrate.CurrentKbps;
                    if (_videoEncoder?.ActiveBitrateKbps is { } active && Math.Abs(target - active) < active * MinAdaptiveRestartChange
                        && (target == active || !_adaptiveBitrate.IsLimit(target)))
                    {
                        Logger.Log("AppOrchestrator", $"adaptive bitrate {target} kbps is within {MinAdaptiveRestartChange:P0} of the running {active} - no restart");
                        return;
                    }
                    RestartVideoEncoder(reasons);
                }
                finally
                {
                    _pipelineGate.Release();
                }
            }
            catch (Exception ex)
            {
                Logger.Log("AppOrchestrator", $"adaptive restart failed: {ex}");
            }
        });
    }

    private void WatchEncoder(VideoEncoder encoder)
    {
        encoder.OutputFps += fps =>
        {
            if (ReferenceEquals(encoder, _videoEncoder)) _adaptiveBitrate.OnEncoderFps(fps, _config.Fps);
        };
    }

    // The motor levels last sent to the Switch, per player (large, small) - only changes go out.
    private readonly byte[] _rumble = new byte[8];
    private readonly object _rumbleLock = new();

    // A stop (0, 0) waits this long before it goes out, and is dropped if the motors are set again
    // meanwhile. Some other XInput client on the PC (seen in a test: zeros between a game's own
    // values) can reset the virtual pad's motors - forwarded as-is, a steady rumble turned into a
    // stream of short jolts on the Switch.
    private static readonly TimeSpan RumbleStopDelay = TimeSpan.FromMilliseconds(60);
    private readonly int[] _rumbleGeneration = new int[4];

    // Debug mode: what the game sends, per player, logged every 5s - to tell a game's background
    // rumble (walking...) from its hits by numbers rather than by feel.
    private sealed class RumbleWindow
    {
        public int Commands, Stops, MaxLarge, MaxSmall;
        public TimeSpan OnTime;
        public DateTime LastUtc;
        public bool LastOn;
        public readonly Dictionary<(byte, byte), int> Levels = new();
        public readonly System.Text.StringBuilder Trace = new();
        public int TraceCount;
    }
    private readonly RumbleWindow[] _rumbleWindows = Enumerable.Range(0, 4).Select(_ => new RumbleWindow()).ToArray();
    private DateTime _rumbleLogUtc = DateTime.UtcNow;

    private void OnGameRumble(int player, byte large, byte small)
    {
        if (player is < 0 or > 3) return;
        if (_config.DebugMode) CountRumble(player, large, small);
        if (!_config.Rumble) large = small = 0;

        int generation;
        lock (_rumbleLock)
        {
            generation = ++_rumbleGeneration[player];
            if (large == 0 && small == 0 && (_rumble[player * 2] != 0 || _rumble[player * 2 + 1] != 0))
            {
                _ = Task.Delay(RumbleStopDelay).ContinueWith(_ =>
                {
                    lock (_rumbleLock)
                        if (_rumbleGeneration[player] != generation) return; // set again meanwhile: not a real stop
                    SetRumble(player, 0, 0);
                }, TaskScheduler.Default);
                return;
            }
        }
        SetRumble(player, large, small);
    }

    private void SetRumble(int player, byte large, byte small)
    {
        byte[] levels;
        lock (_rumbleLock)
        {
            if (_rumble[player * 2] == large && _rumble[player * 2 + 1] == small) return;
            _rumble[player * 2] = large;
            _rumble[player * 2 + 1] = small;
            levels = (byte[])_rumble.Clone();
        }
        _session.SendControl(ControlWire.HostMessage.Rumble, levels);
    }

    private void CountRumble(int player, byte large, byte small)
    {
        var lines = new List<string>();
        lock (_rumbleLock)
        {
            var now = DateTime.UtcNow;
            var w = _rumbleWindows[player];
            if (w.LastOn && w.LastUtc != default) w.OnTime += now - w.LastUtc;
            w.Commands++;
            if (large == 0 && small == 0) w.Stops++;
            w.MaxLarge = Math.Max(w.MaxLarge, large);
            w.MaxSmall = Math.Max(w.MaxSmall, small);
            w.Levels[(large, small)] = w.Levels.GetValueOrDefault((large, small)) + 1;
            // The first commands of the window as "+ms large/small" - shows the rhythm (pulse lengths).
            if (w.TraceCount++ < 40)
                w.Trace.Append($" +{(now - _rumbleLogUtc).TotalMilliseconds:0}:{large}/{small}");
            w.LastUtc = now;
            w.LastOn = large != 0 || small != 0;

            var span = now - _rumbleLogUtc;
            if (span >= TimeSpan.FromSeconds(5))
            {
                for (var i = 0; i < 4; i++)
                {
                    var x = _rumbleWindows[i];
                    if (x.Commands == 0) continue;
                    if (x.LastOn) x.OnTime += now - x.LastUtc;
                    var top = string.Join(" ", x.Levels.OrderByDescending(kv => kv.Value).Take(4).Select(kv => $"{kv.Key.Item1}/{kv.Key.Item2}x{kv.Value}"));
                    lines.Add($"player {i + 1}: {x.Commands} commands, {x.Stops} stops, max {x.MaxLarge}/{x.MaxSmall}, " +
                        $"on {100 * x.OnTime.TotalSeconds / span.TotalSeconds:0}% of the time, most often {top}; trace{x.Trace}");
                    _rumbleWindows[i] = new RumbleWindow { LastOn = x.LastOn, LastUtc = now };
                }
                _rumbleLogUtc = now;
            }
        }
        foreach (var line in lines) Logger.Log("Rumble", $"last 5s - {line}");
    }

    // The Switch said Hello: from now on it takes control messages - tell it the current options.
    private int _keyframeRequests;
    private DateTime _lastKeyframeRequestLogUtc = DateTime.MinValue;

    private void OnControlReceived(ControlWire.ClientMessage type, byte[] payload)
    {
        switch (type)
        {
            case ControlWire.ClientMessage.Log:
                var internet = _session switch
                {
                    AutoSession auto when auto.ActiveMode == ConnectionMode.Internet => auto.Internet,
                    InternetSession direct => direct,
                    _ => null,
                };
                var device = internet?.PeerDeviceId ?? _config.ClientDeviceId;
                _switchLog.Write(payload, string.IsNullOrEmpty(device) ? "unknown" : device[..Math.Min(8, device.Length)]);
                break;
            case ControlWire.ClientMessage.KeyframeRequest:
                // A hook only: the running ffmpeg can't be told to emit an IDR (the next periodic one comes).
                _keyframeRequests++;
                if (DateTime.UtcNow - _lastKeyframeRequestLogUtc >= VideoLinkLogInterval)
                {
                    _lastKeyframeRequestLogUtc = DateTime.UtcNow;
                    Logger.Log("VideoLink", $"the Switch is waiting for a keyframe ({_keyframeRequests} request(s) since the last line)");
                    _keyframeRequests = 0;
                }
                break;
            case ControlWire.ClientMessage.Hello:
                SendOptions();
                SendDebugInfo();
                StartKeyboardMonitor();
                break;
            case ControlWire.ClientMessage.Ping when _config.DebugMode && payload.Length >= 8:
                _session.SendControl(ControlWire.HostMessage.Pong, payload.AsSpan(0, 8));
                break;
            case ControlWire.ClientMessage.SetSetting when _config.DebugMode && payload.Length >= 8:
                ApplyRemoteSetting((ControlWire.DebugSetting)payload[0], System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4)));
                break;
            case ControlWire.ClientMessage.KeyboardKey when _config.KeyboardEnabled && payload.Length >= 4:
                _keyboard.UnicodeInput = _config.KeyboardUnicodeInput;
                _keyboard.SendKey((ControlWire.KeyboardKeyKind)payload[0], System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2)));
                break;
            case ControlWire.ClientMessage.KeyboardToggle when _config.KeyboardEnabled:
                ToggleKeyboardOpen();
                break;
            case ControlWire.ClientMessage.KeyboardClose when _config.KeyboardEnabled:
                _keyboardMonitor?.SuppressUntilFieldChanges();
                SetKeyboardOpen(false, manual: false);
                break;
        }
    }

    private void StartKeyboardMonitor()
    {
        StopKeyboardMonitor();
        lock (_keyboardLock) _keyboardOpen = false;
        if (!_config.KeyboardEnabled || !_config.KeyboardAutoShow) return;
        var peer = _session.SessionPeer;
        if (peer is null || !ProtocolVersion.Supports(peer.Protocol, ProtocolVersion.Keyboard)) return;
        _keyboardMonitor = new KeyboardMonitor(() => _videoEncoder?.CaptureWindow ?? IntPtr.Zero);
        _keyboardMonitor.Shown += () => SetKeyboardOpen(true, manual: false);
        _keyboardMonitor.Hidden += () => SetKeyboardOpen(false, manual: false);
        _keyboardMonitor.Start();
    }

    private void StopKeyboardMonitor()
    {
        var m = _keyboardMonitor;
        _keyboardMonitor = null;
        try { m?.Dispose(); }
        catch (Exception ex) { Logger.Log("AppOrchestrator", $"keyboard monitor stop failed: {ex.Message}"); }
    }

    private void SetKeyboardOpen(bool open, bool manual)
    {
        lock (_keyboardLock) SetKeyboardOpenLocked(open, manual);
    }

    private void ToggleKeyboardOpen()
    {
        lock (_keyboardLock) SetKeyboardOpenLocked(!_keyboardOpen, manual: true);
    }

    // Caller holds _keyboardLock.
    private void SetKeyboardOpenLocked(bool open, bool manual)
    {
        if (open == _keyboardOpen) return;
        _keyboardOpen = open;
        var peer = _session.SessionPeer;
        if (peer is null || !ProtocolVersion.Supports(peer.Protocol, ProtocolVersion.Keyboard)) return;
        if (open) _session.SendControl(ControlWire.HostMessage.KeyboardShow, [(byte)(manual ? 1 : 0), 0, 0, 0]);
        else _session.SendControl(ControlWire.HostMessage.KeyboardHide, ReadOnlySpan<byte>.Empty);
        Logger.Log("Keyboard", open ? $"overlay shown ({(manual ? "manual" : "auto")})" : "overlay hidden");
    }

    private void SendOptions()
    {
        var flags = ControlWire.OptionFlags.None;
        if (_config.TrafficPriority) flags |= ControlWire.OptionFlags.TrafficPriority;
        if (_config.DebugMode) flags |= ControlWire.OptionFlags.DebugMode;
        _session.SendControl(ControlWire.HostMessage.Options, [(byte)flags, 0, 0, 0]);
    }

    // What the Switch's overlay and debug menu show - see ControlWire.HostMessage.DebugInfo.
    private void SendDebugInfo()
    {
        if (!_config.DebugMode) return;
        var encoder = _videoEncoder;
        var running = encoder?.ActiveEncoder;
        var size = encoder?.ActiveSize ?? CurrentStreamSize();
        var name = System.Text.Encoding.UTF8.GetBytes(running is { } kind ? EncoderSelection.DisplayName(kind) : "-");
        if (name.Length > 60) name = name[..60];
        var info = new byte[33 + name.Length];
        var span = info.AsSpan();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)_config.BitrateKbps);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)(encoder?.ActiveBitrateKbps ?? 0));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[8..], (ushort)size.Width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[10..], (ushort)size.Height);
        info[12] = (byte)_config.Fps;
        info[13] = (byte)(encoder?.ActiveCodec == VideoCodec.H264 ? 1 : 0);
        info[14] = (byte)(_config.Codec == VideoCodec.H264 ? 1 : 0);
        info[15] = (byte)(running ?? EncoderKind.Auto);
        info[16] = (byte)(_config.AutoResolution ? 0 : Math.Max(0, Array.IndexOf(ControlWire.DebugResolutions, (_config.TargetWidth, _config.TargetHeight))) + 1);
        var nvenc = encoder?.ActiveNvenc ?? (_config.NvencPreset, _config.NvencTune);
        info[17] = (byte)Math.Max(0, Array.IndexOf(EncoderSelection.NvencPresets, nvenc.Preset));
        info[18] = (byte)Math.Max(0, Array.IndexOf(EncoderSelection.NvencTunes, nvenc.Tune));
        var flags = ControlWire.DebugInfoFlags.None;
        if (_config.AdaptiveBitrate) flags |= ControlWire.DebugInfoFlags.AdaptiveBitrate;
        if (_config.TrafficPriority) flags |= ControlWire.DebugInfoFlags.TrafficPriority;
        if (running == EncoderKind.Nvenc) flags |= ControlWire.DebugInfoFlags.Nvenc;
        info[19] = (byte)flags;
        info[32] = (byte)name.Length;
        name.CopyTo(info, 33);
        _session.SendControl(ControlWire.HostMessage.DebugInfo, info);
    }

    /// <summary>A video setting changed from the Switch's debug menu (or a debug setting in the PC
    /// settings): fired on the thread pool so the settings screen can show the new value.</summary>
    public event Action? SettingsChangedRemotely;

    private void ApplyRemoteSetting(ControlWire.DebugSetting setting, int value)
    {
        switch (setting)
        {
            case ControlWire.DebugSetting.BitrateKbps:
                _config.BitrateKbps = Math.Clamp(value, 1000, 50000);
                break;
            case ControlWire.DebugSetting.AdaptiveBitrate:
                _config.AdaptiveBitrate = value != 0;
                break;
            case ControlWire.DebugSetting.Codec:
                _config.Codec = value == 1 ? VideoCodec.H264 : VideoCodec.Hevc;
                break;
            case ControlWire.DebugSetting.Resolution when value == 0:
                _config.AutoResolution = true;
                break;
            case ControlWire.DebugSetting.Resolution when value >= 1 && value <= ControlWire.DebugResolutions.Length:
                _config.AutoResolution = false;
                (_config.TargetWidth, _config.TargetHeight) = ControlWire.DebugResolutions[value - 1];
                break;
            case ControlWire.DebugSetting.Fps when ControlWire.DebugFps.Contains(value):
                _config.Fps = value;
                break;
            case ControlWire.DebugSetting.NvencPreset when value >= 0 && value < EncoderSelection.NvencPresets.Length:
                _config.NvencPreset = EncoderSelection.NvencPresets[value];
                break;
            case ControlWire.DebugSetting.NvencTune when value >= 0 && value < EncoderSelection.NvencTunes.Length:
                _config.NvencTune = EncoderSelection.NvencTunes[value];
                break;
            case ControlWire.DebugSetting.AdaptivePreset:
                return; // removed after 0.2.5 - a 0.2.5 Switch's debug menu may still send it
            case ControlWire.DebugSetting.TrafficPriority:
                _config.TrafficPriority = value != 0;
                Native.QosMarking.Enabled = _config.TrafficPriority;
                SendOptions();
                // Doesn't affect encoding - no reason to freeze the picture for it.
                _config.Save();
                Logger.Log("AppOrchestrator", $"debug menu on the Switch: {setting} = {value}");
                SettingsChangedRemotely?.Invoke();
                SendDebugInfo();
                return;
            default:
                Logger.Log("AppOrchestrator", $"debug menu: ignored setting {setting} = {value}");
                return;
        }
        _config.Save();
        Logger.Log("AppOrchestrator", $"debug menu on the Switch: {setting} = {value}");
        SettingsChangedRemotely?.Invoke();
        if (setting == ControlWire.DebugSetting.AdaptiveBitrate && _config.AdaptiveBitrate)
        {
            // Turning adaptive on starts from what the encoder is already running at, so there is
            // nothing to restart. Turning it off falls through: the encoder must go back to the
            // configured bitrate.
            if (_pipelineActive) _adaptiveBitrate.Reconfigure(_config.BitrateKbps, _videoEncoder?.ActiveBitrateKbps);
            SendDebugInfo();
            return;
        }
        ApplyVideoSettingsNow($"debug menu: {setting}"); // answers with a fresh DebugInfo either way
    }

    /// <summary>Restarts the running encoder with the current settings (the debug menu, or a debug
    /// setting in the PC settings) - otherwise video settings apply at the next session. The picture
    /// freezes for about a second. Changes less than <see cref="SettingsApplyMerge"/> apart give one
    /// restart; with adaptive bitrate on, the restart keeps the current adaptive bitrate (capped by
    /// the new ceiling) instead of jumping to the ceiling, which flooded a degraded link in the
    /// 2026-12 session.</summary>
    public void ApplyVideoSettingsNow(string reason)
    {
        SendDebugInfo(); // the menu shows the new value at once, not after the merge delay
        int generation;
        lock (_settingsApplyLock)
        {
            _pendingSettingsApply = _pendingSettingsApply is null ? reason : $"{_pendingSettingsApply}; {reason}";
            generation = ++_settingsApplyGeneration;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SettingsApplyMerge);
                if (!await TryEnterPipelineGateAsync()) return;
                try
                {
                    string? reasons;
                    lock (_settingsApplyLock)
                    {
                        if (generation != _settingsApplyGeneration) return; // a later change applies them all
                        reasons = _pendingSettingsApply;
                        _pendingSettingsApply = null;
                    }
                    if (reasons is null) return;
                    if (_pipelineActive)
                    {
                        var kbps = _config.AdaptiveBitrate ? _adaptiveBitrate.Reconfigure(_config.BitrateKbps) : _config.BitrateKbps;
                        RestartVideoEncoder(reasons, kbps); // sends a DebugInfo itself
                    }
                    else
                    {
                        SendDebugInfo(); // not streaming: the menu still gets the new value
                    }
                }
                finally
                {
                    _pipelineGate.Release();
                }
            }
            catch (Exception ex)
            {
                Logger.Log("AppOrchestrator", $"applying video settings failed: {ex}");
            }
        });
    }

    /// <summary>The debug-mode toggle in the PC settings.</summary>
    public void DebugModeSettingChanged()
    {
        _launcher.DebugLog = _config.DebugMode;
        SendOptions();
        SendDebugInfo();
    }

    /// <summary>The settings' traffic-priority toggle: new sockets (the next encoder start) and the
    /// Switch's input follow it; the running video/audio sockets keep their mark until then.</summary>
    public void TrafficPrioritySettingChanged()
    {
        Native.QosMarking.Enabled = _config.TrafficPriority;
        SendOptions();
    }

    /// <summary>The settings' rumble toggle: turning it off stops whatever is vibrating now.</summary>
    public void RumbleSettingChanged()
    {
        if (_config.Rumble) return;
        lock (_rumbleLock) Array.Clear(_rumble);
        _session.SendControl(ControlWire.HostMessage.Rumble, new byte[8]);
    }

    /// <summary>What the Switch said about its version (library channel, Internet Hello, session
    /// Hello) and how it relates to this PC's - the home screen shows it, a different major protocol
    /// blocks sessions.</summary>
    public SwitchCompatibility Compatibility { get; } = new();

    /// <summary>The host-side game library, for the UI's library screen.</summary>
    public GameLibrary Library => _library;

    /// <summary>Whether the app is currently armed (listening for a client) - driven by the main
    /// window's toggle button, replacing the old "always start on launch" behavior.</summary>
    public bool IsArmed { get; private set; }

    /// <summary>Whether a client is currently connected and the capture/encode pipeline is
    /// active. Raises <see cref="ConnectionChanged"/> whenever it changes.</summary>
    public bool IsConnected => _pipelineActive;

    /// <summary>Fired on the thread pool (not the UI thread) whenever <see cref="IsConnected"/>
    /// changes - subscribers touching WinForms controls must marshal back via Invoke/BeginInvoke.</summary>
    public event Action? ConnectionChanged;

    /// <summary>Which app is currently launched/focused (null if neither has been launched yet
    /// this run) - lets MainForm show the user which mode is actually active. Set right before
    /// <see cref="ConnectionChanged"/> fires in OnSessionStarted, so it's always current by the
    /// time subscribers read it from that event.</summary>
    public AppTarget? ActiveTarget => _activeTarget;

    /// <summary>Fired on the thread pool when the Switch asked for shadPS4 but
    /// <see cref="Config.ShadPs4ExePath"/> is empty or points at a missing file - MainForm
    /// subscribes to prompt the user to configure it (and optionally open the download page),
    /// since AppOrchestrator itself has no UI to show one.</summary>
    public event Action? ShadPs4NotConfigured;

    /// <summary>A/B X/Y by label (true) or by position. Takes effect on the very next gamepad
    /// packet, no reconnect needed. Settable here (the PC settings) and on the Switch - see
    /// <see cref="SetSwapAbxy"/> and <see cref="AdoptSwitchButtonLayout"/>.</summary>
    public bool SwapAbxy => _gamepads.SwapAbxy;

    /// <summary>Fired on the thread pool when the Switch's newer layout replaced the PC's, so the
    /// settings screen can show it.</summary>
    public event Action? ButtonLayoutChanged;

    private readonly object _layoutLock = new();

    /// <summary>A change made on the PC: saved with a bumped revision, so it beats the Switch's
    /// current value on the next library-channel sync.</summary>
    public void SetSwapAbxy(bool value)
    {
        lock (_layoutLock)
        {
            _config.SwitchButtonLayout = value;
            _config.ButtonLayoutRevision++;
            _config.Save();
            _gamepads.SwapAbxy = value;
        }
    }

    // The Switch's layout from the library channel: adopted only if it was changed there more
    // recently (higher revision). On a tie the PC's value stands - the Switch adopts it instead.
    private void AdoptSwitchButtonLayout(bool swapAbxy, uint revision)
    {
        lock (_layoutLock)
        {
            if (revision <= _config.ButtonLayoutRevision) return;
            _config.SwitchButtonLayout = swapAbxy;
            _config.ButtonLayoutRevision = revision;
            _config.Save();
            _gamepads.SwapAbxy = swapAbxy;
        }
        Logger.Log("AppOrchestrator", $"button layout changed on the Switch: {(swapAbxy ? "by label" : "by position")} (revision {revision})");
        ButtonLayoutChanged?.Invoke();
    }

    /// <summary>Arms the app - starts listening for the client to connect. Actually launching Big
    /// Picture/starting the capture pipeline still only happens once a client really connects (see
    /// OnSessionStarted) - this alone doesn't touch Steam or anything else yet.</summary>
    public void Arm()
    {
        if (IsArmed) return;
        IsArmed = true;
        // The connection mode may have changed in the settings since the last time.
        var sameMode = _config.ConnectionMode switch
        {
            ConnectionMode.Auto => _session is AutoSession,
            ConnectionMode.Internet => _session is InternetSession,
            _ => _session is SessionController,
        };
        if (!sameMode)
        {
            _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _session = CreateSession();
        }
        _session.Start();
        _libraryPusher.Start();
        StartAutoUpdateSwitch();
    }

    /// <summary>The tray's "Update Switch": pushes update\SolarNX-Switch.nro if the Switch's
    /// version differs from update\client-version.txt. Ignores Config.AutoUpdateSwitch (that only
    /// gates the automatic calls). Never throws.</summary>
    public async Task UpdateSwitchAsync()
    {
        try
        {
            var updated = await _switchUpdater.TryUpdateAsync();
            Logger.Log("AppOrchestrator", updated ? "Switch update: done" : "Switch update: nothing to do or failed");
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"Switch update failed: {ex}");
        }
    }

    /// <summary>Starts the one-per-process automatic Switch update (Config.AutoUpdateSwitch=false
    /// skips it; the tray item still calls UpdateSwitchAsync).</summary>
    private void StartAutoUpdateSwitch()
    {
        if (!_config.AutoUpdateSwitch) return;
        if (Interlocked.Exchange(ref _switchAutoUpdateStarted, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await _switchUpdater.TryUpdateAsync(); }
            catch (Exception ex) { Logger.Log("AppOrchestrator", $"Switch auto-update failed: {ex}"); }
        });
    }

    /// <summary>Periodic re-check for a staged Switch update (see <see cref="SwitchUpdatePollInterval"/>).
    /// Fire-and-forget: the timer callback must never throw, and TryUpdateAsync serializes itself on
    /// its own gate. Gated by Config.AutoUpdateSwitch, unlike the tray's explicit UpdateSwitchAsync.</summary>
    private void OnSwitchUpdateTimerTick(object? sender, EventArgs e)
    {
        if (_disposed || !_config.AutoUpdateSwitch) return;
        _ = Task.Run(async () =>
        {
            try { await _switchUpdater.TryUpdateAsync(); }
            catch (Exception ex) { Logger.Log("AppOrchestrator", $"Switch periodic update failed: {ex}"); }
        });
    }

    /// <summary>The running Internet session, Auto's included (null in Wi-Fi mode or while not
    /// armed) - the settings' pairing window works on it.</summary>
    public InternetSession? Internet => IsArmed ? InternetSessionOf(_session) : null;

    private static InternetSession? InternetSessionOf(ISessionController? session) =>
        session as InternetSession ?? (session as AutoSession)?.Internet;

    /// <summary>Where the stream and the library go right now: never <see cref="ConnectionMode.Auto"/>.
    /// While armed the running controller decides, so a mode changed in the settings meanwhile (it
    /// applies at the next Start) doesn't reroute it.</summary>
    public ConnectionMode EffectiveMode => _session switch
    {
        AutoSession auto when IsArmed || _config.ConnectionMode == ConnectionMode.Auto => auto.ActiveMode,
        InternetSession when IsArmed => ConnectionMode.Internet,
        SessionController when IsArmed => ConnectionMode.Wifi,
        _ => _config.ConnectionMode == ConnectionMode.Internet ? ConnectionMode.Internet : ConnectionMode.Wifi,
    };

    private ISessionController CreateSession()
    {
        ISessionController session = _config.ConnectionMode switch
        {
            ConnectionMode.Auto => new AutoSession(_config, Compatibility, ClientAliveViaLibrary, BindByAddress),
            ConnectionMode.Internet => new InternetSession(_config, Compatibility),
            _ => new SessionController(_config, Compatibility, ClientAliveViaLibrary),
        };
        session.SessionStarted += OnSessionStarted;
        session.SessionStopped += OnSessionStopped;
        session.PacketReceived += OnPacketReceived;
        session.ControlReceived += OnControlReceived;
        var internet = session as InternetSession ?? (session as AutoSession)?.Internet;
        if (internet is not null) internet.AppClosed += OnSwitchAppClosed;
        return session;
    }

    /// <summary>The library channel heard from the Switch app within the last 20s - the liveness
    /// signal <see cref="SessionController"/> uses to hold an idle pre-session HID connection open
    /// (instead of a close/reconnect cycle every ~15s while the Switch sits in its own menu, where
    /// the client deliberately doesn't accept HID traffic). LibraryPusher exchanges once every 5s
    /// while armed, so a gap longer than this means the channel itself is really gone.</summary>
    private bool ClientAliveViaLibrary() =>
        _libraryPusher.LastContactUtc is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromSeconds(20);

    /// <summary>Disarms the app - stops listening entirely. If a client was actually connected,
    /// this also triggers the normal disconnect cleanup (close the game, exit Big Picture, stop
    /// encoders - see OnSessionStopped) since SessionController's own loop observes the
    /// cancellation and fires SessionStopped on its way out.</summary>
    public void Disarm()
    {
        if (!IsArmed) return;
        IsArmed = false;
        _session.Stop();
        _libraryPusher.Stop();
    }

    [SupportedOSPlatform("windows8.0")]
    /// <summary>Stream size for the Switch's current screen - see Config.AutoResolution. A client
    /// that doesn't report its screen (0) gets the configured size.</summary>
    private (int Width, int Height) CurrentStreamSize()
    {
        var height = _switchDisplayHeight;
        if (!_config.AutoResolution || height == 0) return (_config.TargetWidth, _config.TargetHeight);
        return height >= 1080 ? (1920, 1080) : (1280, 720);
    }

    // Network thread, every packet: notices the Switch going in or out of the dock and, once the new
    // mode has held for DisplayChangeSettle, restarts the encoder at the matching size.
    private void FollowSwitchDisplay(HidPacket packet)
    {
        var now = DateTime.UtcNow;
        if (packet.DisplayHeight != _reportedDisplayHeight)
        {
            _reportedDisplayHeight = packet.DisplayHeight;
            _displayReportedUtc = now;
            return;
        }
        if (packet.DisplayHeight == _switchDisplayHeight || now - _displayReportedUtc < DisplayChangeSettle || _resizePending) return;

        _switchDisplayHeight = packet.DisplayHeight;
        if (!_config.AutoResolution) return;
        _resizePending = true;
        _ = Task.Run(async () =>
        {
            if (!await TryEnterPipelineGateAsync())
            {
                _resizePending = false; // shutdown: nothing left to resize
                return;
            }
            try
            {
                var size = CurrentStreamSize();
                if (_pipelineActive && _videoEncoder is { ActiveSize: { } active } && active != size)
                    RestartVideoEncoder($"Switch screen is now {packet.DisplayHeight}p -> {size.Width}x{size.Height}");
            }
            finally
            {
                _resizePending = false;
                _pipelineGate.Release();
            }
        });
    }

    private async void OnSessionStarted(HidPacket firstPacket)
    {
        _switchLog.NewSession();
        _switchDisplayHeight = _reportedDisplayHeight = firstPacket.DisplayHeight;
        _displayReportedUtc = DateTime.UtcNow;
        Logger.Log("AppOrchestrator", "OnSessionStarted: entered, waiting for pipeline gate");
        // Deterministic stop->start ordering (see OnSessionStopped's comment): wait out any
        // still-running teardown of the previous session before queueing on the gate. Normally long
        // done by now (the reconnect delay alone guarantees it); it only ever matters while the
        // previous session's start was still holding the gate when its stop got queued - without
        // this wait, whichever waiter the semaphore happens to release first could reorder the two.
        var previousStop = _lastStopTeardown;
        if (previousStop is not null)
        {
            try { await previousStop; }
            catch (Exception ex) { Logger.Log("AppOrchestrator", $"waiting for the previous session's teardown failed: {ex}"); }
        }
        await _pipelineGate.WaitAsync();
        Logger.Log("AppOrchestrator", "OnSessionStarted: gate acquired");
        try
        {
            var target = firstPacket.AppTarget;
            IntPtr hwnd;

            // shadPS4 gets a virtual DualShock4 instead of Xbox360 - the only path that can carry
            // real gyro/accelerometer data through to the game (see VirtualGamepadHub's class doc
            // comment). Steam/Big Picture keeps Xbox360.
            //
            // History: (1) gamepad silently didn't respond in shadPS4 at all; (2) a standalone test
            // creating a ViGEm DS4 and reading it back via Windows.Gaming.Input.RawGameController
            // confirmed the raw report's button/axis/dpad encoding is correct at the Windows HID
            // level, ruling out a bit-layout bug; (3) with DS4 mode re-enabled, live testing showed
            // stutter/artifacts in the video feed, only in shadPS4 sessions, correlated with
            // ffmpeg's video mux thread dying on WSAENOBUFS (-10055, UDP send buffer exhaustion) -
            // i.e. the video breakage was a downstream symptom of system-wide contention, not
            // shadPS4-specific rendering behavior. Leading suspect: shadPS4 sending DS4 output
            // reports (rumble/lightbar color) that nothing was consuming, backing up the report
            // queue - VirtualGamepadHub.PlugInDs4/DrainDs4OutputReports now actively drains it via
            // AwaitRawOutputReport. If WSAENOBUFS/artifacts recur even with that fix, the next
            // suspect is genuine network congestion unrelated to controller mode, not this report
            // queue.
            // Library entries pick their own controller type (GameEntry.Controller) below.
            if (target != AppTarget.Library)
            {
                CloseKeptGame("another target was picked");
                _gamepads.Mode = target == AppTarget.BigPicture ? ControllerMode.Xbox360 : ControllerMode.DualShock4;
            }

            if (target == AppTarget.Library)
            {
                var entry = _library.Find(firstPacket.LibraryEntryId);
                if (entry is null)
                {
                    // E.g. deleted on the PC after the Switch cached the list - ending the session
                    // sends the Switch back to its menu, where the refreshed list arrives.
                    Logger.Log("AppOrchestrator", $"OnSessionStarted: library entry {firstPacket.LibraryEntryId} not found - disconnecting");
                    _session.ForceDisconnect();
                    return;
                }

                _gamepads.Mode = entry.Controller;
                var game = TakeKeptGame(entry);
                if (game is not null)
                {
                    Logger.Log("AppOrchestrator", $"OnSessionStarted: '{entry.Name}' is still running from the dropped session - continuing it");
                }
                else
                {
                    Logger.Log("AppOrchestrator", $"OnSessionStarted: launching library game '{entry.Name}' ({entry.Type})");
                    game = await GameLauncher.LaunchAsync(entry, _launcher, CancellationToken.None);
                }
                if (game is null)
                {
                    Logger.Log("AppOrchestrator", $"OnSessionStarted: '{entry.Name}' could not be started - disconnecting");
                    _session.ForceDisconnect();
                    return;
                }

                _libraryEntry = entry;
                _libraryGame = game;
                _libraryWindow = IntPtr.Zero;
                _libraryDeadTicks = 0;
                _activeTarget = AppTarget.Library;
                // No window wait: capture is the whole monitor anyway, and some games take far longer
                // than any sensible timeout to show a window (launchers, updates, shader caches). The
                // library watcher hands the game focus once its window exists.
                hwnd = IntPtr.Zero;
            }
            else if (target == AppTarget.BigPicture)
            {
                if (_activeTarget != AppTarget.BigPicture)
                {
                    Logger.Log("AppOrchestrator", "OnSessionStarted: launching Steam");
                    if (!await _launcher.LaunchSteamAsync(CancellationToken.None))
                    {
                        // No Steam install path in the registry and no running Steam: a 30s wait for a
                        // Big Picture window that can never appear would just leave the Switch on a
                        // black screen. End the session so it returns to its menu.
                        Logger.Log("AppOrchestrator", "OnSessionStarted: Steam was not found (no registry install path) - ending the session");
                        _session.ForceDisconnect();
                        return;
                    }
                    Logger.Log("AppOrchestrator", "OnSessionStarted: LaunchSteamAsync returned");
                }
                else
                {
                    // Steam's still running from a previous session but Big Picture was exited on
                    // disconnect (see OnSessionStopped) - make sure Steam itself is still up (it can
                    // have been closed by the user), then re-open Big Picture instead of a full
                    // relaunch.
                    if (!await _launcher.EnsureSteamRunningAsync(CancellationToken.None))
                    {
                        Logger.Log("AppOrchestrator", "OnSessionStarted: Steam is not running and could not be started - ending the session");
                        _session.ForceDisconnect();
                        return;
                    }
                    _launcher.OpenBigPicture();
                }
                _activeTarget = AppTarget.BigPicture;

                Logger.Log("AppOrchestrator", "OnSessionStarted: waiting for Big Picture window");
                hwnd = await _launcher.WaitForWindowAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            }
            else
            {
                if (_activeTarget != AppTarget.ShadPs4)
                {
                    // Launches straight into shadPS4's own --big-picture mode (its native,
                    // gamepad-navigable game list/UI) instead of a specific title picked via our own
                    // Switch-side picker screen - see ShadPs4Launcher.LaunchOrFocusAsync's doc
                    // comment. Passing null always takes the --big-picture branch; the
                    // titleId-driven direct launch is kept in the launcher only.
                    Logger.Log("AppOrchestrator", "OnSessionStarted: launching shadPS4 (--big-picture)");
                    var launched = await _shadLauncher.LaunchOrFocusAsync(_config.ShadPs4ExePath, titleId: null, CancellationToken.None);
                    if (!launched)
                    {
                        Logger.Log("AppOrchestrator", "OnSessionStarted: shadPS4 is not configured or its exe was not found - ending the session");
                        ShadPs4NotConfigured?.Invoke();
                        _session.ForceDisconnect();
                        return;
                    }
                }
                else
                {
                    _shadLauncher.Focus(_config.ShadPs4ExePath);
                }
                _activeTarget = AppTarget.ShadPs4;

                Logger.Log("AppOrchestrator", "OnSessionStarted: waiting for shadPS4 window");
                hwnd = await _shadLauncher.WaitForWindowAsync(_config.ShadPs4ExePath, TimeSpan.FromSeconds(30), CancellationToken.None);
            }

            Logger.Log("AppOrchestrator", $"OnSessionStarted: WaitForWindowAsync returned hwnd={hwnd}");

            if (hwnd == IntPtr.Zero && target != AppTarget.Library)
            {
                // Window never appeared (Steam/shadPS4 launched but no window within 30s): there is
                // nothing to capture, so end the session instead of leaving the Switch on a black
                // screen until it times out on its own.
                Logger.Log("AppOrchestrator", $"OnSessionStarted: {target} window did not appear within 30s - ending the session");
                _session.ForceDisconnect();
                return;
            }

            if (_pipelineActive)
            {
                // A rapid reconnect fired SessionStarted again while the previous session's
                // pipeline is still up (its matching SessionStopped hasn't arrived yet, or already
                // came and went without us tearing anything down because it raced this call) -
                // nothing new to do, the existing capture/encoders are still perfectly valid.
                // Deliberately NOT ForceDisconnect here (unlike the failure exits above): the Switch
                // is already receiving a working stream, so dropping it would break the rapid-
                // reconnect handling this branch exists for.
                Logger.Log("AppOrchestrator", "OnSessionStarted: pipeline is already active - keeping the existing capture/encoders (no relaunch)");
                return;
            }

            // See TimerResolution's doc comment - requested for the whole session, not just while
            // audio is active, since video capture/encode competing for the same CPU quanta is part
            // of the same scheduling-jitter problem.
            TimerResolution.RequestHighResolution();

            // Audio capture/resample/send now all run as managed threads inside this process (see
            // AudioCaptureSender) rather than a separate ffmpeg process - MMCSS on those specific
            // threads (see Mmcss.Register) handles their own scheduling, but this process's overall
            // priority still affects how promptly the CLR schedules everything else they depend on
            // (GC, thread pool). A modest process-wide bump complements the per-thread MMCSS boost
            // rather than replacing it.
            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal;
            }
            catch (Exception ex)
            {
                Logger.Log("AppOrchestrator", $"failed to raise process priority: {ex}");
            }

            // A continued game already has its window: capture it right away instead of restarting
            // the encoder for it a second later.
            var startWindow = IntPtr.Zero;
            if (target == AppTarget.Library && _libraryGame is { } running && _libraryEntry?.CaptureGameWindow == true)
            {
                startWindow = GameLauncher.FindMainWindow(running);
                if (startWindow != IntPtr.Zero && !GameLauncher.IsMinimized(startWindow))
                {
                    _libraryWindow = startWindow;
                    _touch.TargetWindow = startWindow;
                }
                else startWindow = IntPtr.Zero;
            }

            lock (_adaptiveRestartLock) _pendingAdaptiveRestart = null;
            _videoEncoder = new VideoEncoder(_config, () => EffectiveMode);
            WatchEncoder(_videoEncoder);
            _sessionOverInternet = EffectiveMode == ConnectionMode.Internet;
            var startKbps = _config.BitrateKbps;
            if (_sessionOverInternet && _config.AdaptiveBitrate)
            {
                startKbps = Math.Min(startKbps, InternetStartKbps);
                if (_lastInternetKbps > 0) startKbps = Math.Min(startKbps, _lastInternetKbps);
            }
            _videoEncoder.Start(bitrateKbpsOverride: startKbps, captureWindow: startWindow, streamSize: CurrentStreamSize());
            _lastVideoRestartUtc = DateTime.UtcNow;
            _adaptiveBitrate.Start(startKbps);
            SendDebugInfo();

            // Session summary - one line with everything needed to reproduce a report ("what was
            // actually running") without digging through the per-tick diagnostics.
            _sessionStopwatch.Restart();
            var summaryEntry = target == AppTarget.Library ? _libraryEntry?.Name ?? "-" : "-";
            var summarySize = _videoEncoder.ActiveSize ?? CurrentStreamSize();
            Logger.Log("AppOrchestrator",
                $"session start: target={target}, entry={summaryEntry}, encoder={_videoEncoder.ActiveEncoder?.ToString() ?? "-"}, " +
                $"codec={_videoEncoder.ActiveCodec?.ToString() ?? "-"}, size={summarySize.Width}x{summarySize.Height}, " +
                $"fps={_config.Fps}, bitrate={startKbps}");

            // Captures whatever is currently playing on the first user's real default audio
            // device directly via WASAPI loopback - see AudioCaptureSender.
            RestartAudioEncoder("session started");

            _pipelineActive = true;
            ConnectionChanged?.Invoke();

            // This watcher's whole job is working around Steam Input's own focus/rebinding
            // quirks (see the class doc comment and OnContentWindowWatcherTick) - none
            // of that is known to apply to shadPS4's plain single-window process, so it's only
            // started for the Big Picture target. See the "biggest open risk" note in the plan:
            // whether shadPS4 keeps taking gamepad input while unfocused is unverified.
            if (target == AppTarget.BigPicture)
            {
                _contentWindowWatcher = new System.Threading.Timer(
                    _ => OnContentWindowWatcherTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
            else if (target == AppTarget.Library)
            {
                _libraryWatcher = new System.Threading.Timer(
                    _ => OnLibraryWatcherTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
            else
            {
                // shadPS4: the stall watchdog + process-liveness check it previously had neither of.
                _shadWatcher = new System.Threading.Timer(
                    _ => OnShadWatcherTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"session start failed for target={firstPacket.AppTarget}: {ex}");
            // A failed start is a failed session: end it so the Switch returns to its menu instead
            // of waiting on a stream that will never come.
            _session.ForceDisconnect();
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    /// <summary>Stops and recreates the audio capture/stream from scratch - a fresh WASAPI capture
    /// and a fresh TCP connection to the client, both of which the client already has to cope with
    /// on the very first connect, so this needs no special handling on that side. Caller must
    /// already hold <see cref="_pipelineGate"/>. Audio failing to (re)start must never take down
    /// video/gamepad, so failures are caught and logged here rather than propagated.</summary>
    private void RestartAudioEncoder(string reason)
    {
        try
        {
            _audioEncoder?.Stop();
            _audioEncoder = new AudioCaptureSender(_config, () => EffectiveMode);
            _audioEncoder.Start();
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"audio capture (re)start failed ({reason}): {ex}");
        }
    }

    /// <summary>Kills and restarts the ffmpeg video process from scratch - see
    /// VideoEncoder.IsStalled's doc comment for why this exists (a hung Windows.Graphics.Capture
    /// source that nothing else notices or recovers from), and AdaptiveBitrateController's class
    /// doc comment for the other caller (a deliberate bitrate change - VideoEncoder has no live
    /// reconfigure, so a change means killing and relaunching the process with new args). Caller
    /// must already hold <see cref="_pipelineGate"/>. Mirrors RestartAudioEncoder: failures here
    /// must never take down audio/gamepad, so they're caught and logged rather than propagated.</summary>
    /// <param name="bitrateKbpsOverride">Explicit target for an adaptive-bitrate-driven restart -
    /// null (the watchdog's case) carries over whatever bitrate the outgoing encoder was actually
    /// running at, so a stall-triggered restart doesn't silently undo an adaptive change by jumping
    /// back to Config.BitrateKbps (the ceiling).</param>
    private void RestartVideoEncoder(string reason, int? bitrateKbpsOverride = null, IntPtr? captureWindowOverride = null)
    {
        try
        {
            Logger.Log("AppOrchestrator", $"restarting video encoder ({reason})");
            // Any restart takes the adaptive preset/bitrate as they are now - a pending adaptive
            // restart has nothing left to do.
            lock (_adaptiveRestartLock) _pendingAdaptiveRestart = null;
            var adaptiveKbps = _config.AdaptiveBitrate ? _adaptiveBitrate.CurrentKbps : 0;
            var carryOverBitrate = bitrateKbpsOverride ?? (adaptiveKbps > 0 ? adaptiveKbps : _videoEncoder?.ActiveBitrateKbps);
            var carryOverWindow = captureWindowOverride ?? _videoEncoder?.CaptureWindow ?? IntPtr.Zero;
            _videoEncoder?.Stop();
            _videoEncoder = new VideoEncoder(_config, () => EffectiveMode);
            WatchEncoder(_videoEncoder);
            _videoEncoder.Start(bitrateKbpsOverride: carryOverBitrate, captureWindow: carryOverWindow, streamSize: CurrentStreamSize());
            _lastVideoRestartUtc = DateTime.UtcNow;
            _adaptiveBitrate.EncoderRestarted();
            SendDebugInfo();
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"video encoder restart failed ({reason}): {ex}");
        }
    }

    /// <summary>AdaptiveBitrateController's apply callback - runs on its own Timer thread, not
    /// holding <see cref="_pipelineGate"/>, so this acquires it itself (mirrors
    /// ScheduleDelayedAudioRestart) and bails out quietly if the session ended in the meantime.</summary>
    private void ApplyAdaptiveBitrate(int bitrateKbps)
    {
        _ = Task.Run(async () =>
        {
            if (!await TryEnterPipelineGateAsync()) return;
            try
            {
                if (!_pipelineActive) return;
                RequestAdaptiveRestart($"adaptive bitrate -> {bitrateKbps} kbps");
            }
            finally
            {
                _pipelineGate.Release();
            }
        });
    }

    /// <summary>Runs RestartAudioEncoder a few seconds from now instead of immediately - see the
    /// "game launched" call site for why. Re-acquires <see cref="_pipelineGate"/> itself (the
    /// delay means this can't stay under the caller's own acquisition) and bails out quietly if
    /// the session already ended during the wait.</summary>
    private void ScheduleDelayedAudioRestart(string reason)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (!await TryEnterPipelineGateAsync()) return;
            try
            {
                if (!_pipelineActive) return;
                RestartAudioEncoder(reason);
            }
            finally
            {
                _pipelineGate.Release();
            }
        });
    }

    /// <summary>
    /// Fully closes and reopens Big Picture after a game closes, instead of trying to coax Steam
    /// Input into handing the controller binding back to Big Picture's own context on its own.
    /// Confirmed live (via Steam's own C:\steam\logs\controller_ui.txt) that it doesn't: after a
    /// non-Steam-game shortcut (e.g. "Luna Abyss") closes, Steam keeps reloading that game's own
    /// controller config seconds after correctly switching to Big Picture's - neither a forced
    /// gamepad replug (removed, confirmed live to make no difference) nor a synthetic Escape
    /// keypress (SendBackNavigation, kept, also confirmed live not to fully fix it alone) stopped
    /// this. A fresh Big Picture launch is the one thing already known to produce a working,
    /// responsive Big Picture - every session's very first connect goes through exactly this path
    /// (LaunchSteamAsync/OpenBigPicture + WaitForWindowAsync) - so this trades a visible reload
    /// flicker for gamepad control that actually works, rather than a subtler in-place fix that
    /// repeatedly hasn't. Reopening is sequenced after the old window is actually gone (see the
    /// body) - reopening immediately was measured to hang steamwebhelper.
    ///
    /// Runs as a background task (mirrors ScheduleDelayedAudioRestart) since the content-window
    /// watcher tick that triggers this must not block on a multi-second close/reopen/wait sequence.
    /// Deliberately does not hold _pipelineGate for the whole operation - only _launcher state is
    /// touched, and OnSessionStopped's own ExitBigPicture/CloseActiveGame calls are idempotent-ish
    /// enough (matches WaitForWindowAsync's own periodic re-fire-OpenBigPicture pattern) that a
    /// benign race with a concurrent disconnect isn't worth serializing against.
    /// </summary>
    private void RestartBigPictureAfterGameClosed()
    {
        _restartingBigPicture = true;
        _ = Task.Run(async () =>
        {
            try
            {
                // Measured live (SolarNX.log, two game exits in a row, 13:09 and 13:14): Escape,
                // WM_CLOSE and steam://open/bigpicture all landing within the same ~2ms - i.e.
                // asking Steam to reopen Big Picture while its webview was still tearing down -
                // hung steamwebhelper for ~18s every time, until Steam gave up and showed its own
                // "steamwebhelper is not responding" dialog. So: let the Escape (sent by the
                // caller just before this) be handled first, close, wait until the old window is
                // genuinely gone, settle briefly, and only then reopen.
                await Task.Delay(TimeSpan.FromMilliseconds(500));

                var closingHwnd = _launcher.ExitBigPicture();
                var closed = await SteamLauncher.WaitForWindowClosedAsync(closingHwnd, TimeSpan.FromSeconds(15), CancellationToken.None);
                Logger.Log("AppOrchestrator", closed
                    ? "RestartBigPictureAfterGameClosed: old Big Picture window gone"
                    : "RestartBigPictureAfterGameClosed: old Big Picture window still present after 15s - reopening anyway");
                await Task.Delay(TimeSpan.FromSeconds(1));

                if (!_pipelineActive || _activeTarget != AppTarget.BigPicture) return;
                _launcher.OpenBigPicture();

                var hwnd = await _launcher.WaitForWindowAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
                Logger.Log("AppOrchestrator", $"RestartBigPictureAfterGameClosed: reopened, hwnd={hwnd}");
            }
            catch (Exception ex)
            {
                Logger.Log("AppOrchestrator", $"RestartBigPictureAfterGameClosed failed: {ex}");
            }
            finally
            {
                _restartingBigPicture = false;
            }
        });
    }

    // Set for the duration of RestartBigPictureAfterGameClosed - tells the null-content-window
    // handling below that Big Picture's window disappearing right now is our own deliberate doing,
    // not the first user closing it, so it must not count towards ForceDisconnect's tolerance.
    private volatile bool _restartingBigPicture;

    /// <summary>
    /// Watcher tick (1s, Big Picture sessions only): video stall watchdog, game launch/exit
    /// detection, and the Big-Picture-window-gone check. Capture itself never needs to change here
    /// - ffmpeg's gfxcapture reads the whole primary monitor's output regardless of which window is
    /// currently showing there.
    ///
    /// No focus spoofing any more: focushook.dll (injected into steam.exe/steamwebhelper.exe to
    /// make Big Picture always believe it was the foreground window) was removed after a live A/B
    /// test - with it off and Steam restarted, gamepad control returned to Big Picture after a game
    /// exactly as when Big Picture is opened by hand, and Steam's Resume/Stop buttons stopped going
    /// grey. The spoof was what kept Steam from seeing the real focus changes it relies on.
    /// </summary>
    // Tracks whether the last watcher tick's active content window belonged to a game (true) or
    // Big Picture itself (false) - null means unknown/not yet observed. Used to detect the
    // game-just-closed transition below.
    private bool? _lastActiveWasGame;

    // The game process the Switch player is currently in, captured when its window first becomes
    // the active content window, cleared only once that process has actually exited - see the
    // "game is running" comment in OnContentWindowWatcherTick for why window visibility
    // alone isn't trusted. _gameWasRunning is the previous tick's verdict, for edge detection.
    private TrackedProcess? _trackedGame;
    private bool _gameWasRunning;

    // See the isGame-is-null handling below: debounces a transient non-Steam-family window (a
    // third-party game launcher) covering Big Picture against being mistaken for it actually
    // closing.
    private const int NullContentWindowTicksBeforeDisconnect = 5;
    private int _consecutiveNullContentWindowTicks;
    private bool _contentWindowWasKnownBeforeNullStreak;

    private void OnContentWindowWatcherTick()
    {
        // A timer callback must never throw - Dispose can race it. ObjectDisposedException is that
        // race (the gate is gone); a busy gate is just "a start/stop is in progress this tick".
        bool entered;
        try { entered = _pipelineGate.Wait(0); }
        catch (ObjectDisposedException) { return; }
        if (!entered) return;
        try
        {
            if (!_pipelineActive) return;

            // See VideoEncoder.IsStalled's doc comment - this is the only thing in the whole
            // pipeline that ever notices a hung capture and does something about it. 5s: long
            // enough that ffmpeg's own periodic stderr progress cadence never false-positives,
            // short enough to cut a real hang well before it's this noticeable again.
            if (_videoEncoder is { } video && video.IsStalled(TimeSpan.FromSeconds(5)))
            {
                RestartVideoEncoder("no encode progress for 5s");
            }

            var isGame = _launcher.FindActiveContentWindow();

            // "Is a game running" is decided by the game's *process*, not by which window is
            // currently the biggest visible one. Confirmed live (SolarNX.log, Windblown): clicking
            // into Explorer minimized the fullscreen game, its window dropped below the content
            // size floor, Big Picture's window won instead - and that was taken as "game closed":
            // Big Picture got closed and reopened on top of the still-running game (Steam's
            // Resume/Stop buttons then went grey, out of sync with the game), and ten seconds later
            // the same game window came back as "game launched", stealing real focus back. Three
            // false close/launch cycles in ninety seconds.
            if (isGame == true && _launcher.LastActiveContentProcessId is var pid and not 0 && _trackedGame?.Pid != pid)
            {
                _trackedGame = TrackedProcess.Capture(pid);
                Logger.Log("AppOrchestrator", $"tracking game process pid={pid}");
            }
            if (_trackedGame is { } tracked && !tracked.IsAlive())
            {
                Logger.Log("AppOrchestrator", $"game process pid={tracked.Pid} exited");
                _trackedGame = null;
            }
            var gameRunning = isGame == true || _trackedGame is not null;


            // After closing a game launched from Big Picture, gamepad control can stay completely
            // dead in Big Picture itself even though the focus hook keeps correctly targeting its
            // window every tick. FullReplug (a forced ViGEm disconnect/reconnect cycle) used to run
            // here as an attempted fix - removed after live testing via Steam's own
            // controller_ui.txt proved it had no effect: Steam Input re-warmed and correctly
            // switched the active binding back to Big Picture's own appid (769) with or without a
            // replug, then independently reloaded the just-closed game's own config seconds later
            // regardless. That reload is Steam's own behavior, not a device-presence/binding-handoff
            // problem a replug could ever address - see SendBackNavigation's doc comment for the
            // current best lead (the game's own Steam Input config having no navigation-compatible
            // action set) and CloseActiveGame in SteamLauncher.cs's comment history for other things
            // already ruled out.
            if (_gameWasRunning && !gameRunning)
            {
                RestartAudioEncoder("game closed");

                // Steam returns to Big Picture on its own after a game exits - by default that's
                // all that happens now. The Escape + full Big Picture close/reopen below is the old
                // workaround for a dead gamepad after a non-Steam-game shortcut closes, kept behind
                // Config.RestartBigPictureAfterGame (off) in case that problem resurfaces. Escape
                // (SendBackNavigation) backs Big Picture off the just-closed game's own page, where
                // Steam Input loads that game's controller config instead of Big Picture's
                // navigation config - confirmed live NOT to fully fix that on its own.
                if (_config.RestartBigPictureAfterGame)
                {
                    Logger.Log("AppOrchestrator", "game closed - backing off the game's own page and restarting Big Picture (RestartBigPictureAfterGame)");
                    SteamLauncher.SendBackNavigation();
                    RestartBigPictureAfterGameClosed();
                }
                else
                {
                    Logger.Log("AppOrchestrator", "game closed - leaving the return to Big Picture to Steam");
                }
            }

            // A game briefly grabbing/reconfiguring the shared audio endpoint right as it starts can
            // leave audio crackling for the rest of the session if the capture restart lands in the
            // middle of that disturbance - delaying the automatic restart lets it settle first.
            //
            // ForceForegroundWindow: real OS foreground doesn't necessarily move to a freshly
            // launched game window on its own (focus-stealing prevention), and Steam Input's
            // per-context controller binding keys off real focus. Never called per tick - that
            // would steal focus from the first user. Safe here specifically because it fires exactly once, at a confirmed
            // transition, targeting the exact just-detected game hwnd - once per game process now,
            // not every time a minimized game window comes back (see _trackedGame).
            if (!_gameWasRunning && gameRunning)
            {
                Logger.Log("AppOrchestrator", "game launched - forcing real foreground focus and scheduling audio capture restart after a settle delay");
                SteamLauncher.ForceForegroundWindow(_launcher.LastActiveContentWindow);
                ScheduleDelayedAudioRestart("game launched");
            }

            // isGame is null when FindActiveContentWindow found no Steam-family
            // content window at all - neither Big Picture nor a game. Since this watcher only ever
            // runs while _pipelineActive is true, which only becomes true after Big Picture's
            // window was already found once (see OnSessionStarted), a null result here always
            // means it disappeared *during* an active session - the first user closed it (or it
            // crashed) rather than us tearing it down ourselves (which only happens after a
            // disconnect, at which point this watcher has already been disposed).
            //
            // Not necessarily true, though: a game launched through a third-party launcher (Ubisoft
            // Connect, EA app, the game's own separate launcher window, etc.) shows a window that
            // isn't Steam-family at all (it isn't steam.exe/steamwebhelper.exe and typically isn't
            // installed under the Steam directory this check relies on - see IsSteamFamilyProcess),
            // so it can briefly cover/replace Big Picture's window while the launcher does its own
            // thing before the actual game starts. A single null tick here used to force-disconnect
            // the client immediately on exactly that transient case. Requiring several consecutive
            // null ticks before concluding Big Picture is *really* gone tolerates a launcher window
            // sitting there for a few seconds without kicking the client, while still catching a
            // genuine close/crash (which stays null) shortly after.
            if (isGame is null)
            {
                if (_restartingBigPicture)
                {
                    // We're the ones who made Big Picture's window disappear right now (see
                    // RestartBigPictureAfterGameClosed) - don't let the transient-launcher-window
                    // tolerance below mistake our own deliberate close/reopen for the first user
                    // having closed Big Picture themselves.
                    _consecutiveNullContentWindowTicks = 0;
                }
                else
                {
                    if (_consecutiveNullContentWindowTicks == 0)
                    {
                        // Capture this before _lastActiveWasGame gets overwritten to null below - by
                        // the time the tick threshold is reached a few seconds from now,
                        // _lastActiveWasGame would already read null regardless of what it was when
                        // this streak of null ticks actually started.
                        _contentWindowWasKnownBeforeNullStreak = _lastActiveWasGame is not null;
                    }
                    _consecutiveNullContentWindowTicks++;
                    if (_consecutiveNullContentWindowTicks == NullContentWindowTicksBeforeDisconnect && _contentWindowWasKnownBeforeNullStreak)
                    {
                        Logger.Log("AppOrchestrator", "Big Picture window gone for several seconds - forcing client disconnect");
                        _session.ForceDisconnect();
                    }
                }
            }
            else
            {
                _consecutiveNullContentWindowTicks = 0;
            }
            _lastActiveWasGame = isGame;
            _gameWasRunning = gameRunning;
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"content window focus-hook injection failed: {ex}");
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    // A launcher can exit a moment before the game it starts appears as its child, so a single
    // "nothing alive" tick isn't trusted.
    private const int LibraryDeadTicksBeforeExit = 3;

    /// <summary>
    /// Library sessions' 1s watcher: video stall watchdog (the Big Picture watcher's equivalent),
    /// one-shot real focus for the game's window once it exists, and session end once the game's
    /// process family is gone. Ending the session is how the Switch learns the game is over: the HID
    /// connection drops, and for a library target the client goes back to its menu by itself.
    /// </summary>
    private void OnLibraryWatcherTick()
    {
        bool entered;
        try { entered = _pipelineGate.Wait(0); }
        catch (ObjectDisposedException) { return; }
        if (!entered) return;
        try
        {
            if (!_pipelineActive || _libraryGame is not { } game) return;

            // A minimized captured window legitimately delivers no frames - not a hung encoder.
            if (_videoEncoder is { } video && video.IsStalled(TimeSpan.FromSeconds(5)) && !GameLauncher.IsMinimized(video.CaptureWindow))
                RestartVideoEncoder("no encode progress for 5s");

            if (!game.IsAlive())
            {
                if (++_libraryDeadTicks < LibraryDeadTicksBeforeExit) return;
                Logger.Log("AppOrchestrator", $"library game '{_libraryEntry?.Name}' exited - ending the session");
                _libraryGame = null;
                _session.ForceDisconnect();
                return;
            }
            _libraryDeadTicks = 0;

            // Follow the game's main window as it changes, not just the first one: confirmed live,
            // a launcher's splash (LunaAbyss.exe) got the one-shot focus, the real game window
            // (LunaAbyss-Win64-Shipping.exe) opened seconds later without it, and the gamepad went
            // nowhere. Each change of main window: real focus once (never per tick - that would steal
            // focus from the first user), and the capture is pointed at the new window.
            var hwnd = GameLauncher.FindMainWindow(game);

            // Same window, new size (a launcher-sized window growing into the game, a resolution
            // change): the streamed fit was computed for the old size - restart with a new one so the
            // picture stays centred and touches stay aligned. Minimized windows report a bogus size;
            // they're left alone.
            if (hwnd != IntPtr.Zero && hwnd == _libraryWindow && _libraryEntry?.CaptureGameWindow == true
                && _videoEncoder is { } enc && enc.CaptureWindow == hwnd && !GameLauncher.IsMinimized(hwnd)
                && WindowGeometry.TryGetClientSize(hwnd, out var w, out var h) && (w, h) != enc.CaptureSize)
            {
                RestartVideoEncoder($"game window resized to {w}x{h}", captureWindowOverride: hwnd);
            }

            if (hwnd != IntPtr.Zero && hwnd != _libraryWindow)
            {
                var first = _libraryWindow == IntPtr.Zero;
                _libraryWindow = hwnd;
                _libraryWindowSinceUtc = DateTime.UtcNow;
                Logger.Log("AppOrchestrator", $"library game main window is now hwnd={hwnd} - giving it focus");
                SteamLauncher.ForceForegroundWindow(hwnd);
                if (first) ScheduleDelayedAudioRestart("library game launched");
            }

            // The capture moves to the game's window only once that window has stayed the main one
            // for CaptureWindowSettle - until then the whole monitor is streamed. Seen live: Valor
            // Mortis (Unreal 5, D3D12) lost its GPU device 9s after the capture was pointed at its
            // brand-new window, while the game was still creating its swap chain and compiling
            // shaders; started without SolarNX it never crashed. Launchers' splash windows that are
            // replaced within seconds don't get a capture restart of their own either.
            if (hwnd != IntPtr.Zero && hwnd == _libraryWindow && _libraryEntry?.CaptureGameWindow == true
                && _videoEncoder is { } current && current.CaptureWindow != hwnd
                && DateTime.UtcNow - _libraryWindowSinceUtc >= CaptureWindowSettle && !GameLauncher.IsMinimized(hwnd))
            {
                _touch.TargetWindow = hwnd;
                RestartVideoEncoder($"capturing the game window (its main window for {CaptureWindowSettle.TotalSeconds:0}s)", captureWindowOverride: hwnd);
            }
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"library watcher tick failed: {ex}");
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    // A launcher-style process can exit a moment before its window disappears, so a single "gone"
    // tick isn't trusted (mirrors LibraryDeadTicksBeforeExit).
    private const int ShadDeadTicksBeforeExit = 3;

    /// <summary>
    /// shadPS4 sessions' 1s watcher - the missing equivalent of the Big Picture/library watchers.
    /// It covers the two things those targets already get but shadPS4 had none of:
    /// a video stall watchdog (a hung capture would otherwise stream a frozen picture for the rest
    /// of the session) and process-liveness (shadPS4 has no persistent background process, so the
    /// process disappearing means the player's app is gone - end the session instead of streaming
    /// the bare desktop).
    /// </summary>
    private void OnShadWatcherTick()
    {
        bool entered;
        try { entered = _pipelineGate.Wait(0); }
        catch (ObjectDisposedException) { return; }
        if (!entered) return;
        try
        {
            if (!_pipelineActive || _activeTarget != AppTarget.ShadPs4) return;

            if (_videoEncoder is { } video && video.IsStalled(TimeSpan.FromSeconds(5)))
                RestartVideoEncoder("no encode progress for 5s");

            if (!_shadLauncher.IsRunning(_config.ShadPs4ExePath))
            {
                if (++_shadDeadTicks < ShadDeadTicksBeforeExit) return;
                Logger.Log("AppOrchestrator", "shadPS4 process exited - ending the session");
                _session.ForceDisconnect();
                return;
            }
            _shadDeadTicks = 0;
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"shadPS4 watcher tick failed: {ex}");
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    // OnSessionStopped runs on the session controller's network thread. Its whole body used to run
    // synchronously under a blocking _pipelineGate.Wait() - which blocked that network thread for as
    // long as a concurrently running OnSessionStarted held the gate, and that one can legitimately
    // hold it for 30-90s (waiting for the Steam/shadPS4 window, whose waits time out at 30s). A stop
    // must not starve the HID read loop that raised it: with that thread parked here, not even the
    // NEXT connection's packets would be read once it reconnects, its 3s HidIdleTimeout would fire
    // while the gate was still held, and the whole reconnect cycle fell apart.
    //
    // So the teardown runs as fire-and-forget (the project's `_ = Task.Run` pattern, own try/catch -
    // a failure is logged, never escapes through the event handler). The gate is kept exactly as
    // before: stop and start still serialize against each other the same way. What DOES change is
    // that the network thread returns before the teardown completes; the stop->start ORDER is kept
    // deterministic by OnSessionStarted awaiting _lastStopTeardown before it queues on the gate -
    // without that, a fresh session's start could theoretically barge ahead of the previous
    // session's stop and then be torn down by it.
    //
    // Analysis of what must stay synchronous before returning: nothing. Everything in the body
    // either disposes hardware/child processes (must happen under the gate, and must NOT happen on
    // the network thread) or resets state / raises ConnectionChanged - which subscribers already
    // treat as arriving on a thread-pool thread (they marshal via Dispatcher.BeginInvoke), and
    // which must not race the gated region anyway. Returning early only means the network thread
    // gets to its 1s reconnect delay sooner; the reconnect's OnSessionStarted waits for the pending
    // teardown before touching the gate.
    private Task? _lastStopTeardown;
    private readonly object _stopTeardownLock = new();

    private void OnSessionStopped()
    {
        // Session summary before the teardown clears _activeTarget: how long the session ran, why it
        // ended, and which app we are about to close. Stopwatch-based duration (see OnSessionStarted).
        var sessionDuration = _sessionStopwatch.IsRunning ? _sessionStopwatch.Elapsed : TimeSpan.Zero;
        _sessionStopwatch.Stop();
        var stopReason = _session.LastStopWasDropout ? "link dropped" : "client disconnected";
        Logger.Log("AppOrchestrator",
            $"session stop: duration={sessionDuration.TotalSeconds:0.0}s, reason={stopReason}, closed={_activeTarget?.ToString() ?? "none"}");

        // Release any held touch contact before the rest of the teardown. This is a fast,
        // lock-and-enqueue operation (the actual stdin write happens on TouchInjector's writer
        // thread), so it is safe to do synchronously here on the network thread - and doing it
        // first means the "finger" can't stay stuck on Windows while the slower teardown runs.
        _touch.Release();

        // Stop the keyboard overlay's poll before the session teardown - it must not send a
        // KeyboardShow once the session is going away. Idempotent; safe if it was never started.
        StopKeyboardMonitor();
        lock (_keyboardLock) _keyboardOpen = false;

        var teardown = Task.Run(async () =>
        {
            try
            {
                // duringShutdown: the teardown must still run when Dispose set _shuttingDown just
                // before queueing it; it only bails if the gate itself was already disposed.
                if (!await TryEnterPipelineGateAsync(duringShutdown: true)) return;
                try
                {
                    _contentWindowWatcher?.Dispose();
                    _contentWindowWatcher = null;
                    _libraryWatcher?.Dispose();
                    _libraryWatcher = null;
                    _shadWatcher?.Dispose();
                    _shadWatcher = null;

                    _adaptiveBitrate.Stop();
                    if (_sessionOverInternet && _config.AdaptiveBitrate) _lastInternetKbps = _adaptiveBitrate.LastHealthyKbps;
                    _sessionOverInternet = false;
                    lock (_adaptiveRestartLock) _pendingAdaptiveRestart = null;
                    _videoEncoder?.Stop();
                    _audioEncoder?.Stop();
                    _gamepads.DisconnectAll();
                    TimerResolution.Release();
                    try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal; } catch { /* best-effort */ }

                    _videoEncoder = null;
                    _audioEncoder = null;
                    _pipelineActive = false;
                    _lastActiveWasGame = null;
                    _trackedGame = null;
                    _gameWasRunning = false;
                    _shadDeadTicks = 0;
                    ConnectionChanged?.Invoke();

                    // Nothing is hidden anymore - Big Picture/shadPS4 (or a game) sitting idle on the real
                    // screen once nobody is connected would be a visible nuisance to the first user. Steam
                    // itself stays running (see LaunchSteamAsync) so the next connect can jump straight
                    // back in - shadPS4 has no equivalent persistent background process, so its window is
                    // simply closed outright (see ShadPs4Launcher.Close).
                    if (_activeTarget == AppTarget.BigPicture)
                    {
                        _launcher.CloseActiveGame();
                        _launcher.ExitBigPicture();
                    }
                    else if (_activeTarget == AppTarget.Library)
                    {
                        // Same "the player left, close what they were playing" treatment as Big Picture games.
                        // Steam games are closed through Steam's own process family as well, in case the
                        // game relaunched itself outside the tracked tree.
                        if (_session.LastStopWasDropout && _libraryGame is { } kept && kept.IsAlive() && _libraryEntry is { } keptEntry)
                        {
                            KeepGame(kept, keptEntry);
                        }
                        else
                        {
                            if (_libraryEntry?.Type == GameEntryType.Steam) _launcher.CloseActiveGame();
                            _libraryGame?.CloseFamily(TimeSpan.FromSeconds(3));
                        }
                        _libraryGame = null;
                        _libraryEntry = null;
                        _libraryWindow = IntPtr.Zero;
                        _touch.TargetWindow = IntPtr.Zero;
                        _activeTarget = null;
                    }
                    else if (_activeTarget == AppTarget.ShadPs4)
                    {
                        _shadLauncher.Close(_config.ShadPs4ExePath);
                        // Unlike Big Picture (Steam itself keeps running, so _activeTarget staying
                        // BigPicture correctly means "just OpenBigPicture(), don't relaunch Steam" on the
                        // next connect), shadPS4 has no persistent background process - it's now fully
                        // closed. Leaving _activeTarget at ShadPs4 here made the next OnSessionStarted take
                        // the "already active" branch and just Focus() a window that no longer exists,
                        // which silently does nothing and left WaitForWindowAsync timing out 30s later
                        // without ever actually relaunching shadPS4 - confirmed live via SolarNX.log.
                        _activeTarget = null;
                    }
                }
                finally
                {
                    _pipelineGate.Release();
                }
            }
            catch (Exception ex)
            {
                // Same contract as the other fire-and-forget blocks (RequestAdaptiveRestart,
                // RestartBigPictureAfterGameClosed): the teardown never throws out of its task.
                Logger.Log("AppOrchestrator", $"session stop teardown failed: {ex}");
            }
        });
        lock (_stopTeardownLock) _lastStopTeardown = teardown;
    }

    // The Switch app was closed, not just cut off: no point waiting for it to come back.
    private async void OnSwitchAppClosed()
    {
        try
        {
            Task? stop;
            lock (_stopTeardownLock) stop = _lastStopTeardown;
            if (stop is not null) await stop; // it may be the one keeping the game right now
            if (!await TryEnterPipelineGateAsync()) return;
            try { CloseKeptGame("the Switch app was closed"); }
            finally { _pipelineGate.Release(); }
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"closing the kept game failed: {ex}");
        }
    }

    // Caller holds _pipelineGate.
    private void KeepGame(TrackedProcess game, GameEntry entry)
    {
        CloseKeptGame("replaced");
        _keptGame = game;
        _keptEntry = entry;
        Logger.Log("AppOrchestrator", $"the link dropped - keeping '{entry.Name}' running for {DropoutGameGrace.TotalSeconds:0}s in case the Switch comes back");
        _keptGameTimer = new System.Threading.Timer(_ =>
        {
            // Blocking Wait on a timer thread is fine here: the callback fires at most once,
            // minutes after the session died, and nothing realtime depends on it. What is NOT
            // fine is an exception escaping a System.Threading.Timer callback - that kills the
            // whole process, and during shutdown the gate (or its wait) can be disposed right
            // under this callback (DisposeAsync tears the orchestrator down without waiting for
            // this timer). So the whole body is guarded: ObjectDisposedException IS the shutdown
            // racing the timer - swallow it; anything else is logged and swallowed the same way
            // (a timer callback must never throw, and the next dropout creates a fresh one).
            try
            {
                _pipelineGate.Wait();
                try
                {
                    if (ReferenceEquals(_keptGame, game)) CloseKeptGame("the Switch did not come back");
                }
                finally
                {
                    _pipelineGate.Release();
                }
            }
            catch (ObjectDisposedException) { /* shutdown raced the timer - nothing left to keep */ }
            catch (Exception ex)
            {
                Logger.Log("AppOrchestrator", $"kept-game timer failed: {ex}");
            }
        }, null, DropoutGameGrace, Timeout.InfiniteTimeSpan);
    }

    // Caller holds _pipelineGate. The kept game if it's the one picked and still running; any other
    // kept game is closed.
    private TrackedProcess? TakeKeptGame(GameEntry entry)
    {
        if (_keptGame is not { } game) return null;
        if (_keptEntry?.Id != entry.Id || !game.IsAlive())
        {
            CloseKeptGame("a different game was picked");
            return null;
        }
        _keptGameTimer?.Dispose();
        _keptGameTimer = null;
        _keptGame = null;
        _keptEntry = null;
        return game;
    }

    // Caller holds _pipelineGate (or the app is shutting down).
    private void CloseKeptGame(string reason)
    {
        _keptGameTimer?.Dispose();
        _keptGameTimer = null;
        if (_keptGame is not { } game) return;
        Logger.Log("AppOrchestrator", $"closing '{_keptEntry?.Name}' kept after the dropped session ({reason})");
        if (_keptEntry?.Type == GameEntryType.Steam) _launcher.CloseActiveGame();
        _keptGame = null;
        _keptEntry = null;
        game.CloseFamily(TimeSpan.FromSeconds(3));
    }

    private void LogVideoLinkIfDue(HidPacket packet)
    {
        var now = DateTime.UtcNow;
        if (now - _lastVideoLinkLogUtc < VideoLinkLogInterval) return;
        var firstPacket = _lastVideoLinkLogUtc == DateTime.MinValue;
        _lastVideoLinkLogUtc = now;
        // The counters start over when the Switch app restarts - that read as "4294967153 frames lost".
        var recovered = packet.VideoRecoveredPacketCount >= _loggedRecoveredPackets ? packet.VideoRecoveredPacketCount - _loggedRecoveredPackets : 0;
        var lost = packet.VideoLostFrameCount >= _loggedLostFrames ? packet.VideoLostFrameCount - _loggedLostFrames : 0;
        _loggedRecoveredPackets = packet.VideoRecoveredPacketCount;
        _loggedLostFrames = packet.VideoLostFrameCount;
        var concealed = packet.AudioConcealedFrameCount >= _loggedConcealedFrames ? packet.AudioConcealedFrameCount - _loggedConcealedFrames : 0;
        _loggedConcealedFrames = packet.AudioConcealedFrameCount;
        if (firstPacket) return;
        if (recovered != 0 || lost != 0)
            Logger.Log("VideoLink", $"Switch, last {VideoLinkLogInterval.TotalSeconds:0}s: {recovered} datagrams rebuilt from parity, {lost} frames lost");
        if (concealed > 0)
            Logger.Log("AudioLink", $"Switch, last {VideoLinkLogInterval.TotalSeconds:0}s: {concealed} audio frames concealed (lost)");
    }

    private void OnPacketReceived(HidPacket packet)
    {
        try
        {
            _gamepads.Apply(packet);
        }
        catch (Exception ex)
        {
            // Per-packet hot path: throttle to one line per 5s (a broken ViGEmBus used to log
            // hundreds of identical lines a second). The suppressed count is folded into the line.
            var now = DateTime.UtcNow;
            if (now - _lastGamepadErrorLogUtc >= GamepadErrorLogInterval)
            {
                var suppressed = _suppressedGamepadErrors;
                _suppressedGamepadErrors = 0;
                _lastGamepadErrorLogUtc = now;
                Logger.Log("AppOrchestrator", $"gamepad apply failed ({suppressed} more suppressed in the last {GamepadErrorLogInterval.TotalSeconds:0}s): {ex}");
            }
            else
            {
                _suppressedGamepadErrors++;
            }
        }

        try
        {
            _touch.Update(packet.TouchX1, packet.TouchY1);
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"touch inject failed: {ex}");
        }

        LogVideoLinkIfDue(packet);
        FollowSwitchDisplay(packet);

        try
        {
            _adaptiveBitrate.OnPacketReceived(packet);
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"adaptive bitrate telemetry update failed: {ex}");
        }

        try
        {
            // Adaptive FEC lives on the sender (Wi-Fi only); it needs the same client counters but
            // runs independently of Config.AdaptiveBitrate.
            _videoEncoder?.OnClientTelemetry(packet.VideoRecoveredPacketCount, packet.VideoLostFrameCount);
        }
        catch (Exception ex)
        {
            Logger.Log("AppOrchestrator", $"adaptive FEC telemetry update failed: {ex}");
        }
    }

    public void Dispose()
    {
        // Idempotent: both the tray's Exit and app.Exit call this.
        if (_disposed) return;
        _disposed = true;
        // Set before any teardown work: the fire-and-forget restart blocks check it (via
        // TryEnterPipelineGateAsync) so one queued a moment ago can't restart an encoder while we
        // are tearing everything down.
        _shuttingDown = true;
        IsArmed = false;
        _discovery.Dispose();

        // Stop the keyboard overlay's poll before the session goes away (OnSessionStopped below
        // calls this again - it is idempotent).
        StopKeyboardMonitor();
        lock (_keyboardLock) _keyboardOpen = false;

        // Stop the timers first so no new ticks pile up on the gate while we wait. A callback that
        // is already running is handled by its own ObjectDisposedException guard.
        try { _contentWindowWatcher?.Dispose(); } catch { /* best-effort */ }
        _contentWindowWatcher = null;
        try { _libraryWatcher?.Dispose(); } catch { /* best-effort */ }
        _libraryWatcher = null;
        try { _shadWatcher?.Dispose(); } catch { /* best-effort */ }
        _shadWatcher = null;
        try { _keptGameTimer?.Dispose(); } catch { /* best-effort */ }
        _keptGameTimer = null;
        try { _switchUpdateTimer?.Stop(); } catch { /* best-effort */ }

        try { _session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch (Exception ex) { Logger.Log("AppOrchestrator", $"session dispose failed: {ex.Message}"); }
        OnSessionStopped();

        // The stop teardown now runs as a background task (see OnSessionStopped) - Dispose has to
        // wait it out, or the services disposed below (_gamepads, _libraryPusher, ...) could be used
        // by the teardown after we've released them. Engineering diary: this wait is BOUNDED now.
        // The old GetResult() could hang the exit forever if the teardown was stuck (a child process
        // not dying, a socket refusing to close). 4s for the teardown + 1s for the final gate is the
        // ~5s shutdown budget; if a bound is hit the rest is skipped and logged rather than freezing
        // the tray exit.
        Task? teardown;
        lock (_stopTeardownLock) teardown = _lastStopTeardown;
        try
        {
            if (teardown is not null && !teardown.Wait(TimeSpan.FromSeconds(4)))
                Logger.Log("AppOrchestrator", "Dispose: session teardown still running after 4s - continuing with shutdown");
        }
        catch (Exception ex) { Logger.Log("AppOrchestrator", $"Dispose: waiting for the session teardown failed: {ex.Message}"); }

        var entered = false;
        try { entered = _pipelineGate.Wait(TimeSpan.FromSeconds(1)); }
        catch (ObjectDisposedException) { /* gate gone - nothing left to close under it */ }
        if (entered)
        {
            try { CloseKeptGame("SolarNX is closing"); }
            finally { _pipelineGate.Release(); }
        }
        else
        {
            Logger.Log("AppOrchestrator", "Dispose: pipeline gate still busy after 1s - skipping the final kept-game close");
        }

        _gamepads.Dispose();
        // OnSessionStopped above already released touch, but do it again explicitly right before
        // Dispose so a contact can never survive into teardown (Release is idempotent).
        _touch.Release();
        _touch.Dispose();
        _adaptiveBitrate.Dispose();
        _libraryPusher.Dispose();
        Updates.Dispose();
        _switchUpdater.Dispose();
        _switchConsole.Dispose();
        // Deliberately NOT _pipelineGate.Dispose(): a timer/Task.Run callback that was already in
        // flight when Dispose ran may still be waiting on (or holding) it, and disposing the gate
        // would turn its Release() into an ObjectDisposedException. A SemaphoreSlim without a
        // WaitHandle is just managed state, so letting the GC reclaim it is safe - and all callers
        // are still guarded against ODE anyway.
    }
}
