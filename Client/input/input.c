#include "input.h"

#include <string.h>
#include <stdatomic.h>

#include <switch.h>

#include "../common/logger/logger.h"
#include "../video/video.h"
#include "../audio/audio.h"
#include "../common/appstate/appstate.h"
#include "../common/lang/lang.h"
#include "../control/control.h"
#include "../settings/settings.h"

#include <stdio.h>

#define INPUT_MAX_CONTROLLERS 4

static PadState s_pads[INPUT_MAX_CONTROLLERS];
static SolarNxAppTarget s_appTarget = SolarNxAppTarget_BigPicture;
static uint32_t s_libraryEntryId = 0;

void inputSetAppTarget(SolarNxAppTarget target, uint32_t libraryEntryId)
{
    s_appTarget = target;
    s_libraryEntryId = target == SolarNxAppTarget_Library ? libraryEntryId : 0;
}

SolarNxAppTarget inputGetAppTarget(void)
{
    return s_appTarget;
}

static const HidNpadIdType s_npadIds[INPUT_MAX_CONTROLLERS] = {
    HidNpadIdType_No1, HidNpadIdType_No2, HidNpadIdType_No3, HidNpadIdType_No4,
};

// Each controller carries its own motion reading (see network.h's SolarNxControllerState), but a
// given controller only ever reports ONE style at a time (FullKey xor JoyDual-Left xor
// JoyDual-Right) - starting all 3 possible handles per player regardless of which is actually
// current was confirmed live to cause growing CPU pressure with even 1-2 controllers connected
// (audio packet-loss concealment became near-continuous, then the app crashed). This tracks which
// single handle is the *current* one per player and keeps only that one running, switching if the
// controller's style changes at runtime (e.g. a Joy-Con pair splitting apart). Worst case with all
// 4 players connected is now at most 4 active non-handheld sensors (one per player) instead of 12.
static HidSixAxisSensorHandle s_sixaxisHandheld; // player 1 only, always running (a single handle)
static HidSixAxisSensorHandle s_sixaxisFullKey[INPUT_MAX_CONTROLLERS];
static HidSixAxisSensorHandle s_sixaxisJoyDualLeft[INPUT_MAX_CONTROLLERS];
static HidSixAxisSensorHandle s_sixaxisJoyDualRight[INPUT_MAX_CONTROLLERS];
static HidSixAxisSensorHandle s_sixaxisJoyLeft[INPUT_MAX_CONTROLLERS];
static HidSixAxisSensorHandle s_sixaxisJoyRight[INPUT_MAX_CONTROLLERS];

typedef enum {
    SixaxisSlot_None,
    SixaxisSlot_FullKey,
    SixaxisSlot_JoyDualLeft,
    SixaxisSlot_JoyDualRight,
    SixaxisSlot_JoyLeft,
    SixaxisSlot_JoyRight,
} SixaxisSlot;

// Which non-handheld handle is currently started for player i, if any (SixaxisSlot_None = none
// started right now).
static SixaxisSlot s_sixaxisSlot[INPUT_MAX_CONTROLLERS];

// Diary: hidGetSixAxisSensorStates returns 0 when no *new* sample is queued since the last read.
// At 120 Hz that happens regularly (the sensor samples slower than the HID loop), and previously
// the whole packet had been memset to zero, so accel/gyro briefly collapsed to 0 and the host saw
// motion "fall through"/jitter. Keep the last valid sample per player and replay it on a miss; the
// cache is invalidated whenever the source changes (handheld <-> pad, slot switch, disconnect), so a
// stale reading is never carried across controllers or styles.
typedef struct {
    bool valid;
    float accelX, accelY, accelZ;
    float gyroX, gyroY, gyroZ;
} SixaxisCache;
static SixaxisCache s_sixaxisCache[INPUT_MAX_CONTROLLERS];
// Where readSixaxis got the last sample from, to detect a source switch (handheld vs pad slot).
typedef enum { SixaxisSource_None, SixaxisSource_Handheld, SixaxisSource_Slot } SixaxisSource;
static SixaxisSource s_sixaxisSource[INPUT_MAX_CONTROLLERS];

// Holding Minus (alone - Minus+Plus is the host's Guide/Steam-button chord) this long on any
// controller leaves the stream for the app-selection menu - see appRequestMenu. 3s for every target,
// per the user's explicit choice (it started at 15s for Steam/shadPS4; that was too slow to be
// usable). Trade-off: a game that wants Minus/Select held for 3s+ (map, scoreboard) will trip it.
#define INPUT_MENU_HOLD_NS 3000000000ULL
static u64 s_minusHeldSinceTick = 0; // 0 = Minus not currently held alone
static bool s_menuHoldNeedsRelease = false; // already fired - wait for a release before re-arming

