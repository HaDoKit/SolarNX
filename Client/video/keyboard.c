#include "keyboard.h"

#include <switch.h>

#include "../common/fontcache/SDL_FontCache.h"
#include "../common/logger/logger.h"
#include "../control/control.h"
#include "../input/input.h"
#include "overlay.h"

// --- Layouts ---

enum { PAGE_EN, PAGE_RU, PAGE_SYM1, PAGE_SYM2 };

typedef enum {
    ACT_CHAR,
    ACT_BACKSPACE,
    ACT_ENTER,
    ACT_LEFT,
    ACT_RIGHT,
    ACT_UP,
    ACT_DOWN,
    ACT_HOME,
    ACT_END,
    ACT_TAB,
    ACT_ESCAPE,
    ACT_SHIFT,
    ACT_SPACE,
    ACT_PAGE_SYM1,
    ACT_PAGE_SYM2,
    ACT_PAGE_LETTERS,
    ACT_LANG,
    ACT_CLOSE,
} KeyAction;

typedef struct {
    const char *label;
    KeyAction action;
    uint16_t code;  // ACT_CHAR: UTF-16 code unit
    uint8_t width;  // 1 normal, 2 wide, 5 the space bar
} Key;

typedef struct {
    const Key *keys;
    int count;
} Row;

#define MAX_ROW_KEYS 16

typedef struct {
    SDL_Rect rect;
    const Key *key;
    int row;
    int col;
} KeySlot;

typedef struct {
    KeySlot slots[MAX_ROW_KEYS];
    int count;
} RowSlots;

#define CH(label, code) { label, ACT_CHAR, (uint16_t)(code), 1 }
#define KEY(label, action) { label, action, 0, 1 }
#define WIDE(label, action, width) { label, action, 0, (uint8_t)(width) }
#define ROW_COUNT(a) ((int)(sizeof(a) / sizeof((a)[0])))

static const Key kEn1[] = {
    CH("q", 'q'), CH("w", 'w'), CH("e", 'e'), CH("r", 'r'), CH("t", 't'),
    CH("y", 'y'), CH("u", 'u'), CH("i", 'i'), CH("o", 'o'), CH("p", 'p'),
};
static const Key kEn2[] = {
    CH("a", 'a'), CH("s", 's'), CH("d", 'd'), CH("f", 'f'), CH("g", 'g'),
    CH("h", 'h'), CH("j", 'j'), CH("k", 'k'), CH("l", 'l'),
};
static const Key kEn3[] = {
    WIDE("Shift", ACT_SHIFT, 2),
    CH("z", 'z'), CH("x", 'x'), CH("c", 'c'), CH("v", 'v'), CH("b", 'b'), CH("n", 'n'), CH("m", 'm'),
    WIDE("Del", ACT_BACKSPACE, 2),
};
static const Key kEn4[] = {
    KEY("?123", ACT_PAGE_SYM1), KEY("RU", ACT_LANG), WIDE("Space", ACT_SPACE, 5), WIDE("Enter", ACT_ENTER, 2),
};
static const Row kRowsEn[] = {
    { kEn1, ROW_COUNT(kEn1) }, { kEn2, ROW_COUNT(kEn2) }, { kEn3, ROW_COUNT(kEn3) }, { kEn4, ROW_COUNT(kEn4) },
};

