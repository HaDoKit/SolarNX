#include "audio.h"

#include <stdio.h>
#include <string.h>
#include <malloc.h>

#include <switch.h>
#include <opus/opus.h>

#include <errno.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <unistd.h>

#include "../network/network.h"
#include "../transport/transport.h"
#include "../settings/settings.h"
#include "../common/logger/logger.h"
#include "../common/appstate/appstate.h"

// Wire format (see SolarNX/Audio/RtpPacketizer.cs, RtpPacketizer.Wrap): a 12-byte RTP-like header
// (V=2,P=0,X=0,CC=0; PT; u16 BE seq; u32 BE timestamp; u32 BE SSRC), followed by a 2-byte
// big-endian length prefix - NOT part of real RTP, a deliberate deviation the host's own comment
// explains (it exists for a receiver that might see several units coalesced into one read) - then
// the raw Opus frame. On this side, a plain UDP socket (not libavformat/avio - see below) means
// each recv() already returns exactly one datagram = exactly one such unit, so there's nothing to
// walk or reassemble.
#define RTP_HEADER_SIZE        12
#define RTP_LENGTH_PREFIX_SIZE 2
#define RTP_UNIT_HEADER_SIZE   (RTP_HEADER_SIZE + RTP_LENGTH_PREFIX_SIZE)
#define RTP_SEQ_OFFSET         2

// Matches AudioCaptureSender.cs: AudioSampleRate=48000, AudioChannels=2, FrameDurationMs=20.
#define AUDIO_SAMPLE_RATE       48000
#define AUDIO_CHANNELS          2
#define AUDIO_FRAME_DURATION_MS 20
#define AUDIO_SAMPLES_PER_FRAME (AUDIO_SAMPLE_RATE * AUDIO_FRAME_DURATION_MS / 1000) // 960

// One datagram = one RTP-ish unit; a 20ms Opus stereo frame at this app's 128kbps target is a few
// hundred bytes at most (see AudioCaptureSender.cs's OpusBitrateBps) - generous headroom, not a
// tight worst case.
#define AUDIO_DATAGRAM_BUFFER_SIZE 2048

#define AUDIO_RECV_TIMEOUT_US         200000 // 200ms - just for periodic appIsRunning() checks
#define AUDIO_MAX_PLC_FRAMES_PER_GAP  10       // bridge up to 200ms of loss with PLC; longer is a real dropout, reset instead

#define AUDIO_RECONNECT_DELAY_NS     1000000000ULL // 1s
#define AUDIO_HEARTBEAT_EVERY_FRAMES 250u           // ~5s at 50 frames/s (20ms frames)

#define AUDIO_RCVBUF_SIZE            65536    // room for the ~330kbit/s redundant stream - see runStreamSession
#define AUDIO_WATCHDOG_TIMEOUT_NS    3000000000ULL // 3s without a datagram means the stream stalled
#define AUDIO_SUBMIT_WAIT_MS         25       // bounded wait for a free audout slot - absorbs micro-jitter, not backlog

// Playback takes datagrams only as fast as it plays them, so a burst after a network stall never
// drains by itself. Left in the socket it filled all 64KB, the OS dropped new datagrams, and the
// PLC for each hole (time without reading) made the next hole one buffer-length later. So the
// socket is emptied into this queue, and a backlog above MAX frames is cut back to KEEP.
#define AUDIO_QUEUE_CAPACITY         64
#define AUDIO_BACKLOG_MAX_FRAMES     10       // 200ms
#define AUDIO_BACKLOG_KEEP_FRAMES    4        // 80ms

// No level-based drift-drop controller: a completely full audout queue (all 4 slots in flight,
// 80ms buffered) is the NORMAL steady state of a healthy stream. Dropping at level 4 fired every
// 500ms and discarded ~4% of the audio continuously, which was audible as crackle. A backlog of
// received datagrams is a different thing and is bounded by trimBacklog.
#define AUDIO_LOG_RATE_LIMIT_NS             1000000000ULL // hot-path logs at most once per second
#define AUDIO_LOG_EVERY_EVENTS              50u

// RTP-like header fields (see the wire-format comment above).
#define AUDIO_RTP_PAYLOAD_TYPE  97
#define AUDIO_TIMESTAMP_OFFSET  4
#define AUDIO_SSRC_OFFSET       8
#define AUDIO_RTP_CLOCK_RATE    48000
#define AUDIO_TIMESTAMP_JUMP_TICKS (5 * AUDIO_RTP_CLOCK_RATE) // 5s at Opus's mandated 48kHz RTP clock

