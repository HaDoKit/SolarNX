using SolarNX.Capture;
using SolarNX.Input;

namespace SolarNX.Session;

/// <summary>
/// Watches the link-quality telemetry the client stamps onto every HidPacket (see
/// Input/HidProtocol.cs's VideoReconnectCount/VideoLostFrameCount/VideoRecoveredPacketCount/
/// AudioReconnectCount/AudioConcealedFrameCount) and, when Config.AdaptiveBitrate is on, lowers or
/// raises the running ffmpeg video encoder's bitrate between <see cref="MinBitrateKbps"/> and
/// Config.BitrateKbps (the ceiling) by restarting it - VideoEncoder wraps ffmpeg.exe as a subprocess
/// with no live-reconfigure hook of its own, so a restart (a brief, usually sub-second glitch the
/// client's existing UDP reconnect/fifo logic already tolerates) is the only way to change its
/// bitrate mid-session.
///
/// v2 (this version): the old controller compared each 5s window's raw counters against fixed
/// thresholds (lost frames >= 3, PLC > 10, any reconnect) and moved by a fixed step (x0.75 / x1.10).
/// That reacted to a single stray burst (one PLC spike, one reconnect) and could not express "how
/// far" past the target a window was. It now keeps an EWMA of four signals and uses a
/// utility-gradient step (the idea behind Vivace/PCC: utility = throughput - lambda*loss - mu*stalls)
/// - no RL, just a proportional step:
///   (a) fraction of frames lost in the window   = deltaLostFrames / expected frames,
///   (b) fraction of datagrams rebuilt by FEC      = deltaRecovered / expected shards,
///   (c) audio PLC events in the window,
///   (d) video reconnects in the window.
///
/// Why alpha = 0.3 per window: a window is 5s, so the EWMA's time constant is 1/alpha ~= 3.3
/// windows (~16s) - long enough that one bad window (a cutscene, an access-point hiccup) does not
/// move the bitrate, short enough that a sustained change is fully reflected within ~2 windows
/// (~10s) and the controller reacts in the same order of time as the old fixed threshold did. A
/// smaller alpha (0.1) made a real 10s loss stretch take ~40s to cross the target; 0.5 made a single
/// window dominate the decision, which is what v1 already did.
///
/// The denominator for (b): VideoSender does not hand its datagram count to this class, so expected
/// shards are estimated from the running bitrate (CBR): bitrate * window / 8 / ShardSize. That is
/// the same "denominator unavailable -> estimate" fallback the task allows; it only feeds a
/// weighted loss pressure, not the hard floor/ceiling logic, so the estimate's error cannot pin the
/// bitrate on its own.
///
/// Bitrate changes are decided on a fixed evaluation window (<see cref="EvaluationInterval"/>), not
/// per-packet (HidPacket arrives at ~120Hz - reacting per-packet would be noisy and would restart
/// ffmpeg far too often). <see cref="OnPacketReceived"/> just remembers the latest packet; an
/// internal timer ticks independently and diffs it against the previous window's snapshot.
///
/// Only the network is this class's business. Seen live (Valor Mortis loading, Internet mode): the
/// game starved the PC, the encoder fell to ~14 fps, the Switch counted the missing frames as lost,
/// and the bitrate went down - one more encoder restart on top of the preset's and the window
/// capture's, while the game was starting. So no decision is made:
/// - for a window in which this PC's encoder fell short of its frame rate (<see cref="OnEncoderFps"/>)
///   - frames that were never encoded are not a link problem;
/// - for the window in which the encoder was restarted (<see cref="EncoderRestarted"/>) - the Switch
///   loses a frame or two over every restart, whoever asked for it.
/// A one-minute warm-up after each session start was tried as well and dropped: seen live over
/// Wi-Fi, real losses in a video cutscene (37 frames in 10s at 8 Mbps) went unanswered for 35s.
/// </summary>
public sealed class AdaptiveBitrateController : IDisposable
{
    private readonly Config _config;
    private readonly Action<int> _applyBitrate;

    private static readonly TimeSpan EvaluationInterval = TimeSpan.FromSeconds(5);

