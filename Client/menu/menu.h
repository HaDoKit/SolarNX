#pragma once

#include "context.h"
#include "starsystem.h"
#include "../network/network.h"

// Blocking: draws the app-selection screen (Steam Big Picture / shadPS4 / "My games" - the host's
// library, picked from a cover grid) and polls its own pad input until the user confirms with A -
// or until the app is asked to exit, in which case the caller must check appIsRunning()
// (common/appstate) before carrying on. The pick (and library entry id) goes to
// inputSetAppTarget(). Must run after makeRenderer() (needs the render context/font)
// and before the HID send loop ever starts (so the choice is set before the very first
// SolarNxHidPacket is sent - see main.c and input.c's inputSetAppTarget()). starSystem must
// already be initialised (starsystem_init) by the caller - it's the same instance drawSplash
// keeps animating afterwards, so the cosmos background doesn't reset/jump when the menu hands off
// to the post-selection waiting screen.
SolarNxAppTarget runAppSelectMenu(MenuContext *context, StarSystem *starSystem);

#ifdef SOLARNX_TEST_AUTOPICK
// Testing-build only (Makefile: TEST_AUTOPIICK=1 -> -DSOLARNX_TEST_AUTOPICK): arms the next
// runAppSelectMenu() to pick the Steam tile (index 0, SolarNxAppTarget_BigPicture) without any
// real input - the Ryubing emulator's guest input is unreliable. main.c arms it right after
// initNetwork() finishes; the pick itself is performed by the menu's own frame loop and only
// fires once the host has made contact - it is the same pick the A press on that tile performs,
// ending in the same inputSetAppTarget() call.
void menuRequestSteamForTest(void);
#endif