static const Key kRu1[] = {
    CH("й", 0x0439), CH("ц", 0x0446), CH("у", 0x0443), CH("к", 0x043A), CH("е", 0x0435), CH("н", 0x043D),
    CH("г", 0x0433), CH("ш", 0x0448), CH("щ", 0x0449), CH("з", 0x0437), CH("х", 0x0445), CH("ъ", 0x044A),
};
static const Key kRu2[] = {
    CH("ф", 0x0444), CH("ы", 0x044B), CH("в", 0x0432), CH("а", 0x0430), CH("п", 0x043F), CH("р", 0x0440),
    CH("о", 0x043E), CH("л", 0x043B), CH("д", 0x0434), CH("ж", 0x0436), CH("э", 0x044D),
};
static const Key kRu3[] = {
    WIDE("Shift", ACT_SHIFT, 2),
    CH("я", 0x044F), CH("ч", 0x0447), CH("с", 0x0441), CH("м", 0x043C), CH("и", 0x0438), CH("т", 0x0442),
    CH("ь", 0x044C), CH("б", 0x0431), CH("ю", 0x044E),
    WIDE("Del", ACT_BACKSPACE, 2),
};
static const Key kRu4[] = {
    KEY("?123", ACT_PAGE_SYM1), KEY("EN", ACT_LANG), WIDE("Пробел", ACT_SPACE, 5), WIDE("Enter", ACT_ENTER, 2),
};
static const Row kRowsRu[] = {
    { kRu1, ROW_COUNT(kRu1) }, { kRu2, ROW_COUNT(kRu2) }, { kRu3, ROW_COUNT(kRu3) }, { kRu4, ROW_COUNT(kRu4) },
};

static const Key kSym1_1[] = {
    CH("1", '1'), CH("2", '2'), CH("3", '3'), CH("4", '4'), CH("5", '5'),
    CH("6", '6'), CH("7", '7'), CH("8", '8'), CH("9", '9'), CH("0", '0'),
};
static const Key kSym1_2[] = {
    CH("-", '-'), CH("/", '/'), CH(":", ':'), CH(";", ';'), CH("(", '('),
    CH(")", ')'), CH("$", '$'), CH("&", '&'), CH("@", '@'), CH("\"", '"'),
};
static const Key kSym1_3[] = {
    KEY("#+=", ACT_PAGE_SYM2), CH(".", '.'), CH(",", ','), CH("?", '?'), CH("!", '!'), CH("'", '\''),
    WIDE("Del", ACT_BACKSPACE, 2),
};
static const Key kSym1_4[] = {
    KEY("ABC", ACT_PAGE_LETTERS), KEY("RU", ACT_LANG), WIDE("Space", ACT_SPACE, 5), WIDE("Enter", ACT_ENTER, 2),
};
static const Row kRowsSym1[] = {
    { kSym1_1, ROW_COUNT(kSym1_1) }, { kSym1_2, ROW_COUNT(kSym1_2) },
    { kSym1_3, ROW_COUNT(kSym1_3) }, { kSym1_4, ROW_COUNT(kSym1_4) },
};

static const Key kSym2_1[] = {
    CH("[", '['), CH("]", ']'), CH("{", '{'), CH("}", '}'), CH("#", '#'),
    CH("%", '%'), CH("^", '^'), CH("*", '*'), CH("+", '+'), CH("=", '='),
};
static const Key kSym2_2[] = {
    CH("_", '_'), CH("\\", '\\'), CH("|", '|'), CH("~", '~'), CH("<", '<'),
    CH(">", '>'), CH("€", 0x20AC), CH("£", 0x00A3), CH("¥", 0x00A5), CH("•", 0x2022),
};
static const Key kSym2_3[] = {
    KEY("123", ACT_PAGE_SYM1), CH(".", '.'), CH(",", ','), CH("?", '?'), CH("!", '!'), CH("'", '\''),
    WIDE("Del", ACT_BACKSPACE, 2),
};
static const Key kSym2_4[] = {
    KEY("ABC", ACT_PAGE_LETTERS), KEY("RU", ACT_LANG), WIDE("Space", ACT_SPACE, 5), WIDE("Enter", ACT_ENTER, 2),
};
static const Row kRowsSym2[] = {
    { kSym2_1, ROW_COUNT(kSym2_1) }, { kSym2_2, ROW_COUNT(kSym2_2) },
    { kSym2_3, ROW_COUNT(kSym2_3) }, { kSym2_4, ROW_COUNT(kSym2_4) },
};

// --- State ---

static int s_page = PAGE_EN;
static int s_lang = 0; // 0 EN, 1 RU
static int s_row = 0;
static int s_col = 0;
static bool s_shift = false;
static bool s_caps = false;
static uint64_t s_lastShiftTap = 0;
static bool s_open = false;