    // Minimum time between two bitrate changes, in either direction - a change is itself a brief
    // disruption (an ffmpeg restart), so this must not fire every single evaluation tick under
    // sustained bad conditions or the encoder would spend more time restarting than encoding.
    private static readonly TimeSpan MinChangeInterval = TimeSpan.FromSeconds(10);

    // Encoder output below this share of the target frame rate means the PC itself is too busy.
    private const double EncoderStarvedRatio = 0.8;

    // EWMA smoothing factor - see the class doc comment for the 0.3 / ~16s justification.
    private const double EwmaAlpha = 0.3;

    // Target fraction of video frames the link may lose. 0.5% at 60fps over a 5s window is ~1.5
    // frames - the old v1 threshold (>= 3 raw frames) was already ~1%, so the target is deliberately
    // a little stricter, and the EWMA keeps a single window from acting on it alone.
    private const double TargetLossRatio = 0.005;

    // Utility gradient: factor = 1 - clamp(k * (loss - target), MinDownStep, MaxDownStep). k = 20
    // maps a 0.5% overshoot (1.0% loss) to a 10% step, a 1.25% overshoot to the 25% cap. Asymmetric
    // on purpose: down fast when the link is clearly bad.
    private const double LossStepGain = 20.0;
    private const double MinDownStep = 0.05;
    private const double MaxDownStep = 0.25;

    // A pure stall signal (audio PLC or a video reconnect) with loss still under target: step down
    // moderately, since these can be a one-off jitter burst - the EWMA already filtered the single
    // spikes, so what reaches here is sustained. 15% rather than 10%: fewer, larger steps mean
    // fewer ffmpeg restarts, and each restart is a ~1s freeze.
    private const double DefaultStallDownStep = 0.15;

    // Audio loss alone (video clean, no reconnects) is not fixed by starving video - seen live
    // 2026-12: plc ratcheted 9000->1500 kbps with 0% video loss. A PLC-only decision never goes
    // below this share of the configured bitrate.
    private const double PlcOnlyFloorFraction = 0.5;

    // Up is still gentler than down (Vivace/PCC-style asymmetry): 15% per raise. Every change is an
    // encoder restart, and 5% steps took ~40 restarts to climb from 1500 back to 10000.
    private const double RaiseFactor = 1.15;

    // Minimum time since the last change before raising - longer than MinChangeInterval, because a
    // raise is the step that can re-trigger the congestion that caused the last drop.
    private static readonly TimeSpan MinRaiseInterval = TimeSpan.FromSeconds(20);

    // "Clean enough to raise": loss must be well under target (20% of it, i.e. 0.1% of frames), not
    // merely under it. Together with GoodWindowsBeforeRaise this is the anti-flap hysteresis.
    private const double CleanLossFractionOfTarget = 0.2;

    // Consecutive clean windows required before cautiously raising bitrate back up - much more
    // conservative than lowering (which reacts to the very next bad window) since raising risks
    // re-triggering the exact congestion that caused the previous drop.
    private const int GoodWindowsBeforeRaise = 4;

    // EWMA thresholds for the two stall signals. A concealed Opus frame is 20ms of PLC audio; ~2 per
    // 5s window sustained is real loss, not ordinary jitter. A video reconnect is expensive enough
    // that any sustained rate is worth a step down.
    private const double EwmaPlcBadThreshold = 2.0;
    private const double EwmaReconnectBadThreshold = 0.5;

    // FEC-recovered datagrams are pre-FEC loss the parity already hid; weight them into the same
    // loss pressure as lost frames. A 2% shard-recovery rate then counts as 0.5% loss (the target).
    private const double RecoveredLossWeight = 0.25;

    // After a raise, if the link turns bad within this many windows, roll back to the bitrate that
    // was good before the raise (lastGood) instead of applying another proportional step down.
    private const int RollbackWindowCount = 2;

    // Never sent to ffmpeg below this regardless of how bad the link looks - a picture is still
    // meant to be visible. Not user-configurable (unlike Config.BitrateKbps, the ceiling this scales
    // down from) - there's no evidence yet a fixed floor needs to vary per setup.
    private const int MinBitrateKbps = 1500;

    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();

    private uint _lastVideoReconnectCount;
    private uint _lastVideoLostFrameCount;
    private uint _lastVideoRecoveredPacketCount;
    private uint _lastAudioReconnectCount;
    private uint _lastAudioConcealedFrameCount;
    private bool _baselineCaptured;
    private bool _wasEnabledLastTick;

