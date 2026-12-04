#pragma once

#include <switch.h>

// Fills the two PlFontData slots every UI font loader needs (menu renderer + debug overlay) and
// returns true when both point at usable font bytes. Order of preference, see menu/fonts.c:
// the testing build's romfs marker (embedded-only mode) > the OS shared font service > the bundled
// romfs FallbackSans.ttf. Data handed out stays valid until the app exits - the embedded fallback
// is loaded once and deliberately never freed (see fonts.c).
bool menuFontDataLoad(PlFontData *standard, PlFontData *ext);

// True when the testing build's romfs marker is present (embedded-only mode, see menu/fonts.c).
// In that mode the pl shared-font service must not be opened at all - not even plInitialize,
// which on the firmware-less Ryubing emulator dies inside the emulator itself before the guest
// ever sees a failure code. Callers therefore skip both plInitialize and plExit (exiting without
// a matching initialize is invalid on libnx). The check is cached: the marker file only changes
// between builds, never while the app runs.
bool menuFontsEmbeddedOnly(void);