// Direction repeat state: 0 up, 1 down, 2 left, 3 right.
static bool s_dirActive[4];
static bool s_dirRepeating[4];
static uint64_t s_dirTick[4];
static int s_stickDir = -1;

// Theme, smoothed over frames. s_dark starts false (LIGHT).
static bool s_haveLuma = false;
static float s_luma = 0.0f;
static bool s_dark = false;

#define REPEAT_DELAY_NS 350000000ULL
#define REPEAT_RATE_NS 90000000ULL
#define STICK_DEADZONE 20000

static const Row *currentRows(void)
{
    switch (s_page)
    {
    case PAGE_RU:   return kRowsRu;
    case PAGE_SYM1: return kRowsSym1;
    case PAGE_SYM2: return kRowsSym2;
    default:        return kRowsEn;
    }
}

// Fills the panel rect and every key's pixel rect for the current page.
static void buildLayout(int w, int h, SDL_Rect *panel, RowSlots rows[4], SDL_Rect *closeRect)
{
    float s = h / 720.0f;

    panel->x = (int)(w * 0.03f);
    panel->w = (int)(w * 0.94f);
    panel->y = (int)(h * 0.52f);
    panel->h = h - panel->y;

    int pad = (int)(14.0f * s);
    int closeSize = (int)(34.0f * s);
    if (closeSize < 20)
        closeSize = 20;
    closeRect->w = closeSize;
    closeRect->h = closeSize;
    closeRect->x = panel->x + panel->w - pad - closeSize;
    closeRect->y = panel->y + (int)(8.0f * s);

    int keysTop = panel->y + (int)(50.0f * s);
    int keysBottom = panel->y + panel->h - (int)(12.0f * s);
    int rowGap = (int)(8.0f * s);
    int rowH = (keysBottom - keysTop - rowGap * 3) / 4;
    if (rowH < 1)
        rowH = 1;

    int avail = panel->w - pad * 2;
    int gap = (int)(8.0f * s);
    const Row *layout = currentRows();
    for (int r = 0; r < 4; r++)
    {
        int count = layout[r].count;
        if (count > MAX_ROW_KEYS)
            count = MAX_ROW_KEYS;
        int totalUnits = 0;
        for (int i = 0; i < count; i++)
            totalUnits += layout[r].keys[i].width;
        if (totalUnits < 1)
            totalUnits = 1;

        int unitW = (avail - gap * (count - 1)) / totalUnits;
        if (unitW < 1)
            unitW = 1;
        int rowW = unitW * totalUnits + gap * (count - 1);
        int x = panel->x + (panel->w - rowW) / 2;
        int y = keysTop + r * (rowH + rowGap);
        for (int i = 0; i < count; i++)
        {
            const Key *key = &layout[r].keys[i];
            KeySlot *slot = &rows[r].slots[i];
            slot->rect.x = x;
            slot->rect.y = y;
            slot->rect.w = unitW * key->width;
            slot->rect.h = rowH;
            slot->key = key;
            slot->row = r;
            slot->col = i;
            x += slot->rect.w + gap;
        }
        rows[r].count = count;
    }
}

static void clampSelection(void)
{
    const Row *rows = currentRows();
    if (s_row < 0)
        s_row = 0;
    if (s_row > 3)
        s_row = 3;
    int count = rows[s_row].count;
    if (count < 1)
        count = 1;
    if (s_col < 0)
        s_col = 0;
    if (s_col >= count)
        s_col = count - 1;
}

static void moveSelection(const RowSlots rows[4], int dx, int dy)
{
    clampSelection();
    if (dy == 0)
    {
        int count = rows[s_row].count;
        s_col += dx;
        if (s_col < 0)
            s_col = 0;
        if (s_col >= count)
            s_col = count - 1;
        return;
    }

    int next = s_row + dy;
    if (next < 0)
        next = 0;
    if (next > 3)
        next = 3;
    if (next == s_row)
        return;

    int centre = rows[s_row].slots[s_col].rect.x + rows[s_row].slots[s_col].rect.w / 2;
    int best = 0;
    int bestDistance = -1;
    for (int i = 0; i < rows[next].count; i++)
    {
        int slotCentre = rows[next].slots[i].rect.x + rows[next].slots[i].rect.w / 2;
        int distance = slotCentre - centre;
        if (distance < 0)
            distance = -distance;
        if (bestDistance < 0 || distance < bestDistance)
        {
            bestDistance = distance;
            best = i;
        }
    }
    s_row = next;
    s_col = best;
}