    private HidPacket? _latestPacket;

    private int _currentBitrateKbps;
    private DateTime _lastChangeUtc = DateTime.MinValue;
    private int _goodWindowStreak;
    private bool _skipWindow;   // the encoder restarted or starved during the current window

    // EWMA state (v2). Initialised from the first usable window, so a fresh session does not have
    // to climb up from zero for half a minute.
    private bool _ewmaInitialized;
    private double _ewmaLossRatio;
    private double _ewmaRecoveredRatio;
    private double _ewmaPlc;
    private double _ewmaReconnects;

    // Anti-chatter after a raise: remember the bitrate before it, and how many windows have gone by
    // since. A bad window inside the rollback window goes back to lastGood.
    private int _lastGoodKbps;
    // The bitrate of the latest window whose video was fine, pulled down by any later
    // step down; 0 until there was one. Remembered across sessions, see LastHealthyKbps.
    private int _healthyKbps;
    private bool _rollbackArmed;
    private int _windowsSinceRaise;

    // The target frame rate, taken from OnEncoderFps - the denominator for the lost-frame fraction.
    private int _targetFps;

    /// <summary>The bitrate the encoder should run at now - a restart for another reason keeps it.</summary>
    public int CurrentKbps
    {
        get { lock (_gate) return _currentBitrateKbps; }
    }

    /// <summary>What this session showed the link can carry (its current bitrate if no window was ever
    /// fine) - the starting point for the next session on the same path.</summary>
    public int LastHealthyKbps
    {
        get { lock (_gate) return _healthyKbps > 0 ? _healthyKbps : _currentBitrateKbps; }
    }

    private int PlcOnlyFloorKbps => Math.Max(MinBitrateKbps, (int)(_config.BitrateKbps * PlcOnlyFloorFraction));

    /// <summary>The ceiling or one of the floors: the controller stops there, so a last step onto it
    /// has to reach the encoder however small - nothing would follow to make up the difference.</summary>
    public bool IsLimit(int kbps) => kbps >= _config.BitrateKbps || kbps == PlcOnlyFloorKbps || kbps == MinBitrateKbps;

