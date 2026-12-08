using System.Text.Json;
using System.Text.Json.Serialization;

namespace SolarNX;

public sealed class Config
{
    public string ClientIp { get; set; } = "";

    /// <summary>Device id (hex) of the Switch <see cref="ClientIp"/> belongs to, learned when the user picks
    /// this PC on it (or from its probe at that address, Session/LanDiscovery) - so the address can follow it across DHCP changes
    /// without another Switch on the network taking it over. Empty = not bound yet.</summary>
    public string ClientDeviceId { get; set; } = "";
    public int VideoPort { get; set; } = 19000;
    public int HidPort { get; set; } = 19001;
    public int AudioPort { get; set; } = 19002;

    /// <summary>shadPS4 game-library picker channel (separate TCP port from HidPort - that one is
    /// fixed-size/fixed-rate/one-way, no room for a variable-length game list + icons). Next free
    /// port after 19000/19001/19002. Keep numerically identical to SOLARNX_LIBRARY_PORT in
    /// Client/network/network.h (no shared build).</summary>
    public int LibraryPort { get; set; } = 19003;
    public int TargetWidth { get; set; } = 1280;
    public int TargetHeight { get; set; } = 720;

    /// <summary>Stream at the Switch's own screen resolution - 1280x720 handheld, 1920x1080 docked,
    /// following it when the console goes in or out of the dock (AppOrchestrator restarts the
    /// encoder). Off: always <see cref="TargetWidth"/> x <see cref="TargetHeight"/>.</summary>
    public bool AutoResolution { get; set; } = true;
    public int Fps { get; set; } = 60;

    /// <summary>Confirmed live: at 8000-10000 the video stream's constant (CBR) bitrate was
    /// saturating the real Wi-Fi link's actual sustainable throughput - not just a quality setting,
    /// this caused severe audio packet loss (a client-side heartbeat log showed one 54-second stretch
    /// with over 96% of expected RTP/Opus packets never arriving at all) and video's own H.264
    /// keyframes coming through corrupted (decoded frames with 0x0 dimensions, forcing that session
    /// to abort and restart) - both symptoms of a genuinely oversaturated channel, not an
    /// encoder-quality problem (raising the bitrate previously made no visible improvement to picture
    /// quality precisely because the bottleneck was already the network, not the encoder). 4000
    /// leaves real headroom for audio (~130kbps) and HID to coexist on the same link instead of
    /// being crowded out.</summary>
    public int BitrateKbps { get; set; } = 4000;

    /// <summary>When true, BitrateKbps above is treated as a ceiling rather than a fixed value -
    /// AdaptiveBitrateController scales the running video encoder's actual bitrate down (and
    /// cautiously back up) between a fixed floor and this ceiling based on link-quality telemetry
    /// the client reports every HidPacket (reconnects, concealed audio frames - see
    /// Input/HidProtocol.cs). MainForm disables the bitrate control while this is on, since the
    /// manual value no longer reflects what's actually being sent. See
    /// Session/AdaptiveBitrateController.cs - applies by restarting VideoEncoder's ffmpeg process
    /// with new args, since it has no live reconfigure of its own.</summary>
    public bool AdaptiveBitrate { get; set; } = false;

    /// <summary>Wi-Fi only: let VideoSender vary the Reed-Solomon parity percentage from the client's
    /// own FEC telemetry (videoRecoveredPacketCount/videoLostFrameCount) instead of the fixed 20%.
    /// Sustained loss steps the parity up by 5% (up to <see cref="MaxParityPercent"/>), six clean
    /// windows step it down by 5% (to <see cref="MinParityPercent"/>). Internet mode keeps its fixed
    /// 40% - see VideoSender for why. Missing from an old config.json means the default (on); the
    /// percentage bounds are clamped so a stale file cannot produce an unsafe parity.</summary>
    public bool AdaptiveFec { get; set; } = true;

    /// <summary>Lower bound of the adaptive Wi-Fi parity percentage (10% default). The block still
    /// keeps at least 2 parity shards regardless (see VideoSender._minParityShards).</summary>
    public int MinParityPercent { get; set; } = 10;

