using System.Diagnostics;
using System.Management;
using System.Text.Json.Serialization;

namespace SolarNX.Capture;

/// <summary>Encoder used for the video stream. Auto picks the best one that actually works on this
/// machine (see <see cref="EncoderSelection.Resolve"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EncoderKind
{
    Auto,
    Nvenc,
    Amf,
    Qsv,
    MediaFoundation,
    Software,
}

/// <summary>Video codec. H.265 gives a noticeably better picture at the same bitrate (or the same
/// picture at a lower one); the Switch decodes both in hardware (NVTEGRA). An encoder that can't do
/// H.265 here streams H.264 instead (<see cref="EncoderSelection.ResolveCodec"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VideoCodec
{
    Hevc,
    H264,
}

public enum GpuVendor
{
    Nvidia,
    Amd,
    Intel,
    Other,
}

public sealed record GpuInfo(string Name, GpuVendor Vendor);

/// <summary>
/// Detects the GPUs and which hardware H.264/H.265 encoders of the bundled ffmpeg really work here.
///
/// Availability is decided by a real probe - encoding one throwaway frame with the encoder - not by
/// the GPU list: an encoder can be missing even on its own vendor's card (too old a driver: this
/// ffmpeg build's NVENC needs NVIDIA driver 610+, "Driver does not support the required nvenc API
/// version"; AMF needs amfrt64.dll from the AMD driver; QSV needs a supported Intel GPU), and
/// Media Foundation works on any GPU whose driver ships an H.264 encoder MFT. Probes are cached for
/// the process lifetime - the answer can't change without a driver update, which needs a restart.
/// </summary>
internal static class EncoderSelection
{
    private static readonly object Lock = new();
    private static IReadOnlyList<GpuInfo>? _gpus;
    private static readonly Dictionary<(EncoderKind, VideoCodec), bool> Available = new()
    {
        [(EncoderKind.Software, VideoCodec.H264)] = true,
        // libx265 can't keep up with real time at a usable quality - the CPU always streams H.264.
        [(EncoderKind.Software, VideoCodec.Hevc)] = false,
    };

    public static string DisplayName(VideoCodec codec) => codec == VideoCodec.Hevc ? "H.265 (HEVC)" : "H.264";

    public static string DisplayName(EncoderKind kind) => kind switch
    {
        EncoderKind.Auto => Loc.T("Encoder.Auto"),
        EncoderKind.Nvenc => "NVIDIA NVENC",
        // Not tested on real AMD/Intel hardware yet (the dev machine is NVIDIA-only) - labelled
        // experimental until a working stream is confirmed there.
        EncoderKind.Amf => Loc.T("Encoder.Amf"),
        EncoderKind.Qsv => Loc.T("Encoder.Qsv"),
        EncoderKind.MediaFoundation => Loc.T("Encoder.MediaFoundation"),
        EncoderKind.Software => Loc.T("Encoder.Software"),
        _ => kind.ToString(),
    };

    /// <summary>Physical display adapters (virtual ones - remote desktop, virtual monitors - are
    /// left out), vendor from the PCI vendor id in PNPDeviceID.</summary>
    public static IReadOnlyList<GpuInfo> Gpus
    {
        get
        {
            lock (Lock)
            {
                return _gpus ??= DetectGpus();
            }
        }
    }

