#include "video.h"

#include <stdio.h>
#include <string.h>
#include <errno.h>
#include <stdatomic.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <unistd.h>

#include <switch.h>
#include <SDL.h>

#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libavutil/pixfmt.h>

#include "../network/network.h"
#include "../settings/settings.h"
#include "../common/logger/logger.h"
#include "../common/appstate/appstate.h"
#include "reassembly.h"
#include "videowire.h"
#include "overlay.h"
#include "keyboard.h"

// Hardware H264 decode via NVTEGRA (the Tegra X1's NVDEC engine), through libavcodec's standard
// hwaccel API - devkitPro's ffmpeg portlib is built with --enable-nvtegra (confirmed directly in
// the installed libavutil.a: av_nvtegra_channel_open, ff_hwcontext_type_nvtegra, etc. are present
// as real exported symbols), so this needs no custom FFmpeg build.
//
// Decoded NVTEGRA frames live in Tegra-local hardware memory in NV12 layout and can't be handed
// to SDL2 directly - av_hwframe_transfer_data() reads them back into a normal system-memory NV12
// AVFrame first, which SDL2 renders via SDL_UpdateNVTexture(). This isn't zero-copy (a true
// zero-copy path would render the hardware surface directly via deko3d instead of SDL2, skipping
// this readback) - that's a possible later optimization once this path is proven; the readback
// still moves the actual decode work off the CPU, which is the expensive part.
//
// hw_device_ctx creation is attempted once in videoInit() and reused across reconnects (opening
// an NVDEC hardware channel isn't something to redo on every network hiccup). If it fails for any
// reason, get_format() below just never gets offered AV_PIX_FMT_NVTEGRA and libavcodec falls back
// to its normal software H264 decoder. The encoder sends High profile without B-frames (see
// SolarNX/Capture/VideoEncoder.cs) - CABAC makes that fallback somewhat more CPU-hungry than the
// baseline profile used previously, but the NVTEGRA path is the one that normally runs.

// The stream: SolarNX's own framing (videowire.h) - each H.265 or H.264 frame cut into datagrams with
// Reed-Solomon parity, rebuilt by reassembly.c and handed to libavcodec as one packet. No
// libavformat: there is no container to probe, so the first keyframe decodes the moment it lands.
// In Internet mode transport.c unseals the same datagrams and delivers them to this port on loopback.

#define VIDEO_RECONNECT_DELAY_NS 1000000000ULL // 1s between attempts after a failed setup
#define VIDEO_HEARTBEAT_EVERY_FRAMES 300u       // ~once per 5s at 60fps

// The decode thread reads continuously (see the decode/render split below), so the socket buffer
// only has to absorb a frame's worth of datagrams while one frame decodes - 256KB is several
// keyframes' worth at the PC's pacing.
#define VIDEO_SOCKET_RCVBUF_BYTES 0x40000 // == network.c's cfg.udp_rx_buf_size - see its comment
// recv() timeout - how often the decode thread looks at the stop flag while no video arrives.
#define VIDEO_RECV_TIMEOUT_US 50000
#define VIDEO_BITRATE_WINDOW_NS 2000000000ULL

// The host's configured bitrate (from its SessionConfig - see videoStart) until frames arrive, then
// the measured one; only reported back as telemetry (videoGetMeasuredBitrateKbps) and logged.
#define VIDEO_DEFAULT_BITRATE_KBPS 4000
static int s_lastKnownBitrateKbps = VIDEO_DEFAULT_BITRATE_KBPS;

// Bumped once per runStreamSession() that ended without being asked to (setup failed, socket
// error) - see videoStart()'s loop. Read by input.c via videoGetReconnectCount() to stamp onto the outgoing HID packet; the
// host's AdaptiveBitrateController (SolarNX/Session/AdaptiveBitrateController.cs) diffs this
// against its own last-seen value to detect video instability. Plain word, no locking - see
// network.h's telemetry field doc comment.
static uint32_t s_videoReconnectCount = 0;

// Frames presented, free-running - videoGetFpsForRemote() turns deltas into a ~1s average. Updated
// on the render thread, read from the remote thread; atomic so the read never tears.
static atomic_uint s_framesPresented = 0;

uint32_t videoGetReconnectCount(void)
{
    return (uint32_t)s_videoReconnectCount;
}

uint32_t videoGetFpsForRemote(void)
{
    static u64 lastTick = 0;
    static uint32_t lastCount = 0;
    static uint32_t lastFps = 0;

    uint32_t count = atomic_load(&s_framesPresented);
    u64 now = armGetSystemTick();
    if (lastTick != 0)
    {
        u64 elapsedNs = armTicksToNs(now - lastTick);
        if (elapsedNs >= 1000000000ULL)
        {
            lastFps = (uint32_t)(((u64)(count - lastCount) * 1000000000ULL) / elapsedNs);
            lastTick = now;
            lastCount = count;
        }
    }
    else
    {
        lastTick = now;
        lastCount = count;
    }
    return lastFps;
}