static void handleShiftTap(void)
{
    uint64_t now = armGetSystemTick();
    if (s_caps)
    {
        s_caps = false;
        s_shift = false;
        s_lastShiftTap = 0;
        return;
    }
    if (s_lastShiftTap != 0 && armTicksToNs(now - s_lastShiftTap) <= 350000000ULL)
    {
        s_caps = true;
        s_shift = false;
        s_lastShiftTap = 0;
        return;
    }
    s_shift = !s_shift;
    s_lastShiftTap = s_shift ? now : 0;
}

static void pressKey(const Key *key)
{
    switch (key->action)
    {
    case ACT_CHAR:
    {
        uint16_t code = key->code;
        if (s_shift || s_caps)
        {
            if (code >= 'a' && code <= 'z')
                code = (uint16_t)(code - 0x20);
            else if (code >= 0x0430 && code <= 0x044F)
                code = (uint16_t)(code - 0x20);
            else if (code == 0x0451)
                code = 0x0401;
        }
        controlSendKey(KeyboardKey_Char, code);
        if (s_shift && !s_caps)
            s_shift = false;
        break;
    }
    case ACT_BACKSPACE: controlSendKey(KeyboardKey_Backspace, 0); break;
    case ACT_ENTER:     controlSendKey(KeyboardKey_Enter, 0); break;
    case ACT_LEFT:      controlSendKey(KeyboardKey_Left, 0); break;
    case ACT_RIGHT:     controlSendKey(KeyboardKey_Right, 0); break;
    case ACT_UP:        controlSendKey(KeyboardKey_Up, 0); break;
    case ACT_DOWN:      controlSendKey(KeyboardKey_Down, 0); break;
    case ACT_HOME:      controlSendKey(KeyboardKey_Home, 0); break;
    case ACT_END:       controlSendKey(KeyboardKey_End, 0); break;
    case ACT_TAB:       controlSendKey(KeyboardKey_Tab, 0); break;
    case ACT_ESCAPE:    controlSendKey(KeyboardKey_Escape, 0); break;
    case ACT_SPACE:     controlSendKey(KeyboardKey_Char, ' '); break;
    case ACT_SHIFT:     handleShiftTap(); break;
    case ACT_PAGE_SYM1:
        s_page = PAGE_SYM1;
        clampSelection();
        break;
    case ACT_PAGE_SYM2:
        s_page = PAGE_SYM2;
        clampSelection();
        break;
    case ACT_PAGE_LETTERS:
        s_page = s_lang ? PAGE_RU : PAGE_EN;
        clampSelection();
        break;
    case ACT_LANG:
        s_lang ^= 1;
        if (s_page == PAGE_EN || s_page == PAGE_RU)
            s_page = s_lang ? PAGE_RU : PAGE_EN;
        clampSelection();
        break;
    case ACT_CLOSE:     controlSendKeyboardClose(); break;
    default:            break;
    }
}

static void activateSelected(void)
{
    const Row *rows = currentRows();
    clampSelection();
    pressKey(&rows[s_row].keys[s_col]);
}

static void updateDirection(const RowSlots rows[4], int index, bool edge, bool active, int dx, int dy)
{
    uint64_t now = armGetSystemTick();
    if (edge)
    {
        moveSelection(rows, dx, dy);
        s_dirTick[index] = now;
        s_dirRepeating[index] = false;
    }
    else if (active && s_dirActive[index])
    {
        uint64_t threshold = s_dirRepeating[index] ? REPEAT_RATE_NS : REPEAT_DELAY_NS;
        if (armTicksToNs(now - s_dirTick[index]) >= threshold)
        {
            moveSelection(rows, dx, dy);
            s_dirTick[index] = now;
            s_dirRepeating[index] = true;
        }
    }
    s_dirActive[index] = active;
}