#define AUDIO_OUT_BUFFER_COUNT      4
#define AUDIO_OUT_BUFFER_DATA_SIZE  (AUDIO_SAMPLES_PER_FRAME * AUDIO_CHANNELS * (int)sizeof(s16))
#define AUDIO_OUT_BUFFER_SIZE       ((AUDIO_OUT_BUFFER_DATA_SIZE + 0xFFF) & ~0xFFF)

static OpusDecoder *s_opusDecoder = NULL;
static bool s_audoutReady = false;

// See audio.h's doc comment on the getters below - fed to the host as link-quality telemetry.
static uint32_t s_audioReconnectCount = 0;
static uint32_t s_audioConcealedFrameCount = 0;

uint32_t audioGetReconnectCount(void)
{
    return s_audioReconnectCount;
}

uint32_t audioGetConcealedFrameCount(void)
{
    return s_audioConcealedFrameCount;
}

// Live playback applies in every mode now (Wi-Fi used to keep playing late/duplicate frames
// backwards): a datagram behind the last one played was already concealed or is a duplicate, so
// replaying it only adds delay. submitPcm waits only a bounded 25ms for a slot, so a post-stall
// burst can't park the stall's delay in the out queue.
static uint32_t s_audioDroppedLate = 0;
static uint32_t s_audioDuplicates = 0; // redundant copies of the last played frame - expected, not a fault
static uint32_t s_audioDroppedBacklog = 0;
static uint32_t s_audioDroppedInvalid = 0;
static uint32_t s_driftDropped = 0;

static u64 s_lastDataTick = 0; // updated on every received datagram; read by the watchdog/heartbeat

typedef struct
{
    int length;
    uint8_t data[AUDIO_DATAGRAM_BUFFER_SIZE];
} AudioDatagram;

static AudioDatagram s_queue[AUDIO_QUEUE_CAPACITY]; // audio thread only
static uint32_t s_audioReceived = 0;
static uint32_t s_audioTrimmed = 0; // frames skipped to stay live
static int s_audioQueuePeak = 0;    // since the last heartbeat

// Per-category throttles for packet-hot-path logging.
typedef struct
{
    u64 lastTick;
    uint32_t count;
} AudioLogThrottle;

static bool audioLogThrottleAllow(AudioLogThrottle *t)
{
    t->count++;
    u64 now = armGetSystemTick();
    if (t->lastTick == 0 || (t->count % AUDIO_LOG_EVERY_EVENTS) == 0 ||
        armTicksToNs(now - t->lastTick) >= AUDIO_LOG_RATE_LIMIT_NS)
    {
        t->lastTick = now;
        return true;
    }
    return false;
}

static AudioLogThrottle s_lateLog;
static AudioLogThrottle s_gapLog;
static AudioLogThrottle s_opusFailLog;
static AudioLogThrottle s_rtpInvalidLog;
static AudioLogThrottle s_streamRestartLog;
static AudioLogThrottle s_backlogLog;

static AudioOutBuffer s_outBuffers[AUDIO_OUT_BUFFER_COUNT];
static u8 *s_outBufferData[AUDIO_OUT_BUFFER_COUNT];
static bool s_outBufferInFlight[AUDIO_OUT_BUFFER_COUNT];

// Per-session stream tracking: sequence state plus the SSRC/timestamp used to notice a host-side
// stream restart (new SSRC, or a >5s jump in the 48kHz timestamp) so a restarted stream resyncs
// instead of looking like a huge loss/reorder.
typedef struct
{
    bool haveLastSeq;
    u16 lastSeq;
    bool haveStreamRef;
    u32 lastSsrc;
    u32 lastTimestamp;
} AudioStreamState;

static int audioInFlightLevel(void)
{
    int level = 0;
    for (int i = 0; i < AUDIO_OUT_BUFFER_COUNT; i++)
        if (s_outBufferInFlight[i])
            level++;
    return level;
}