uint32_t videoGetMeasuredBitrateKbps(void)
{
    return (uint32_t)s_lastKnownBitrateKbps;
}

uint32_t videoGetLostFrameCount(void)
{
    return reassemblyStats()->framesLost;
}

uint32_t videoGetRecoveredPacketCount(void)
{
    return reassemblyStats()->shardsRecovered;
}

static SDL_Window *s_window = NULL;
static SDL_Renderer *s_renderer = NULL;
static SDL_Texture *s_texture = NULL;
static int s_textureWidth = 0;
static int s_textureHeight = 0;
static Uint32 s_textureFormat = 0;

// Hot-path log rate limit (texture/format/readback failures can repeat every frame). Each path has
// its own timestamp so one kind of failure doesn't suppress the others; the render paths run on
// the main thread, the readback path on the decode thread - each timestamp is touched by one only.
#define VIDEO_HOT_LOG_INTERVAL_NS 1000000000ULL // at most one line per second
static u64 s_lastTextureFailureLogTick = 0;
static u64 s_lastFormatLogTick = 0;
static u64 s_lastTransferLogTick = 0;

static bool hotLogAllowed(u64 *lastTick)
{
    u64 now = armGetSystemTick();
    if (armTicksToNs(now - *lastTick) < VIDEO_HOT_LOG_INTERVAL_NS)
        return false;
    *lastTick = now;
    return true;
}

static AVBufferRef *s_hwDeviceCtx = NULL;

// Decode-thread -> render-thread handoff of the newest finished frame - see decodeThreadFunc.
static Mutex s_frameMutex;             // guards s_pendingFrame/s_pendingValid/s_pendingTick
static AVFrame *s_pendingFrame = NULL; // newest decoded system-memory frame not yet shown
static bool s_pendingValid = false;
static u64 s_pendingTick = 0;          // its first datagram's arrival (debug overlay latency)

// Debug overlay counters (overlay.h) - collected only while it is active.
static atomic_ullong s_dbgDecodeNs = 0;
static atomic_uint s_dbgDecodeCount = 0;
static atomic_ullong s_dbgLatencyNs = 0;
static atomic_uint s_dbgLatencyCount = 0;
static atomic_uint s_dbgPresents = 0;

void videoTakeDebugCounters(VideoDebugCounters *out)
{
    out->decodeNsSum = atomic_exchange(&s_dbgDecodeNs, 0);
    out->decodeCount = atomic_exchange(&s_dbgDecodeCount, 0);
    out->latencyNsSum = atomic_exchange(&s_dbgLatencyNs, 0);
    out->latencyCount = atomic_exchange(&s_dbgLatencyCount, 0);
    out->presents = atomic_exchange(&s_dbgPresents, 0);
}

bool videoInit(void)
{
    // See logger.h's doc comment on logInstallFfmpegCallback - unifies FFmpeg's own av_log output
    // with logWrite()'s mutex instead of racing it. Also called from audio.c's audioInit(); safe
    // to call from both, idempotent (av_log_set_callback just overwrites the same pointer).
    logInstallFfmpegCallback();

    if (SDL_Init(SDL_INIT_VIDEO) != 0)
    {
        logWrite("video", "SDL_Init failed: %s", SDL_GetError());
        return false;
    }

    // The screen's own resolution - 1920x1080 docked, 1280x720 handheld - so a 1080p stream (the
    // host's automatic resolution when docked) isn't squeezed into 720p first. RESIZABLE: SDL's Switch
    // backend then resizes the window itself when the console goes in or out of the dock (it does
    // only for resizable windows); renderFrame stretches the picture over whatever size it is.
    bool docked = appletGetOperationMode() == AppletOperationMode_Console;
    s_window = SDL_CreateWindow("SolarNX", SDL_WINDOWPOS_CENTERED, SDL_WINDOWPOS_CENTERED,
        docked ? 1920 : 1280, docked ? 1080 : 720, SDL_WINDOW_SHOWN | SDL_WINDOW_RESIZABLE);
    if (s_window == NULL)
    {
        logWrite("video", "SDL_CreateWindow failed: %s", SDL_GetError());
        return false;
    }

    s_renderer = SDL_CreateRenderer(s_window, -1, SDL_RENDERER_ACCELERATED | SDL_RENDERER_PRESENTVSYNC);
    if (s_renderer == NULL)
    {
        logWrite("video", "SDL_CreateRenderer failed: %s", SDL_GetError());
        return false;
    }

    if (!reassemblyInit())
    {
        logWrite("video", "reassembly buffers could not be allocated");
        return false;
    }

    mutexInit(&s_frameMutex);
    s_pendingFrame = av_frame_alloc();
    if (s_pendingFrame == NULL)
    {
        logWrite("video", "av_frame_alloc for the decode->render handoff failed");
        return false;
    }

    int hwResult = av_hwdevice_ctx_create(&s_hwDeviceCtx, AV_HWDEVICE_TYPE_NVTEGRA, NULL, NULL, 0);
    if (hwResult < 0)
    {
        logWrite("video", "NVTEGRA hwaccel unavailable (%d) - falling back to software decode", hwResult);
        s_hwDeviceCtx = NULL;
    }
    else
    {
        logWrite("video", "NVTEGRA hwaccel ready");
    }

    logWrite("video", "SDL2 video ready");
    return true;
}