// Rumble (HD rumble): two vibration devices per controller style - left and right Joy-Con, or the
// Pro Controller's two motors. Handles for every style are fetched once; inputRead() sends to the
// style the player has right now. The levels arrive from the PC on another thread, so they sit in
// atomics: (large << 8) | small per player.
typedef enum {
    RumbleStyle_None,
    RumbleStyle_Handheld,
    RumbleStyle_FullKey,
    RumbleStyle_JoyDual,
    RumbleStyle_JoyLeft,
    RumbleStyle_JoyRight,
} RumbleStyle;
static HidVibrationDeviceHandle s_vibHandheld[2];
static HidVibrationDeviceHandle s_vibFullKey[INPUT_MAX_CONTROLLERS][2];
static HidVibrationDeviceHandle s_vibJoyDual[INPUT_MAX_CONTROLLERS][2];
static HidVibrationDeviceHandle s_vibJoyLeft[INPUT_MAX_CONTROLLERS][2];
static HidVibrationDeviceHandle s_vibJoyRight[INPUT_MAX_CONTROLLERS][2];
static bool s_vibReady = false;
static atomic_uint s_rumbleTarget[INPUT_MAX_CONTROLLERS];
static uint32_t s_rumbleApplied[INPUT_MAX_CONTROLLERS];
static RumbleStyle s_rumbleStyle[INPUT_MAX_CONTROLLERS];

// HD rumble at full amplitude is harsh on a Joy-Con; XInput's 255 is "full", so it is scaled to this.
#define RUMBLE_MAX_AMPLITUDE 0.8f
// An Xbox pad's small motor is a tiny one - a faint buzz even at 255. Games lean on that: footsteps in
// Phantom Blade Zero are the small motor alone, 0..134 every 20ms, which at full HD-rumble strength
// on the high band felt like a constant tremor. Scaled down to match how it feels on the original.
#define RUMBLE_SMALL_MOTOR_SCALE 0.35f
// Hz. The Switch's own defaults for its two bands are 160/320 - at those the Joy-Con's actuator is
// audible: with a game changing the level every 20ms (Phantom Blade Zero's footsteps) it whined.
// An Xbox pad's motors spin far slower; down here it feels like them and stays quiet.
#define RUMBLE_FREQ_LOW  80.0f
#define RUMBLE_FREQ_HIGH 160.0f


// Debug menu (debug mode only): the chord, the presses handed to the menu, and per player the
// style for the overlay. The menu itself lives in video/overlay.c on the main thread.
#define DEBUG_CHORD (HidNpadButton_Minus | HidNpadButton_Plus | HidNpadButton_ZL | HidNpadButton_ZR)
static atomic_bool s_debugMenuOpen = false;
static atomic_ullong s_debugMenuDown = 0;
static u64 s_debugPrevButtons = 0;
static bool s_debugChordLatched = false;
// After the menu closes, whatever is still held (B, the chord) must not reach the game.
static bool s_debugMenuWasOpen = false;
static bool s_holdUntilReleased = false;
static atomic_ullong s_playerStyle[INPUT_MAX_CONTROLLERS]; // padGetStyleSet, 0 = not connected
static atomic_uint s_playerAttributes[INPUT_MAX_CONTROLLERS];

// On-screen keyboard (control.h): while the PC's overlay is open the controller is captured here -
// the PC gets a controller at rest and the overlay reads the presses/touches instead.
static atomic_uint_fast64_t s_keyboardDown;   // newly pressed while open
static atomic_uint_fast64_t s_keyboardHeld;   // held while open
static atomic_uint_least32_t s_keyboardTouchX, s_keyboardTouchY;
static atomic_bool s_keyboardTouchEdge;
static atomic_int_least32_t s_keyboardStickX, s_keyboardStickY;
static uint64_t s_keyboardPrevButtons;        // input thread only
static bool s_keyboardTouchWasDown;           // input thread only
static bool s_keyboardChordLatched;           // input thread only

// The host turns Minus + Plus into Guide/PS (its GuideButtonChord) the moment it sees both. In debug
// mode they are held back here for a moment, and not sent at all while ZL + ZR are held, so the
// debug chord never reaches the host as a Guide press. A quick tap still goes through, a little late.
#define DEBUG_MINUS_PLUS_HOLD_NS 100000000ULL // 100ms
#define DEBUG_TAP_PACKETS 3
static u64 s_mpSinceTick[INPUT_MAX_CONTROLLERS];
static u64 s_mpLastBits[INPUT_MAX_CONTROLLERS];
static int s_mpTapPackets[INPUT_MAX_CONTROLLERS];