static void handleGamepad(const RowSlots rows[4])
{
    uint64_t down = 0, held = 0;
    inputTakeKeyboardInput(&down, &held);

    int32_t stickX = 0, stickY = 0;
    inputTakeKeyboardStick(&stickX, &stickY);

    bool buttonEdge[4];
    bool buttonHeld[4];
    buttonEdge[0] = (down & HidNpadButton_AnyUp) != 0;
    buttonEdge[1] = (down & HidNpadButton_AnyDown) != 0;
    buttonEdge[2] = (down & HidNpadButton_AnyLeft) != 0;
    buttonEdge[3] = (down & HidNpadButton_AnyRight) != 0;
    buttonHeld[0] = (held & HidNpadButton_AnyUp) != 0;
    buttonHeld[1] = (held & HidNpadButton_AnyDown) != 0;
    buttonHeld[2] = (held & HidNpadButton_AnyLeft) != 0;
    buttonHeld[3] = (held & HidNpadButton_AnyRight) != 0;

    int stickDir = -1;
    int32_t ax = stickX < 0 ? -stickX : stickX;
    int32_t ay = stickY < 0 ? -stickY : stickY;
    if (ax > ay)
    {
        if (stickX < -STICK_DEADZONE)
            stickDir = 2;
        else if (stickX > STICK_DEADZONE)
            stickDir = 3;
    }
    else
    {
        if (stickY > STICK_DEADZONE)
            stickDir = 0; // libnx stick Y is positive up
        else if (stickY < -STICK_DEADZONE)
            stickDir = 1;
    }

    bool stickEdge[4] = { false, false, false, false };
    if (stickDir >= 0 && stickDir != s_stickDir)
        stickEdge[stickDir] = true;
    s_stickDir = stickDir;

    static const int kDx[4] = { 0, 0, -1, 1 };
    static const int kDy[4] = { -1, 1, 0, 0 };
    for (int i = 0; i < 4; i++)
    {
        bool edge = buttonEdge[i] || stickEdge[i];
        bool active = buttonHeld[i] || (stickDir == i);
        updateDirection(rows, i, edge, active, kDx[i], kDy[i]);
    }

    if (down & HidNpadButton_A)
        activateSelected();
    if (down & HidNpadButton_B)
        controlSendKey(KeyboardKey_Backspace, 0);
    if (down & HidNpadButton_X)
        handleShiftTap();
    if (down & HidNpadButton_Y)
        controlSendKey(KeyboardKey_Char, ' ');
    if (down & HidNpadButton_Plus)
        controlSendKey(KeyboardKey_Enter, 0);
    if (down & HidNpadButton_Minus)
        controlSendKeyboardClose();
}

// --- Theme ---

typedef struct {
    SDL_Color panel;
    SDL_Color key;
    SDL_Color label;
    SDL_Color selectedKey;
    SDL_Color selectedLabel;
    SDL_Color border;
} Theme;

static const Theme kDarkTheme = {
    { 5, 5, 10, 205 }, { 20, 20, 28, 240 }, { 255, 235, 192, 255 },
    { 232, 184, 74, 255 }, { 5, 5, 10, 255 }, { 232, 184, 74, 210 },
};
static const Theme kLightTheme = {
    { 255, 235, 192, 170 }, { 255, 214, 140, 240 }, { 20, 20, 28, 255 },
    { 232, 184, 74, 255 }, { 20, 20, 28, 255 }, { 232, 184, 74, 230 },
};

