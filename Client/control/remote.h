#pragma once

#include <stdbool.h>
#include <stdint.h>

// adb-like remote control channel, Wi-Fi mode only. The Switch listens on TCP 19004 and the PC dials
// in - the same direction and lifetime model as the HID (network.c) and library (library.c) channels.
// Mirrors the PC side's RemoteWire (change both together, like every other wire format in this
// repo). One connection at a time.
//
// Frame: u16 length (LE, the bytes after this field: 1 type byte + payload), u8 type, payload.
// Payload is capped at REMOTE_MAX_PAYLOAD (4096) bytes. A malformed frame or an ERROR reply closes
// the connection (the PC is expected to reconnect).
//
// PC -> Switch:  0x01 PING (empty)
//                0x02 STATS (empty)
//                0x03 LOGTAIL (u16 line count)
//                0x04 LOGCLEAR (empty)
//                0x05 UPDATE_BEGIN (u32 total_size, 32-byte sha256)
//                0x06 UPDATE_CHUNK (u32 offset + data)
//                0x07 UPDATE_END (empty)
//                0x08 RESTART (empty)
//                0x09 GET_VERSION (empty)
//
// Switch -> PC:  0x81 PONG (u16 proto_major, u16 proto_minor, char[24] version, u32 uptime_s,
//                       u32 free_heap)
//                0x82 STATS (u32 fps, audio_inflight, audio_dropped_late, audio_dropped_backlog,
//                       audio_concealed, drift_dropped, video_reconnects, audio_reconnects)
//                0x83 LOG (u32 total_len + UTF-8 text)
//                0x84 OK (u8 code: 0 = ok)
//                0x85 ERROR (u8 code + text)
//                0x86 VERSION (char[24])

#define SOLARNX_CONTROL_PORT 19004 // TCP, Switch listens+accepts, PC dials in (this module)

#define REMOTE_MAX_PAYLOAD 4096

// PC -> Switch message types.
#define REMOTE_MSG_PING         0x01
#define REMOTE_MSG_STATS        0x02
#define REMOTE_MSG_LOGTAIL      0x03
#define REMOTE_MSG_LOGCLEAR     0x04
#define REMOTE_MSG_UPDATE_BEGIN 0x05
#define REMOTE_MSG_UPDATE_CHUNK 0x06
#define REMOTE_MSG_UPDATE_END   0x07
#define REMOTE_MSG_RESTART      0x08
#define REMOTE_MSG_GET_VERSION  0x09

// Switch -> PC message types.
#define REMOTE_MSG_PONG    0x81
#define REMOTE_MSG_STATS_R 0x82
#define REMOTE_MSG_LOG     0x83
#define REMOTE_MSG_OK      0x84
#define REMOTE_MSG_ERROR   0x85
#define REMOTE_MSG_VERSION 0x86

// ERROR codes (first payload byte).
#define REMOTE_ERR_GENERIC       1 // malformed request / anything not covered below
#define REMOTE_ERR_UNSUPPORTED   2 // e.g. LOGCLEAR while the logger keeps the file open
#define REMOTE_ERR_HASH_MISMATCH 3 // UPDATE_END: size or sha256 did not match
#define REMOTE_ERR_NO_UPDATE     4 // UPDATE_CHUNK/END without an active UPDATE_BEGIN
#define REMOTE_ERR_IO            5 // SD/file operation failed
#define REMOTE_ERR_RENAME        6 // could not move the new .nro into place
#define REMOTE_ERR_UNKNOWN_TYPE  7 // unrecognised message type

// Opens the listen socket and starts the receiver thread (Wi-Fi only; Internet mode creates no
// listener, exactly like libraryStart()). Requires the socket service (call after networkInit()).
bool remoteStart(void);

// Closes the listen socket. Call once at shutdown, before networkExit() tears the socket service down.
void remoteExit(void);