// (Re)creates the streaming texture only when the decoded frame size or pixel format actually
// changes, instead of trusting a hardcoded resolution/format - the host's Config.cs
// TargetWidth/Height is never actually transmitted on the wire, and whether NVTEGRA hwaccel is
// active can in principle differ session to session, so the decoded AVFrame is the only source of
// truth for both.
static bool ensureTexture(int width, int height, Uint32 sdlFormat)
{
    if (width <= 0 || height <= 0)
    {
        if (hotLogAllowed(&s_lastTextureFailureLogTick))
            logWrite("video", "refusing a %dx%d texture (format %u)", width, height, sdlFormat);
        return false;
    }

    if (s_texture != NULL && width == s_textureWidth && height == s_textureHeight && sdlFormat == s_textureFormat)
        return true;

    // Create the replacement first: destroying the old one up front would leave the screen with no
    // texture at all if the new resolution/format can't be allocated. On failure the old texture
    // stays around (and renderFrame refuses to present this frame).
    SDL_Texture *texture = SDL_CreateTexture(s_renderer, sdlFormat, SDL_TEXTUREACCESS_STREAMING, width, height);
    if (texture == NULL)
    {
        if (hotLogAllowed(&s_lastTextureFailureLogTick))
            logWrite("video", "SDL_CreateTexture failed at %dx%d (format %u): %s", width, height, sdlFormat, SDL_GetError());
        return false;
    }

    if (s_texture != NULL)
        SDL_DestroyTexture(s_texture);
    s_texture = texture;
    s_textureWidth = width;
    s_textureHeight = height;
    s_textureFormat = sdlFormat;
    logWrite("video", "texture (re)created at %dx%d, format %u", width, height, sdlFormat);
    return true;
}

// Renders one decoded software-memory frame (already read back from hardware if it came from
// NVTEGRA - see decodeThreadFunc). Handles the two layouts this app can actually produce: NV12
// from the hwaccel readback, or plain YUV420P from the software decoder fallback. Main thread only
// (SDL). Returns whether the frame was actually presented.
static bool renderFrame(const AVFrame *swFrame, u64 firstDatagramTick)
{
    if (swFrame->width <= 0 || swFrame->height <= 0)
    {
        if (hotLogAllowed(&s_lastTextureFailureLogTick))
            logWrite("video", "dropping a frame with invalid size %dx%d", swFrame->width, swFrame->height);
        return false;
    }

    // Each branch handles its own format only, and an unsupported format is the only thing that
    // logs "unexpected pixel format" - a texture allocation/upload failure is reported separately.
    if (swFrame->format == AV_PIX_FMT_NV12)
    {
        if (!ensureTexture(swFrame->width, swFrame->height, SDL_PIXELFORMAT_NV12))
            return false;
        if (SDL_UpdateNVTexture(s_texture, NULL,
                swFrame->data[0], swFrame->linesize[0],
                swFrame->data[1], swFrame->linesize[1]) != 0)
        {
            if (hotLogAllowed(&s_lastTextureFailureLogTick))
                logWrite("video", "SDL_UpdateNVTexture failed at %dx%d: %s", swFrame->width, swFrame->height, SDL_GetError());
            return false;
        }
    }
    else if (swFrame->format == AV_PIX_FMT_YUV420P)
    {
        if (!ensureTexture(swFrame->width, swFrame->height, SDL_PIXELFORMAT_IYUV))
            return false;
        if (SDL_UpdateYUVTexture(s_texture, NULL,
                swFrame->data[0], swFrame->linesize[0],
                swFrame->data[1], swFrame->linesize[1],
                swFrame->data[2], swFrame->linesize[2]) != 0)
        {
            if (hotLogAllowed(&s_lastTextureFailureLogTick))
                logWrite("video", "SDL_UpdateYUVTexture failed at %dx%d: %s", swFrame->width, swFrame->height, SDL_GetError());
            return false;
        }
    }
    else
    {
        if (hotLogAllowed(&s_lastFormatLogTick))
            logWrite("video", "unexpected pixel format %d (expected NV12 or YUV420P) - dropping frame", swFrame->format);
        return false;
    }

    SDL_RenderClear(s_renderer);
    SDL_RenderCopy(s_renderer, s_texture, NULL, NULL);
    keyboardDraw(s_renderer, swFrame);
    overlayDraw(s_renderer); // debug mode only
    SDL_RenderPresent(s_renderer); // blocks until vblank (PRESENTVSYNC) - fine here, see decodeThreadFunc
    atomic_fetch_add(&s_framesPresented, 1); // remote STATS fps (videoGetFpsForRemote)
    if (overlayActive())
    {
        // Presented = on its way to the screen at this vblank.
        if (firstDatagramTick != 0)
        {
            atomic_fetch_add(&s_dbgLatencyNs, armTicksToNs(armGetSystemTick() - firstDatagramTick));
            atomic_fetch_add(&s_dbgLatencyCount, 1);
        }
        atomic_fetch_add(&s_dbgPresents, 1);
    }
    return true;
}