// Remote control STATS (control/remote.c). Same plain-word reads as the getters above; the in-flight
// level is a snapshot of the audout slots and is allowed to be momentarily stale.
void audioGetRemoteStats(uint32_t *inflight, uint32_t *late, uint32_t *backlog,
                         uint32_t *concealed, uint32_t *driftDropped, uint32_t *reconnects)
{
    if (inflight != NULL)
        *inflight = (uint32_t)audioInFlightLevel();
    if (late != NULL)
        *late = s_audioDroppedLate;
    if (backlog != NULL)
        *backlog = s_audioDroppedBacklog;
    if (concealed != NULL)
        *concealed = s_audioConcealedFrameCount;
    if (driftDropped != NULL)
        *driftDropped = s_driftDropped;
    if (reconnects != NULL)
        *reconnects = s_audioReconnectCount;
}

static void dropInvalidDatagram(void)
{
    s_audioDroppedInvalid++;
    if (audioLogThrottleAllow(&s_rtpInvalidLog))
        logWrite("audio", "dropped non-audio/invalid RTP datagram (%u so far)", s_audioDroppedInvalid);
}

bool audioInit(void)
{
    // See logger.h's doc comment on logInstallFfmpegCallback - unifies FFmpeg's own av_log output
    // with logWrite()'s mutex instead of racing it. Kept even though audio.c no longer uses
    // libavformat itself (see runStreamSession) - video.c still does.
    logInstallFfmpegCallback();

    if (R_FAILED(audoutInitialize()))
    {
        logWrite("audio", "audoutInitialize failed");
        return false;
    }

    if (R_FAILED(audoutStartAudioOut()))
    {
        logWrite("audio", "audoutStartAudioOut failed");
        return false;
    }
    s_audoutReady = true;

    for (int i = 0; i < AUDIO_OUT_BUFFER_COUNT; i++)
    {
        s_outBufferData[i] = (u8 *)memalign(0x1000, AUDIO_OUT_BUFFER_SIZE);
        if (s_outBufferData[i] == NULL)
        {
            logWrite("audio", "failed to allocate audout buffer %d", i);
            return false;
        }
        memset(s_outBufferData[i], 0, AUDIO_OUT_BUFFER_SIZE);
        s_outBufferInFlight[i] = false;
    }

    int opusError = OPUS_OK;
    s_opusDecoder = opus_decoder_create(AUDIO_SAMPLE_RATE, AUDIO_CHANNELS, &opusError);
    if (s_opusDecoder == NULL || opusError != OPUS_OK)
    {
        logWrite("audio", "opus_decoder_create failed: %s", opus_strerror(opusError));
        return false;
    }

    logWrite("audio", "audout ready (%uHz, %u ch), opus decoder ready",
        audoutGetSampleRate(), audoutGetChannelCount());
    return true;
}

// Reclaims any audout buffers that finished playing (clears their in-flight flag). Shared by the
// initial submit attempt and the bounded-wait loop below.
static void reclaimReleasedBuffers(void)
{
    AudioOutBuffer *released = NULL;
    u32 releasedCount = 0;
    audoutGetReleasedAudioOutBuffer(&released, &releasedCount);
    for (AudioOutBuffer *b = released; b != NULL; b = b->next)
    {
        for (int i = 0; i < AUDIO_OUT_BUFFER_COUNT; i++)
            if (&s_outBuffers[i] == b)
                s_outBufferInFlight[i] = false;
    }
}

static int findFreeSlot(void)
{
    for (int i = 0; i < AUDIO_OUT_BUFFER_COUNT; i++)
        if (!s_outBufferInFlight[i])
            return i;
    return -1;
}

