using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SolarNX.Native;

namespace SolarNX.Audio;

/// <summary>
/// Captures system audio via WASAPI loopback (no third-party driver) and registers its own capture
/// and network-send threads with MMCSS's "Pro Audio" task (see Native/Mmcss.cs) for consistently
/// prompt scheduling under load.
///
/// Wire format: Opus over RTP (RFC 7587), sent over plain UDP. There is no hand-rolled loss
/// handling here - RTP framing and Opus decoding both run through the Switch client's own libav
/// (SolarNX/source/audio.c), and Opus's built-in packet-loss concealment synthesizes plausible audio
/// for a missing frame instead of silence or a naive repeat. Encoding happens in-process via
/// Concentus (a pure C# Opus port).
///
/// UDP has no connection to drop, so there's no reconnect logic here - a failed send is just
/// logged and the loop continues; the client's RTP jitter buffer/Opus PLC absorbs gaps.
/// </summary>
public sealed class AudioCaptureSender : IDisposable
{
    private const string MmcssTaskName = "Pro Audio";

    // 20ms is the conventional real-time-streaming default for Opus - short enough to keep latency
    // low, long enough that per-packet overhead (RTP header, UDP/IP headers) stays a small fraction
    // of the payload.
    private const int FrameDurationMs = 20;

    // How much real captured audio must have accumulated before SenderLoop starts pulling frames.
    // WASAPI loopback delivers nothing during true silence, so this only applies at startup/after
    // an idle gap; once 60ms is buffered each tick always has a full 20ms available.
    private const int PrebufferMs = 60;

    // Upper bound on how long a short read is retried within a single tick, absorbing capture-
    // callback jitter without ever stalling the 20ms cadence.
    private const int FrameWaitMs = 10;

    // Dynamic RTP payload type (RFC 3551 reserves 96-127 for this) - the exact number only has to
    // agree with what the client's static SDP declares (SolarNX/source/audio.c).
    private const byte OpusPayloadType = 97;

    // 160 kbps stereo is comfortably transparent for game audio and still negligible next to the
    // video stream. internal, not private: SessionController references this when building the
    // SessionConfig it sends the client, so the two stay in sync instead of duplicating the literal.
    internal const int OpusBitrateBps = 160_000;

    /// <summary>Time-shifted redundancy. Audio has no FEC, unlike video; on degraded Wi-Fi the
    /// Switch lost up to ~46% of frames (2026-12 session). Resending frame N-1 right before frame N,
    /// 20ms after its original, recovers isolated losses with no protocol change - the client plays
    /// the copy in order if the original was lost and drops it as a duplicate otherwise. Costs
    /// ~166 kbit/s.</summary>
    private const bool AudioRedundancy = true;

    private readonly Config _config;
    private readonly Func<Session.ConnectionMode> _effectiveMode;

    private WasapiLoopbackCapture? _capture;
    private BufferedWaveProvider? _buffer;
    private IWaveProvider? _pcmSource;
    private Thread? _senderThread;
    private volatile bool _stopping;

    private UdpClient? _udpClient;
    private IDisposable? _qosFlow; // DSCP mark on _udpClient (Native/QosMarking)
    private WaveFileWriter? _debugWriter;
    private IOpusEncoder? _opusEncoder;
    private RtpPacketizer? _rtpPacketizer;

    private IntPtr _captureMmcssHandle;
    private bool _captureMmcssApplied;
    private readonly ManualResetEventSlim _captureStoppedEvent = new(false);

    // Throughput visibility: how many bytes/packets actually went out and over what wall-clock
    // span, logged periodically rather than per-packet (at 50 packets/sec that would be far too
    // noisy to read) - this is the only place in the app that answers "how much audio data is
    // actually being sent, and how fast" instead of just "did a send fail".
    private static readonly TimeSpan ThroughputLogInterval = TimeSpan.FromSeconds(5);
    private long _bytesSinceLastLog;
    private long _packetsSinceLastLog;
    private long _redundantPacketsSinceLastLog;
    private DateTime _lastThroughputLogUtc;