static u64 filterMinusPlus(int i, u64 buttons, u64 now)
{
    const u64 mp = HidNpadButton_Minus | HidNpadButton_Plus;
    u64 held = buttons & mp;
    bool triggers = (buttons & HidNpadButton_ZL) && (buttons & HidNpadButton_ZR);
    u64 out = buttons & ~mp;

    if (s_mpTapPackets[i] > 0)
    {
        s_mpTapPackets[i]--;
        out |= s_mpLastBits[i];
    }
    if (held == 0)
    {
        // Released before the hold time was up and not part of the chord: deliver it as a tap now.
        if (s_mpSinceTick[i] != 0 && s_mpLastBits[i] != 0 && armTicksToNs(now - s_mpSinceTick[i]) < DEBUG_MINUS_PLUS_HOLD_NS)
            s_mpTapPackets[i] = DEBUG_TAP_PACKETS;
        s_mpSinceTick[i] = 0;
        return out;
    }
    if (triggers)
    {
        s_mpSinceTick[i] = 0; // part of the debug chord - never a tap
        s_mpLastBits[i] = 0;
        return out;
    }
    if (s_mpSinceTick[i] == 0)
        s_mpSinceTick[i] = now;
    s_mpLastBits[i] = held;
    if (armTicksToNs(now - s_mpSinceTick[i]) >= DEBUG_MINUS_PLUS_HOLD_NS)
        out |= held;
    return out;
}

bool inputDebugMenuOpen(void)
{
    return atomic_load(&s_debugMenuOpen);
}

void inputCloseDebugMenu(void)
{
    atomic_store(&s_debugMenuOpen, false);
}

uint64_t inputTakeDebugMenuButtons(void)
{
    return atomic_exchange(&s_debugMenuDown, 0);
}

void inputTakeKeyboardInput(uint64_t *down, uint64_t *held)
{
    *down = atomic_exchange(&s_keyboardDown, 0);
    *held = atomic_load(&s_keyboardHeld);
}

bool inputTakeKeyboardTouch(uint32_t *x, uint32_t *y)
{
    *x = atomic_load(&s_keyboardTouchX);
    *y = atomic_load(&s_keyboardTouchY);
    return atomic_exchange(&s_keyboardTouchEdge, false);
}

void inputTakeKeyboardStick(int32_t *x, int32_t *y)
{
    *x = atomic_load(&s_keyboardStickX);
    *y = atomic_load(&s_keyboardStickY);
}

void inputDescribeControllers(char *out, size_t size)
{
    size_t used = 0;
    out[0] = '\0';
    for (int i = 0; i < INPUT_MAX_CONTROLLERS && used + 1 < size; i++)
    {
        u64 style = atomic_load(&s_playerStyle[i]);
        if (style == 0)
            continue;
        u32 attributes = atomic_load(&s_playerAttributes[i]);
        const char *name =
            (i == 0 && (style & HidNpadStyleTag_NpadHandheld)) ? tr(Str_PadHandheld)
            : (style & HidNpadStyleTag_NpadFullKey) ? "Pro Controller"
            : (style & HidNpadStyleTag_NpadGc) ? "GameCube"
            : (style & HidNpadStyleTag_NpadJoyDual) ? ((attributes & HidNpadAttribute_IsLeftConnected) && (attributes & HidNpadAttribute_IsRightConnected)
                ? "Joy-Con (L+R)" : (attributes & HidNpadAttribute_IsLeftConnected) ? "Joy-Con (L)" : "Joy-Con (R)")
            : (style & HidNpadStyleTag_NpadJoyLeft) ? "Joy-Con (L)"
            : (style & HidNpadStyleTag_NpadJoyRight) ? "Joy-Con (R)"
            : tr(Str_PadOther);
        int n = snprintf(out + used, size - used, "%s%d: %s", used == 0 ? "" : ", ", i + 1, name);
        if (n < 0)
            break;
        used += (size_t)n < size - used ? (size_t)n : size - used - 1;
    }
}

static void configurePads(void)
{
    padConfigureInput(INPUT_MAX_CONTROLLERS, HidNpadStyleSet_NpadStandard);

    // Player 1 combines No1 (a physical/paired controller) and Handheld (built-in Joy-Cons) into
    // one PadState, matching padInitializeDefault's own convention - whichever is actually active
    // is what padGetButtons/padGetStickPos read from. Players 2-4 have no handheld equivalent.
    padInitialize(&s_pads[0], HidNpadIdType_No1, HidNpadIdType_Handheld);
    padInitialize(&s_pads[1], HidNpadIdType_No2);
    padInitialize(&s_pads[2], HidNpadIdType_No3);
    padInitialize(&s_pads[3], HidNpadIdType_No4);
}

void inputReconfigure(void)
{
    configurePads();
    s_minusHeldSinceTick = 0;
    s_menuHoldNeedsRelease = true; // whatever is still held from the menu must be let go first
}

static void updateMenuHold(bool minusHeldAlone)
{
    if (!minusHeldAlone)
    {
        s_minusHeldSinceTick = 0;
        s_menuHoldNeedsRelease = false;
        return;
    }
    if (s_menuHoldNeedsRelease)
        return;

    u64 now = armGetSystemTick();
    if (s_minusHeldSinceTick == 0)
    {
        s_minusHeldSinceTick = now;
        return;
    }
    if (armTicksToNs(now - s_minusHeldSinceTick) >= INPUT_MENU_HOLD_NS)
    {
        logWrite("input", "Minus held for %llus - returning to the app-selection menu", INPUT_MENU_HOLD_NS / 1000000000ULL);
        appRequestMenu();
        s_menuHoldNeedsRelease = true;
    }
}