// Reclaims any audout buffers that finished playing, then submits pcm for playback in a free
// slot. Bounded wait, not non-blocking and not unbounded: under CPU load this thread can be
// scheduled a few ms late while the queue is momentarily full, and dropping the frame immediately
// produced short ~20ms holes that real hardware hears as a crackly/loose-jack stutter. So wait up
// to AUDIO_SUBMIT_WAIT_MS (a hair over one 20ms frame) for a slot to free, then drop rather than
// sleep further - waiting without a bound is what used to convert a network stall into permanent
// playback delay (each held-back datagram waited its turn in the queue).
static bool submitPcm(const s16 *pcm, u32 sampleCount)
{
    reclaimReleasedBuffers();
    int slot = findFreeSlot();

    for (int waitedMs = 0; slot < 0 && waitedMs < AUDIO_SUBMIT_WAIT_MS; waitedMs++)
    {
        svcSleepThread(1000000ULL); // 1ms
        reclaimReleasedBuffers();
        slot = findFreeSlot();
    }

    if (slot < 0)
    {
        s_audioDroppedBacklog++;
        if (audioLogThrottleAllow(&s_backlogLog))
            logWrite("audio", "playback queue full after %dms - dropping to stay live (%u so far)",
                AUDIO_SUBMIT_WAIT_MS, s_audioDroppedBacklog);
        return false;
    }

    size_t dataSize = (size_t)sampleCount * AUDIO_CHANNELS * sizeof(s16);
    memcpy(s_outBufferData[slot], pcm, dataSize);
    // CPU writes to this buffer aren't guaranteed visible to the audio service until
    // flushed - matches the devkitPro hwopus-decoder example's use of the same call
    // before handing a written buffer off.
    armDCacheFlush(s_outBufferData[slot], dataSize);

    s_outBuffers[slot].next = NULL;
    s_outBuffers[slot].buffer = s_outBufferData[slot];
    s_outBuffers[slot].buffer_size = AUDIO_OUT_BUFFER_SIZE;
    s_outBuffers[slot].data_size = dataSize;
    s_outBuffers[slot].data_offset = 0;

    if (R_FAILED(audoutAppendAudioOutBuffer(&s_outBuffers[slot])))
        return false;

    s_outBufferInFlight[slot] = true;
    return true;
}