    private static IReadOnlyList<GpuInfo> DetectGpus()
    {
        var result = new List<GpuInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_VideoController");
            foreach (var item in searcher.Get())
            {
                using (item)
                {
                    var name = item["Name"] as string ?? "";
                    var pnp = (item["PNPDeviceID"] as string ?? "").ToUpperInvariant();
                    if (!pnp.StartsWith("PCI\\", StringComparison.Ordinal)) continue; // virtual adapters
                    var vendor = pnp.Contains("VEN_10DE", StringComparison.Ordinal) ? GpuVendor.Nvidia
                        : pnp.Contains("VEN_1002", StringComparison.Ordinal) || pnp.Contains("VEN_1022", StringComparison.Ordinal) ? GpuVendor.Amd
                        : pnp.Contains("VEN_8086", StringComparison.Ordinal) ? GpuVendor.Intel
                        : GpuVendor.Other;
                    result.Add(new GpuInfo(name.Trim(), vendor));
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Log("encoder", $"GPU detection failed: {ex.Message}");
        }
        Logger.Log("encoder", result.Count == 0
            ? "no physical GPUs detected"
            : "GPUs: " + string.Join("; ", result.Select(g => $"{g.Name} ({g.Vendor})")));
        return result;
    }

    /// <summary>Whether the encoder can actually open here for H.264 (probes once, then cached).
    /// Auto is never "available" itself - resolve it first.</summary>
    public static bool IsAvailable(EncoderKind kind) => IsAvailable(kind, VideoCodec.H264);

    /// <summary>Whether the encoder can actually open here for <paramref name="codec"/> (probes once,
    /// then cached).</summary>
    public static bool IsAvailable(EncoderKind kind, VideoCodec codec)
    {
        if (kind == EncoderKind.Auto) return false;
        lock (Lock)
        {
            if (Available.TryGetValue((kind, codec), out var known)) return known;
            var ok = Probe(kind, codec);
            Available[(kind, codec)] = ok;
            Logger.Log("encoder", $"probe {DisplayName(kind)} {DisplayName(codec)}: {(ok ? "available" : "not available")}");
            return ok;
        }
    }

    /// <summary>The codec <paramref name="kind"/> (already resolved) streams: the preferred one if it
    /// works with that encoder, otherwise H.264 - which every resolved encoder can do.</summary>
    public static VideoCodec ResolveCodec(EncoderKind kind, VideoCodec preference)
    {
        if (preference == VideoCodec.H264 || IsAvailable(kind, preference)) return preference;
        Logger.Log("encoder", $"{DisplayName(preference)} is not available with {DisplayName(kind)} - streaming H.264");
        return VideoCodec.H264;
    }

    /// <summary>The encoder to use for <paramref name="preference"/>. A specific choice is used when it
    /// works, otherwise this falls back to Auto. Auto: each detected GPU's own encoder - discrete
    /// vendors first (NVIDIA, AMD, then Intel), so a laptop's dedicated card wins over its integrated
    /// one - then Media Foundation (any GPU), and the CPU only when nothing else works.</summary>
    public static EncoderKind Resolve(EncoderKind preference)
    {
        if (preference != EncoderKind.Auto)
        {
            if (IsAvailable(preference)) return preference;
            Logger.Log("encoder", $"{DisplayName(preference)} is not available - falling back to Auto");
        }

        var candidates = Gpus
            .Select(g => g.Vendor)
            .Distinct()
            .OrderBy(v => v)
            .Select(v => v switch
            {
                GpuVendor.Nvidia => EncoderKind.Nvenc,
                GpuVendor.Amd => EncoderKind.Amf,
                GpuVendor.Intel => EncoderKind.Qsv,
                _ => EncoderKind.MediaFoundation,
            })
            .Append(EncoderKind.MediaFoundation)
            .Distinct();
        foreach (var kind in candidates)
        {
            if (IsAvailable(kind)) return kind;
        }
        return EncoderKind.Software;
    }

    /// <summary>Pixel format the encoder is fed in - the last step of the capture filter chain.
    /// QSV and Media Foundation take NV12 only; the others take yuv420p directly.</summary>
    public static string PixelFormat(EncoderKind kind) =>
        kind is EncoderKind.Qsv or EncoderKind.MediaFoundation ? "nv12" : "yuv420p";

    /// <summary>ffmpeg encoder arguments, all tuned the same way: constant bitrate (the bitrate bounds
    /// themselves are added by VideoEncoder), High (H.264) / Main (H.265) profile, no B-frames and no
    /// lookahead, so nothing holds frames back, and a keyframe every <paramref name="keyframeInterval"/>
    /// frames. Main, not Main 10: the stream is 8-bit, which is what the Switch's NV12 path shows.</summary>
    /// <param name="nvencPreset">NVENC only: p1..p7 (Config.NvencPreset, debug mode); anything else = p4.</param>
    /// <param name="nvencTune">NVENC only: hq, ll or ull (Config.NvencTune); anything else = ll.</param>
    public static string EncodeArgs(EncoderKind kind, VideoCodec codec, int keyframeInterval, string? nvencPreset = null, string? nvencTune = null)
    {
        var args = codec == VideoCodec.Hevc ? HevcArgs(kind, keyframeInterval) : H264Args(kind, keyframeInterval);
        if (kind != EncoderKind.Nvenc) return args;
        var preset = NvencPresets.Contains(nvencPreset) ? nvencPreset : "p4";
        var tune = NvencTunes.Contains(nvencTune) ? nvencTune : "ll";
        return args.Replace("-preset p4 -tune ll", $"-preset {preset} -tune {tune}");
    }

    /// <summary>The NVENC presets and tunings the debug settings offer (both sides: the Switch's debug
    /// menu steps through the same lists by index - Client/control/control.h).</summary>
    public static readonly string[] NvencPresets = ["p1", "p2", "p3", "p4", "p5", "p6", "p7"];
    public static readonly string[] NvencTunes = ["hq", "ll", "ull"];

    // Same tuning as H264Args, per encoder. AMF: header_insertion_mode idr + gops_per_idr 1 put
    // VPS/SPS/PPS on every keyframe and make every keyframe an IDR (the Switch starts decoding at one).
    // NVENC also gets -multipass qres (Sunshine's low-latency practice: the two-pass's first pass at
    // quarter resolution distributes bitrate better with no visible latency cost, and -zerolatency 1
    // / -delay 0 above are what actually keep the frame pipeline empty). Verified against the bundled
    // ffmpeg's own `-h encoder=...nvenc` output: the option exists on both h264_nvenc and hevc_nvenc,
    // and this build's value names are disabled|qres|fullres - NOT the none|quarter_res|full_res
    // Sunshine's docs use ("-multipass quarter_res" is rejected outright here: "Error applying
    // encoder options: Invalid argument", while "-multipass qres" opens fine).
    private static string HevcArgs(EncoderKind kind, int keyframeInterval) => kind switch
    {
        EncoderKind.Nvenc =>
            $"-c:v hevc_nvenc -gpu 0 -preset p4 -tune ll -multipass qres -rc cbr -zerolatency 1 -delay 0 -rc-lookahead 0 -bf 0 -profile:v main -g {keyframeInterval}",
        EncoderKind.Amf =>
            $"-c:v hevc_amf -usage ultralowlatency -quality speed -rc cbr -latency 1 -async_depth 1 -preencode 0 -header_insertion_mode idr -gops_per_idr 1 -bf 0 -profile:v main -g {keyframeInterval}",
        EncoderKind.Qsv =>
            $"-c:v hevc_qsv -preset veryfast -async_depth 1 -bf 0 -profile:v main -g {keyframeInterval}",
        EncoderKind.MediaFoundation =>
            $"-c:v hevc_mf -hw_encoding 1 -scenario display_remoting -rate_control cbr -bf 0 -g {keyframeInterval}",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "no H.265 for this encoder"),
    };