// Average the frame's Y plane over the panel, on a coarse 16x8 grid. Returns -1 when unavailable.
static float sampleLuma(const AVFrame *frame, int outW, int outH, SDL_Rect panel)
{
    if (frame == NULL || frame->data[0] == NULL || frame->width <= 0 || frame->height <= 0)
        return -1.0f;
    if (frame->linesize[0] <= 0 || outW <= 0 || outH <= 0)
        return -1.0f;

    int fw = frame->width, fh = frame->height;
    int x0 = (int)((int64_t)panel.x * fw / outW);
    int y0 = (int)((int64_t)panel.y * fh / outH);
    int x1 = (int)((int64_t)(panel.x + panel.w) * fw / outW);
    int y1 = (int)((int64_t)(panel.y + panel.h) * fh / outH);
    if (x0 < 0) x0 = 0;
    if (y0 < 0) y0 = 0;
    if (x1 > fw) x1 = fw;
    if (y1 > fh) y1 = fh;
    if (x1 <= x0) x1 = x0 + 1;
    if (y1 <= y0) y1 = y0 + 1;
    if (x1 > fw) x1 = fw;
    if (y1 > fh) y1 = fh;
    if (x0 >= fw || y0 >= fh)
        return -1.0f;

    int64_t sum = 0;
    int count = 0;
    for (int gy = 0; gy < 8; gy++)
    {
        int py = y0 + (y1 - y0) * (2 * gy + 1) / 16;
        if (py >= fh) py = fh - 1;
        const uint8_t *line = frame->data[0] + (size_t)py * (size_t)frame->linesize[0];
        for (int gx = 0; gx < 16; gx++)
        {
            int px = x0 + (x1 - x0) * (2 * gx + 1) / 32;
            if (px >= fw) px = fw - 1;
            sum += line[px];
            count++;
        }
    }
    return count > 0 ? (float)sum / count : -1.0f;
}

static void updateTheme(const AVFrame *frame, int w, int h, SDL_Rect panel)
{
    float sample = sampleLuma(frame, w, h, panel);
    if (sample < 0.0f)
        return;
    if (!s_haveLuma)
    {
        s_luma = sample;
        s_haveLuma = true;
    }
    else
    {
        s_luma += 0.15f * (sample - s_luma);
    }
    if (!s_dark && s_luma > 150.0f)
        s_dark = true;
    else if (s_dark && s_luma < 120.0f)
        s_dark = false;
}

// --- Drawing ---

static const char *keyLabel(const Key *key)
{
    if (key->action == ACT_LANG)
        return s_lang ? "EN" : "RU";
    return key->label;
}

static void fillKey(SDL_Renderer *renderer, SDL_Rect rect, SDL_Color fill, SDL_Color border, int thickness)
{
    SDL_SetRenderDrawColor(renderer, border.r, border.g, border.b, border.a);
    SDL_RenderFillRect(renderer, &rect);
    SDL_Rect inner = { rect.x + thickness, rect.y + thickness, rect.w - thickness * 2, rect.h - thickness * 2 };
    if (inner.w > 0 && inner.h > 0)
    {
        SDL_SetRenderDrawColor(renderer, fill.r, fill.g, fill.b, fill.a);
        SDL_RenderFillRect(renderer, &inner);
    }
}

static void drawLabel(SDL_Renderer *renderer, FC_Font *font, SDL_Rect rect, const char *label, SDL_Color colour, float s)
{
    if (font == NULL || label == NULL || label[0] == '\0')
        return;
    float scale = 0.5f * s;
    int width = FC_GetWidth(font, "%s", label);
    if (width > 0 && width * scale > rect.w - (int)(12.0f * s))
    {
        scale = (rect.w - 12.0f * s) / width;
        if (scale < 0.1f)
            scale = 0.1f;
    }
    if (scale < 0.1f)
        scale = 0.1f;
    int height = FC_GetHeight(font, "%s", label);
    float x = rect.x + rect.w * 0.5f;
    float y = rect.y + (rect.h - height * scale) * 0.5f;
    FC_DrawEffect(font, renderer, x, y, FC_MakeEffect(FC_ALIGN_CENTER, FC_MakeScale(scale, scale), colour), "%s", label);
}