    public AudioCaptureSender(Config config, Func<Session.ConnectionMode> effectiveMode)
    {
        _config = config;
        _effectiveMode = effectiveMode;
    }

    public void Start()
    {
        _udpClient = new UdpClient();
        // Internet mode: to the loopback relay of Session/InternetSession, which forwards to the Switch.
        if (_effectiveMode() == Session.ConnectionMode.Internet)
            _udpClient.Connect("127.0.0.1", Session.InternetSession.AudioRelayPort);
        else
            _udpClient.Connect(_config.ClientIp, _config.AudioPort);
        _qosFlow = Native.QosMarking.Mark(_udpClient.Client, Native.QosMarking.DscpInteractive, "audio");
        // OpusCodecFactory (not the OpusEncoder constructor directly) - lets Concentus pick a
        // native implementation if the platform supports one, falling back to its pure-managed
        // encoder otherwise; the constructor-based API is obsolete precisely because it always
        // forces the managed path.
        _opusEncoder = OpusCodecFactory.CreateEncoder(_config.AudioSampleRate, _config.AudioChannels, OpusApplication.OPUS_APPLICATION_AUDIO, messageLogger: null);
        _opusEncoder.Bitrate = OpusBitrateBps;
        _rtpPacketizer = new RtpPacketizer(OpusPayloadType);

        if (_config.AudioDebugRecordToFile)
        {
            // Diagnostic-only, and additive: streaming still runs normally, this just also records
            // the pre-encode PCM straight to a local file to isolate the capture chain from the
            // network/Opus/client decode entirely.
            _debugWriter = new WaveFileWriter(Path.Combine(AppContext.BaseDirectory, "audio_debug.wav"), TargetFormat());
        }

        _capture = new WasapiLoopbackCapture();
        _buffer = new BufferedWaveProvider(_capture.WaveFormat)
        {
            // ReadFully defaults to true, which pads a Read() with silence instead of returning
            // fewer bytes when nothing new has arrived yet - that would hide how much real audio is
            // actually available. false makes Read() return only what's actually been captured
            // (down to 0), so SenderLoop can stop reading at the first empty read and fill the rest
            // of the clock-paced frame with explicit silence.
            ReadFully = false,
            DiscardOnBufferOverflow = true,
            // Short on purpose: bounds how much lag can silently build up before the overflow
            // discard kicks in and catches back up.
            BufferDuration = TimeSpan.FromMilliseconds(300),
        };
        _pcmSource = CreatePcmSource(_buffer, _capture.WaveFormat, TargetFormat());

        _captureStoppedEvent.Reset();
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null) Logger.Log("AudioCaptureSender", $"WASAPI capture stopped unexpectedly: {e.Exception}");
            _captureStoppedEvent.Set();
        };

        Logger.Log("AudioCaptureSender", $"starting: source={_capture.WaveFormat}, target={TargetFormat()}, pcmSource={_pcmSource.GetType().Name}, gain={_config.AudioGain}, debugFile={_config.AudioDebugRecordToFile}");
        _capture.StartRecording();

        _stopping = false;
        _senderThread = new Thread(SenderLoop) { IsBackground = true, Priority = ThreadPriority.Highest };
        _senderThread.Start();
    }

    private WaveFormat TargetFormat() => new(_config.AudioSampleRate, 16, _config.AudioChannels);

    /// <summary>The device's shared-mode mix format is essentially always 32-bit IEEE float at
    /// whatever the endpoint's native rate/channel count is - which, by default, already matches
    /// TargetFormat() (48000Hz/stereo, see Config.AudioSampleRate/AudioChannels). Routing that
    /// common case through MediaFoundationResampler anyway meant paying its transform/buffering
    /// overhead on every single buffer for a "conversion" that's really just a bit-depth cast - one
    /// more thing competing for CPU time exactly when it's already scarce (heavy game/GPU load).
    /// FloatToInt16Provider below does only that cast, directly, with no resampling machinery at
    /// all. Only falls back to the real resampler when the source doesn't already match - e.g. a
    /// device whose native rate isn't 48000Hz, or AudioSampleRate/AudioChannels changed away from
    /// the client-matching defaults.</summary>
    private static IWaveProvider CreatePcmSource(IWaveProvider source, WaveFormat sourceFormat, WaveFormat targetFormat)
    {
        var sourceIsPlainFloatMatchingRateAndChannels =
            sourceFormat.Encoding == WaveFormatEncoding.IeeeFloat &&
            sourceFormat.BitsPerSample == 32 &&
            sourceFormat.SampleRate == targetFormat.SampleRate &&
            sourceFormat.Channels == targetFormat.Channels;

        if (sourceIsPlainFloatMatchingRateAndChannels)
        {
            return new FloatToInt16Provider(source, targetFormat);
        }

        return new MediaFoundationResampler(source, targetFormat) { ResamplerQuality = 30 };
    }

    /// <summary>Casts 32-bit float samples straight to 16-bit PCM, no sample-rate conversion - see
    /// CreatePcmSource for when this applies instead of the full resampler.</summary>
    private sealed class FloatToInt16Provider : IWaveProvider
    {
        private readonly IWaveProvider _source;
        private byte[] _floatBuffer = [];

        public FloatToInt16Provider(IWaveProvider source, WaveFormat outputFormat)
        {
            _source = source;
            WaveFormat = outputFormat;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            var floatBytesNeeded = count * 2; // 4 bytes/float sample -> 2 bytes/int16 sample
            if (_floatBuffer.Length < floatBytesNeeded) _floatBuffer = new byte[floatBytesNeeded];

            var floatBytesRead = _source.Read(_floatBuffer, 0, floatBytesNeeded);
            var sampleCount = floatBytesRead / 4;
            for (var i = 0; i < sampleCount; i++)
            {
                var sample = Math.Clamp(BitConverter.ToSingle(_floatBuffer, i * 4), -1f, 1f);
                var pcm = (short)(sample * short.MaxValue);
                buffer[offset + i * 2] = (byte)(pcm & 0xFF);
                buffer[offset + i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
            }
            return sampleCount * 2;
        }
    }

    // Runs on NAudio's own WASAPI capture thread - registering MMCSS here (once) is what actually
    // affects that thread, since MMCSS characteristics are per-thread and can't be set from outside.
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_captureMmcssApplied)
        {
            _captureMmcssHandle = Mmcss.Register(MmcssTaskName);
            _captureMmcssApplied = true;
        }
        _buffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
    }

    private void SenderLoop()
    {
        var senderMmcssHandle = Mmcss.Register(MmcssTaskName);
        try
        {
            var samplesPerChannel = _config.AudioSampleRate * FrameDurationMs / 1000;
            var frame = new byte[samplesPerChannel * _config.AudioChannels * 2]; // 2 = bytes/s16 sample
            // A 20ms Opus frame is nowhere near this large even at a high bitrate - generous
            // headroom rather than a tightly-computed worst case.
            var opusBuffer = _opusEncoder is null ? null : new byte[4000];

            _bytesSinceLastLog = 0;
            _packetsSinceLastLog = 0;
            _redundantPacketsSinceLastLog = 0;
            _lastThroughputLogUtc = DateTime.UtcNow;

            // Last tick's RTP packet, for AudioRedundancy. The packetizer is only created in
            // Start(), so it always belongs to the current SSRC.
            byte[]? previousPacket = null;

            // Continuous, clock-paced sender (engineering diary): WASAPI loopback delivers nothing
            // while the system has no active audio stream (pure silence), and the old inner loop
            // simply blocked waiting for a full 20ms frame - so no RTP left the host at all during
            // silence. The client's 3s audio watchdog then reconnected the audio session, and those
            // false reconnects were fed back into audioReconnectCount / the adaptive bitrate
            // controller as if the network were failing. Emitting a real (silence-filled) frame
            // every tick keeps the RTP cadence alive and the watchdog quiet.
            //
            // Pacing is by the clock, not by how fast capture/CPU hands us samples: a CPU-paced
            // loop would burst frames whenever a backlog arrived, which is worse than the steady
            // 50 fps real-time rate the client's jitter buffer expects.
            var intervalTicks = (long)(FrameDurationMs * (double)Stopwatch.Frequency / 1000.0);
            // If we fall more than this far behind, jump the deadline to "now" instead of trying
            // to catch up by sending a burst of frames.
            var resyncThresholdTicks = (long)(100 * (double)Stopwatch.Frequency / 1000.0);
            var nextTick = Stopwatch.GetTimestamp();

            while (!_stopping)
            {
                // The buffer is reused across frames: clear it first so a short/empty read leaves
                // the unfilled tail as silence rather than stale samples from the previous frame.
                Array.Clear(frame, 0, frame.Length);

                // Prebuffer: WASAPI loopback delivers nothing during true silence, so this only
                // kicks in until real audio has accumulated PrebufferMs; afterwards each tick
                // always has a full 20ms available, so no frame ever contains a mid-frame silence
                // seam (which real hardware hears as crackle).
                var buffer = _buffer;
                if (buffer is not null && buffer.BufferedDuration.TotalMilliseconds < PrebufferMs)
                {
                    // Not enough real audio yet - leave the frame all-zero and fall through to the
                    // normal gain/encode/send path as a full 20ms silence frame.
                }
                else
                {
                    // Pull whatever PCM is available right now. When a read comes up short, poll
                    // briefly instead of breaking at once: absorbs capture-callback jitter without
                    // introducing a seam. After FrameWaitMs the remainder stays silence.
                    var pcmSource = _pcmSource;
                    var filled = 0;
                    if (pcmSource is not null)
                    {
                        var waitStart = Environment.TickCount64;
                        while (filled < frame.Length && !_stopping)
                        {
                            var read = pcmSource.Read(frame, filled, frame.Length - filled);
                            if (read > 0)
                            {
                                filled += read;
                                continue;
                            }

                            if (Environment.TickCount64 - waitStart >= FrameWaitMs) break;
                            Thread.Sleep(1);
                        }
                    }
                }
                if (_stopping) break;

                // Gain/encode/send the whole frame, silence tail included - Opus needs exactly
                // samplesPerChannel samples per packet, and the client expects one every 20ms.
                ApplyGain(frame, frame.Length, _config.AudioGain);

                var pcmShorts = MemoryMarshal.Cast<byte, short>(frame.AsSpan());
                var encodedLength = _opusEncoder!.Encode(pcmShorts, samplesPerChannel, opusBuffer.AsSpan()!, opusBuffer!.Length);
                var packet = _rtpPacketizer!.Wrap(opusBuffer.AsSpan(0, encodedLength), samplesPerChannel);

                // The previous frame's copy goes first, so a client that lost the original still
                // gets the two in order.
                if (previousPacket is not null && TrySend(previousPacket)) _redundantPacketsSinceLastLog++;
                TrySend(packet);
                if (AudioRedundancy) previousPacket = packet.ToArray(); // own copy, whatever Wrap does with its buffer

                if (_debugWriter is not null)
                {
                    // Same frame that also went on the wire (silence padding included), so the
                    // debug WAV has a continuous, correctly-timed length too.
                    _debugWriter.Write(frame, 0, frame.Length);
                }

                var now = DateTime.UtcNow;
                var sinceLastLog = now - _lastThroughputLogUtc;
                if (sinceLastLog >= ThroughputLogInterval)
                {
                    var bufferForLog = _buffer;
                    var bufferedMs = bufferForLog?.BufferedDuration.TotalMilliseconds ?? 0;
                    var kbps = _bytesSinceLastLog * 8.0 / 1000.0 / sinceLastLog.TotalSeconds;
                    Logger.Log("AudioCaptureSender", $"throughput: {_bytesSinceLastLog} bytes / {_packetsSinceLastLog} packets over {sinceLastLog.TotalSeconds:F1}s ({kbps:F1} kbit/s incl. {_redundantPacketsSinceLastLog} redundant), buffered={bufferedMs:F0}ms");
                    _bytesSinceLastLog = 0;
                    _packetsSinceLastLog = 0;
                    _redundantPacketsSinceLastLog = 0;
                    _lastThroughputLogUtc = now;
                }

                // Sleep until the next 20ms tick. Self-correcting: nextTick advances by exactly one
                // frame interval regardless of how long the send took, so small overshoots don't
                // accumulate. Falling more than 100ms behind resyncs the deadline rather than
                // sending a catch-up burst (see resyncThresholdTicks above).
                nextTick += intervalTicks;
                var remaining = nextTick - Stopwatch.GetTimestamp();
                if (remaining < -resyncThresholdTicks)
                {
                    nextTick = Stopwatch.GetTimestamp();
                }
                else if (remaining > 0)
                {
                    var sleepMs = (int)(remaining * 1000L / Stopwatch.Frequency);
                    if (sleepMs > 0) Thread.Sleep(sleepMs);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stopping) Logger.Log("AudioCaptureSender", $"sender loop stopped unexpectedly: {ex}");
        }
        finally
        {
            Mmcss.Revert(senderMmcssHandle);
        }
    }

    private bool TrySend(byte[] packet)
    {
        try
        {
            _udpClient!.Send(packet, packet.Length);
            _bytesSinceLastLog += packet.Length;
            _packetsSinceLastLog++;
            return true;
        }
        catch (Exception ex)
        {
            // UDP send failures are a local/routing problem, not a "connection" dropping - unlike
            // the old TCP path, there's nothing to reconnect. Log and keep going; the client's own
            // RTP jitter buffer/Opus PLC is what's meant to absorb any gap this causes on the wire,
            // not a host-side retry.
            Logger.Log("AudioCaptureSender", $"UDP send failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Linear gain with a soft ceiling at 90% of full scale (mirrors the old ffmpeg chain's
    /// "volume=X,alimiter=limit=0.9" - turn the whole signal down/up, then hard-clip only the very
    /// tips of whatever peaks that leaves) - operates in place on interleaved 16-bit PCM.</summary>
    private static void ApplyGain(byte[] buffer, int count, double gain)
    {
        if (gain == 1.0) return;
        const int ceiling = (int)(short.MaxValue * 0.9);
        for (var i = 0; i + 1 < count; i += 2)
        {
            var sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            var scaled = (int)(sample * gain);
            scaled = Math.Clamp(scaled, -ceiling, ceiling);
            buffer[i] = (byte)(scaled & 0xFF);
            buffer[i + 1] = (byte)((scaled >> 8) & 0xFF);
        }
    }

    public void Stop()
    {
        _stopping = true;
        try
        {
            _capture?.StopRecording();
            // StopRecording() only requests the stop - it doesn't block until NAudio's internal
            // capture thread has actually unwound and let go of its WASAPI COM interfaces.
            // Confirmed live (repeated restarts across a session behaving progressively worse):
            // Disposing _capture right after StopRecording() raced that internal thread, risking a
            // torn-down-while-still-in-use IAudioClient/IAudioCaptureClient. RecordingStopped only
            // fires once that thread is genuinely done, so waiting for it here (capped, in case it
            // never fires for some reason) makes teardown actually deterministic before Dispose().
            if (_capture is not null) _captureStoppedEvent.Wait(1000);
        }
        catch { /* best-effort teardown */ }

        _senderThread?.Join(500);
        Mmcss.Revert(_captureMmcssHandle);
        _captureMmcssHandle = IntPtr.Zero;
        _captureMmcssApplied = false;

        try { (_pcmSource as IDisposable)?.Dispose(); } catch { /* best-effort teardown */ }
        try { _capture?.Dispose(); } catch { /* best-effort teardown */ }
        try { _opusEncoder?.Dispose(); } catch { /* best-effort teardown */ }
        try { _qosFlow?.Dispose(); } catch { /* best-effort teardown */ }
        _qosFlow = null;
        try { _udpClient?.Dispose(); } catch { /* best-effort teardown */ }
        try { _debugWriter?.Dispose(); } catch { /* best-effort teardown */ }

        _pcmSource = null;
        _capture = null;
        _buffer = null;
        _opusEncoder = null;
        _udpClient = null;
        _debugWriter = null;
        _rtpPacketizer = null;
        _senderThread = null;
    }

    public void Dispose() => Stop();
}
