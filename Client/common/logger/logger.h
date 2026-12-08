#pragma once

#include <stdbool.h>
#include <stddef.h>

// Opens the on-SD log file (sdmc:/switch/SolarNX/orbitnx.log, append mode) and, in a DEBUG build,
// also brings up nxlink stdio redirection so logWrite() output streams live to the PC that
// launched this .nro via `nxlink -s` through hbmenu's netloader (see the Makefile's DEBUG=1 /
// `make debug` variant). The file log works in both DEBUG and release builds - it is the only
// diagnostic channel a release build has (pull it over FTP with sys-ftpd). Everything here is
// best-effort: if the SD file cannot be opened (or sdmc is not ready), logging still falls back
// to nxlink in DEBUG and to silence in release, without failing. Requires the BSD socket service
// to already be initialized for the nxlink part - call this after networkInit() (network/network.h).
bool logInit(void);

// printf-style, category-tagged log line - deliberately mirrors the PC host's
// Logger.Log(category, message) (SolarNX/Logger.cs) so logs from both sides read the same way
// side by side. Safe to call from any thread (internally mutex-guarded). When the SD log file is
// open, each line is also written there and flushed immediately so it is visible over FTP.
__attribute__((format(printf, 2, 3)))
void logWrite(const char *category, const char *fmt, ...);

// Closes the SD log file and the nxlink socket opened by logInit(), if any. Call once at
// shutdown, before networkExit() tears down the socket service.
void logExit(void);

// Copies the newest maxLines lines (at most outCap bytes) of the in-memory log ring into out.
// Returns the byte count (0 when the ring is empty). Thread-safe; never touches the SD file.
size_t logReadTail(char *out, size_t outCap, unsigned maxLines);

// Forwarding to the PC: every log line (and, from logInit, the previous session's tail) also goes into
// a 64KB buffer, which network.c's HID thread drains while a session is up. The oldest bytes are
// dropped on overflow, and the next chunk says how many.
size_t logUploadPending(void);
// Moves up to outCap bytes (outCap >= 64) of the buffer into out. Lines may be split.
size_t logTakeUpload(char *out, size_t outCap);
// While on, this thread's log lines stay out of the buffer - for the sender, so it can't feed itself.
void logUploadSuppress(bool on);

// Routes FFmpeg's own internal logging (av_log) through logWrite()'s mutex instead of FFmpeg's
// own independent, unrelated logging lock. Call once from any thread that's about to use
// libavformat/libavcodec (audio.c and video.c both do) - idempotent, safe to call from both.
//
// Why this matters: nxlinkStdio() (logInit(), DEBUG builds) redirects both stdout and stderr to
// the same socket. Without this, av_log's default handler writes to stderr under FFmpeg's own
// lock while logWrite() writes to stdout under s_logMutex - two independently-locked writers to
// the same underlying fd from different threads, which is exactly the kind of unsynchronized
// concurrent access that caused a live, reproducible crash (consistently ~2s into HID+audio
// running concurrently, unaffected by unrelated changes like bsd session count or poll interval -
// both ruled out as the cause by not changing the crash timing at all).
void logInstallFfmpegCallback(void);