static enum AVPixelFormat negotiatePixelFormat(AVCodecContext *ctx, const enum AVPixelFormat *pixFmts)
{
    (void)ctx;
    for (const enum AVPixelFormat *p = pixFmts; *p != AV_PIX_FMT_NONE; p++)
    {
        if (*p == AV_PIX_FMT_NVTEGRA)
            return *p;
    }
    return pixFmts[0]; // no NVTEGRA offered (hwaccel unavailable) - take the software format
}

// The main loop pumps applet messages (HOME, close requests) while it waits for frames - at most
// every 50ms, since appMainLoop() is an IPC round-trip.
#define VIDEO_INTERRUPT_POLL_NS 50000000ULL
static u64 s_lastAppletPollTick = 0;

// Rate-limited appMainLoop() - main thread only (appMainLoop() refuses to touch the applet queue
// off it, see common/appstate).
static bool pumpAppletRateLimited(void)
{
    u64 now = armGetSystemTick();
    if (armTicksToNs(now - s_lastAppletPollTick) < VIDEO_INTERRUPT_POLL_NS)
        return appIsRunning();

    s_lastAppletPollTick = now;
    return appMainLoop();
}

// Set by the main thread to make the decode thread give up - checked between recv() timeouts.
static atomic_bool s_decodeStop = false;

// Decode thread vs. render (main) thread split.
//
// Confirmed live (nxlink log, 13:37): in Big Picture the client decoded and showed a steady 60fps
// with zero UDP overruns, but as soon as a game was running it fell to ~43fps and libavformat
// logged ~100 "Circular buffer overrun" per second - video datagrams dropped on the Switch itself,
// which is the "water running down glass, then clean again" artifact. One thread used to do it
// all in sequence - read, decode, NVTEGRA readback, texture upload and SDL_RenderPresent with
// VSYNC. Present blocks until the next vblank, so whenever a (heavier, in-game) frame's work
// didn't fit in one 16.7ms refresh it waited for the one after, the effective rate dropped
// towards 30fps, and nothing read the socket in the meantime. Enlarging the receive buffer could
// only delay that overflow: the deficit was continuous, not a burst.
//
// Now the decode thread never waits on the display: it reads/decodes/reads back continuously and
// keeps only the newest finished frame in s_pendingFrame; the main thread presents whatever is
// newest at each vsync and frames it never got to are simply superseded (every frame is still
// decoded - H.264 needs them as references - just not every frame is shown).
#define VIDEO_DECODE_THREAD_STACK_SIZE 0x100000
// One step below the main thread's 0x2C, on the same core (MAIN_THREAD_CORE in main.c): the main
// thread spends nearly all its time blocked in Present/sleep, and when a vblank arrives it should
// preempt the decode thread's CPU-side readback rather than queue behind it.
#define VIDEO_DECODE_THREAD_PRIORITY   0x2D
#define VIDEO_DECODE_THREAD_CORE       1
#define VIDEO_RENDER_IDLE_SLEEP_NS     1000000ULL // 1ms - main thread poll while no new frame is ready

typedef struct
{
    int socket;
    bool internet; // the path the reassembly window was set up for at the start
} DecodeJob;

static atomic_uint s_framesDecoded = 0;
static atomic_bool s_decodeEnded = false; // decode thread -> main: socket failed, set up again

// Decode-thread-local recovery state (this module only ever runs one decode thread); reset at the
// start of every decodeThreadFunc run.
#define VIDEO_DECODER_STALL_NS 2000000000ULL // 2s with no decoded frame
#define VIDEO_DATA_FLOWING_NS  500000000ULL  // a datagram this recently = the host is still sending
#define VIDEO_WATCHDOG_STRIKES 3
static u64 s_lastDecodedTick = 0;    // last frame actually decoded/read back
static u64 s_lastDatagramTick = 0;   // last datagram received (the watchdog's "data is flowing" check)
static u64 s_lastWatchdogLogTick = 0;
static int s_consecutiveTransferFailures = 0;
static int s_consecutiveWatchdogStrikes = 0;
static bool s_decoderReopenNeeded = false; // set by the watchdog / readback failures, handled by the loop