// Decodes and plays one already-received RTP-ish unit (header+prefix+Opus payload), handling PLC
// for any sequence-number gap since the last one.
static void handleUnit(const uint8_t *unit, int len, u32 *framesDecoded, AudioStreamState *st, s16 *pcm)
{
    if (len < RTP_UNIT_HEADER_SIZE)
    {
        dropInvalidDatagram(); // too short to even hold the header
        return;
    }

    u16 payloadLength = ((u16)unit[12] << 8) | unit[13];
    if (RTP_UNIT_HEADER_SIZE + payloadLength > len)
    {
        dropInvalidDatagram(); // length prefix disagrees with what actually arrived - read OOB otherwise
        return;
    }

    // Header sanity: V must be 2 and the payload type must be this app's Opus PT. A stray datagram
    // from another sender on this port (or plain garbage) is dropped before it can touch seq/SSRC.
    if ((unit[0] & 0xC0) != 0x80 || (unit[1] & 0x7F) != AUDIO_RTP_PAYLOAD_TYPE)
    {
        dropInvalidDatagram();
        return;
    }

    u16 seq = ((u16)unit[RTP_SEQ_OFFSET] << 8) | unit[RTP_SEQ_OFFSET + 1];
    u32 timestamp = ((u32)unit[AUDIO_TIMESTAMP_OFFSET] << 24) |
                    ((u32)unit[AUDIO_TIMESTAMP_OFFSET + 1] << 16) |
                    ((u32)unit[AUDIO_TIMESTAMP_OFFSET + 2] << 8) |
                    (u32)unit[AUDIO_TIMESTAMP_OFFSET + 3];
    u32 ssrc = ((u32)unit[AUDIO_SSRC_OFFSET] << 24) |
               ((u32)unit[AUDIO_SSRC_OFFSET + 1] << 16) |
               ((u32)unit[AUDIO_SSRC_OFFSET + 2] << 8) |
               (u32)unit[AUDIO_SSRC_OFFSET + 3];
    const uint8_t *opusPayload = unit + RTP_UNIT_HEADER_SIZE;

    // A new SSRC (host restarted its packetizer) or a >5s timestamp jump on the same SSRC means
    // the sequence stream is discontinuous for reasons other than loss: drop seq state and reset
    // the decoder instead of concealing a huge gap or replaying the new stream's early frames.
    int32_t tsDelta = 0;
    bool streamRestarted = false;
    if (st->haveStreamRef)
    {
        tsDelta = (int32_t)(timestamp - st->lastTimestamp);
        if (ssrc != st->lastSsrc)
            streamRestarted = true;
        else if (tsDelta > AUDIO_TIMESTAMP_JUMP_TICKS || tsDelta < -AUDIO_TIMESTAMP_JUMP_TICKS)
            streamRestarted = true;
    }

    if (streamRestarted)
    {
        st->haveLastSeq = false;
        st->lastSeq = 0;
        opus_decoder_ctl(s_opusDecoder, OPUS_RESET_STATE);
        if (audioLogThrottleAllow(&s_streamRestartLog))
            logWrite("audio", "audio stream restarted (SSRC %08x, ts jump %d) - resyncing",
                (unsigned)ssrc, (int)tsDelta);
    }
    st->haveStreamRef = true;
    st->lastSsrc = ssrc;
    st->lastTimestamp = timestamp;

    // Duplicate or late (its gap was already concealed): playing it now only adds delay. This is
    // not a loss, so leave the seq state and the concealment counter untouched. The host sends
    // every datagram twice, time-shifted (frame N-1 is resent just before frame N), so an exact
    // duplicate of the last played seq is the normal case when the original arrived: count it
    // silently. If the original was lost, the copy is ahead of lastSeq and plays normally.
    if (st->haveLastSeq)
    {
        int16_t ahead = (int16_t)(u16)(seq - st->lastSeq);
        if (ahead == 0)
        {
            s_audioDuplicates++;
            return;
        }
        if (ahead < 0)
        {
            s_audioDroppedLate++;
            if (audioLogThrottleAllow(&s_lateLog))
                logWrite("audio", "late datagram (seq %u after %u) dropped (%u so far)",
                    seq, st->lastSeq, s_audioDroppedLate);
            return;
        }
    }

    // Opus's own packet-loss concealment synthesizes plausible audio for a missing frame instead
    // of a gap or a naive repeat - AudioCaptureSender.cs's doc comment explicitly says the
    // client's RTP jitter buffer/Opus PLC is what's meant to absorb gaps, not a host-side retry.
    // A sequence-number gap here is exactly that signal - but only a short one.
    if (st->haveLastSeq)
    {
        u16 missing = (u16)(seq - st->lastSeq - 1);
        if (missing > 0 && missing <= AUDIO_MAX_PLC_FRAMES_PER_GAP)
        {
            for (u16 i = 0; i < missing; i++)
            {
                int plcSamples = opus_decode(s_opusDecoder, NULL, 0, pcm, AUDIO_SAMPLES_PER_FRAME, 0);
                if (plcSamples > 0)
                {
                    submitPcm(pcm, (u32)plcSamples);
                    s_audioConcealedFrameCount++;
                }
            }
            if (audioLogThrottleAllow(&s_gapLog))
                logWrite("audio", "concealed %u missing frame(s) (seq %u -> %u)", missing, st->lastSeq, seq);
        }
        else if (missing > AUDIO_MAX_PLC_FRAMES_PER_GAP)
        {
            // A gap this large is a real dropout, not jitter: PLC would smear it into a long
            // synthetic burst. Reset the decoder and resync on the next real frame instead.
            opus_decoder_ctl(s_opusDecoder, OPUS_RESET_STATE);
            if (audioLogThrottleAllow(&s_gapLog))
                logWrite("audio", "large sequence gap (%u frames, seq %u -> %u) - reset decoder, resyncing",
                    missing, st->lastSeq, seq);
        }
    }
    st->lastSeq = seq;
    st->haveLastSeq = true;

    int decodedSamples = opus_decode(s_opusDecoder, opusPayload, payloadLength, pcm, AUDIO_SAMPLES_PER_FRAME, 0);
    if (decodedSamples > 0)
    {
        submitPcm(pcm, (u32)decodedSamples);
        (*framesDecoded)++;
        if (*framesDecoded % AUDIO_HEARTBEAT_EVERY_FRAMES == 0)
        {
            u64 now = armGetSystemTick();
            u64 ageNs = s_lastDataTick != 0 ? armTicksToNs(now - s_lastDataTick) : 0;
            // fwd/fwdFail are the Internet transport's loopback hand-over (0 on Wi-Fi): fwd running
            // ahead of rx means datagrams are lost inside the Switch, not on the network.
            uint32_t forwarded, forwardFailed;
            transportGetForwardStats(&forwarded, &forwardFailed);
            logWrite("audio",
                "connection stable - %u frames decoded, inFlight=%d, driftDropped=%u, "
                "late=%u, dup=%u, backlog=%u, dataAge=%llums, rx=%u, trimmed=%u, queuePeak=%d, "
                "fwd=%u, fwdFail=%u",
                *framesDecoded, audioInFlightLevel(), s_driftDropped,
                s_audioDroppedLate, s_audioDuplicates, s_audioDroppedBacklog,
                (unsigned long long)(ageNs / 1000000ULL), s_audioReceived, s_audioTrimmed,
                s_audioQueuePeak, forwarded, forwardFailed);
            s_audioQueuePeak = 0;
        }
    }
    else
    {
        if (audioLogThrottleAllow(&s_opusFailLog))
            logWrite("audio", "opus_decode failed: %s", opus_strerror(decodedSamples));
    }
}

