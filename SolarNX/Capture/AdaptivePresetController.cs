namespace SolarNX.Capture;

/// <summary>
/// Adaptive NVENC preset (Config.NvencAdaptive): starts at the best quality, p7 / hq, and steps down
/// a ladder when the encoder can't keep up - the frames per second VideoSender actually gets from
/// ffmpeg fall short of the target. The fps filter in front of the encoder pads a static picture up to
/// the full rate, so a shortfall means the encoder itself is too slow, not a quiet screen.
///
/// The network is not this class's business: a bad link is handled by the adaptive bitrate
/// (Session/AdaptiveBitrateController), and a better preset only helps there - it gets more picture
/// out of the same bitrate.
///
/// Each step restarts the encoder (the picture freezes for about a second), so it moves slowly. The
/// level survives sessions within one run of the app.
///
/// 0.2.5 stepped up mid-session after a while of smooth running, and stepped down after two short
/// windows. Seen live with Valor Mortis (an Unreal 5 game that compiles shaders for its first
/// minute): the game's loading starved the encoder, the preset went down, an "upgrade" timer that had
/// counted 44 minutes of idle time fired at the same moment, and together with the adaptive bitrate
/// and the switch to window capture the encoder was restarted four times within five seconds - right
/// when the game was creating its own GPU device. The game then lost its D3D12 device (a GPU reset).
/// Now:
/// - nothing is decided during <see cref="WarmUp"/> after a session starts (games load then);
/// - a step down needs <see cref="BadWindowsToStepDown"/> windows in a row (~15s of shortfall);
/// - a step up never restarts a running encoder: it is taken at the next session start, after
///   enough smooth streaming (not wall-clock time) - and a step down soon after an upgrade makes the
///   next upgrade wait twice as long (up to 20 minutes of streaming).
/// </summary>
public sealed class AdaptivePresetController
{
    public static readonly (string Preset, string Tune)[] Ladder =
        [("p7", "hq"), ("p6", "hq"), ("p5", "hq"), ("p4", "hq"), ("p4", "ll"), ("p3", "ll"), ("p1", "ll")];

    private const double ShortfallRatio = 0.92;
    private const int BadWindowsToStepDown = 3;
    private static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FirstUpgradeWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxUpgradeWait = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan FailedUpgradeWindow = TimeSpan.FromMinutes(2);
    // A stats window counts for at most this much smooth streaming (VideoSender reports every ~5s).
    private static readonly TimeSpan MaxWindowCredit = TimeSpan.FromSeconds(10);

    private readonly object _lock = new();
    private readonly Action<string> _restart;
    private int _level;
    private int _badWindows;
    private bool _skipNextWindow = true;
    private DateTime _warmUpEndsUtc = DateTime.MinValue;
    private DateTime? _lastWindowUtc;
    private TimeSpan _steady;           // smooth streaming since the last change of level
    private TimeSpan _sinceUpgrade;     // streaming since the last upgrade (null-like when none)
    private bool _upgradedThisRun;
    private TimeSpan _upgradeWait = FirstUpgradeWait;

    /// <param name="restart">Asks for an encoder restart with <see cref="Current"/> - called on a
    /// step down, from the thread that reported the window (VideoSender's). The caller may merge it
    /// with other pending restarts.</param>
    public AdaptivePresetController(Action<string> restart) => _restart = restart;

    public (string Preset, string Tune) Current
    {
        get { lock (_lock) return Ladder[_level]; }
    }

    /// <summary>A session is starting (before its encoder starts): takes a pending step up, and
    /// starts the warm-up during which nothing is decided.</summary>
    public void SessionStarted()
    {
        string? reason = null;
        lock (_lock)
        {
            _warmUpEndsUtc = DateTime.UtcNow + WarmUp;
            _badWindows = 0;
            _lastWindowUtc = null;
            if (_level > 0 && _steady >= _upgradeWait)
            {
                _level--;
                _steady = TimeSpan.Zero;
                _sinceUpgrade = TimeSpan.Zero;
                _upgradedThisRun = true;
                reason = $"adaptive NVENC preset: smooth for a while -> starting this session with {Ladder[_level].Preset}/{Ladder[_level].Tune}";
            }
        }
        if (reason is not null) Logger.Log("AdaptivePreset", reason);
    }

    /// <summary>A new encoder started: its first window includes the start-up, so it doesn't count.</summary>
    public void EncoderStarted()
    {
        lock (_lock)
        {
            _skipNextWindow = true;
            _badWindows = 0;
            _lastWindowUtc = null;
        }
    }

    /// <summary>One of VideoSender's stats windows: the frames per second it got from ffmpeg.</summary>
    public void OnWindow(double fps, int targetFps)
    {
        string? reason = null;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var credit = _lastWindowUtc is { } last ? now - last : TimeSpan.Zero;
            if (credit > MaxWindowCredit) credit = MaxWindowCredit;
            _lastWindowUtc = now;

            if (_skipNextWindow)
            {
                _skipNextWindow = false;
                return;
            }
            if (now < _warmUpEndsUtc) return;
            if (_upgradedThisRun) _sinceUpgrade += credit;

            if (fps >= targetFps * ShortfallRatio)
            {
                _badWindows = 0;
                _steady += credit;
                return;
            }

            if (++_badWindows < BadWindowsToStepDown || _level == Ladder.Length - 1) return;
            if (_upgradedThisRun && _sinceUpgrade < FailedUpgradeWindow)
                _upgradeWait = TimeSpan.FromTicks(Math.Min(_upgradeWait.Ticks * 2, MaxUpgradeWait.Ticks));
            _upgradedThisRun = false;
            _level++;
            _steady = TimeSpan.Zero;
            _badWindows = 0;
            reason = $"adaptive NVENC preset: encoder at {fps:0.#} of {targetFps} fps -> {Ladder[_level].Preset}/{Ladder[_level].Tune}";
        }
        Logger.Log("AdaptivePreset", reason);
        _restart(reason);
    }
}
