#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

// Settings kept on the SD card (sdmc:/switch/SolarNX/settings.cfg). Thread-safe: the menu changes
// them, the library thread syncs them with the PC.
//
// Button layout (A/B and X/Y): true = by label (pressing A sends the game A), false = by position
// (Xbox layout). It can be changed both here and on the PC; the revision counter decides which
// change is newer - every change bumps it, and the side with the higher revision wins when the two
// sync over the library channel (see library.c). The host applies the swap itself; this side only
// stores and shows the setting.
//
// Connection: Auto (default - both of the following run, and each session takes Wi-Fi when the PC is
// on the local network, the Internet otherwise), Wi-Fi (the PC finds this console on the local network)
// or the experimental Internet mode (this console dials the PC over UDP, see transport/transport.c).
// The Internet needs pairing once: it leaves a 32-byte pairing key and the PC's host id here, next to
// this console's random device id. The mode is read at startup - a change applies after restarting.

#define SETTINGS_ADDRESS_MAX 128
#define SETTINGS_HOST_ID_SIZE 8
#define SETTINGS_PC_NAME_SIZE 32

typedef enum {
    SettingsConnection_Wifi = 0,
    SettingsConnection_Internet = 1,
    SettingsConnection_Auto = 2,
} SettingsConnectionMode;

// Interface language (see common/lang): Auto follows the console's language.
typedef enum {
    SettingsLanguage_Auto = 0,
    SettingsLanguage_Russian = 1,
    SettingsLanguage_English = 2,
} SettingsLanguage;

// Loads the file (defaults if missing). Call once at startup, before the library thread starts.
void settingsInit(void);

void settingsGetButtonLayout(bool *swapAbxy, uint32_t *revision);

// Flips the layout from the menu and saves it.
void settingsToggleButtonLayout(void);

// Adopts the PC's value when it is newer (higher revision; on a tie the PC wins), and saves it.
void settingsSyncButtonLayout(bool hostSwapAbxy, uint32_t hostRevision);

SettingsConnectionMode settingsGetConnectionMode(void);
// The mode the app started with - what is actually running, whatever the menu changed since.
SettingsConnectionMode settingsGetStartupMode(void);
void settingsSetConnectionMode(SettingsConnectionMode mode);

// "host" or "host:port" (port defaults to the PC's Internet-mode port).
void settingsGetPcAddress(char *out, size_t size);
void settingsSetPcAddress(const char *address);

// This console's id for pairing - 16 random bytes, made on first use.
void settingsGetDeviceId(uint8_t out[16]);

// The pairing with the PC: false if not paired. hostId gets SETTINGS_HOST_ID_SIZE chars + NUL.
bool settingsGetPairing(uint8_t key[32], char hostId[SETTINGS_HOST_ID_SIZE + 1]);
void settingsSetPairing(const uint8_t key[32], const char *hostId);

// Optional rendezvous server ("host" or "host:port", default port 19020) and its access key: with a
// server set, the PC is found by its id (settingsGetPcId) instead of pcAddress.
void settingsGetServer(char *out, size_t size);
void settingsSetServer(const char *server);
void settingsGetServerKey(char *out, size_t size);
void settingsSetServerKey(const char *key);
// The PC's id on the server: typed in before the first pairing, the paired PC's host id afterwards.
void settingsGetPcId(char out[SETTINGS_HOST_ID_SIZE + 1]);
void settingsSetPcId(const char *id);

// The PC chosen on the local network (menu, or by itself when only one answers): its host id, empty if
// none, and its name for the menu.
void settingsGetLanPc(char id[SETTINGS_HOST_ID_SIZE + 1], char name[SETTINGS_PC_NAME_SIZE + 1]);
void settingsSetLanPc(const char *id, const char *name);

// Rumble from the PC's games on this console's controllers - X > Settings (default All). LargeOnly
// drops the small (high-frequency) motor: games use it for the constant fine buzz - footsteps in
// Phantom Blade Zero are the small motor alone, every 20ms - while hits drive both motors.
typedef enum {
    SettingsRumble_Off = 0,
    SettingsRumble_All = 1,
    SettingsRumble_LargeOnly = 2,
} SettingsRumble;

SettingsRumble settingsGetRumble(void);
// All -> Large motor only -> Off -> All, saved.
void settingsCycleRumble(void);

SettingsLanguage settingsGetLanguage(void);
// Auto -> Russian -> English -> Auto, saved; applies at once.
void settingsCycleLanguage(void);