bool inputInit(void)
{
    configurePads();

    hidInitializeTouchScreen();

    hidGetSixAxisSensorHandles(&s_sixaxisHandheld, 1, HidNpadIdType_Handheld, HidNpadStyleTag_NpadHandheld);
    hidStartSixAxisSensor(s_sixaxisHandheld);

    for (int i = 0; i < INPUT_MAX_CONTROLLERS; i++)
    {
        // Handles are fetched up front (cheap, no ongoing cost) - only hidStartSixAxisSensor
        // (below, lazily, one at a time per player) has an ongoing resource cost.
        hidGetSixAxisSensorHandles(&s_sixaxisFullKey[i], 1, s_npadIds[i], HidNpadStyleTag_NpadFullKey);

        // JoyDual style yields two handles (left + right Joy-Con) from one call, in that order -
        // matches the devkitPro sixaxis example.
        HidSixAxisSensorHandle joyDualHandles[2];
        hidGetSixAxisSensorHandles(joyDualHandles, 2, s_npadIds[i], HidNpadStyleTag_NpadJoyDual);
        s_sixaxisJoyDualLeft[i] = joyDualHandles[0];
        s_sixaxisJoyDualRight[i] = joyDualHandles[1];

        // Single Joy-Con styles (one half used on its own) have their own one-handle-per-style
        // sensor - previously they had no motion at all. Fetched here like the others; started
        // lazily by updateSixaxisSlot when that style is actually current.
        hidGetSixAxisSensorHandles(&s_sixaxisJoyLeft[i], 1, s_npadIds[i], HidNpadStyleTag_NpadJoyLeft);
        hidGetSixAxisSensorHandles(&s_sixaxisJoyRight[i], 1, s_npadIds[i], HidNpadStyleTag_NpadJoyRight);
    }

    // Diary: vibration used to be all-or-nothing - the first failed hidInitializeVibrationDevices
    // (very common: a style/player that isn't connected) left s_vibReady false and killed rumble for
    // every style, including ones that had initialised fine. Initialise each style independently and
    // only report "no rumble" when literally every call failed.
    bool vibAny = false;
    Result rc;

    rc = hidInitializeVibrationDevices(s_vibHandheld, 2, HidNpadIdType_Handheld, HidNpadStyleTag_NpadHandheld);
    logWrite("input", "vib handheld: %s (0x%x)", R_SUCCEEDED(rc) ? "ok" : "failed", rc);
    vibAny |= R_SUCCEEDED(rc);

    for (int i = 0; i < INPUT_MAX_CONTROLLERS; i++)
    {
        rc = hidInitializeVibrationDevices(s_vibFullKey[i], 2, s_npadIds[i], HidNpadStyleTag_NpadFullKey);
        logWrite("input", "vib p%d FullKey: %s (0x%x)", i + 1, R_SUCCEEDED(rc) ? "ok" : "failed", rc);
        vibAny |= R_SUCCEEDED(rc);

        rc = hidInitializeVibrationDevices(s_vibJoyDual[i], 2, s_npadIds[i], HidNpadStyleTag_NpadJoyDual);
        logWrite("input", "vib p%d JoyDual: %s (0x%x)", i + 1, R_SUCCEEDED(rc) ? "ok" : "failed", rc);
        vibAny |= R_SUCCEEDED(rc);

        rc = hidInitializeVibrationDevices(s_vibJoyLeft[i], 2, s_npadIds[i], HidNpadStyleTag_NpadJoyLeft);
        logWrite("input", "vib p%d JoyLeft: %s (0x%x)", i + 1, R_SUCCEEDED(rc) ? "ok" : "failed", rc);
        vibAny |= R_SUCCEEDED(rc);

        rc = hidInitializeVibrationDevices(s_vibJoyRight[i], 2, s_npadIds[i], HidNpadStyleTag_NpadJoyRight);
        logWrite("input", "vib p%d JoyRight: %s (0x%x)", i + 1, R_SUCCEEDED(rc) ? "ok" : "failed", rc);
        vibAny |= R_SUCCEEDED(rc);
    }
    s_vibReady = vibAny;
    if (!s_vibReady)
        logWrite("input", "no vibration devices available - no rumble");

    logWrite("input", "pad/touch/sixaxis ready for up to %d controllers", INPUT_MAX_CONTROLLERS);
    return true;
}

void inputSetRumble(int player, uint8_t large, uint8_t small)
{
    if (player < 0 || player >= INPUT_MAX_CONTROLLERS)
        return;
    atomic_store(&s_rumbleTarget[player], ((unsigned)large << 8) | small);
}