    /// <summary>Upper bound of the adaptive Wi-Fi parity percentage (35% default). 35% of the
    /// 64-shard block cap is 23 parity shards, well under ReedSolomon.MaxParity/MaxShards, so the
    /// client's "frame must fit in one FEC block" check cannot be violated - see VideoSender.</summary>
    public int MaxParityPercent { get; set; } = 35;

    /// <summary>H.264 encoder: Auto (default) picks the GPU's own hardware encoder, then Media
    /// Foundation, then the CPU - see Capture/EncoderSelection. A specific choice that doesn't work
    /// on this machine falls back to Auto.</summary>
    public Capture.EncoderKind Encoder { get; set; } = Capture.EncoderKind.Auto;

    /// <summary>H.265 by default - a better picture at the same bitrate. Falls back to H.264 when the
    /// resolved encoder can't do H.265 here - see Capture/EncoderSelection.ResolveCodec.</summary>
    public Capture.VideoCodec Codec { get; set; } = Capture.VideoCodec.Hevc;

    /// <summary>Sample rate the PCM is captured/resampled to before Opus encoding (see
    /// AudioCaptureSender). RFC 7587 mandates Opus's RTP clock rate be 48000Hz regardless of this
    /// value, and the client (SolarNX/source/audio.c) decodes via libavcodec/libswresample rather than
    /// assuming any particular rate - but 48000 is still the practical choice since it matches the
    /// Switch's native audout rate and needs no client-side resampling on top of Opus's own.</summary>
    public int AudioSampleRate { get; set; } = 48000;

    /// <summary>1 (mono) or 2 (stereo) - halving to mono at the same sample rate roughly halves the
    /// Opus-encoded bitrate, an alternative lever to lowering AudioSampleRate when the client can't
    /// keep up.</summary>
    public int AudioChannels { get; set; } = 2;

    /// <summary>Linear gain applied to the audio signal before it's sent (1.0 = unchanged, 0.5 =
    /// half amplitude/-6dB). Distinct from AudioCaptureSender's peak limiter - that only clips the
    /// very tips of the loudest peaks, this turns the whole signal down. The client's decode/playback
    /// is a black box that can't be patched, so a lower overall level is the only lever available
    /// for amplitude-dependent client-side audio artifacts.</summary>
    public double AudioGain { get; set; } = 1.0;

    /// <summary>When true (default - matches the client's physical Nintendo Switch controller
    /// layout), A/B and X/Y are swapped relative to the wire protocol's bit positions before being
    /// applied to the virtual Xbox 360 controller - see VirtualGamepadHub.</summary>
    public bool SwitchButtonLayout { get; set; } = true;

    /// <summary>Bumped on every change of <see cref="SwitchButtonLayout"/>, here or on the Switch -
    /// the side with the higher revision wins when the two sync over the library channel (see
    /// LibraryWire), so the last change made on either side is the one that sticks.</summary>
    public uint ButtonLayoutRevision { get; set; }

    /// <summary>Forward the game's rumble (the virtual Xbox/DS4 pad's motors) to the Switch's HD
    /// rumble - needs SolarNX 0.2.5+ on the Switch (protocol 1.1, Session/ControlWire.cs).</summary>
    public bool Rumble { get; set; } = true;

    /// <summary>On-screen keyboard: when a text field on the PC has focus, the Switch shows a keyboard
    /// overlay and its key presses are injected into the foreground window. Master switch.</summary>
    public bool KeyboardEnabled { get; set; } = true;

    /// <summary>Keyboard: show the Switch overlay automatically when the foreground window reports a
    /// text caret or an open IME. Off: only the Switch's manual chord (L+R+Plus) opens it.</summary>
    public bool KeyboardAutoShow { get; set; } = true;

    /// <summary>Keyboard: inject characters as Unicode (KEYEVENTF_UNICODE - correct characters with any
    /// Windows layout). Off: inject hardware scan codes via VkKeyScanW, for games that ignore VK_PACKET
    /// (layout-dependent).</summary>
    public bool KeyboardUnicodeInput { get; set; } = true;

