#include "fonts.h"

#include <stdio.h>
#include <stdlib.h>
#include <unistd.h>

#include "../common/logger/logger.h"

// Testing-build marker: when the file below exists in romfs (only for builds made with
// `make EMBEDDED_FONTS=1` - the Makefile drops the file, a plain `make` deletes it), the pl
// shared-font service is never touched at all. On the Ryubing emulator without installed firmware
// any pl font request dies with an unhandled exception ("FontStandard not found"), so the emulator
// test build swaps every UI font for the bundled FallbackSans.ttf instead. The marker must never
// end up in a regular build - on real hardware the shared fonts are the good ones.
#define EMBEDDED_FONT_MARKER "romfs:/fonts/embedded-only"
#define EMBEDDED_FONT_PATH "romfs:/fonts/FallbackSans.ttf"

// The loaded fallback font, shared by every caller that ends up in embedded mode. The bytes are
// deliberately kept for the whole process lifetime: homebrew doesn't need the heap back, and both
// the menu renderer and the debug overlay re-ask for the data (the overlay also reloads its font
// whenever video.c's renderer is recreated). Loaded once, never freed; both current callers run on
// the main thread, so there is no locking around this.
static void *s_embeddedFont = NULL;
static u32 s_embeddedFontSize = 0;

// Embedded-only marker check, shared by menuFontDataLoad and menuFontsEmbeddedOnly so both see
// exactly one logic. Cached after the first access(): the marker is dropped/deleted by the
// Makefile at build time only, so the answer cannot change while the app runs.
static bool s_embeddedOnly = false;
static bool s_embeddedOnlyChecked = false;

static bool embeddedOnlyMode(void)
{
    if (!s_embeddedOnlyChecked)
    {
        s_embeddedOnlyChecked = true;
        s_embeddedOnly = access(EMBEDDED_FONT_MARKER, F_OK) == 0;
        if (s_embeddedOnly)
            logWrite("fonts", "embedded-only mode - using romfs FallbackSans.ttf");
    }
    return s_embeddedOnly;
}

// Points both slots at the bundled FallbackSans.ttf, loading it once on the first call. NintendoExt
// doesn't exist as a bundled file - both slots get the same fallback (the ext slot only adds a
// handful of Nintendo-specific glyphs nothing in this client draws).
static bool loadEmbeddedFont(PlFontData *standard, PlFontData *ext)
{
    if (s_embeddedFont == NULL)
    {
        FILE *file = fopen(EMBEDDED_FONT_PATH, "rb");
        if (file == NULL)
        {
            logWrite("fonts", "%s could not be opened", EMBEDDED_FONT_PATH);
            return false;
        }

        fseek(file, 0, SEEK_END);
        long size = ftell(file);
        fseek(file, 0, SEEK_SET);
        void *buffer = malloc(size);
        if (buffer == NULL || fread(buffer, 1, size, file) != (size_t)size)
        {
            logWrite("fonts", "failed to read %s", EMBEDDED_FONT_PATH);
            free(buffer);
            fclose(file);
            return false;
        }
        fclose(file);

        s_embeddedFont = buffer;
        s_embeddedFontSize = (u32)size;
        logWrite("fonts", "loaded %s (%ld bytes)", EMBEDDED_FONT_PATH, size);
    }

    standard->type = PlSharedFontType_Standard;
    standard->offset = 0;
    standard->size = s_embeddedFontSize;
    standard->address = s_embeddedFont;
    ext->type = PlSharedFontType_NintendoExt;
    ext->offset = 0;
    ext->size = s_embeddedFontSize;
    ext->address = s_embeddedFont;
    return true;
}

bool menuFontDataLoad(PlFontData *standard, PlFontData *ext)
{
    // romfs must already be mounted (main.c's romfsInit()). All paths are "romfs:/..."-absolute so
    // renderer.c's chdir("romfs:/") has no effect on these lookups.
    if (embeddedOnlyMode())
        return loadEmbeddedFont(standard, ext);

    // Regular build: OS shared fonts first, exactly as the client always did. Treated as a unit -
    // one slot without the other would poison both FC_LoadFont_RW calls with garbage data, and on
    // the emulator every extra font request is one more chance to die.
    if (R_SUCCEEDED(plGetSharedFontByType(standard, PlSharedFontType_Standard)) &&
        R_SUCCEEDED(plGetSharedFontByType(ext, PlSharedFontType_NintendoExt)) &&
        standard->size != 0 && ext->size != 0)
        return true;

    logWrite("fonts", "shared font unavailable (R failed) - falling back to romfs FallbackSans.ttf");
    return loadEmbeddedFont(standard, ext);
}

bool menuFontsEmbeddedOnly(void)
{
    return embeddedOnlyMode();
}