static void drawKeyboard(SDL_Renderer *renderer, int h, const SDL_Rect *panel, const RowSlots rows[4],
    const SDL_Rect *closeRect, const Theme *theme, FC_Font *font)
{
    float s = h / 720.0f;
    int border = (int)(2.0f * s);
    if (border < 1)
        border = 1;

    SDL_SetRenderDrawBlendMode(renderer, SDL_BLENDMODE_BLEND);
    SDL_SetRenderDrawColor(renderer, theme->panel.r, theme->panel.g, theme->panel.b, theme->panel.a);
    SDL_RenderFillRect(renderer, panel);

    for (int r = 0; r < 4; r++)
    {
        for (int i = 0; i < rows[r].count; i++)
        {
            const KeySlot *slot = &rows[r].slots[i];
            bool selected = r == s_row && i == s_col;
            bool capsShift = slot->key->action == ACT_SHIFT && s_caps;
            bool oneShotShift = slot->key->action == ACT_SHIFT && s_shift && !s_caps;

            SDL_Color fill = theme->key;
            SDL_Color label = theme->label;
            SDL_Color borderColour = { theme->label.r, theme->label.g, theme->label.b, 45 };
            if (selected || capsShift)
            {
                fill = theme->selectedKey;
                label = theme->selectedLabel;
                borderColour = theme->border;
            }
            else if (oneShotShift)
            {
                borderColour = theme->border;
            }

            fillKey(renderer, slot->rect, fill, borderColour, border);
            drawLabel(renderer, font, slot->rect, keyLabel(slot->key), label, s);
        }
    }

    SDL_Color closeBorder = { theme->label.r, theme->label.g, theme->label.b, 45 };
    fillKey(renderer, *closeRect, theme->key, closeBorder, border);
    drawLabel(renderer, font, *closeRect, "X", theme->label, s);
}

static bool pointInRect(const SDL_Rect *rect, int x, int y)
{
    return x >= rect->x && x < rect->x + rect->w && y >= rect->y && y < rect->y + rect->h;
}

static void handleTouch(int w, int h, const RowSlots rows[4], const SDL_Rect *closeRect)
{
    uint32_t tx = 0, ty = 0;
    if (!inputTakeKeyboardTouch(&tx, &ty))
        return;

    int x = (int)((int64_t)tx * w / 1280);
    int y = (int)((int64_t)ty * h / 720);

    if (pointInRect(closeRect, x, y))
    {
        controlSendKeyboardClose();
        return;
    }

    for (int r = 0; r < 4; r++)
    {
        for (int i = 0; i < rows[r].count; i++)
        {
            if (pointInRect(&rows[r].slots[i].rect, x, y))
            {
                s_row = r;
                s_col = i;
                pressKey(rows[r].slots[i].key);
                return;
            }
        }
    }
}

// --- Entry points ---

static void resetState(void)
{
    s_page = s_lang ? PAGE_RU : PAGE_EN;
    s_row = 0;
    s_col = 0;
    s_shift = false;
    s_caps = false;
    s_lastShiftTap = 0;
    for (int i = 0; i < 4; i++)
    {
        s_dirActive[i] = false;
        s_dirRepeating[i] = false;
        s_dirTick[i] = 0;
    }
    s_stickDir = -1;
}

void keyboardDraw(SDL_Renderer *renderer, const AVFrame *frame)
{
    bool open = controlKeyboardOpen();
    if (open != s_open)
    {
        logWrite("keyboard", open ? "overlay opened" : "overlay closed");
        if (open)
            resetState();
        s_open = open;
    }
    if (!open)
        return;

    int w = 1280, h = 720;
    SDL_GetRendererOutputSize(renderer, &w, &h);
    if (w <= 0 || h <= 0)
        return;

    SDL_Rect panel;
    RowSlots rows[4];
    SDL_Rect closeRect;

    buildLayout(w, h, &panel, rows, &closeRect);
    updateTheme(frame, w, h, panel);

    handleGamepad(rows);

    // The gamepad may have switched pages, so build the layout again before hit-testing/drawing.
    buildLayout(w, h, &panel, rows, &closeRect);
    handleTouch(w, h, rows, &closeRect);

    // A touch may have switched pages too.
    buildLayout(w, h, &panel, rows, &closeRect);

    FC_Font *font = overlayGetFont(renderer);
    const Theme *theme = s_dark ? &kDarkTheme : &kLightTheme;
    drawKeyboard(renderer, h, &panel, rows, &closeRect, theme, font);
}

void keyboardExit(void)
{
    s_open = false;
}