// Hands one decoded frame (read back from NVTEGRA first if needed) to the render thread. Tracks the
// readback-failure streak: three in a row asks decodeThreadFunc to reopen the decoder.
static void publishDecodedFrame(AVFrame *frame, AVFrame *swFrame, u64 firstTick, bool measure, u64 decodeStart)
{
    AVFrame *displayable = frame;
    if (frame->format == AV_PIX_FMT_NVTEGRA)
    {
        // Deliberately NOT pre-allocating swFrame with 256-byte alignment (tried live:
        // it does make av_hwframe_transfer_data take a faster path - the "Frame
        // address/pitch not aligned to 256, falling back to cpu transfer" log line
        // disappeared entirely - but that faster path was confirmed live to bring real
        // instability with it: video glitches, then total loss of HID input on a
        // completely separate, dedicated core, which points at broader system
        // instability rather than a video-only rendering glitch. This experimental
        // hwaccel's internals aren't documented or debuggable from here (mailing-list
        // patches, no source access to the actual transfer implementation) - reverted
        // to the slower but proven-stable CPU-copy fallback rather than chase
        // instability inside code neither of us can step through. The auto-allocated
        // (unaligned) buffer below is what reliably takes that slow-but-stable path.
        // Kept on this thread (the one that decoded the frame), not moved to the
        // render thread, for the same reason: don't find out the hard way whether
        // NVTEGRA's transfer tolerates a different thread.
        if (av_hwframe_transfer_data(swFrame, frame, 0) < 0)
        {
            av_frame_unref(swFrame); // don't let a half-filled readback buffer linger
            av_frame_unref(frame);
            s_consecutiveTransferFailures++;
            if (s_consecutiveTransferFailures >= 3)
            {
                // Repeated readback failures: same recovery as the watchdog - a fresh decoder plus
                // a keyframe, since the reopened one must not start mid-GOP.
                s_decoderReopenNeeded = true;
                reassemblyRequestKeyframe();
            }
            if (hotLogAllowed(&s_lastTransferLogTick))
                logWrite("video", "av_hwframe_transfer_data failed (%d in a row) - dropping frame", s_consecutiveTransferFailures);
            return;
        }
        s_consecutiveTransferFailures = 0;
        displayable = swFrame;
    }

    atomic_fetch_add(&s_framesDecoded, 1);
    if (measure)
    {
        atomic_fetch_add(&s_dbgDecodeNs, armTicksToNs(armGetSystemTick() - decodeStart));
        atomic_fetch_add(&s_dbgDecodeCount, 1);
    }

    mutexLock(&s_frameMutex);
    av_frame_unref(s_pendingFrame); // an older frame the display never got to is superseded
    av_frame_move_ref(s_pendingFrame, displayable);
    s_pendingValid = true;
    s_pendingTick = firstTick;
    mutexUnlock(&s_frameMutex);

    av_frame_unref(frame);
    av_frame_unref(swFrame);

    // A frame made it through: the decoder isn't wedged (see decoderWatchdog).
    s_lastDecodedTick = armGetSystemTick();
    s_consecutiveWatchdogStrikes = 0;
}

// Decodes one reassembled frame and hands the newest picture to the render thread.
static void decodeFrame(AVCodecContext *codecCtx, AVPacket *packet, AVFrame *frame, AVFrame *swFrame,
    const ReassembledFrame *assembled)
{
    bool measure = overlayActive();
    u64 decodeStart = measure ? armGetSystemTick() : 0;
    packet->data = (uint8_t *)assembled->data; // not reference-counted: libavcodec copies it
    packet->size = (int)assembled->size;
    packet->flags = assembled->keyframe ? AV_PKT_FLAG_KEY : 0;

    int sendResult = avcodec_send_packet(codecCtx, packet);
    if (sendResult == AVERROR(EAGAIN))
    {
        // EAGAIN means "the decoder still has output queued", not a damaged packet: drain it and
        // retry the send instead of dropping this frame and forcing a keyframe (which used to lose
        // a whole frame every time the decoder's output queue was full).
        while (avcodec_receive_frame(codecCtx, frame) == 0)
            publishDecodedFrame(frame, swFrame, assembled->firstTick, measure, decodeStart);
        sendResult = avcodec_send_packet(codecCtx, packet);
    }
    if (sendResult < 0)
    {
        // Only a real send error means whatever the decoder would make of the next frames until a
        // keyframe would be garbage.
        reassemblyRequestKeyframe();
        return;
    }

    while (avcodec_receive_frame(codecCtx, frame) == 0)
        publishDecodedFrame(frame, swFrame, assembled->firstTick, measure, decodeStart);
}

// If datagrams keep arriving but the decoder has produced nothing for 2s and we are not already
// recovering from a loss (s_needKeyframe), it is wedged on a reference NVTEGRA couldn't recover
// from: flush it and ask for a keyframe. Three strikes in a row (no frame in between) reopen the
// decoder - handled by decodeThreadFunc. Called from the recv-timeout path, decode thread only.
static void decoderWatchdog(AVCodecContext *codecCtx)
{
    u64 now = armGetSystemTick();
    if (armTicksToNs(now - s_lastDatagramTick) > VIDEO_DATA_FLOWING_NS)
        return; // nothing arriving - a network stall, not the decoder
    if (armTicksToNs(now - s_lastDecodedTick) < VIDEO_DECODER_STALL_NS)
        return;
    if (reassemblyNeedsKeyframe())
        return; // already recovering from a loss - a keyframe is on its way

    avcodec_flush_buffers(codecCtx);
    reassemblyRequestKeyframe();
    s_lastDecodedTick = now; // give the next keyframe another 2s before the next strike
    s_consecutiveWatchdogStrikes++;
    if (hotLogAllowed(&s_lastWatchdogLogTick))
        logWrite("video", "no decoded frame for 2s while data is arriving - flushed decoder, requested keyframe (strike %d/%d)",
            s_consecutiveWatchdogStrikes, VIDEO_WATCHDOG_STRIKES);
    if (s_consecutiveWatchdogStrikes >= VIDEO_WATCHDOG_STRIKES)
    {
        s_consecutiveWatchdogStrikes = 0;
        s_decoderReopenNeeded = true;
    }
}