    /// <summary>DSCP marks on video (AF41), audio and input (EF) in Wi-Fi mode, so a router with WMM
    /// lets them ahead of other traffic - see Native/QosMarking. The Switch marks its input the same
    /// way when told so (control message Options).</summary>
    public bool TrafficPriority { get; set; } = true;

    /// <summary>Look for a newer release on GitHub at start-up and once a day (Update/UpdateChecker).
    /// The settings' "check now" button works either way.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Push the Switch app from the update\ folder (SolarNX-Switch.nro + client-version.txt)
    /// at start-up and when arming, if the Switch reports a different version (Update/SwitchUpdater).
    /// The tray's "Update Switch" works either way.</summary>
    public bool AutoUpdateSwitch { get; set; } = true;

    /// <summary>Debug mode: the Switch shows stream statistics over the video and opens its debug
    /// menu on Minus + Plus + ZL + ZR (changing the video settings below live); the NVENC preset and
    /// tuning appear in the PC settings.</summary>
    public bool DebugMode { get; set; } = false;

    /// <summary>NVENC preset p1 (fastest) .. p7 (best quality) - see EncoderSelection.EncodeArgs.
    /// p3 with ll tuning: fast enough to keep 60 fps next to a game that holds the GPU at 100%.
    /// 0.2.5 had an adaptive preset (p7/hq stepping down when the encoder fell short); removed - seen
    /// live with Valor Mortis: p7 got 22 of 60 fps, ffmpeg queued the rest (the picture on the Switch
    /// fell ~10s behind), and every step was another encoder restart while the game was starting.</summary>
    public string NvencPreset { get; set; } = "p3";

    /// <summary>NVENC tuning: ll (low latency, default), ull (ultra-low latency), hq (high quality).</summary>
    public string NvencTune { get; set; } = "ll";

    /// <summary>Off by default: after a game exits, Steam returns to Big Picture by itself. When on,
    /// AppOrchestrator additionally sends Escape and fully closes/reopens Big Picture - an old
    /// workaround for the gamepad staying dead in Big Picture after a non-Steam-game shortcut (e.g.
    /// "Luna Abyss") closes, see AppOrchestrator.RestartBigPictureAfterGameClosed. Turn this on
    /// (config.json only, no UI) only if that problem comes back.</summary>
    public bool RestartBigPictureAfterGame { get; set; } = false;

    /// <summary>Diagnostic-only: when true, AudioCaptureSender writes to a local "audio_debug.wav" file
    /// next to the exe instead of streaming to the client over UDP - isolates the host's own
    /// capture/encode chain from the network and client's decode, to tell whether an audible
    /// artifact is introduced before or after the audio leaves this machine. Deliberately not
    /// persisted (JsonIgnore) - always resets to off on the next launch, so it can't be
    /// accidentally left on and mistaken for a broken stream in a later, unrelated session.</summary>
    [JsonIgnore]
    public bool AudioDebugRecordToFile { get; set; }

    /// <summary>Absolute path to shadPS4's portable exe. shadPS4 has no installer and no registry
    /// entries (see ShadPs4Launcher) - unlike Steam there's no auto-detect, must be set manually via
    /// MainForm's browse button. Empty means "not configured."</summary>
    public string ShadPs4ExePath { get; set; } = "";

    private static string ConfigPath =>
        Path.Combine(AppContext.BaseDirectory, "config.json");