static RumbleStyle currentRumbleStyle(int i)
{
    if (!padIsConnected(&s_pads[i]))
        return RumbleStyle_None;
    u64 styleSet = padGetStyleSet(&s_pads[i]);
    if (i == 0 && (styleSet & HidNpadStyleTag_NpadHandheld))
        return RumbleStyle_Handheld;
    if (styleSet & HidNpadStyleTag_NpadFullKey)
        return RumbleStyle_FullKey;
    if (styleSet & HidNpadStyleTag_NpadJoyDual)
        return RumbleStyle_JoyDual;
    if (styleSet & HidNpadStyleTag_NpadJoyLeft)
        return RumbleStyle_JoyLeft;
    if (styleSet & HidNpadStyleTag_NpadJoyRight)
        return RumbleStyle_JoyRight;
    return RumbleStyle_None;
}

static const HidVibrationDeviceHandle *rumbleHandles(int i, RumbleStyle style)
{
    switch (style)
    {
    case RumbleStyle_Handheld: return s_vibHandheld;
    case RumbleStyle_FullKey:  return s_vibFullKey[i];
    case RumbleStyle_JoyDual:  return s_vibJoyDual[i];
    case RumbleStyle_JoyLeft:  return s_vibJoyLeft[i];
    case RumbleStyle_JoyRight: return s_vibJoyRight[i];
    default:                   return NULL;
    }
}

static void sendRumble(int i, RumbleStyle style, uint32_t levels)
{
    const HidVibrationDeviceHandle *handles = rumbleHandles(i, style);
    if (handles == NULL)
        return;
    HidVibrationValue value = {
        .amp_low = (float)((levels >> 8) & 0xFF) / 255.0f * RUMBLE_MAX_AMPLITUDE,
        .freq_low = RUMBLE_FREQ_LOW,
        .amp_high = (float)(levels & 0xFF) / 255.0f * RUMBLE_MAX_AMPLITUDE * RUMBLE_SMALL_MOTOR_SCALE,
        .freq_high = RUMBLE_FREQ_HIGH,
    };
    HidVibrationValue values[2] = {value, value};
    hidSendVibrationValues(handles, values, 2);
}

// Sends what changed: new levels from the PC, or a player whose controller changed style (e.g. the
// Joy-Cons went into the console) - the old devices are stopped, the new ones get the current level.
static void applyRumble(void)
{
    if (!s_vibReady)
        return;
    SettingsRumble mode = settingsGetRumble(); // off on this console: everything stays (or goes) still
    for (int i = 0; i < INPUT_MAX_CONTROLLERS; i++)
    {
        RumbleStyle style = currentRumbleStyle(i);
        uint32_t target = mode == SettingsRumble_Off ? 0 : atomic_load(&s_rumbleTarget[i]);
        if (mode == SettingsRumble_LargeOnly)
            target &= 0xFF00u; // the small motor's byte gone
        if (style != s_rumbleStyle[i])
        {
            if (s_rumbleApplied[i] != 0)
                sendRumble(i, s_rumbleStyle[i], 0);
            s_rumbleStyle[i] = style;
            s_rumbleApplied[i] = 0;
        }
        if (target != s_rumbleApplied[i])
        {
            sendRumble(i, style, target);
            s_rumbleApplied[i] = target;
        }
    }
}

void inputStopRumble(void)
{
    for (int i = 0; i < INPUT_MAX_CONTROLLERS; i++)
        atomic_store(&s_rumbleTarget[i], 0);
    applyRumble();
}

static HidSixAxisSensorHandle sixaxisHandleForSlot(int i, SixaxisSlot slot)
{
    switch (slot)
    {
        case SixaxisSlot_JoyDualLeft:  return s_sixaxisJoyDualLeft[i];
        case SixaxisSlot_JoyDualRight: return s_sixaxisJoyDualRight[i];
        case SixaxisSlot_JoyLeft:      return s_sixaxisJoyLeft[i];
        case SixaxisSlot_JoyRight:     return s_sixaxisJoyRight[i];
        case SixaxisSlot_FullKey:
        case SixaxisSlot_None:
        default:                       return s_sixaxisFullKey[i];
    }
}

// Figures out which single non-handheld handle should be active for player i right now (or None),
// and starts/stops sensors so exactly that one (and no other) is running for this player. Player
// 1's handheld style is handled separately (see s_sixaxisHandheld) and never touches this slot.
static void updateSixaxisSlot(int i)
{
    SixaxisSlot desired = SixaxisSlot_None;

    if (padIsConnected(&s_pads[i]))
    {
        u64 styleSet = padGetStyleSet(&s_pads[i]);
        bool isHandheld = (i == 0) && (styleSet & HidNpadStyleTag_NpadHandheld);

        if (!isHandheld)
        {
            if (styleSet & HidNpadStyleTag_NpadFullKey)
            {
                desired = SixaxisSlot_FullKey;
            }
            else if (styleSet & HidNpadStyleTag_NpadJoyDual)
            {
                u64 attrib = padGetAttributes(&s_pads[i]);
                if (attrib & HidNpadAttribute_IsLeftConnected)
                    desired = SixaxisSlot_JoyDualLeft;
                else if (attrib & HidNpadAttribute_IsRightConnected)
                    desired = SixaxisSlot_JoyDualRight;
            }
            // A single Joy-Con used on its own reports JoyLeft/JoyRight - these had no motion
            // before; give each its own one-handle slot (still only one active per player).
            else if (styleSet & HidNpadStyleTag_NpadJoyLeft)
            {
                desired = SixaxisSlot_JoyLeft;
            }
            else if (styleSet & HidNpadStyleTag_NpadJoyRight)
            {
                desired = SixaxisSlot_JoyRight;
            }
        }
    }

    if (desired == s_sixaxisSlot[i])
        return;

    // A different handle is about to be read: drop the cached sample so the first packet after the
    // switch can't replay the previous controller's motion (see s_sixaxisCache's diary note).
    s_sixaxisCache[i].valid = false;

    if (s_sixaxisSlot[i] != SixaxisSlot_None)
        hidStopSixAxisSensor(sixaxisHandleForSlot(i, s_sixaxisSlot[i]));

    if (desired != SixaxisSlot_None)
        hidStartSixAxisSensor(sixaxisHandleForSlot(i, desired));

    logWrite("input", "player %d sixaxis slot %d -> %d", i + 1, s_sixaxisSlot[i], desired);
    s_sixaxisSlot[i] = desired;
}