static AVCodecContext *openDecoder(enum AVCodecID codecId);

// Rebuilds the decoder from scratch (and, optionally, the NVTEGRA device) - the recovery step for a
// decoder that stopped producing output or repeated readback failures. Callers own oldCtx.
static AVCodecContext *reopenDecoder(AVCodecContext *oldCtx, enum AVCodecID codecId, bool recreateHw)
{
    avcodec_free_context(&oldCtx);
    if (recreateHw && s_hwDeviceCtx != NULL)
    {
        av_buffer_unref(&s_hwDeviceCtx);
        int hwResult = av_hwdevice_ctx_create(&s_hwDeviceCtx, AV_HWDEVICE_TYPE_NVTEGRA, NULL, NULL, 0);
        if (hwResult < 0)
        {
            logWrite("video", "NVTEGRA hwaccel reopen failed (%d) - falling back to software decode", hwResult);
            s_hwDeviceCtx = NULL;
        }
    }
    return openDecoder(codecId);
}

// Whether a new stream's first keyframe has the size the decoder already runs at (read from its SPS
// before decoding). False when it can't be told.
static bool sameSizeAsDecoder(const AVCodecContext *codecCtx, const ReassembledFrame *assembled)
{
    AVCodecParserContext *parser = av_parser_init(codecCtx->codec_id);
    AVCodecContext *scratch = avcodec_alloc_context3(avcodec_find_decoder(codecCtx->codec_id));
    bool same = false;
    if (parser != NULL && scratch != NULL)
    {
        uint8_t *out = NULL;
        int outSize = 0;
        parser->flags |= PARSER_FLAG_COMPLETE_FRAMES;
        av_parser_parse2(parser, scratch, &out, &outSize, assembled->data, (int)assembled->size,
            AV_NOPTS_VALUE, AV_NOPTS_VALUE, 0);
        same = parser->width > 0 && parser->width == codecCtx->width && parser->height == codecCtx->height;
    }
    if (parser != NULL)
        av_parser_close(parser);
    avcodec_free_context(&scratch);
    return same;
}