static u16 datagramSeq(const AudioDatagram *d)
{
    return (u16)(((u16)d->data[RTP_SEQ_OFFSET] << 8) | d->data[RTP_SEQ_OFFSET + 1]);
}

// Skips the oldest queued frames when more than AUDIO_BACKLOG_MAX_FRAMES wait. The sequence state
// moves along with them, so the skipped frames are not concealed afterwards.
static void trimBacklog(int *head, int *count, AudioStreamState *st)
{
    if (*count < 2)
        return;
    const AudioDatagram *newest = &s_queue[(*head + *count - 1) % AUDIO_QUEUE_CAPACITY];
    int limit = AUDIO_BACKLOG_MAX_FRAMES;
    while (*count > 1)
    {
        const AudioDatagram *oldest = &s_queue[*head];
        if (oldest->length < RTP_UNIT_HEADER_SIZE || newest->length < RTP_UNIT_HEADER_SIZE ||
            memcmp(oldest->data + AUDIO_SSRC_OFFSET, newest->data + AUDIO_SSRC_OFFSET, 4) != 0)
            return;
        u16 seq = datagramSeq(oldest);
        if ((int16_t)(u16)(datagramSeq(newest) - seq) <= limit)
            return;
        limit = AUDIO_BACKLOG_KEEP_FRAMES - 1;
        if (!st->haveLastSeq || (int16_t)(u16)(seq - st->lastSeq) > 0)
        {
            st->lastSeq = seq;
            st->haveLastSeq = true;
            s_audioTrimmed++;
        }
        *head = (*head + 1) % AUDIO_QUEUE_CAPACITY;
        (*count)--;
    }
}