// Reads player i's motion sensor into *pkt's per-controller accel/gyro fields, from whichever
// handle updateSixaxisSlot (called just before this, in inputRead) determined is current. No-op
// (leaves them zeroed) if nothing is connected/readable.
static void readSixaxis(int i, SolarNxControllerState *dst)
{
    // Which source this player's motion is coming from right now. A change here means the cache
    // holds another controller's/style's reading and must be dropped (handheld <-> pad, or a pad
    // disconnecting). Slot-to-slot changes are dropped in updateSixaxisSlot.
    SixaxisSource source = SixaxisSource_None;
    if (i == 0 && (padGetStyleSet(&s_pads[0]) & HidNpadStyleTag_NpadHandheld))
        source = SixaxisSource_Handheld;
    else if (s_sixaxisSlot[i] != SixaxisSlot_None)
        source = SixaxisSource_Slot;

    if (source != s_sixaxisSource[i])
    {
        s_sixaxisCache[i].valid = false;
        s_sixaxisSource[i] = source;
    }

    if (source == SixaxisSource_None)
        return;

    HidSixAxisSensorState sixaxis = {0};
    bool got;
    if (source == SixaxisSource_Handheld)
        got = hidGetSixAxisSensorStates(s_sixaxisHandheld, &sixaxis, 1) > 0;
    else
        got = hidGetSixAxisSensorStates(sixaxisHandleForSlot(i, s_sixaxisSlot[i]), &sixaxis, 1) > 0;

    if (!got)
    {
        // No fresh sample this tick (the sensor runs slower than the 120 Hz HID loop). Replay the
        // last valid one instead of letting the packet fall back to the memset zeros.
        SixaxisCache *cache = &s_sixaxisCache[i];
        if (!cache->valid)
            return;
        dst->accelX = cache->accelX;
        dst->accelY = cache->accelY;
        dst->accelZ = cache->accelZ;
        dst->gyroX = cache->gyroX;
        dst->gyroY = cache->gyroY;
        dst->gyroZ = cache->gyroZ;
        return;
    }

    // libnx reports acceleration in g and angular_velocity in rad/s. The host's DS4 output path
    // (VirtualGamepad.cs's ApplyDs4State) multiplies gyro by 180/pi to get deg/s and accel by a
    // raw-units-per-g constant - both imply the wire values are expected in rad/s and g
    // respectively, so these are sent as-is with no conversion.
    dst->accelX = sixaxis.acceleration.x;
    dst->accelY = sixaxis.acceleration.y;
    dst->accelZ = sixaxis.acceleration.z;
    dst->gyroX = sixaxis.angular_velocity.x;
    dst->gyroY = sixaxis.angular_velocity.y;
    dst->gyroZ = sixaxis.angular_velocity.z;

    s_sixaxisCache[i].valid = true;
    s_sixaxisCache[i].accelX = dst->accelX;
    s_sixaxisCache[i].accelY = dst->accelY;
    s_sixaxisCache[i].accelZ = dst->accelZ;
    s_sixaxisCache[i].gyroX = dst->gyroX;
    s_sixaxisCache[i].gyroY = dst->gyroY;
    s_sixaxisCache[i].gyroZ = dst->gyroZ;
}

// Diary: a single Joy-Con (JoyLeft/JoyRight style) reports its shoulder buttons as SL/SR at libnx
// bits 24-27. The wire format's heldKeys is a 16-bit value (the host reads a ushort), so those bits
// are masked off in inputRead and the buttons were silently lost. Map them onto the ordinary L/R
// bits, but ONLY for the matching single-Joy-Con style: a left Joy-Con's SL/SR -> L, a right one's
// -> R. Handheld/FullKey/JoyDual keep their real L/R and are deliberately untouched, so a paired
// Joy-Con (JoyDual) never doubles its shoulder buttons. The wire format itself is unchanged.
static u64 mapJoyConShoulders(int i, u64 buttons)
{
    u64 styleSet = padGetStyleSet(&s_pads[i]);
    if (styleSet & HidNpadStyleTag_NpadJoyLeft)
    {
        if (buttons & (HidNpadButton_LeftSL | HidNpadButton_LeftSR))
            buttons |= HidNpadButton_L;
    }
    else if (styleSet & HidNpadStyleTag_NpadJoyRight)
    {
        if (buttons & (HidNpadButton_RightSL | HidNpadButton_RightSR))
            buttons |= HidNpadButton_R;
    }
    return buttons;
}