static void decodeThreadFunc(void *arg)
{
    const DecodeJob *job = (const DecodeJob *)arg;
    // Opened for the codec of the first frame, and again whenever it changes (the PC switched
    // between H.265 and H.264 - a restart with another encoder): the flag in every datagram says.
    AVCodecContext *codecCtx = NULL;
    AVPacket *packet = av_packet_alloc();
    AVFrame *frame = av_frame_alloc();
    AVFrame *swFrame = av_frame_alloc(); // readback target for NVTEGRA frames only
    // Room for more than a valid datagram, so an oversized one shows up as the wrong length.
    static uint8_t datagram[VIDEO_WIRE_DATAGRAM_SIZE + 64];

    // Fresh recovery state for this session.
    s_lastDecodedTick = armGetSystemTick();
    s_lastDatagramTick = armGetSystemTick();
    s_lastWatchdogLogTick = 0;
    s_consecutiveTransferFailures = 0;
    s_consecutiveWatchdogStrikes = 0;
    s_decoderReopenNeeded = false;
    uint32_t decoderGeneration = reassemblyGeneration();
    bool internet = job->internet; // the path the reassembly window is set up for

    u64 windowStart = armGetSystemTick();
    u64 windowBytes = 0;

    if (packet == NULL || frame == NULL || swFrame == NULL)
    {
        logWrite("video", "decode thread: frame/packet allocation failed");
    }
    else
    {
        while (!atomic_load(&s_decodeStop) && appIsRunning())
        {
            // The watchdog (or three readback failures) asked for a fresh decoder: do it before
            // reading more. The NVTEGRA device is recreated too, in case the channel itself went bad.
            if (s_decoderReopenNeeded && codecCtx != NULL)
            {
                s_decoderReopenNeeded = false;
                codecCtx = reopenDecoder(codecCtx, codecCtx->codec_id, true);
                decoderGeneration = reassemblyGeneration();
                if (codecCtx == NULL)
                    break;
            }

            ReassembledFrame assembled;
            bool have;
            ssize_t length = recv(job->socket, datagram, sizeof(datagram), 0);
            if (length < 0)
            {
                if (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR)
                {
                    // The recv timeout: the only place the time-based reassembly expiry and the
                    // decoder watchdog get a chance to run while no datagrams are arriving.
                    if (codecCtx != NULL)
                        decoderWatchdog(codecCtx);
                    have = reassemblyTick(&assembled);
                }
                else
                {
                    logWrite("video", "recv failed (errno %d) after %u frames decoded", errno, atomic_load(&s_framesDecoded));
                    break;
                }
            }
            else
            {
                s_lastDatagramTick = armGetSystemTick(); // data is flowing - for the watchdog
                // Auto mode: the next session may use the other path while this stream stays open.
                if (networkSessionIsInternet() != internet)
                {
                    internet = !internet;
                    reassemblyReset(internet);
                }
                have = reassemblyPush(datagram, (size_t)length, &assembled);
            }

            bool noDecoder = false;
            // One datagram can finish two frames (a late older one with the next one already
            // waiting) - decode them in order.
            for (; have; have = reassemblyNext(&assembled))
            {
                windowBytes += assembled.size;
                u64 now = armGetSystemTick();
                u64 elapsedNs = armTicksToNs(now - windowStart);
                if (elapsedNs >= VIDEO_BITRATE_WINDOW_NS)
                {
                    s_lastKnownBitrateKbps = (int)(windowBytes * 8ULL * 1000000ULL / elapsedNs);
                    windowStart = now;
                    windowBytes = 0;
                }

                enum AVCodecID codecId = assembled.hevc ? AV_CODEC_ID_HEVC : AV_CODEC_ID_H264;
                uint32_t generation = reassemblyGeneration();
                if (codecCtx == NULL || codecCtx->codec_id != codecId)
                {
                    avcodec_free_context(&codecCtx);
                    codecCtx = openDecoder(codecId);
                    decoderGeneration = generation;
                    noDecoder = codecCtx == NULL;
                    if (noDecoder)
                        break;
                }
                else if (decoderGeneration != generation && assembled.keyframe)
                {
                    // The first keyframe of a new stream (reassembly bumps the generation on reset
                    // or a detected encoder restart). Only a new size (dock/undock) needs a fresh
                    // decoder - NVTEGRA may not survive a size change inside one context.
                    // Otherwise it is kept: reopening it was a visible hitch on every restart.
                    decoderGeneration = generation;
                    if (sameSizeAsDecoder(codecCtx, &assembled))
                        logWrite("video", "stream restarted at %dx%d - decoder kept", codecCtx->width, codecCtx->height);
                    else
                    {
                        avcodec_free_context(&codecCtx);
                        codecCtx = openDecoder(codecId);
                        noDecoder = codecCtx == NULL;
                        if (noDecoder)
                            break;
                    }
                }

                decodeFrame(codecCtx, packet, frame, swFrame, &assembled);
            }
            if (noDecoder)
                break; // nothing to decode with - runStreamSession sets up again
        }
    }

    avcodec_free_context(&codecCtx);
    av_frame_free(&swFrame);
    av_frame_free(&frame);
    av_packet_free(&packet);
    atomic_store(&s_decodeEnded, true);
}

static int openVideoSocket(void)
{
    int sock = socket(AF_INET, SOCK_DGRAM, 0);
    if (sock < 0)
    {
        logWrite("video", "socket failed (errno %d)", errno);
        return -1;
    }

    int rcvbuf = VIDEO_SOCKET_RCVBUF_BYTES;
    setsockopt(sock, SOL_SOCKET, SO_RCVBUF, &rcvbuf, sizeof(rcvbuf));
    struct timeval timeout = { .tv_sec = 0, .tv_usec = VIDEO_RECV_TIMEOUT_US };
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));

    struct sockaddr_in local;
    memset(&local, 0, sizeof(local));
    local.sin_family = AF_INET;
    local.sin_addr.s_addr = htonl(INADDR_ANY);
    local.sin_port = htons(SOLARNX_VIDEO_PORT);
    if (bind(sock, (struct sockaddr *)&local, sizeof(local)) < 0)
    {
        logWrite("video", "bind to port %d failed (errno %d)", SOLARNX_VIDEO_PORT, errno);
        close(sock);
        return -1;
    }
    return sock;
}

static AVCodecContext *openDecoder(enum AVCodecID codecId)
{
    const AVCodec *decoder = avcodec_find_decoder(codecId);
    if (decoder == NULL)
    {
        logWrite("video", "no decoder for codec id %d", (int)codecId);
        return NULL;
    }

    AVCodecContext *codecCtx = avcodec_alloc_context3(decoder);
    if (codecCtx == NULL)
    {
        logWrite("video", "decoder context allocation failed");
        return NULL;
    }
    // Every frame goes out as soon as it is decoded - the stream has no B-frames to reorder.
    // Decoded on NVTEGRA either way (H.264 High and H.265 Main, both 8-bit NV12).
    codecCtx->flags |= AV_CODEC_FLAG_LOW_DELAY;

    if (s_hwDeviceCtx != NULL)
    {
        codecCtx->hw_device_ctx = av_buffer_ref(s_hwDeviceCtx);
        codecCtx->get_format = negotiatePixelFormat;
    }

    if (avcodec_open2(codecCtx, decoder, NULL) < 0)
    {
        logWrite("video", "avcodec_open2 failed");
        avcodec_free_context(&codecCtx);
        return NULL;
    }

    logWrite("video", "decoder ready - %s (%s)", decoder->name, s_hwDeviceCtx != NULL ? "NVTEGRA hwaccel" : "software");
    return codecCtx;
}