    public static Config Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<Config>(json);
                if (cfg is not null)
                {
                    cfg.MigrateLegacyPorts();
                    // A file from before the setting existed was running in Wi-Fi mode - Auto is
                    // the default for new installs only.
                    if (!json.Contains("\"ConnectionMode\"", StringComparison.Ordinal))
                        cfg.ConnectionMode = Session.ConnectionMode.Wifi;
                    // Saved by 0.2.5 (it had the adaptive preset): back to p3/ll once - the key is
                    // gone from the file after this save.
                    if (json.Contains("\"NvencAdaptive\"", StringComparison.Ordinal))
                    {
                        cfg.NvencPreset = "p3";
                        cfg.NvencTune = "ll";
                        try { cfg.Save(); } catch { /* best-effort */ }
                    }
                    return cfg;
                }
            }
        }
        catch
        {
            // fall through to defaults on corrupt/unreadable config
        }
        return new Config();
    }

    /// <summary>Ports moved from 2222-2225 to 19000-19003. A config.json saved before that still
    /// holds the old defaults, which the new Switch client no longer listens on - map exactly those
    /// old defaults to the new ones, but leave any port a user set by hand alone.</summary>
    private void MigrateLegacyPorts()
    {
        if (VideoPort == 2222) VideoPort = 19000;
        if (HidPort == 2223) HidPort = 19001;
        if (AudioPort == 2224) AudioPort = 19002;
        if (LibraryPort == 2225) LibraryPort = 19003;
    }

    // Save() is called from several threads at once - the UI thread (every settings change), the
    // network thread (ApplyRemoteSetting, when the Switch's debug menu changes a video setting),
    // and InternetSession (generating a HostId on Start). File.WriteAllText does not take kindly to
    // a second writer while one is running (IOException - the file being open by another process),
    // so two overlapping Save calls could fail or race each other's file contents. Writes are
    // serialized with one lock, and serializing happens under it too so the JSON that lands in the
    // file can't interleave two different property snapshots.
    private static readonly object _saveLock = new();

    public void Save()
    {
        lock (_saveLock)
        {
            // Engineering diary: Save is best-effort now (it never throws) and atomic. Before this,
            // a disk-full/permission/AV-lock IOException escaped straight into whichever caller
            // saved - including the HID network thread (ApplyRemoteSetting), where it could take the
            // session down. It also wrote the real file in place, so a crash mid-write left a
            // truncated config.json that the next start silently replaced with defaults. Write to a
            // temp file next to it, then swap it in (File.Replace keeps the previous contents as
            // .bak); on any failure the old config is still intact and the caller is not bothered.
            var tempPath = ConfigPath + ".tmp";
            try
            {
                var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tempPath, json);
                if (File.Exists(ConfigPath)) File.Replace(tempPath, ConfigPath, ConfigPath + ".bak", ignoreMetadataErrors: true);
                else File.Move(tempPath, ConfigPath, overwrite: true);
            }
            catch (Exception ex)
            {
                Logger.Log("Config", $"failed to save {ConfigPath}: {ex.Message}");
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            }
        }
    }

    /// <summary>Interface language of the PC app (Auto = Windows' display language).</summary>
    public UiLanguage Language { get; set; } = UiLanguage.Auto;

    /// <summary>Wi-Fi: the PC dials the Switch at <see cref="ClientIp"/>. Internet (experimental): a
    /// paired Switch dials the PC on UDP <see cref="Session.InternetSession.Port"/>, encrypted
    /// (Session/PairedDevices, InternetCrypto). Auto (default): both at once, the Switch picks.
    /// Applied the next time streaming is turned on.</summary>
    public Session.ConnectionMode ConnectionMode { get; set; } = Session.ConnectionMode.Auto;

    /// <summary>This PC's id in Internet mode (8 characters, generated on first use) - a paired Switch
    /// learns it, and a rendezvous server will use it to find this PC.</summary>
    public string HostId { get; set; } = "";

    /// <summary>Optional rendezvous server ("host" or "host:port", default port 19020) - with it the
    /// Switch finds this PC by <see cref="HostId"/> and no port forwarding is needed (UDP hole punching,
    /// or the server's relay if it allows it). Empty = the Switch dials the PC's address directly.</summary>
    public string RendezvousServer { get; set; } = "";

    /// <summary>The server's access key, if it has one.</summary>
    public string RendezvousKey { get; set; } = "";

    /// <summary>Wi-Fi needs the Switch's address; in Internet and Auto mode the Switch can find the
    /// PC itself.</summary>
    public bool IsValid() => ConnectionMode != Session.ConnectionMode.Wifi || !string.IsNullOrWhiteSpace(ClientIp);
}