void inputRead(SolarNxHidPacket *pkt)
{
    memset(pkt, 0, sizeof(*pkt));

    u32 connectedCount = 0;
    bool minusHeldAlone = false;
    bool debug = controlDebugEnabled();
    if (!debug)
        atomic_store(&s_debugMenuOpen, false);
    u64 now = armGetSystemTick();
    u64 allButtons = 0;
    bool chordHeld = false;
    for (int i = 0; i < INPUT_MAX_CONTROLLERS; i++)
    {
        padUpdate(&s_pads[i]);
        updateSixaxisSlot(i);

        if (!padIsConnected(&s_pads[i]))
        {
            atomic_store(&s_playerStyle[i], 0);
            continue;
        }
        atomic_store(&s_playerStyle[i], padGetStyleSet(&s_pads[i]));
        atomic_store(&s_playerAttributes[i], (u32)padGetAttributes(&s_pads[i]));

        connectedCount++;

        // libnx's HidNpadButton bit positions (A=0,B=1,X=2,Y=3,StickL=4,StickR=5,L=6,R=7,ZL=8,
        // ZR=9,Plus=10,Minus=11,Left=12,Up=13,Right=14,Down=15) match the wire format's heldKeys
        // bit-for-bit (see SolarNX/Input/HidProtocol.cs's ControllerState.IsSet) - no remapping,
        // just mask to the low 16 bits the host actually reads (HeldKeys is a C# ushort).
        u64 buttons = padGetButtons(&s_pads[i]);
        allButtons |= buttons;
        if ((buttons & DEBUG_CHORD) == DEBUG_CHORD)
            chordHeld = true;
        u64 sent = debug ? filterMinusPlus(i, buttons, now) : buttons;
        sent = mapJoyConShoulders(i, sent);
        pkt->controllers[i].heldKeys = (uint32_t)(sent & 0xFFFFu);
        // The hold-Minus back-to-menu gesture belongs to player 1 only. Previously any pad could
        // arm it, so in multiplayer another player holding Minus could yank everyone to the menu.
        // Player 1's own Plus is excluded here; any pad's Plus is excluded below via allButtons.
        if (i == 0 && (buttons & HidNpadButton_Minus) && !(buttons & HidNpadButton_Plus))
            minusHeldAlone = true;

        HidAnalogStickState left = padGetStickPos(&s_pads[i], 0);
        HidAnalogStickState right = padGetStickPos(&s_pads[i], 1);
        // libnx's stick range (JOYSTICK_MIN/MAX = -0x7FFF..0x7FFF) matches what the host's
        // ConvertAnalog (VirtualGamepad.cs: "axis / 32767.5") expects - sent as-is, no rescale.
        pkt->controllers[i].lJoyX = left.x;
        pkt->controllers[i].lJoyY = left.y;
        pkt->controllers[i].rJoyX = right.x;
        pkt->controllers[i].rJoyY = right.y;

        readSixaxis(i, &pkt->controllers[i]);
    }
    pkt->controllerCount = connectedCount;

    // Plus is the other half of the host's Guide/Steam chord. If any pad holds Plus, the hold-Minus
    // gesture must not fire (the per-player check above only covers player 1's own Plus), otherwise
    // a Guide chord on another controller could open the menu mid-session.
    minusHeldAlone = minusHeldAlone && !(allButtons & HidNpadButton_Plus);

    // The debug chord toggles the menu once per press (all four have to be let go to toggle again).
    if (debug && chordHeld && !s_debugChordLatched)
    {
        bool open = !atomic_load(&s_debugMenuOpen);
        atomic_store(&s_debugMenuOpen, open);
        atomic_store(&s_debugMenuDown, 0);
        logWrite("input", "debug menu %s", open ? "opened" : "closed");
    }
    s_debugChordLatched = chordHeld;

    bool menuOpen = atomic_load(&s_debugMenuOpen);
    if (s_debugMenuWasOpen && !menuOpen)
        s_holdUntilReleased = true;
    s_debugMenuWasOpen = menuOpen;
    if (s_holdUntilReleased && allButtons == 0)
        s_holdUntilReleased = false;

    // On-screen keyboard (protocol 1.2): L + R + Plus toggles it once per press; while it is open
    // the overlay owns the controller and the PC gets a controller at rest. The debug menu has
    // priority - keyboardOpen is false while it is open.
    const u64 kChord = HidNpadButton_L | HidNpadButton_R | HidNpadButton_Plus;
    bool keyboardChord = (allButtons & kChord) == kChord;
    if (keyboardChord && !s_keyboardChordLatched && controlKeyboardSupported())
        controlSendKeyboardToggle();
    s_keyboardChordLatched = keyboardChord;
    bool keyboardOpen = controlKeyboardOpen() && !atomic_load(&s_debugMenuOpen);
    if (keyboardChord)
        allButtons &= ~kChord; // the chord is never delivered to the game
    if (keyboardOpen)
    {
        uint64_t fresh = allButtons & ~s_keyboardPrevButtons;
        atomic_fetch_or(&s_keyboardDown, fresh);
        atomic_store(&s_keyboardHeld, allButtons);
        // raw left stick before it is zeroed below
        atomic_store(&s_keyboardStickX, pkt->controllers[0].lJoyX);
        atomic_store(&s_keyboardStickY, pkt->controllers[0].lJoyY);
        for (int i = 0; i < INPUT_MAX_CONTROLLERS; i++)
        {
            pkt->controllers[i].heldKeys = 0;
            pkt->controllers[i].lJoyX = pkt->controllers[i].lJoyY = 0;
            pkt->controllers[i].rJoyX = pkt->controllers[i].rJoyY = 0;
        }
        minusHeldAlone = false;
    }
    else
    {
        atomic_store(&s_keyboardDown, 0);
        atomic_store(&s_keyboardHeld, 0);
        atomic_store(&s_keyboardStickX, 0);
        atomic_store(&s_keyboardStickY, 0);
    }
    s_keyboardPrevButtons = allButtons;

    if (menuOpen || s_holdUntilReleased)
    {
        // The menu has the controller: presses go to it, the PC gets a controller at rest.
        if (menuOpen)
            atomic_fetch_or(&s_debugMenuDown, allButtons & ~s_debugPrevButtons & ~(u64)DEBUG_CHORD);
        for (int i = 0; i < INPUT_MAX_CONTROLLERS; i++)
        {
            pkt->controllers[i].heldKeys = 0;
            pkt->controllers[i].lJoyX = pkt->controllers[i].lJoyY = 0;
            pkt->controllers[i].rJoyX = pkt->controllers[i].rJoyY = 0;
        }
        minusHeldAlone = false;
    }
    s_debugPrevButtons = allButtons;

    updateMenuHold(minusHeldAlone);
    applyRumble();

    HidTouchScreenState touch = {0};
    // The Switch's touch digitizer is natively 1280x720 (matches the console's screen resolution),
    // which already matches what the host expects - see
    // .claude/skills/solarnx-pc-architect/references/switch-protocol.md: "Touch coordinates
    // arrive pre-normalized to a 1280x720 reference frame". No rescale needed.
    bool touchDown = hidGetTouchScreenStates(&touch, 1) && touch.count > 0;
    if (touchDown && !s_keyboardTouchWasDown && controlKeyboardOpen())
    {
        atomic_store(&s_keyboardTouchX, touch.touches[0].x);
        atomic_store(&s_keyboardTouchY, touch.touches[0].y);
        atomic_store(&s_keyboardTouchEdge, true);
    }
    s_keyboardTouchWasDown = touchDown;
    if (touchDown)
    {
        pkt->touchX1 = touch.touches[0].x;
        pkt->touchY1 = touch.touches[0].y;
    }
    // While the debug menu or the on-screen keyboard owns the controller the PC must get no input -
    // that already zeroes the pads/sticks above, but touch was still leaking through to the host.
    if (menuOpen || controlKeyboardOpen())
    {
        pkt->touchX1 = 0;
        pkt->touchY1 = 0;
    }

    // Chosen once via menu.c's runAppSelectMenu(), before the HID send loop ever starts - see
    // inputSetAppTarget().
    pkt->appTarget = s_appTarget;
    // appletGetOperationMode() is the value libnx caches from the applet messages the main thread
    // pumps - a plain read, fine from this thread.
    pkt->displayHeight = appletGetOperationMode() == AppletOperationMode_Console ? 1080 : 720;
    pkt->libraryEntryId = s_libraryEntryId;

    // Link-quality telemetry for the host's AdaptiveBitrateController - see network.h's doc
    // comment on these fields.
    pkt->videoReconnectCount = videoGetReconnectCount();
    pkt->videoMeasuredBitrateKbps = videoGetMeasuredBitrateKbps();
    pkt->videoLostFrameCount = videoGetLostFrameCount();
    pkt->videoRecoveredPacketCount = videoGetRecoveredPacketCount();
    pkt->audioReconnectCount = audioGetReconnectCount();
    pkt->audioConcealedFrameCount = audioGetConcealedFrameCount();
}

void inputExit(void)
{
    hidStopSixAxisSensor(s_sixaxisHandheld);
    for (int i = 0; i < INPUT_MAX_CONTROLLERS; i++)
    {
        if (s_sixaxisSlot[i] != SixaxisSlot_None)
            hidStopSixAxisSensor(sixaxisHandleForSlot(i, s_sixaxisSlot[i]));
    }
}