// One receive-decode-render cycle; returns when the player goes back to the menu, the app is
// exiting, or the socket failed - the caller (videoStart) decides whether to set up again.
static void runStreamSession(void)
{
    atomic_store(&s_decodeStop, false);
    atomic_store(&s_decodeEnded, false);
    atomic_store(&s_framesDecoded, 0);

    int sock = openVideoSocket();
    if (sock < 0)
        return;

    DecodeJob job = { sock, networkSessionIsInternet() };
    reassemblyReset(job.internet);
    Thread decodeThread;
    if (R_FAILED(threadCreate(&decodeThread, decodeThreadFunc, &job, NULL,
            VIDEO_DECODE_THREAD_STACK_SIZE, VIDEO_DECODE_THREAD_PRIORITY, VIDEO_DECODE_THREAD_CORE)))
    {
        logWrite("video", "failed to create decode thread");
        close(sock);
        return;
    }
    if (R_FAILED(threadStart(&decodeThread)))
    {
        logWrite("video", "failed to start decode thread");
        threadClose(&decodeThread);
        close(sock);
        return;
    }

    AVFrame *displayFrame = av_frame_alloc();
    u32 framesShown = 0;

    while (displayFrame != NULL && !atomic_load(&s_decodeEnded) && !appMenuRequested() && pumpAppletRateLimited())
    {
        SDL_Event event;
        while (SDL_PollEvent(&event)) { /* no input handling yet - see input.c */ }

        bool haveFrame = false;
        u64 frameTick = 0;
        mutexLock(&s_frameMutex);
        if (s_pendingValid)
        {
            av_frame_move_ref(displayFrame, s_pendingFrame);
            s_pendingValid = false;
            frameTick = s_pendingTick;
            haveFrame = true;
        }
        mutexUnlock(&s_frameMutex);

        if (!haveFrame)
        {
            svcSleepThread(VIDEO_RENDER_IDLE_SLEEP_NS);
            continue;
        }

        if (renderFrame(displayFrame, frameTick) && ++framesShown % VIDEO_HEARTBEAT_EVERY_FRAMES == 0)
        {
            const ReassemblyStats *stats = reassemblyStats();
            logWrite("video", "%u frames shown, %u decoded, %d kbps; since start: %u packets rebuilt from parity, %u frames lost, %u skipped waiting for a keyframe, %u datagrams too late",
                framesShown, atomic_load(&s_framesDecoded), s_lastKnownBitrateKbps,
                stats->shardsRecovered, stats->framesLost, stats->framesSkipped, stats->datagramsLate);
        }
        av_frame_unref(displayFrame);
    }

    // The decode thread notices within one recv() timeout.
    atomic_store(&s_decodeStop, true);
    threadWaitForExit(&decodeThread);
    threadClose(&decodeThread);
    close(sock);

    mutexLock(&s_frameMutex);
    av_frame_unref(s_pendingFrame);
    s_pendingValid = false;
    mutexUnlock(&s_frameMutex);
    av_frame_free(&displayFrame);
}

bool videoStart(void)
{
    if (s_renderer == NULL)
    {
        logWrite("video", "videoStart() called before videoInit() succeeded");
        return false;
    }

    // Also returns (true) when the player asked to go back to the menu - main.c takes it from there.
    while (!appMenuRequested() && appMainLoop())
    {
        // Blocks (briefly, only before the very first session ever) until the host's real
        // BitrateKbps is known - see s_lastKnownBitrateKbps's doc comment.
        SolarNxSessionConfig sessionConfig;
        if (networkWaitForSessionConfig(&sessionConfig) && sessionConfig.videoBitrateKbps > 0)
            s_lastKnownBitrateKbps = (int)sessionConfig.videoBitrateKbps;

        logWrite("video", "waiting for video on port %d (host bitrate %d kbps)...", SOLARNX_VIDEO_PORT, s_lastKnownBitrateKbps);
        runStreamSession();
        if (!appIsRunning() || appMenuRequested())
            break; // interrupted on purpose (exit / back to menu) - not a reconnect, and no point waiting 1s first
        s_videoReconnectCount++;
        svcSleepThread(VIDEO_RECONNECT_DELAY_NS);
    }

    return true;
}

void videoExit(void)
{
    overlayExit(); // its font belongs to this renderer
    if (s_texture != NULL) { SDL_DestroyTexture(s_texture); s_texture = NULL; }
    if (s_renderer != NULL) { SDL_DestroyRenderer(s_renderer); s_renderer = NULL; }
    if (s_window != NULL) { SDL_DestroyWindow(s_window); s_window = NULL; }
    if (s_hwDeviceCtx != NULL) { av_buffer_unref(&s_hwDeviceCtx); }
    av_frame_free(&s_pendingFrame);
    reassemblyExit();
    SDL_Quit();
}