    private static string H264Args(EncoderKind kind, int keyframeInterval) => kind switch
    {
        // -delay 0 -rc-lookahead 0: NVENC still buffers a few frames in a low-latency preset
        // without them. "p4" keeps real motion-search effort while staying well within real time.
        // -multipass qres: see the comment above HevcArgs (bundled build's value spelling is qres).
        EncoderKind.Nvenc =>
            $"-c:v h264_nvenc -gpu 0 -preset p4 -tune ll -multipass qres -rc cbr -zerolatency 1 -delay 0 -rc-lookahead 0 -bf 0 -profile:v high -g {keyframeInterval}",
        // header_spacing = the keyframe interval: SPS/PPS with every keyframe, so the Switch can start
        // decoding mid-stream (the stream has no out-of-band headers). async_depth 1: AMF otherwise keeps
        // up to 16 frames in flight.
        EncoderKind.Amf =>
            $"-c:v h264_amf -usage ultralowlatency -quality speed -rc cbr -latency 1 -async_depth 1 -preencode 0 -header_spacing {keyframeInterval} -bf 0 -profile:v high -g {keyframeInterval}",
        EncoderKind.Qsv =>
            $"-c:v h264_qsv -preset veryfast -look_ahead 0 -async_depth 1 -repeat_pps 1 -bf 0 -profile:v high -g {keyframeInterval}",
        // hw_encoding 1: only a hardware MFT - never Microsoft's software one, which is slower than x264.
        // h264_mf takes the profile only as a number: 100 = High.
        EncoderKind.MediaFoundation =>
            $"-c:v h264_mf -hw_encoding 1 -scenario display_remoting -rate_control cbr -bf 0 -profile:v 100 -g {keyframeInterval}",
        _ =>
            $"-c:v libx264 -preset faster -tune zerolatency -profile:v high -crf 18 -g {keyframeInterval}",
    };

    /// <summary>Encodes one throwaway 256x256 frame with the encoder's real arguments. Not smaller:
    /// NVENC rejects 64x64 ("Frame Dimension less than the minimum supported value"), which would be
    /// a false negative.</summary>
    private static bool Probe(EncoderKind kind, VideoCodec codec)
    {
        var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(ffmpegPath,
                    $"-hide_banner -f lavfi -i color=black:s=256x256:d=0.1 -frames:v 1 -pix_fmt {PixelFormat(kind)} " +
                    $"{EncodeArgs(kind, codec, 30)} -b:v 2000k -f null -")
                {
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            process.Start();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(10000))
            {
                process.Kill();
                return false;
            }
            if (process.ExitCode != 0)
            {
                var lastLine = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
                Logger.Log("encoder", $"{DisplayName(kind)} {DisplayName(codec)} probe failed: {lastLine}");
            }
            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Logger.Log("encoder", $"{DisplayName(kind)} {DisplayName(codec)} probe could not run: {ex.Message}");
            return false;
        }
    }
}