    public AdaptiveBitrateController(Config config, Action<int> applyBitrate)
    {
        _config = config;
        _applyBitrate = applyBitrate;
        _timer = new System.Threading.Timer(_ => Evaluate(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Call once whenever the capture pipeline (re)starts (AppOrchestrator.OnSessionStarted)
    /// - clears the running baseline (the client's own telemetry counters keep climbing while no
    /// one is connected, e.g. video.c's reconnect-wait loop, so diffing against a pre-connect value
    /// would look like a burst of link failures on the very first evaluation window) and starts the
    /// evaluation timer.</summary>
    public void Start(int startingBitrateKbps)
    {
        lock (_gate)
        {
            _baselineCaptured = false;
            _wasEnabledLastTick = false;
            _currentBitrateKbps = startingBitrateKbps;
            _goodWindowStreak = 0;
            _lastChangeUtc = DateTime.MinValue;
            _latestPacket = null;
            _skipWindow = false;
            _ewmaInitialized = false;
            _ewmaLossRatio = _ewmaRecoveredRatio = _ewmaPlc = _ewmaReconnects = 0;
            _lastGoodKbps = startingBitrateKbps;
            _healthyKbps = 0;
            _rollbackArmed = false;
            _windowsSinceRaise = 0;
            _targetFps = Math.Max(1, _config.Fps);
        }
        _timer.Change(EvaluationInterval, EvaluationInterval);
    }

    /// <summary>Called when settings change mid-session; keeps EWMA/baseline/lastGood/lastChange,
    /// unlike Start. <paramref name="currentKbps"/>, when given, is the bitrate the encoder is
    /// actually running at and replaces the controller's own before clamping to the ceiling.
    /// Returns the resulting bitrate.</summary>
    public int Reconfigure(int ceilingKbps, int? currentKbps = null)
    {
        lock (_gate)
        {
            if (currentKbps is { } running) _currentBitrateKbps = running;
            _currentBitrateKbps = Math.Clamp(_currentBitrateKbps > 0 ? _currentBitrateKbps : ceilingKbps,
                MinBitrateKbps, Math.Max(MinBitrateKbps, ceilingKbps));
            if (_lastGoodKbps > _currentBitrateKbps) _lastGoodKbps = _currentBitrateKbps;
            if (_healthyKbps > _currentBitrateKbps) _healthyKbps = _currentBitrateKbps;
            _skipWindow = true;
            _goodWindowStreak = 0;
            _rollbackArmed = false;
            return _currentBitrateKbps;
        }
    }

    /// <summary>Call once whenever the capture pipeline stops (AppOrchestrator.OnSessionStopped) -
    /// stops the evaluation timer until the next Start().</summary>
    public void Stop()
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Cheap - just remembers the latest packet for the next timer tick to diff against.
    /// Called from SessionController's PacketReceived event (~43Hz). No-ops while adaptive mode is
    /// off so a disabled controller costs nothing beyond the field write check.</summary>
    public void OnPacketReceived(HidPacket packet)
    {
        if (!_config.AdaptiveBitrate) return;
        lock (_gate) { _latestPacket = packet; }
    }

    /// <summary>The video encoder was restarted (for any reason): the current window's losses are
    /// the restart's, not the link's.</summary>
    public void EncoderRestarted()
    {
        lock (_gate) { _skipWindow = true; }
    }

    /// <summary>One of VideoSender's stats windows: frames per second the encoder delivered.</summary>
    public void OnEncoderFps(double fps, int targetFps)
    {
        lock (_gate)
        {
            if (targetFps > 0) _targetFps = targetFps;
            if (fps >= targetFps * EncoderStarvedRatio) return;
            _skipWindow = true;
        }
    }

    private void Evaluate()
    {
        if (!_config.AdaptiveBitrate)
        {
            lock (_gate) { _wasEnabledLastTick = false; }
            return;
        }

        HidPacket? packet;
        lock (_gate) { packet = _latestPacket; }
        if (packet is null) return; // no client connected / no packet seen yet this window

        lock (_gate)
        {
            // Also re-baselines on every off->on transition (the checkbox can be toggled
            // mid-session) - otherwise the first window after re-enabling would diff against
            // counters from whenever it was last on, misreading stale history as a fresh burst of
            // link failures.
            var skip = _skipWindow;
            _skipWindow = false;
            if (!_baselineCaptured || !_wasEnabledLastTick || skip)
            {
                if (skip) _goodWindowStreak = 0;
                _lastVideoReconnectCount = packet.VideoReconnectCount;
                _lastVideoLostFrameCount = packet.VideoLostFrameCount;
                _lastVideoRecoveredPacketCount = packet.VideoRecoveredPacketCount;
                _lastAudioReconnectCount = packet.AudioReconnectCount;
                _lastAudioConcealedFrameCount = packet.AudioConcealedFrameCount;
                _baselineCaptured = true;
                _wasEnabledLastTick = true;
                return; // this window only establishes the baseline, no decision yet
            }
            _wasEnabledLastTick = true;

            var deltaVideoReconnects = Unwrap(packet.VideoReconnectCount, _lastVideoReconnectCount);
            var deltaLostFrames = Unwrap(packet.VideoLostFrameCount, _lastVideoLostFrameCount);
            var deltaRecovered = Unwrap(packet.VideoRecoveredPacketCount, _lastVideoRecoveredPacketCount);
            var deltaAudioReconnects = Unwrap(packet.AudioReconnectCount, _lastAudioReconnectCount);
            var deltaConcealed = Unwrap(packet.AudioConcealedFrameCount, _lastAudioConcealedFrameCount);

            _lastVideoReconnectCount = packet.VideoReconnectCount;
            _lastVideoLostFrameCount = packet.VideoLostFrameCount;
            _lastVideoRecoveredPacketCount = packet.VideoRecoveredPacketCount;
            _lastAudioReconnectCount = packet.AudioReconnectCount;
            _lastAudioConcealedFrameCount = packet.AudioConcealedFrameCount;

            var windowSeconds = EvaluationInterval.TotalSeconds;
            var targetFps = _targetFps > 0 ? _targetFps : Math.Max(1, _config.Fps);
            var expectedFrames = Math.Max(1.0, targetFps * windowSeconds);
            // CBR estimate of the data shards the window should have carried - see the class doc
            // comment for why VideoSender's exact datagram count is not plumbed through here.
            var expectedShards = Math.Max(1.0,
                _currentBitrateKbps * 1000.0 / 8.0 * windowSeconds / VideoSender.ShardSize);

            var lossSample = Math.Clamp(deltaLostFrames / expectedFrames, 0.0, 1.0);
            var recoveredSample = Math.Clamp(deltaRecovered / expectedShards, 0.0, 1.0);
            var plcSample = (double)deltaConcealed;
            var reconnectSample = (double)deltaVideoReconnects;

            if (!_ewmaInitialized)
            {
                _ewmaLossRatio = lossSample;
                _ewmaRecoveredRatio = recoveredSample;
                _ewmaPlc = plcSample;
                _ewmaReconnects = reconnectSample;
                _ewmaInitialized = true;
            }
            else
            {
                _ewmaLossRatio = EwmaAlpha * lossSample + (1 - EwmaAlpha) * _ewmaLossRatio;
                _ewmaRecoveredRatio = EwmaAlpha * recoveredSample + (1 - EwmaAlpha) * _ewmaRecoveredRatio;
                _ewmaPlc = EwmaAlpha * plcSample + (1 - EwmaAlpha) * _ewmaPlc;
                _ewmaReconnects = EwmaAlpha * reconnectSample + (1 - EwmaAlpha) * _ewmaReconnects;
            }

            // Utility = throughput - lambda*loss - mu*stalls, with the two stall signals (audio PLC
            // and video reconnects) as the "mu" term and the loss pressure as "lambda". Recovered
            // shards are pre-FEC loss the parity hid, so they are folded into the same pressure.
            var lossPressure = Math.Max(_ewmaLossRatio, _ewmaRecoveredRatio * RecoveredLossWeight);
            var reconnectStall = _ewmaReconnects >= EwmaReconnectBadThreshold;
            var plcStall = _ewmaPlc >= EwmaPlcBadThreshold;
            var stall = plcStall || reconnectStall;
            var bad = lossPressure > TargetLossRatio || stall;
            var videoClean = lossPressure < TargetLossRatio * CleanLossFractionOfTarget && !reconnectStall;
            var clean = videoClean && _ewmaPlc < EwmaPlcBadThreshold;

            var sinceLastChange = DateTime.UtcNow - _lastChangeUtc;

            if (lossPressure <= TargetLossRatio && !reconnectStall) _healthyKbps = _currentBitrateKbps;

            if (bad)
            {
                var excess = lossPressure - TargetLossRatio;
                var plcOnly = excess <= 0 && !reconnectStall;
                // Bad only because of audio, with the video link clean: not evidence against the
                // video bitrate, so it neither breaks the clean streak nor rolls back a raise.
                var plcOnlyVideoClean = plcOnly && videoClean;
                if (!plcOnlyVideoClean) _goodWindowStreak = 0;
                else if (_rollbackArmed) AgeRollbackLocked(); // the video survived another window

                // Anti-chatter: a raise that turns bad within RollbackWindowCount windows goes back
                // to the last known-good value instead of taking another proportional step down.
                // Wait for MinChangeInterval without consuming a rollback window, so a raise 5s
                // before the loss is still rolled back at the 10s mark.
                if (_rollbackArmed && !plcOnlyVideoClean)
                {
                    if (sinceLastChange < MinChangeInterval) return;
                    if (_windowsSinceRaise < RollbackWindowCount)
                    {
                        _rollbackArmed = false;
                        if (_lastGoodKbps != _currentBitrateKbps && _lastGoodKbps >= MinBitrateKbps)
                        {
                            Logger.Log("AdaptiveBitrateController",
                                $"adaptive bitrate: {_currentBitrateKbps} -> {_lastGoodKbps} kbps (reason: rollback after raise, ewma loss {_ewmaLossRatio * 100:0.##}%, plc {_ewmaPlc:0.##}, clean {_goodWindowStreak})");
                            if (_healthyKbps > _lastGoodKbps) _healthyKbps = _lastGoodKbps;
                            ApplyLocked(_lastGoodKbps);
                        }
                        return;
                    }
                    _rollbackArmed = false;
                }

                var floor = plcOnly ? PlcOnlyFloorKbps : MinBitrateKbps;

                // A real video-loss drop can leave the bitrate under the PLC-only floor; with PLC
                // still bad no window is ever "clean", so climb back to the floor from here.
                if (plcOnlyVideoClean && _currentBitrateKbps < floor)
                {
                    _goodWindowStreak++;
                    TryRaiseLocked(Math.Min(floor, _config.BitrateKbps), sinceLastChange, "plc-only, video clean - raising toward floor, ");
                    return;
                }

                if (sinceLastChange < MinChangeInterval) return;
                if (plcOnly && _currentBitrateKbps <= floor) return;

                var downStep = excess > 0
                    ? Math.Clamp(LossStepGain * excess, MinDownStep, MaxDownStep)
                    : DefaultStallDownStep;
                var lowered = Math.Max(floor, (int)Math.Round(_currentBitrateKbps * (1 - downStep)));
                if (lowered == _currentBitrateKbps) return; // already at the floor

                Logger.Log("AdaptiveBitrateController",
                    $"adaptive bitrate: {_currentBitrateKbps} -> {lowered} kbps (reason: {(plcOnly ? "plc-only, " : "")}ewma loss {_ewmaLossRatio * 100:0.##}%, plc {_ewmaPlc:0.##}, clean {_goodWindowStreak}, recovered {_ewmaRecoveredRatio * 100:0.##}%, reconnects {_ewmaReconnects:0.##})");
                _rollbackArmed = false; // or a later "rollback" could go back up to lastGood
                if (_healthyKbps > lowered) _healthyKbps = lowered;
                ApplyLocked(lowered);
            }
            else
            {
                if (_rollbackArmed) AgeRollbackLocked();

                // Only a genuinely clean window counts towards the raise streak - "not bad" is not
                // enough when the whole point of the streak is to wait out the congestion.
                if (!clean) return;
                _goodWindowStreak++;
                TryRaiseLocked(_config.BitrateKbps, sinceLastChange, "");
            }
        }
    }

    // Caller holds _gate. One more window without a rollback; the raise is accepted after
    // RollbackWindowCount of them.
    private void AgeRollbackLocked()
    {
        _windowsSinceRaise++;
        if (_windowsSinceRaise >= RollbackWindowCount) _rollbackArmed = false;
    }

    // Caller holds _gate and has already counted the current window into _goodWindowStreak.
    private void TryRaiseLocked(int ceilingKbps, TimeSpan sinceLastChange, string reasonPrefix)
    {
        if (_currentBitrateKbps >= ceilingKbps) return; // already at the ceiling
        if (_goodWindowStreak < GoodWindowsBeforeRaise) return;
        if (sinceLastChange < MinRaiseInterval) return;

        var raised = Math.Min(ceilingKbps, (int)Math.Round(_currentBitrateKbps * RaiseFactor));
        if (raised == _currentBitrateKbps) return;
        Logger.Log("AdaptiveBitrateController",
            $"adaptive bitrate: {_currentBitrateKbps} -> {raised} kbps (reason: {reasonPrefix}ewma loss {_ewmaLossRatio * 100:0.##}%, plc {_ewmaPlc:0.##}, clean {_goodWindowStreak})");
        _lastGoodKbps = _currentBitrateKbps;
        ApplyLocked(raised);
        _rollbackArmed = true;
        _windowsSinceRaise = 0;
    }

    private void ApplyLocked(int newBitrateKbps)
    {
        _currentBitrateKbps = newBitrateKbps;
        _lastChangeUtc = DateTime.UtcNow;
        _goodWindowStreak = 0;
        _applyBitrate(newBitrateKbps);
    }

    // Counters are free-running uint32 on the client (see network.h's telemetry field doc comment)
    // - a session long enough to actually wrap one isn't realistic (billions of reconnects), but
    // subtracting unsigned values the naive way would still misbehave if "current" ever ended up
    // smaller than "last" (e.g. the client process itself restarting mid-session) - clamp to zero
    // instead of wrapping to a huge positive delta that would look like a catastrophic link failure.
    private static uint Unwrap(uint current, uint last) => current >= last ? current - last : 0;

    public void Dispose() => _timer.Dispose();
}