// One connect-decode-play cycle; returns when the socket errors or the app is exiting, so the
// caller (audioStart) decides whether to reconnect.
//
// Plain BSD UDP socket, not libavformat/avio - this used to go through avio_open2/avio_read_partial
// (matching what video.c then did for its MPEG-TS input), but that combination was confirmed live to
// crash the whole process after ~2s of running alongside the HID thread, consistently, regardless
// of bsd session headroom or poll interval (both changed independently with zero effect on the
// crash timing) or of unifying FFmpeg's av_log with logWrite()'s mutex (also no effect) - and the
// crash reproduced with video entirely disabled, while HID alone (network.c, this same raw-socket
// approach) ran stable well past that point. Audio doesn't need libavformat's demuxing at all (no
// container, just this app's own length-prefixed framing), so this switches to the same
// already-proven-stable raw-socket pattern network.c uses instead of chasing a bug inside a
// library layer neither of us can step through on-device.
static void runStreamSession(void)
{
    int sock = socket(AF_INET, SOCK_DGRAM, 0);
    if (sock < 0)
    {
        logWrite("audio", "socket() failed");
        return;
    }

    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = INADDR_ANY;
    addr.sin_port = htons(SOLARNX_AUDIO_PORT);

    if (bind(sock, (struct sockaddr *)&addr, sizeof(addr)) != 0)
    {
        logWrite("audio", "bind() failed on port %d", SOLARNX_AUDIO_PORT);
        close(sock);
        return;
    }

    // Just so recv() returns periodically to let this loop re-check appIsRunning(), not a
    // real per-packet deadline.
    struct timeval tv;
    tv.tv_sec = 0;
    tv.tv_usec = AUDIO_RECV_TIMEOUT_US;
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));

    // The OS buffer only has to cover this thread being away between two reads (a playback wait,
    // a run of PLC frames, video.c hogging the CPU): the loop below empties it into s_queue. With
    // the host's time-shifted redundancy the stream is ~330kbit/s, so 64KB is about a second.
    int rcvBufSize = AUDIO_RCVBUF_SIZE;
    if (setsockopt(sock, SOL_SOCKET, SO_RCVBUF, &rcvBufSize, sizeof(rcvBufSize)) != 0)
        logWrite("audio", "setsockopt(SO_RCVBUF) failed (errno %d)", errno);
    int effectiveRcvBuf = 0;
    socklen_t rcvBufLen = sizeof(effectiveRcvBuf);
    if (getsockopt(sock, SOL_SOCKET, SO_RCVBUF, &effectiveRcvBuf, &rcvBufLen) == 0)
        logWrite("audio", "audio socket SO_RCVBUF = %d bytes", effectiveRcvBuf);

    int head = 0, count = 0;
    s16 pcm[AUDIO_SAMPLES_PER_FRAME * AUDIO_CHANNELS];
    u32 framesDecoded = 0;
    AudioStreamState streamState = {0};
    bool watchdogLogged = false;
    s_lastDataTick = armGetSystemTick();

    // appIsRunning(), never appletMainLoop(): this runs on the audio thread, and appletMainLoop()
    // here used to race the main thread for the applet's exit request - see common/appstate.
    while (appIsRunning())
    {
        // Empty the socket; block (up to SO_RCVTIMEO) only when there is nothing left to play.
        ssize_t received = 0;
        while (count < AUDIO_QUEUE_CAPACITY)
        {
            AudioDatagram *slot = &s_queue[(head + count) % AUDIO_QUEUE_CAPACITY];
            received = recv(sock, slot->data, sizeof(slot->data), count == 0 ? 0 : MSG_DONTWAIT);
            if (received < 0)
                break;
            slot->length = (int)received;
            count++;
            s_audioReceived++;
            s_lastDataTick = armGetSystemTick();
            watchdogLogged = false;
        }

        if (count == 0)
        {
            // SO_RCVTIMEO expiring with nothing received also comes back as -1 with errno
            // EAGAIN/EWOULDBLOCK - that's the common idle case while waiting for a stream, not a
            // real error, so just keep going. Any other errno is a genuine socket failure - previously
            // treated identically to a timeout, which meant a real error would spin this loop
            // calling recv() as fast as possible forever instead of ever breaking out to reconnect.
            if (errno == EAGAIN || errno == EWOULDBLOCK)
            {
                // Watchdog: if the stream has gone quiet for 3s, say so once and reset seq state so
                // the next datagram (after the host resumes) resyncs cleanly rather than looking
                // like a huge loss. s_audioReconnectCount is diagnostic only - the host doesn't use
                // it to make decisions.
                u64 now = armGetSystemTick();
                if (!watchdogLogged && s_lastDataTick != 0 &&
                    armTicksToNs(now - s_lastDataTick) > AUDIO_WATCHDOG_TIMEOUT_NS)
                {
                    watchdogLogged = true;
                    logWrite("audio", "no audio data for 3s - resetting stream state");
                    streamState.haveLastSeq = false;
                    opus_decoder_ctl(s_opusDecoder, OPUS_RESET_STATE);
                    s_audioReconnectCount++;
                }
                continue;
            }

            logWrite("audio", "recv() failed (errno %d) after %u frames - reconnecting", errno, framesDecoded);
            break;
        }

        if (count > s_audioQueuePeak)
            s_audioQueuePeak = count;
        trimBacklog(&head, &count, &streamState);
        handleUnit(s_queue[head].data, s_queue[head].length, &framesDecoded, &streamState, pcm);
        head = (head + 1) % AUDIO_QUEUE_CAPACITY;
        count--;
    }

    close(sock);
}

bool audioStart(void)
{
    if (!s_audoutReady || s_opusDecoder == NULL)
    {
        logWrite("audio", "audioStart() called before audioInit() succeeded");
        return false;
    }

    while (appIsRunning())
    {
        logWrite("audio", "waiting for audio stream on port %d...", SOLARNX_AUDIO_PORT);
        runStreamSession();
        // runStreamSession() also returns when the app is exiting - don't count that as a
        // reconnect or sleep a second before the loop notices and breaks.
        if (!appIsRunning())
            break;
        s_audioReconnectCount++;
        svcSleepThread(AUDIO_RECONNECT_DELAY_NS);
    }

    return true;
}

void audioExit(void)
{
    // Stop playback and tear down audout before releasing the buffers it may still reference -
    // freeing them while the audio service could still read them is a use-after-free.
    if (s_audoutReady)
    {
        audoutStopAudioOut();
        audoutExit();
        s_audoutReady = false;
    }

    if (s_opusDecoder != NULL)
    {
        opus_decoder_destroy(s_opusDecoder);
        s_opusDecoder = NULL;
    }

    for (int i = 0; i < AUDIO_OUT_BUFFER_COUNT; i++)
    {
        if (s_outBufferData[i] != NULL)
        {
            free(s_outBufferData[i]);
            s_outBufferData[i] = NULL;
        }
        s_outBufferInFlight[i] = false;
    }
}
