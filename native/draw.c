#include "app.h"

#include <math.h>
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>

#define COUNT(a) ((int)(sizeof(a) / sizeof((a)[0])))
#define FORMAT(a, ...) format(a, COUNT(a), __VA_ARGS__)

static const COLORREF ink = RGB(16, 17, 22), title = RGB(21, 22, 29);
static const COLORREF surface = RGB(27, 29, 38), raised = RGB(36, 39, 54);
static const COLORREF edge = RGB(52, 56, 73), grid = RGB(41, 44, 57);
static const COLORREF white = RGB(241, 242, 250), secondary = RGB(196, 200, 218);
static const COLORREF muted = RGB(157, 163, 186), primary = RGB(166, 175, 255);
static const COLORREF amber = RGB(255, 189, 130);
static const COLORREF accents[] = { RGB(242, 167, 141), RGB(143, 170, 255),
    RGB(235, 200, 120), RGB(192, 166, 255), RGB(111, 210, 190) };
static const wchar_t *const ids[] = { L"claude", L"codex", L"google", L"deepseek", L"openrouter" };
static const wchar_t *const names[] = { L"Claude", L"Codex", L"Google", L"DeepSeek", L"OpenRouter" };
enum { CLAUDE, CODEX, GOOGLE, DEEPSEEK, OPENROUTER };

typedef struct Painter {
    HDC dc;
    int dpi;
    RECT clip;
    const Snapshot *snapshot;
    View *view;
    Layout *layout;
    int64_t now;
} Painter;

enum { FONT_TEXT, FONT_DISPLAY, FONT_NUMBER, FONT_ROLE_COUNT };
static HFONT fonts[FONT_ROLE_COUNT][33][2];
static HFONT icon_font;
static bool icon_font_missing;
static HICON app_icon;
static int font_dpi;

static int clamp(int value, int low, int high)
{
    return value < low ? low : value > high ? high : value;
}

static int smaller(int a, int b)
{
    return a < b ? a : b;
}

static int larger(int a, int b)
{
    return a > b ? a : b;
}

static void format(wchar_t *out, size_t size, const wchar_t *pattern, ...)
{
    va_list args;
    va_start(args, pattern);
    out[0] = L'\0';
    vswprintf(out, size, pattern, args);
    out[size - 1] = L'\0';
    va_end(args);
}

static const wchar_t *with_default(const wchar_t *text, const wchar_t *fallback)
{
    return *text ? text : fallback;
}

static int px(const Painter *p, int value)
{
    return MulDiv(value, p->dpi, 96);
}

static RECT box(int x, int y, int w, int h)
{
    return (RECT){x, y, x + w, y + h};
}

static RECT physical(const Painter *p, RECT r)
{
    return (RECT){px(p, r.left), px(p, r.top), px(p, r.right), px(p, r.bottom)};
}

static COLORREF blend(COLORREF base, COLORREF over, int percent)
{
    int under = 100 - percent;
    return RGB((GetRValue(base) * under + GetRValue(over) * percent) / 100,
               (GetGValue(base) * under + GetGValue(over) * percent) / 100,
               (GetBValue(base) * under + GetBValue(over) * percent) / 100);
}

static void fill_pixels(HDC dc, RECT r, COLORREF color)
{
    SetDCBrushColor(dc, color);
    FillRect(dc, &r, GetStockObject(DC_BRUSH));
}

static void fill(Painter *p, RECT r, COLORREF color)
{
    fill_pixels(p->dc, physical(p, r), color);
}

static void round_box(Painter *p, RECT r, int radius, COLORREF color, COLORREF outline)
{
    RECT b = physical(p, r);
    HGDIOBJ old_brush = SelectObject(p->dc, GetStockObject(DC_BRUSH));
    HGDIOBJ old_pen = SelectObject(p->dc, GetStockObject(outline == color ? NULL_PEN : DC_PEN));
    int diameter = smaller(px(p, radius * 2), smaller(b.right - b.left, b.bottom - b.top));
    SetDCBrushColor(p->dc, color);
    SetDCPenColor(p->dc, outline);
    RoundRect(p->dc, b.left, b.top, b.right, b.bottom, diameter, diameter);
    SelectObject(p->dc, old_pen);
    SelectObject(p->dc, old_brush);
}

static void stroke(Painter *p, int x1, int y1, int x2, int y2)
{
    MoveToEx(p->dc, px(p, x1), px(p, y1), NULL);
    LineTo(p->dc, px(p, x2), px(p, y2));
}

static void line(Painter *p, int x1, int y1, int x2, int y2, COLORREF color)
{
    HGDIOBJ previous = SelectObject(p->dc, GetStockObject(DC_PEN));
    SetDCPenColor(p->dc, color);
    stroke(p, x1, y1, x2, y2);
    SelectObject(p->dc, previous);
}

static void dot(Painter *p, int x, int y, int size, COLORREF color)
{
    RECT r = physical(p, box(x, y, size, size));
    HGDIOBJ previous_pen = SelectObject(p->dc, GetStockObject(NULL_PEN));
    HGDIOBJ previous_brush = SelectObject(p->dc, GetStockObject(DC_BRUSH));
    SetDCBrushColor(p->dc, color);
    Ellipse(p->dc, r.left, r.top, r.right, r.bottom);
    SelectObject(p->dc, previous_brush);
    SelectObject(p->dc, previous_pen);
}

void free_drawing(void)
{
    for (int role = 0; role < FONT_ROLE_COUNT; ++role)
        for (int size = 0; size < COUNT(fonts[role]); ++size)
            for (int weight = 0; weight < COUNT(fonts[role][size]); ++weight)
                if (fonts[role][size][weight]) {
                    DeleteObject(fonts[role][size][weight]);
                    fonts[role][size][weight] = NULL;
                }
    if (icon_font) DeleteObject(icon_font);
    if (app_icon) DestroyIcon(app_icon);
    icon_font = NULL;
    app_icon = NULL;
    icon_font_missing = false;
    font_dpi = 0;
}

static HFONT create_face(Painter *p, int size, int weight, const wchar_t *family)
{
    return CreateFontW(-px(p, size), 0, 0, 0, weight, FALSE, FALSE, FALSE,
                       DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                       CLEARTYPE_QUALITY, DEFAULT_PITCH | FF_DONTCARE, family);
}

/* GDI substitutes missing families, so check which face it selected. */
static HFONT create_installed_face(Painter *p, int size, int weight, const wchar_t *family)
{
    HFONT font = create_face(p, size, weight, family);
    if (!font)
        return NULL;
    wchar_t realized[LF_FACESIZE] = L"";
    HGDIOBJ previous = SelectObject(p->dc, font);
    if (previous && previous != HGDI_ERROR) {
        GetTextFaceW(p->dc, COUNT(realized), realized);
        SelectObject(p->dc, previous);
    }
    if (_wcsicmp(realized, family) == 0)
        return font;
    DeleteObject(font);
    return NULL;
}

static HGDIOBJ font_face(Painter *p, int size, bool strong, int role)
{
    static const wchar_t *const families[] = {
        L"Segoe UI Variable Text", L"Segoe UI Variable Display", L"Consolas"
    };
    size = clamp(size, 1, COUNT(fonts[role]) - 1);
    HFONT *font = &fonts[role][size][strong];
    if (!*font) {
        int weight = !strong ? FW_NORMAL : role == FONT_NUMBER ? FW_BOLD : FW_SEMIBOLD;
        *font = create_installed_face(p, size, weight, families[role]);
        if (!*font)
            *font = create_face(p, size, weight, role == FONT_NUMBER ? L"Courier New" : L"Segoe UI");
    }
    return *font ? (HGDIOBJ)*font : GetStockObject(DEFAULT_GUI_FONT);
}

static HGDIOBJ face(Painter *p, int size, bool strong)
{
    return font_face(p, size, strong, size >= 16 ? FONT_DISPLAY : FONT_TEXT);
}

static void draw_label(Painter *p, RECT bounds, const wchar_t *text, COLORREF color,
                       UINT alignment, HGDIOBJ font)
{
    RECT r = physical(p, bounds);
    if (r.left >= r.right || r.top >= r.bottom)
        return;
    int margin = larger(2, px(p, 2));
    r.top -= margin;
    r.bottom += margin;
    HGDIOBJ previous = SelectObject(p->dc, font);
    SetTextColor(p->dc, color);
    DrawTextW(p->dc, text, -1, &r,
              alignment | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS | DT_NOPREFIX);
    SelectObject(p->dc, previous);
}

static void label(Painter *p, RECT bounds, const wchar_t *text, int size, COLORREF color,
                  bool strong, UINT alignment)
{
    draw_label(p, bounds, text, color, alignment, face(p, size, strong));
}

static void number_label(Painter *p, RECT bounds, const wchar_t *text, int size, COLORREF color,
                         bool strong, UINT alignment)
{
    draw_label(p, bounds, text, color, alignment, font_face(p, size, strong, FONT_NUMBER));
}

static int label_width(Painter *p, const wchar_t *text, HGDIOBJ font)
{
    SIZE width = {0};
    HGDIOBJ previous = SelectObject(p->dc, font);
    GetTextExtentPoint32W(p->dc, text, (int)wcslen(text), &width);
    SelectObject(p->dc, previous);
    return (width.cx * 96 + p->dpi - 1) / p->dpi;
}

static int text_width(Painter *p, const wchar_t *text, int size, bool strong)
{
    return label_width(p, text, face(p, size, strong));
}

static int number_width(Painter *p, const wchar_t *text, int size, bool strong)
{
    return label_width(p, text, font_face(p, size, strong, FONT_NUMBER));
}

static int add_target(Painter *p, RECT bounds, int action, const wchar_t *tip)
{
    RECT r = physical(p, bounds);
    RECT visible;
    Layout *layout = p->layout;
    if (layout->count >= COUNT(layout->targets) || !IntersectRect(&visible, &r, &p->clip))
        return -1;
    int index = layout->count++;
    Target *target = &layout->targets[index];
    target->rect = visible;
    target->action = action;
    wcsncpy(target->tip, tip, COUNT(target->tip) - 1);
    target->tip[COUNT(target->tip) - 1] = L'\0';
    return index;
}

static bool hovered(const Painter *p, int target)
{
    return target >= 0 && p->view->hover == target;
}

static bool focused(const Painter *p, int target)
{
    return target >= 0 && p->view->focus == target;
}

static void focus_ring(Painter *p, RECT r)
{
    RECT b = physical(p, box(r.left + 2, r.top + 2, r.right - r.left - 4, r.bottom - r.top - 4));
    HGDIOBJ brush = SelectObject(p->dc, GetStockObject(NULL_BRUSH));
    HGDIOBJ pen = SelectObject(p->dc, GetStockObject(DC_PEN));
    SetDCPenColor(p->dc, primary);
    RoundRect(p->dc, b.left, b.top, b.right, b.bottom, px(p, 10), px(p, 10));
    SelectObject(p->dc, pen);
    SelectObject(p->dc, brush);
}

enum { ICON_INFO = 100, ICON_CLAUDE, ICON_CODEX, ICON_GOOGLE, ICON_DEEPSEEK, ICON_OPENROUTER };

static void stroke_path(Painter *p, int x, int y, const POINT *offsets, int count)
{
    POINT points[16];
    for (int i = 0; i < count; ++i)
        points[i] = (POINT){px(p, x + offsets[i].x), px(p, y + offsets[i].y)};
    Polyline(p->dc, points, count);
}

static void fill_glyph(Painter *p, int x, int y, const POINT *offsets, int count, COLORREF color)
{
    POINT points[24];
    for (int i = 0; i < count; ++i)
        points[i] = (POINT){px(p, x + offsets[i].x), px(p, y + offsets[i].y)};
    HGDIOBJ pen = SelectObject(p->dc, GetStockObject(NULL_PEN));
    HGDIOBJ brush = SelectObject(p->dc, GetStockObject(DC_BRUSH));
    SetDCBrushColor(p->dc, color);
    Polygon(p->dc, points, count);
    SelectObject(p->dc, brush);
    SelectObject(p->dc, pen);
}

/* Windows 11 and 10 ship these glyphs at the same code points. */
static bool system_glyph(Painter *p, int type, int x, int y, COLORREF color)
{
    wchar_t glyph[2] = L"";
    switch (type) {
    case ACT_REFRESH: *glyph = 0xE72C; break;
    case ACT_PIN: *glyph = p->view->pinned ? 0xE842 : 0xE718; break;
    case ACT_COMPACT: *glyph = p->view->compact ? 0xE740 : 0xE73F; break;
    case ACT_SETTINGS: *glyph = 0xE713; break;
    case ACT_MINIMIZE: *glyph = 0xE921; break;
    case ACT_HIDE: *glyph = 0xE8BB; break;
    case ACT_UPDATE: *glyph = 0xE896; break;
    case ICON_INFO: *glyph = 0xE946; break;
    default: return false;
    }
    if (!icon_font && !icon_font_missing) {
        icon_font = create_installed_face(p, 13, FW_NORMAL, L"Segoe Fluent Icons");
        if (!icon_font)
            icon_font = create_installed_face(p, 13, FW_NORMAL, L"Segoe MDL2 Assets");
        icon_font_missing = !icon_font;
    }
    if (!icon_font)
        return false;
    draw_label(p, box(x - 12, y - 10, 24, 20), glyph, color, DT_CENTER | DT_NOCLIP, icon_font);
    return true;
}

static void icon(Painter *p, int type, int x, int y, COLORREF color)
{
    if (system_glyph(p, type, x, y, color))
        return;
    static const POINT pin[] = {{2,-7},{7,-2},{3,-1},{1,4},{-4,-1},{1,-3},{2,-7}};
    static const POINT gear[] = {{-2,-6},{2,-6},{3,-4},{5,-3},{6,0},{5,3},{3,4},
                                 {2,6},{-2,6},{-3,4},{-5,3},{-6,0},{-5,-3},{-3,-4},{-2,-6}};
    static const POINT prompt[] = {{-4,-2},{-1,0},{-4,3}};
    static const POINT burst[] = {{-1,-8},{1,-3},{4,-7},{3,-2},{7,-4},{4,-1},
        {8,0},{4,2},{7,5},{3,4},{4,8},{1,4},{-1,8},{-2,4},{-6,7},{-4,3},
        {-8,4},{-4,1},{-8,-1},{-4,-2},{-7,-5},{-3,-3},{-4,-7},{-1,-4}};
    static const POINT spark[] = {{0,-8},{2,-3},{4,-1},{8,0},{4,1},{2,3},
        {0,8},{-2,3},{-4,1},{-8,0},{-4,-1},{-2,-3}};
    static const POINT whale[] = {{-8,1},{-7,-1},{-4,-3},{-1,-3},{2,-1},{4,0},
        {6,-2},{5,-5},{7,-4},{9,-5},{8,-2},{6,2},{3,4},{-2,5},{-6,4},{-8,2}};
    static const POINT upper_route[] = {{-8,-1},{-4,-1},{0,-5},{3,-5},{3,-8},{9,-4},{3,0},{3,-3},{1,-3},{-3,1},{-8,1}};
    static const POINT lower_route[] = {{-8,1},{-4,1},{0,5},{3,5},{3,8},{9,4},{3,0},{3,3},{1,3},{-3,-1},{-8,-1}};
    HGDIOBJ pen = SelectObject(p->dc, GetStockObject(DC_PEN));
    HGDIOBJ brush = SelectObject(p->dc, GetStockObject(NULL_BRUSH));
    SetDCPenColor(p->dc, color);
    switch (type) {
    case ACT_REFRESH:
        Arc(p->dc, px(p, x-6), px(p, y-6), px(p, x+7), px(p, y+7),
            px(p, x+6), px(p, y-3), px(p, x+7), px(p, y+2));
        stroke(p, x+6, y-6, x+6, y-2);
        stroke(p, x+6, y-2, x+2, y-2);
        break;
    case ACT_PIN:
        stroke_path(p, x, y, pin, COUNT(pin));
        stroke(p, x-2, y+2, x-6, y+7);
        break;
    case ACT_COMPACT:
        Rectangle(p->dc, px(p, x-7), px(p, y-5), px(p, x+8), px(p, y+6));
        if (p->view->compact)
            stroke(p, x-6, y-2, x+7, y-2);
        else
            Rectangle(p->dc, px(p, x+1), px(p, y), px(p, x+6), px(p, y+4));
        break;
    case ACT_SETTINGS:
        stroke_path(p, x, y, gear, COUNT(gear));
        Ellipse(p->dc, px(p, x-2), px(p, y-2), px(p, x+3), px(p, y+3));
        break;
    case ACT_MINIMIZE:
        fill(p, box(x-5, y, 11, 1), color);
        break;
    case ACT_HIDE:
        stroke(p, x-5, y-5, x+6, y+6);
        stroke(p, x+5, y-5, x-6, y+6);
        break;
    case ACT_UPDATE:
        stroke(p, x, y-6, x, y+3);
        stroke(p, x-4, y-1, x, y+3);
        stroke(p, x+4, y-1, x, y+3);
        stroke(p, x-5, y+6, x+6, y+6);
        break;
    case ICON_INFO:
        Ellipse(p->dc, px(p, x-5), px(p, y-5), px(p, x+6), px(p, y+6));
        stroke(p, x, y, x, y+3);
        stroke(p, x, y-2, x+1, y-2);
        break;
    case ICON_CLAUDE:
        fill_glyph(p, x, y, burst, COUNT(burst), color);
        break;
    case ICON_CODEX:
        dot(p, x - 5, y - 7, 10, color);
        dot(p, x - 8, y - 4, 9, color);
        dot(p, x, y - 4, 8, color);
        round_box(p, box(x - 7, y - 2, 14, 7), 3, color, color);
        SetDCPenColor(p->dc, ink);
        stroke_path(p, x, y, prompt, COUNT(prompt));
        fill(p, box(x, y + 2, 4, 1), ink);
        break;
    case ICON_GOOGLE:
        fill_glyph(p, x, y, spark, COUNT(spark), color);
        break;
    case ICON_DEEPSEEK:
        fill_glyph(p, x, y, whale, COUNT(whale), color);
        dot(p, x - 5, y - 1, 2, ink);
        line(p, x - 7, y + 2, x - 3, y + 2, ink);
        break;
    case ICON_OPENROUTER:
        fill_glyph(p, x, y, upper_route, COUNT(upper_route), color);
        fill_glyph(p, x, y, lower_route, COUNT(lower_route), color);
        break;
    }
    SelectObject(p->dc, brush);
    SelectObject(p->dc, pen);
}

static int provider_kind(const Provider *provider)
{
    for (int i = 0; i < COUNT(ids); ++i)
        if (_wcsicmp(provider->id, ids[i]) == 0)
            return i;
    return -1;
}

static const wchar_t *provider_name(const Provider *provider, int kind)
{
    return kind >= 0 ? names[kind] : with_default(provider->id, L"Unknown provider");
}

static COLORREF provider_color(int kind)
{
    return kind >= 0 ? accents[kind] : primary;
}

static int provider_count(const Snapshot *s)
{
    return clamp(s->providerCount, 0, COUNT(s->providers));
}

static int meter_count(const Provider *provider)
{
    return clamp(provider->meterCount, 0, COUNT(provider->meters));
}

static bool has_percent(const Meter *meter)
{
    return isfinite(meter->remaining) && meter->remaining >= 0;
}

enum { CARD_HEADER = 33, CARD_GAP = 8, WIDGET_TOP = TITLE_HEIGHT + 30 };

static bool is_prepaid(int kind)
{
    return kind == DEEPSEEK || kind == OPENROUTER;
}

static int meter_height(const Meter *meter, int kind)
{
    if (has_percent(meter))
        return 25;
    if (meter->reset > 0)
        return 30;
    return is_prepaid(kind) ? 19 : 21;
}

static int card_height(const Provider *provider, bool compact)
{
    int count = meter_count(provider);
    int kind = provider_kind(provider);
    int height = CARD_HEADER + (compact ? 8 : 16);
    for (int i = 0; i < count; ++i)
        height += meter_height(&provider->meters[i], kind);
    return height + (count == 0 ? 22 : 0);
}

static int quota_height(const Snapshot *s, bool compact)
{
    int count = provider_count(s);
    int height = count == 0 ? 50 : (count - 1) * CARD_GAP;
    for (int i = 0; i < count; ++i)
        height += card_height(&s->providers[i], compact);
    return height;
}

int widget_height(const Snapshot *s)
{
    return clamp(WIDGET_TOP + quota_height(s, true) + 12, WIDGET_TOP + 62, 600);
}

static void percent_text(wchar_t *out, size_t size, double remaining)
{
    if (remaining > 0 && remaining < 1)
        format(out, size, L"<1%%");
    else if (remaining > 99 && remaining < 100)
        format(out, size, L">99%%");
    else
        format(out, size, L"%.0f%%", remaining);
}

/* One line per provider with its tightest limit, or its balance without one. */
void tray_summary(const Snapshot *s, wchar_t *out, size_t size)
{
    format(out, size, L"AiUsage");
    for (int i = 0; i < provider_count(s); ++i) {
        const Provider *provider = &s->providers[i];
        const Meter *tightest = NULL;
        for (int j = 0; j < meter_count(provider); ++j) {
            const Meter *meter = &provider->meters[j];
            if (has_percent(meter) && (!tightest || meter->remaining < tightest->remaining))
                tightest = meter;
        }
        wchar_t value[40];
        if (tightest)
            percent_text(value, COUNT(value), tightest->remaining);
        /* Without a balance, OpenRouter starts with what the key spent. */
        else if (meter_count(provider) && _wcsnicmp(provider->meters[0].label, L"Spent", 5) != 0)
            FORMAT(value, L"%.24ls", with_default(provider->meters[0].value, L"Unknown"));
        else
            continue;
        size_t used = wcslen(out);
        wchar_t entry[80];
        FORMAT(entry, L"\n%.16ls %ls%ls", provider_name(provider, provider_kind(provider)), value,
               wcscmp(provider->status, L"Stale") == 0 ? L" (stale)" : L"");
        if (used + wcslen(entry) >= size)
            break;
        wcscpy(out + used, entry);
    }
}

static void age_text(wchar_t *out, size_t size, int64_t now, int64_t stamp)
{
    int64_t age = stamp > now ? 0 : now - stamp;
    if (age < 60)
        format(out, size, L"just now");
    else if (age < 3600)
        format(out, size, L"%lldm ago", (long long)(age / 60));
    else if (age < 86400)
        format(out, size, L"%lldh ago", (long long)(age / 3600));
    else
        format(out, size, L"%lldd ago", (long long)(age / 86400));
}

static void countdown(wchar_t *out, size_t size, int64_t now, int64_t stamp, bool expires)
{
    const wchar_t *prefix = expires ? L"Expires in " : L"in ";
    int64_t remaining = stamp - now;
    if (remaining <= 0)
        format(out, size, L"%ls", expires ? L"Expired" : L"Reset due");
    else if (remaining >= 86400)
        format(out, size, L"%ls%lldd %lldh", prefix,
               (long long)(remaining / 86400), (long long)(remaining / 3600 % 24));
    else if (remaining >= 3600)
        format(out, size, L"%ls%lldh %lldm", prefix,
               (long long)(remaining / 3600), (long long)(remaining / 60 % 60));
    else if (remaining >= 60)
        format(out, size, L"%ls%lldm", prefix, (long long)(remaining / 60));
    else
        format(out, size, L"%ls<1m", prefix);
}

static bool as_system_time(int64_t unix_seconds, SYSTEMTIME *out)
{
    if (unix_seconds < -11644473600LL || unix_seconds > 253402300799LL)
        return false;
    uint64_t ticks = (uint64_t)(unix_seconds + 11644473600LL) * 10000000;
    FILETIME time = {(DWORD)ticks, (DWORD)(ticks >> 32)};
    return FileTimeToSystemTime(&time, out) != 0;
}

static void date_text(int day, const wchar_t *pattern, wchar_t *out, int size)
{
    SYSTEMTIME date;
    out[0] = L'\0';
    if (as_system_time((int64_t)day * 86400, &date))
        GetDateFormatW(LOCALE_USER_DEFAULT, 0, &date, pattern, out, size);
}

static void datetime_text(int64_t stamp, wchar_t *out, int size)
{
    SYSTEMTIME utc, local;
    wchar_t date[64] = L"", time[40] = L"";
    out[0] = L'\0';
    if (as_system_time(stamp, &utc) && SystemTimeToTzSpecificLocalTime(NULL, &utc, &local)) {
        GetDateFormatW(LOCALE_USER_DEFAULT, DATE_SHORTDATE, &local, NULL, date, COUNT(date));
        GetTimeFormatW(LOCALE_USER_DEFAULT, TIME_NOSECONDS, &local, NULL, time, COUNT(time));
        format(out, size, L"%ls %ls", date, time);
    }
}

static void freshness(Painter *p, RECT bounds)
{
    const Snapshot *s = p->snapshot;
    int64_t latest = 0;
    for (int i = 0; i < provider_count(s); ++i)
        if (s->providers[i].success && s->providers[i].updated > latest)
            latest = s->providers[i].updated;
    wchar_t age[40], text[64];
    const wchar_t *tip = L"Latest successful provider update";
    COLORREF color = primary;
    if (p->view->activity) {
        FORMAT(text, L"%ls", p->view->activity);
        tip = L"Contacting GitHub";
        color = accents[GOOGLE];
    } else if (p->view->busy) {
        FORMAT(text, L"Refreshing…");
        tip = L"Fetching provider data and local usage";
        color = accents[GOOGLE];
    } else if (p->view->failed) {
        FORMAT(text, L"Refresh failed");
        tip = L"Showing the last available snapshot. Use Refresh to retry.";
        color = amber;
    } else if (latest > 0) {
        age_text(age, COUNT(age), p->now, latest);
        FORMAT(text, L"Updated %ls", age);
    } else {
        FORMAT(text, L"Awaiting usage");
        color = muted;
        tip = L"Waiting for a successful provider update";
    }
    int width = text_width(p, text, 11, true);
    int left = bounds.right - width;
    dot(p, left - 15, (bounds.top + bounds.bottom) / 2 - 3, 6, color);
    label(p, bounds, text, 11, color == amber ? amber : secondary, true, DT_RIGHT);
    add_target(p, box(left - 17, bounds.top, width + 17, bounds.bottom - bounds.top), ACT_NONE, tip);
}

static void draw_app_icon(Painter *p, int x, int y, int size)
{
    int pixels = px(p, size);
    if (!app_icon)
        app_icon = LoadImageW(GetModuleHandleW(NULL), MAKEINTRESOURCEW(1), IMAGE_ICON, pixels, pixels, 0);
    if (app_icon)
        DrawIconEx(p->dc, px(p, x), px(p, y), app_icon, pixels, pixels, 0, NULL, DI_NORMAL);
    else
        round_box(p, box(x, y, size, size), 5, primary, primary);
}

/* Returns the left edge of the space the button uses. */
static int draw_update_button(Painter *p, int right)
{
    bool compact = p->view->compact;
    wchar_t text[48], tip[96];
    FORMAT(text, L"Update to %ls", p->view->update);
    FORMAT(tip, L"AiUsage %ls is available. Select to install it.", p->view->update);
    int width = compact ? 26 : text_width(p, text, 11, true) + 20;
    RECT r = box(right - width, (TITLE_HEIGHT - 24) / 2, width, 24);
    int target = add_target(p, r, ACT_UPDATE, tip);
    COLORREF color = blend(title, primary, hovered(p, target) ? 38 : 24);
    round_box(p, r, 6, color, color);
    if (compact)
        icon(p, ACT_UPDATE, r.left + 13, TITLE_HEIGHT / 2, primary);
    else
        label(p, r, text, 11, primary, true, DT_CENTER);
    if (focused(p, target))
        focus_ring(p, r);
    return r.left;
}

static void draw_title(Painter *p, int width)
{
    bool compact = p->view->compact;
    int x = compact ? 13 : 16;
    int step = compact ? 28 : 32;
    int button = 26, middle = TITLE_HEIGHT / 2;
    fill(p, box(0, 0, width, TITLE_HEIGHT), title);
    line(p, 0, TITLE_HEIGHT, width, TITLE_HEIGHT, edge);
    draw_app_icon(p, x, middle - 9, 18);
    const wchar_t *tips[] = {
        p->view->busy ? L"Refreshing data" : L"Refresh now",
        p->view->pinned ? L"Unpin window" : L"Keep window on top",
        compact ? L"Expand dashboard" : L"Open compact widget",
        L"Settings", L"Minimize", L"Hide to tray"
    };
    int first = width - 8 - button - (COUNT(tips) - 1) * step;
    int left = first;
    if (*p->view->update && !p->view->activity)
        left = draw_update_button(p, first - (compact ? 2 : 8));
    if (!compact) {
        freshness(p, box(left - 212, 0, 200, TITLE_HEIGHT));
        left -= 212;
    }
    label(p, box(x + 26, 0, smaller(120, left - x - 30), TITLE_HEIGHT), L"AiUsage", 13, white, true, DT_LEFT);
    for (int i = 0; i < COUNT(tips); ++i) {
        int action = ACT_REFRESH + i;
        RECT r = box(first + i * step, middle - button / 2, button, button);
        int target = add_target(p, r, action, tips[i]);
        bool active = (action == ACT_PIN && p->view->pinned) ||
                      (action == ACT_REFRESH && p->view->busy);
        if (active || hovered(p, target) || focused(p, target)) {
            COLORREF color = action == ACT_HIDE ? RGB(68, 36, 49) : raised;
            round_box(p, r, 6, color, color);
        }
        icon(p, action, r.left + button / 2, middle,
             active ? primary : hovered(p, target) ? white : secondary);
        if (focused(p, target))
            focus_ring(p, r);
    }
}

static void draw_scrollbar(Painter *p, RECT area, int total, int offset, int maximum)
{
    if (maximum <= 0 || area.bottom <= area.top)
        return;
    int height = area.bottom - area.top;
    int thumb = clamp(MulDiv(height, height, total), smaller(20, height), height);
    int y = area.top + MulDiv(height - thumb, offset, maximum);
    round_box(p, box(area.right - 4, area.top, 3, height), 2, grid, grid);
    round_box(p, box(area.right - 4, y, 3, thumb), 2, muted, muted);
}

static const wchar_t *meter_label(const Meter *meter, int kind)
{
    if (kind == GOOGLE) {
        if (_wcsicmp(meter->label, L"Gemini Models Weekly") == 0) return L"Gemini Weekly";
        if (_wcsicmp(meter->label, L"Gemini Models 5-hour") == 0) return L"Gemini 5-hour";
        if (_wcsicmp(meter->label, L"Claude and GPT models Weekly") == 0) return L"Claude + GPT Weekly";
        if (_wcsicmp(meter->label, L"Claude and GPT models 5-hour") == 0) return L"Claude + GPT 5-hour";
    }
    return with_default(meter->label, L"Usage");
}

static bool contains_word(const wchar_t *text, const wchar_t *word)
{
    size_t size = wcslen(word);
    for (; *text; ++text)
        if (_wcsnicmp(text, word, size) == 0)
            return true;
    return false;
}

static void draw_meter(Painter *p, RECT row, const Meter *meter, int kind, bool stale)
{
    bool percent = has_percent(meter);
    bool expires = !percent && contains_word(meter->label, L"reset");
    double remaining = fmin(100, meter->remaining);
    wchar_t value[128], tail[200], reset[64] = L"", date[96] = L"", tip[640];
    if (!percent)
        FORMAT(value, L"%ls", with_default(meter->value, L"Unknown"));
    else
        percent_text(value, COUNT(value), remaining);
    if (meter->reset > 0) {
        countdown(reset, COUNT(reset), p->now, meter->reset, expires);
        datetime_text(meter->reset, date, COUNT(date));
    }
    if (percent && *reset)
        FORMAT(tail, L"%ls  ·  %ls", value, reset);
    else
        FORMAT(tail, L"%ls", value);

    int width = row.right - row.left;
    const wchar_t *digits = value + (*value == L'-' || *value == L'$');
    bool numeric = percent || (*digits >= L'0' && *digits <= L'9');
    int tail_width = numeric ? number_width(p, tail, 11, true) : text_width(p, tail, 11, true);
    int available = smaller(width * 57 / 100, tail_width + 2);
    COLORREF warning = stale || (percent && remaining <= 10) ? amber : white;
    if (!percent && _wcsicmp(value, L"Disabled") == 0)
        warning = muted;
    label(p, box(row.left, row.top, width - available - 8, 16),
          meter_label(meter, kind), 12, secondary, false, DT_LEFT);
    RECT value_bounds = box(row.right - available, row.top, available, 16);
    if (numeric)
        number_label(p, value_bounds, tail, 11, warning, true, DT_RIGHT);
    else
        label(p, value_bounds, tail, 11, warning, true, DT_RIGHT);
    if (percent) {
        RECT track = box(row.left, row.top + 18, width, 4);
        round_box(p, track, 2, edge, edge);
        if (remaining > 0) {
            COLORREF color = remaining <= 10 ? amber : provider_color(kind);
            track.right = track.left + larger(2, (int)(width * remaining / 100 + 0.5));
            round_box(p, track, 2, color, color);
        }
    } else if (*reset) {
        label(p, box(row.left, row.top + 15, width, 15), reset, 11, muted, false, DT_RIGHT);
    } else if (is_prepaid(kind)) {
        line(p, row.left, row.bottom - 2, row.right, row.bottom - 2, grid);
    }

    FORMAT(tip, L"%ls\n%ls%ls%ls%ls%ls%ls%ls",
           with_default(meter->label, L"Usage"), value, percent ? L" remaining" : L"",
           percent && remaining == 0 ? L" (exhausted)" : L"",
           percent && *meter->value ? L"\n" : L"", percent ? meter->value : L"",
           *date ? (expires ? L"\nExpires " : L"\nReset ") : L"", date);
    add_target(p, row, ACT_NONE, tip);
}

static void draw_provider(Painter *p, RECT card, int index)
{
    const Provider *provider = &p->snapshot->providers[index];
    int kind = provider_kind(provider);
    const wchar_t *name = provider_name(provider, kind);
    const wchar_t *status = with_default(provider->status, L"Awaiting data");
    COLORREF accent = provider_color(kind);
    bool compact = p->view->compact;
    bool selected = !compact && p->view->filter == index;
    bool stale = _wcsicmp(status, L"Stale") == 0 || contains_word(provider->detail, L"stale quota");
    bool warning = stale || (!provider->success && *provider->status);
    wchar_t filter_tip[128], diagnostic[1024], stamp[96], age[40] = L"", source[192];
    FORMAT(filter_tip, selected ? L"Clear %ls filter" : L"Filter analytics to %ls", name);
    int first = p->layout->count;
    int target = compact ? -1 : add_target(p, card, ACT_PROVIDER + index, filter_tip);
    datetime_text(provider->updated, stamp, COUNT(stamp));
    if (provider->updated <= 0)
        stamp[0] = L'\0';
    else
        age_text(age, COUNT(age), p->now, provider->updated);
    FORMAT(diagnostic, L"%ls · %ls%ls%ls%ls%ls", name, status,
           *provider->detail ? L"\n" : L"", provider->detail, *stamp ? L"\nUpdated " : L"", stamp);

    int left = card.left + 13, right = card.right - 13;
    int width = right - left, top = card.top + CARD_HEADER;
    int count = meter_count(provider);
    /* A tooltip overlay within this card can also drive its hover outline. */
    bool hover = hovered(p, target);
    if (!compact && p->view->hover >= first) {
        int overlays = 0;
        RECT visible;
        for (int i = 0, y = top; i < count; ++i) {
            int height = meter_height(&provider->meters[i], kind);
            RECT row = physical(p, box(left, y, width, height));
            if (IntersectRect(&visible, &row, &p->clip)) ++overlays;
            y += height;
        }
        RECT empty = physical(p, box(left, top, width, 22));
        RECT footer = physical(p, box(left, card.bottom - 17, width, 15));
        if (count == 0 && IntersectRect(&visible, &empty, &p->clip)) ++overlays;
        if (IntersectRect(&visible, &footer, &p->clip)) ++overlays;
        hover = p->view->hover < p->layout->count + overlays;
    }

    COLORREF fill_color = selected ? blend(surface, accent, 9) : hover ? raised : surface;
    COLORREF border = selected ? blend(edge, accent, 62) : hover ? blend(edge, accent, 28) : edge;
    round_box(p, card, 10, fill_color, border);
    round_box(p, box(left, card.top + 7, 23, 23), 6,
              blend(fill_color, accent, 15), blend(fill_color, accent, 15));
    if (kind >= 0)
        icon(p, ICON_CLAUDE + kind, left + 11, card.top + 18, accent);
    else
        dot(p, left + 9, card.top + 16, 5, accent);
    label(p, box(left + 32, card.top + 6, width - 55, 25), name, 14, white, true, DT_LEFT);
    if (compact || warning) {
        RECT info = box(right - 18, card.top + 8, 18, 20);
        icon(p, ICON_INFO, right - 8, card.top + 18, warning ? amber : muted);
        if (compact)
            add_target(p, info, ACT_NONE, diagnostic);
    }
    for (int i = 0; i < count; ++i) {
        const Meter *meter = &provider->meters[i];
        int height = meter_height(meter, kind);
        RECT row = box(left, top, width, height);
        RECT physical_row = physical(p, row), visible;
        if (IntersectRect(&visible, &physical_row, &p->clip))
            draw_meter(p, row, meter, kind, stale);
        top += height;
    }
    if (count == 0) {
        RECT empty = box(left, top, width, 22);
        label(p, empty, status, 12, warning ? amber : secondary, false, DT_LEFT);
        add_target(p, empty, ACT_NONE, diagnostic);
    }
    if (!compact) {
        RECT footer = box(left, card.bottom - 17, width, 15);
        FORMAT(source, L"%ls%ls%ls", stale ? L"Stale" : status, *age ? L"  ·  " : L"", age);
        label(p, footer, source, 11, warning ? amber : muted, false, DT_LEFT);
        add_target(p, footer, ACT_NONE, diagnostic);
    }
    if (focused(p, target))
        focus_ring(p, card);
}

static void draw_quota(Painter *p, RECT area)
{
    Layout *layout = p->layout;
    int total = quota_height(p->snapshot, p->view->compact);
    int maximum = larger(0, total - (area.bottom - area.top));
    RECT pixels = physical(p, area), previous = p->clip;
    if (!IntersectRect(&layout->quotaArea, &pixels, &p->clip)) {
        p->view->quotaScroll = 0;
        return;
    }
    layout->quotaMax = maximum;
    p->view->quotaScroll = clamp(p->view->quotaScroll, 0, maximum);

    int saved = SaveDC(p->dc);
    if (!saved)
        return;
    p->clip = layout->quotaArea;
    IntersectClipRect(p->dc, p->clip.left, p->clip.top, p->clip.right, p->clip.bottom);
    int count = provider_count(p->snapshot);
    int y = area.top - p->view->quotaScroll;
    int width = area.right - area.left - (maximum > 0 ? 9 : 0);
    for (int i = 0; i < count && y < area.bottom; ++i) {
        int height = card_height(&p->snapshot->providers[i], p->view->compact);
        if (y + height > area.top)
            draw_provider(p, box(area.left, y, width, height), i);
        y += height + CARD_GAP;
    }
    if (count == 0) {
        RECT empty = box(area.left, y, width, 50);
        round_box(p, empty, 9, surface, edge);
        label(p, box(empty.left + 12, empty.top, width - 24, 50),
              p->snapshot->captured > 0 ? L"No providers enabled" :
              p->view->busy ? L"Loading provider data…" : L"Awaiting provider data",
              12, secondary, false, DT_LEFT);
    }
    RestoreDC(p->dc, saved);
    p->clip = previous;
    draw_scrollbar(p, area, total, p->view->quotaScroll, maximum);
}

/* A snapshot can split counts across rows, each of which can hold INT64_MAX tokens. */
enum { TOKENS_PER_BILLION = 1000000000 };
typedef struct TokenCount {
    uint64_t billions;
    unsigned remainder;
} TokenCount;

typedef struct Totals {
    TokenCount tokens[4], unpriced_tokens;
    double cost;
    int rows, priced;
} Totals;

typedef struct Model {
    const Usage *usage;
    Totals total;
} Model;

enum { LEADING_MODELS = 5, CHART_SERIES = LEADING_MODELS + 1 };
typedef struct Series {
    const wchar_t *name;
    COLORREF color;
    int action;
    TokenCount tokens, daily[30];
} Series;

typedef struct Analytics {
    int days, start, recorded, model_count, selected, series_count;
    bool google_history, ready;
    Totals total, daily[30];
    TokenCount mix;
    Model *models;
    Series series[CHART_SERIES];
} Analytics;

static void add_tokens(TokenCount *total, TokenCount count)
{
    unsigned remainder = total->remainder + count.remainder;
    total->billions += count.billions + remainder / TOKENS_PER_BILLION;
    total->remainder = remainder % TOKENS_PER_BILLION;
}

static TokenCount token_count(const Totals *t)
{
    TokenCount total = {0};
    for (int i = 0; i < COUNT(t->tokens); ++i)
        add_tokens(&total, t->tokens[i]);
    return total;
}

static double token_magnitude(TokenCount count)
{
    return (double)count.billions * TOKENS_PER_BILLION + count.remainder;
}

static TokenCount add_usage(Totals *t, const Usage *u)
{
    const int64_t fields[] = {u->input, u->output, u->read, u->write};
    bool priced = u->cost >= 0 && isfinite(u->cost);
    TokenCount tokens = {0};
    ++t->rows;
    for (int i = 0; i < COUNT(fields); ++i) {
        uint64_t n = fields[i] < 0 ? 0 : (uint64_t)fields[i];
        TokenCount count = {n / TOKENS_PER_BILLION, (unsigned)(n % TOKENS_PER_BILLION)};
        add_tokens(&tokens, count);
        add_tokens(&t->tokens[i], count);
        if (!priced)
            add_tokens(&t->unpriced_tokens, count);
    }
    if (priced) {
        t->cost += u->cost;
        ++t->priced;
    }
    return tokens;
}

static const wchar_t *model_name(const Usage *u)
{
    return with_default(u->model, L"Unknown model");
}

bool select_analytics_model(View *v, const Snapshot *s, int action)
{
    if (action == ACT_CLEAR_MODEL && *v->modelProvider) {
        *v->modelProvider = *v->modelFilter = L'\0';
        return true;
    }
    int row = action - ACT_MODEL;
    if (row < 0 || row >= s->rowCount || row >= COUNT(s->rows))
        return false;
    const Usage *u = &s->rows[row];
    if (u->provider < 0 || u->provider >= provider_count(s))
        return false;
    const wchar_t *id = s->providers[u->provider].id;
    if (wcscmp(v->modelProvider, id) == 0 && wcscmp(v->modelFilter, u->model) == 0) {
        *v->modelProvider = *v->modelFilter = L'\0';
    } else {
        wcscpy(v->modelProvider, id);
        wcscpy(v->modelFilter, u->model);
    }
    return true;
}

static int compare_model(const void *left, const void *right)
{
    const Usage *a = ((const Model *)left)->usage, *b = ((const Model *)right)->usage;
    int model = wcscmp(a->model, b->model);
    return model ? model : a->provider - b->provider;
}

static int compare_rank(const void *left, const void *right)
{
    TokenCount a = token_count(&((const Model *)left)->total);
    TokenCount b = token_count(&((const Model *)right)->total);
    if (a.billions != b.billions)
        return a.billions > b.billions ? -1 : 1;
    if (a.remainder != b.remainder)
        return a.remainder > b.remainder ? -1 : 1;
    return compare_model(left, right);
}

static COLORREF model_color(int rank)
{
    switch (rank) {
    case 0: return primary;
    case 1: return provider_color(CLAUDE);
    case 2: return RGB(111, 210, 190);
    case 3: return RGB(224, 150, 199);
    case 4: return provider_color(GOOGLE);
    default: return blend(surface, muted, 68);
    }
}

static Analytics collect_analytics(const Painter *p)
{
    const Snapshot *s = p->snapshot;
    Analytics a = {0};
    a.selected = -1;
    a.days = p->view->days;
    a.start = local_day(p->now) - a.days + 1;
    int count = clamp(s->rowCount, 0, COUNT(s->rows));
    int providers = provider_count(s);
    int filter = p->view->filter;
    bool model_filter = *p->view->modelProvider != L'\0';
    int google = -1, selected_provider = -1;
    for (int i = 0; i < providers; ++i) {
        if (provider_kind(&s->providers[i]) == GOOGLE)
            google = i;
        if (model_filter && wcscmp(s->providers[i].id, p->view->modelProvider) == 0)
            selected_provider = i;
    }
    if (count > 0)
        a.models = calloc((size_t)count, sizeof(a.models[0]));
    a.ready = count == 0 || a.models != NULL;
    for (int i = 0; i < count; ++i) {
        const Usage *u = &s->rows[i];
        if (u->provider < 0 || u->provider >= providers)
            continue;
        if (u->provider == google)
            a.google_history = true;
        int64_t day = (int64_t)u->day - a.start;
        if (day < 0 || day >= a.days || (filter >= 0 && u->provider != filter))
            continue;
        if (a.models)
            a.models[a.model_count++].usage = u;
    }
    int grouped = 0;
    if (a.model_count) {
        qsort(a.models, (size_t)a.model_count, sizeof(a.models[0]), compare_model);
        for (int i = 0; i < a.model_count; ++i) {
            const Usage *u = a.models[i].usage;
            if (grouped == 0 || compare_model(&a.models[i], &a.models[grouped - 1]) != 0)
                a.models[grouped++] = (Model){.usage = u};
            add_usage(&a.models[grouped - 1].total, u);
        }
        qsort(a.models, (size_t)grouped, sizeof(a.models[0]), compare_rank);
    }
    a.model_count = grouped;
    for (int i = 0; i < grouped; ++i) {
        const Model *m = &a.models[i];
        add_tokens(&a.mix, token_count(&m->total));
        if (m->usage->provider == selected_provider && wcscmp(m->usage->model, p->view->modelFilter) == 0)
            a.selected = i;
    }

    bool by_model = p->view->groupModels && a.ready;
    int leading = smaller(a.model_count, LEADING_MODELS);
    if (by_model && model_filter) {
        if (a.selected >= 0) {
            const Usage *u = a.models[a.selected].usage;
            a.series[a.series_count++] = (Series){
                .name = model_name(u), .color = model_color(a.selected),
                .action = ACT_MODEL + (int)(u - s->rows)
            };
        }
    } else if (by_model) {
        for (int i = 0; i < leading; ++i) {
            const Usage *u = a.models[i].usage;
            a.series[a.series_count++] = (Series){
                .name = model_name(u), .color = model_color(i),
                .action = ACT_MODEL + (int)(u - s->rows)
            };
        }
        if (grouped > leading)
            a.series[a.series_count++] = (Series){.name = L"Other models", .color = model_color(leading)};
    } else {
        for (int i = 0; i < providers; ++i) {
            const Provider *provider = &s->providers[i];
            int kind = provider_kind(provider);
            a.series[a.series_count++] = (Series){
                .name = provider_name(provider, kind), .color = provider_color(kind),
                .action = ACT_PROVIDER + i
            };
        }
    }

    for (int i = 0; i < count; ++i) {
        const Usage *u = &s->rows[i];
        int64_t day = (int64_t)u->day - a.start;
        if (day < 0 || day >= a.days || u->provider < 0 || u->provider >= providers ||
            (filter >= 0 && u->provider != filter) ||
            (model_filter && (u->provider != selected_provider || wcscmp(u->model, p->view->modelFilter) != 0)))
            continue;
        if (a.daily[day].rows == 0)
            ++a.recorded;
        TokenCount tokens = add_usage(&a.daily[day], u);
        add_usage(&a.total, u);
        if (a.days == 1 || !a.series_count)
            continue;
        int series = u->provider;
        if (by_model) {
            series = 0;
            if (!model_filter) {
                Model key = {.usage = u};
                while (series < leading && compare_model(&key, &a.models[series]) != 0)
                    ++series;
                if (series == a.series_count)
                    continue;
            }
        }
        add_tokens(&a.series[series].daily[day], tokens);
        add_tokens(&a.series[series].tokens, tokens);
    }
    return a;
}

static void compact_number(wchar_t *text, size_t count, double value)
{
    const wchar_t *const suffix[] = {L"", L"K", L"M", L"B", L"T", L"Q"};
    int i = 0;
    while (value >= 999.95 && i < COUNT(suffix) - 1) {
        value /= 1000;
        ++i;
    }
    double nearest = round(value);
    if (i == 0 || fabs(value - nearest) < 0.05)
        format(text, count, L"%.0f%ls", value, suffix[i]);
    else
        format(text, count, L"%.1f%ls", value, suffix[i]);
}

static void exact_number(wchar_t *out, int capacity, TokenCount count)
{
    wchar_t raw[40];
    if (count.billions)
        FORMAT(raw, L"%llu%09u", (unsigned long long)count.billions, count.remainder);
    else
        FORMAT(raw, L"%u", count.remainder);
    if (!GetNumberFormatW(LOCALE_USER_DEFAULT, 0, raw,
                          &(NUMBERFMTW){0, 1, 3, L".", L",", 1}, out, capacity))
        format(out, (size_t)capacity, L"%ls", raw);
}

static void cost_text(wchar_t *text, size_t count, const Totals *t, bool mark_partial)
{
    if (!t->priced || !isfinite(t->cost))
        format(text, count, L"—");
    else {
        const wchar_t *star = mark_partial && t->priced < t->rows ? L"*" : L"";
        if (t->cost > 0 && t->cost < 0.01)
            format(text, count, L"<$0.01%ls", star);
        else if (t->cost > 1e12)
            format(text, count, L"$%.2e%ls", t->cost, star);
        else
            format(text, count, L"$%.2f%ls", t->cost, star);
    }
}

static void cost_detail(wchar_t *text, size_t count, const Totals *t)
{
    wchar_t amount[40], unpriced[48];
    cost_text(amount, COUNT(amount), t, false);
    exact_number(unpriced, COUNT(unpriced), t->unpriced_tokens);
    if (!t->rows)
        format(text, count, L"No local cost data");
    else if (!t->priced)
        format(text, count, L"Rates unavailable for %ls tokens", unpriced);
    else if (!isfinite(t->cost))
        format(text, count, L"Cost estimate unavailable");
    else if (t->priced < t->rows)
        format(text, count, L"Partial estimate · %ls USD\n%ls tokens have no known price", amount, unpriced);
    else
        format(text, count, L"Estimated API cost %ls USD", amount);
}

static void draw_periods(Painter *p, RECT bounds)
{
    static const int days[] = {1, 7, 30};
    static const wchar_t *const captions[] = {L"Today", L"7 days", L"30 days"};
    int width = bounds.right - bounds.left - 4;
    round_box(p, bounds, 7, surface, edge);
    for (int i = 0; i < COUNT(days); ++i) {
        int left = bounds.left + 2 + width * i / COUNT(days);
        RECT r = box(left, bounds.top + 2, bounds.left + 2 + width * (i + 1) / COUNT(days) - left,
                     bounds.bottom - bounds.top - 4);
        wchar_t tip[64];
        FORMAT(tip, i == 0 ? L"Show today’s local history" : L"Show %ls of local history", captions[i]);
        int target = add_target(p, r, ACT_TODAY + i, tip);
        bool selected = p->view->days == days[i];
        if (selected || hovered(p, target)) {
            COLORREF color = selected ? blend(surface, primary, 17) : raised;
            round_box(p, r, 5, color, color);
        }
        label(p, r, captions[i], 11, selected ? primary : secondary, true, DT_CENTER);
        if (focused(p, target))
            focus_ring(p, r);
    }
}

static double chart_step(double raw)
{
    static const double increments[] = {1, 2, 2.5, 5, 10};
    if (raw <= 1)
        return 1;
    double magnitude = pow(10, floor(log10(raw)));
    for (int i = 0; i < COUNT(increments); ++i)
        if (raw <= increments[i] * magnitude)
            return increments[i] * magnitude;
    return 10 * magnitude;
}

static void draw_plot(Painter *p, RECT plot, const Analytics *a)
{
    double peak = 0;
    for (int i = 0; i < a->days; ++i)
        peak = fmax(peak, token_magnitude(token_count(&a->daily[i])));
    int width = plot.right - plot.left, height = plot.bottom - plot.top;
    int ideal_lines = height < 69 ? 2 : 3;
    double step = chart_step(peak / ideal_lines);
    int divisions = peak > 0 ? larger(1, (int)ceil(peak / step)) : ideal_lines;
    double ceiling = step * divisions;
    for (int i = 0; i <= divisions; ++i) {
        int y = plot.bottom - height * i / divisions;
        line(p, plot.left, y, plot.right, y, i == 0 ? edge : grid);
        if (i == 0 || peak > 0) {
            wchar_t tick[32];
            compact_number(tick, COUNT(tick), step * i);
            number_label(p, box(plot.left - 47, y - 8, 39, 16), tick, 11, secondary, false, DT_RIGHT);
        }
    }

    for (int i = 0; i < a->days; ++i) {
        const Totals *day = &a->daily[i];
        int left = plot.left + i * width / a->days, right = plot.left + (i + 1) * width / a->days;
        int slot = right - left, center = left + slot / 2;
        int bar = smaller(34, larger(2, slot * (a->days > 7 ? 68 : 56) / 100));
        bool last = i == a->days - 1;
        wchar_t date[96], exact[48], cost[180], tip[1024];
        date_text(a->start + i, L"dddd, MMMM d, yyyy", date, COUNT(date));
        exact_number(exact, COUNT(exact), token_count(day));
        cost_detail(cost, COUNT(cost), day);
        if (day->rows)
            FORMAT(tip, L"%ls\n%ls tokens\n%ls", date, exact, cost);
        else
            FORMAT(tip, L"%ls\nNo local usage recorded", date);
        for (int j = 0; j < a->series_count; ++j) {
            const Series *series = &a->series[j];
            if (token_magnitude(series->daily[i]) <= 0)
                continue;
            exact_number(exact, COUNT(exact), series->daily[i]);
            size_t length = wcslen(tip);
            format(tip + length, COUNT(tip) - length, L"\n%.56ls%ls · %ls",
                   series->name, wcslen(series->name) > 56 ? L"…" : L"", exact);
        }
        int target = add_target(p, box(left, plot.top - 2, slot, height + 22), ACT_NONE, tip);
        bool hover = hovered(p, target);
        if (hover)
            round_box(p, box(left, plot.top - 2, slot, height + 3),
                      4, blend(surface, primary, 12), blend(surface, primary, 25));

        double tokens = token_magnitude(token_count(day));
        if (tokens > 0) {
            int tall = larger(1, (int)round(height * tokens / ceiling));
            int bottom = plot.bottom;
            double cumulative = 0;
            for (int j = 0; j < a->series_count; ++j) {
                const Series *series = &a->series[j];
                cumulative += token_magnitude(series->daily[i]);
                int top = plot.bottom - (int)round(tall * cumulative / tokens);
                if (top < bottom) {
                    fill(p, box(center - bar / 2, top, bar, bottom - top),
                         hover ? blend(series->color, white, 14) : series->color);
                    if (bottom != plot.bottom && bottom - top >= 4)
                        fill(p, box(center - bar / 2, bottom - 1, bar, 1), surface);
                    bottom = top;
                }
            }
        } else if (peak > 0) {
            fill(p, box(center - bar / 2, plot.bottom - 1, bar, 2), edge);
        }

        int frequency = width < 420 ? 9 : 6;
        if (a->days <= 7 || i == 0 || last || (i % frequency == 0 && i < a->days - 3)) {
            wchar_t caption[64];
            date_text(a->start + i, a->days == 7 ? L"ddd" : L"MMM d", caption, COUNT(caption));
            int label_x = clamp(center, plot.left + 18, plot.right - 18);
            label(p, box(label_x - 23, plot.bottom + 5, 46, 15), caption, 11,
                  last || hover ? white : secondary, last || hover, DT_CENTER);
        }
    }
    if (peak == 0)
        label(p, plot, a->total.rows ? L"No tokens recorded" : L"No local usage in this period",
              12, secondary, false, DT_CENTER);
}

static void draw_groups(Painter *p, RECT r)
{
    static const wchar_t *const groups[] = {L"Provider", L"Model"};
    round_box(p, r, 6, ink, edge);
    for (int i = 0; i < COUNT(groups); ++i) {
        int half = (r.right - r.left - 4) / 2;
        RECT item = box(r.left + 2 + half * i, r.top + 2, half, r.bottom - r.top - 4);
        bool selected = p->view->groupModels == (i != 0);
        int target = add_target(p, item, ACT_GROUP_PROVIDERS + i,
                                i == 0 ? L"Stack daily tokens by provider" : L"Stack daily tokens by model");
        if (selected || hovered(p, target)) {
            COLORREF color = selected ? blend(surface, primary, 17) : raised;
            round_box(p, item, 4, color, color);
        }
        label(p, item, groups[i], 11, selected ? primary : secondary, true, DT_CENTER);
        if (focused(p, target))
            focus_ring(p, item);
    }
}

static int model_target(Painter *p, RECT row, const Analytics *a, int rank)
{
    const Model *model = &a->models[rank];
    const Provider *provider = &p->snapshot->providers[model->usage->provider];
    wchar_t exact[48], cost[180], tip[512];
    TokenCount tokens = token_count(&model->total);
    exact_number(exact, COUNT(exact), tokens);
    cost_detail(cost, COUNT(cost), &model->total);
    double mix = token_magnitude(a->mix);
    double share = mix > 0 ? token_magnitude(tokens) * 100 / mix : 0;
    FORMAT(tip, L"%ls · %ls\n%ls tokens · %.1f%% of model mix\n%ls\n%ls",
           model_name(model->usage), provider_name(provider, provider_kind(provider)), exact, share, cost,
           a->selected == rank ? L"Select to clear this model filter" : L"Select to filter analytics to this model");
    return add_target(p, row, ACT_MODEL + (int)(model->usage - p->snapshot->rows), tip);
}

static void draw_today(Painter *p, RECT area, const Analytics *a)
{
    int width = area.right - area.left;
    int available = area.bottom - area.top;
    int count = a->selected >= 0 ? 1 : smaller(a->model_count, available / 20);
    count = smaller(count, LEADING_MODELS);
    if (!a->total.rows || !a->ready || count == 0 || !token_magnitude(token_count(&a->total))) {
        const wchar_t *message = L"No local usage today";
        if (!a->ready)
            message = L"Model rankings unavailable";
        else if (a->total.rows)
            message = L"No tokens recorded today";
        label(p, area, message, 12, secondary, false, DT_CENTER);
        return;
    }

    int name_width = clamp(width * 33 / 100, 92, 188);
    int bars = width - name_width - 69;
    int height = smaller(26, available / count);
    int first = larger(0, a->selected);
    double largest = token_magnitude(token_count(&a->models[first].total));
    for (int i = 0; i < count; ++i) {
        int rank = first + i, y = area.top + i * height;
        const Model *model = &a->models[rank];
        double tokens = token_magnitude(token_count(&model->total));
        wchar_t amount[36];
        compact_number(amount, COUNT(amount), tokens);
        RECT row = box(area.left - 4, y, width + 8, height);
        int target = model_target(p, row, a, rank);
        if (hovered(p, target) || a->selected == rank)
            round_box(p, row, 5, raised, raised);
        label(p, box(area.left, y, name_width - 9, height), model_name(model->usage),
              12, white, true, DT_LEFT);
        RECT track = box(area.left + name_width, y + (height - 8) / 2, bars, 8);
        round_box(p, track, 4, grid, grid);
        if (tokens > 0) {
            track.right = track.left + larger(1, (int)round(bars * tokens / largest));
            COLORREF color = model_color(rank);
            round_box(p, track, 4, color, color);
        }
        number_label(p, box(area.right - 61, y, 61, height), amount, 12, white, true, DT_RIGHT);
        if (focused(p, target))
            focus_ring(p, row);
    }
}

static void draw_legend(Painter *p, RECT area, const Analytics *a, const int *indices, int count, int columns)
{
    int width = area.right - area.left;
    for (int i = 0; i < count; ++i) {
        const Series *series = &a->series[indices[i]];
        int column = i % columns;
        int left = area.left + column * width / columns;
        RECT item = box(left, area.top + i / columns * 19,
                        area.left + (column + 1) * width / columns - left - 4, 18);
        wchar_t tip[420], exact[48];
        exact_number(exact, COUNT(exact), series->tokens);
        double share = token_magnitude(series->tokens) * 100 / token_magnitude(token_count(&a->total));
        if (series->action >= ACT_MODEL) {
            const Usage *u = &p->snapshot->rows[series->action - ACT_MODEL];
            const Provider *provider = &p->snapshot->providers[u->provider];
            FORMAT(tip, L"%ls · %ls\n%ls tokens · %.1f%% of total\nSelect to toggle this model filter",
                   series->name, provider_name(provider, provider_kind(provider)), exact, share);
        } else if (series->action >= ACT_PROVIDER) {
            FORMAT(tip, L"%ls\n%ls tokens · %.1f%% of total\nSelect to toggle this provider filter",
                   series->name, exact, share);
        } else {
            FORMAT(tip, L"%ls\n%ls tokens across %d models outside the top %d",
                   series->name, exact, a->model_count - LEADING_MODELS, LEADING_MODELS);
        }
        int target = add_target(p, item, series->action, tip);
        if (hovered(p, target))
            round_box(p, item, 4, raised, raised);
        dot(p, item.left + 4, item.top + 5, 8, series->color);
        label(p, box(item.left + 17, item.top, item.right - item.left - 21, 18),
              series->name, 11, secondary, true, DT_LEFT);
        if (focused(p, target))
            focus_ring(p, item);
    }
}

static void draw_chart(Painter *p, RECT card, const Analytics *a)
{
    int width = card.right - card.left;
    int pad = width < 405 ? 12 : 16;
    int left = card.left + pad, right = card.right - pad, top = card.top + 9;
    int half = (right - left) / 2;
    bool short_card = card.bottom - card.top < 200;
    int hero_height = short_card ? 30 : 37;
    int hero_bottom = top + 15 + hero_height;
    wchar_t total[36], exact[48], cost[40], cost_tip[180], tip[380];
    compact_number(total, COUNT(total), token_magnitude(token_count(&a->total)));
    exact_number(exact, COUNT(exact), token_count(&a->total));
    cost_text(cost, COUNT(cost), &a->total, false);
    cost_detail(cost_tip, COUNT(cost_tip), &a->total);

    round_box(p, card, 12, surface, edge);
    label(p, box(left, top, half, 15), L"Total tokens", 12, secondary, true, DT_LEFT);
    RECT total_box = box(left, top + 15, half, hero_height);
    number_label(p, total_box, a->total.rows ? total : L"—", short_card ? 27 : 32, white, true, DT_LEFT);
    FORMAT(tip, a->total.rows ? L"%ls local tokens" : L"No local usage in this period", exact);
    add_target(p, total_box, ACT_NONE, tip);

    label(p, box(right - half, top, half, 15),
          a->total.rows && !a->total.priced ? L"API rates unavailable" :
          a->total.priced < a->total.rows ? L"Est. API cost (partial)" : L"Est. API cost",
          12, a->total.priced < a->total.rows ? amber : secondary, true, DT_RIGHT);
    number_label(p, box(right - half, top + 15, half, hero_height), cost,
                 short_card ? 22 : 26, white, true, DT_RIGHT);
    FORMAT(tip, L"%ls\nAPI-equivalent pricing. Subscription billing is separate.", cost_tip);
    add_target(p, box(right - half, top, half, hero_bottom - top), ACT_NONE, tip);

    line(p, left, hero_bottom + 4, right, hero_bottom + 4, edge);
    int row = hero_bottom + 10;
    const wchar_t *caption = a->days == 1 ? L"Today by model" : L"Daily tokens";
    if (a->days != 1 && *p->view->modelProvider)
        caption = with_default(p->view->modelFilter, L"Unknown model");
    label(p, box(left, row, right - left - (a->days == 1 ? 0 : 138), 24),
          caption, 13, white, true, DT_LEFT);
    if (a->days == 1) {
        draw_today(p, (RECT){left, row + 25, right, card.bottom - 9}, a);
        return;
    }

    draw_groups(p, box(right - 130, row, 130, 23));
    int visible[CHART_SERIES], count = 0;
    for (int i = 0; i < a->series_count; ++i)
        if (token_magnitude(a->series[i].tokens) > 0)
            visible[count++] = i;
    int columns = smaller(count, p->view->groupModels ? 3 : COUNT(p->snapshot->providers));
    int legend_height = count ? (count + columns - 1) / columns * 19 : 0;
    RECT plot = {left + 43, row + 33, right, card.bottom - 27 - legend_height};
    if (plot.bottom - plot.top > 12 && plot.right - plot.left > 55) {
        draw_plot(p, plot, a);
        if (count)
            draw_legend(p, box(left, plot.bottom + 23, right - left, legend_height),
                        a, visible, count, columns);
    }
}

static void draw_summary(Painter *p, RECT card, const Totals *total)
{
    static const wchar_t *const labels[] = {L"Input", L"Output", L"Cache read", L"Cache write"};
    int width = card.right - card.left, height = card.bottom - card.top;
    int pad = width < 405 ? 10 : 15;
    round_box(p, card, 9, surface, edge);
    for (int i = 0; i < COUNT(labels); ++i) {
        int x = card.left + width * i / COUNT(labels);
        int w = card.left + width * (i + 1) / COUNT(labels) - x;
        wchar_t amount[32], exact[48], tip[120];
        if (i > 0)
            line(p, x, card.top + 9, x, card.bottom - 9, edge);
        compact_number(amount, COUNT(amount), token_magnitude(total->tokens[i]));
        exact_number(exact, COUNT(exact), total->tokens[i]);
        label(p, box(x + pad, card.top + 4, w - 2 * pad, 15), labels[i], 11, muted, false, DT_LEFT);
        number_label(p, box(x + pad, card.top + 20, w - 2 * pad, height - 23),
                     total->rows ? amount : L"—", 15, white, true, DT_LEFT);
        FORMAT(tip, total->rows ? L"%ls · %ls tokens" : L"%ls · No local data", labels[i], exact);
        add_target(p, box(x, card.top, w, height), ACT_NONE, tip);
    }
}

static void draw_ring(HDC dc, int size, const Analytics *a)
{
    const double circle = 6.283185307179586;
    int leading = smaller(a->model_count, LEADING_MODELS);
    int slices = leading + (a->model_count > leading);
    int ring = larger(1, size / 8);
    double total = token_magnitude(a->mix), radius = size / 2.0, cumulative = 0;
    fill_pixels(dc, (RECT){0, 0, size, size}, surface);
    HGDIOBJ pen = SelectObject(dc, GetStockObject(NULL_PEN));
    HGDIOBJ brush = SelectObject(dc, GetStockObject(DC_BRUSH));
    SetDCBrushColor(dc, grid);
    Ellipse(dc, 0, 0, size, size);
    for (int i = 0; i < slices && total > 0; ++i) {
        double tokens = i < leading ? token_magnitude(token_count(&a->models[i].total)) : total - cumulative;
        if (tokens <= 0)
            continue;
        double start = cumulative / total * circle;
        cumulative = fmin(total, cumulative + tokens);
        double end = cumulative / total * circle;
        int segments = clamp((int)ceil((end - start) * 18), 1, 114);
        POINT points[116] = {{(int)radius, (int)radius}};
        for (int j = 0; j <= segments; ++j) {
            double angle = start + (end - start) * j / segments;
            points[j + 1] = (POINT){(int)round(radius + radius * sin(angle)),
                                    (int)round(radius - radius * cos(angle))};
        }
        COLORREF color = model_color(i);
        if (a->selected >= 0 && smaller(a->selected, LEADING_MODELS) != i)
            color = blend(surface, color, 48);
        SetDCBrushColor(dc, color);
        Polygon(dc, points, segments + 2);
    }
    SetDCBrushColor(dc, surface);
    Ellipse(dc, ring, ring, size - ring, size - ring);
    SelectObject(dc, brush);
    SelectObject(dc, pen);
}

static void draw_donut(Painter *p, RECT area, const Analytics *a)
{
    int size = smaller(134, smaller(area.right - area.left - 12, area.bottom - area.top - 4));
    if (size < 20)
        return;
    int x = (area.left + area.right - size) / 2, y = (area.top + area.bottom - size) / 2;
    int pixels = px(p, size);
    /* GDI has no antialiasing. Draw large and let the halftone filter shrink it. */
    int scale = p->dpi >= 144 ? 2 : 4;
    HDC large = CreateCompatibleDC(p->dc);
    HBITMAP bitmap = large ? CreateCompatibleBitmap(p->dc, pixels * scale, pixels * scale) : NULL;
    HGDIOBJ original = bitmap ? SelectObject(large, bitmap) : NULL;
    if (original && original != HGDI_ERROR) {
        draw_ring(large, pixels * scale, a);
        int mode = SetStretchBltMode(p->dc, HALFTONE);
        SetBrushOrgEx(p->dc, 0, 0, NULL);
        StretchBlt(p->dc, px(p, x), px(p, y), pixels, pixels, large, 0, 0,
                   pixels * scale, pixels * scale, SRCCOPY);
        SetStretchBltMode(p->dc, mode);
        SelectObject(large, original);
    }
    if (bitmap)
        DeleteObject(bitmap);
    if (large)
        DeleteDC(large);
    int ring = larger(5, size / 8);
    if (size >= 65) {
        wchar_t count[32];
        FORMAT(count, L"%d", a->model_count);
        number_label(p, box(x + ring, y + size / 2 - 19, size - 2 * ring, 23),
                     count, 20, white, true, DT_CENTER);
        label(p, box(x + ring, y + size / 2 + 3, size - 2 * ring, 15),
              a->model_count == 1 ? L"model" : L"models", 11, muted, false, DT_CENTER);
    }
    wchar_t exact[48], tip[180];
    exact_number(exact, COUNT(exact), a->mix);
    FORMAT(tip, L"Model mix\n%ls tokens across %d models%ls", exact, a->model_count,
           a->model_count > LEADING_MODELS ? L"\nGray combines models outside the top five" : L"");
    add_target(p, box(x, y, size, size), ACT_NONE, tip);
}

static void draw_models(Painter *p, RECT card, const Analytics *a)
{
    int width = card.right - card.left;
    int pad = width < 405 ? 11 : 15;
    int left = card.left + pad, right = card.right - pad;
    p->layout->modelMax = 0;
    round_box(p, card, 10, surface, edge);
    label(p, box(left, card.top + 5, 104, 24), L"Model mix", 14, white, true, DT_LEFT);
    if (*p->view->modelProvider) {
        RECT clear = box(left + 89, card.top + 6, 104, 21);
        wchar_t tip[200];
        FORMAT(tip, L"Clear model filter · %ls", with_default(p->view->modelFilter, L"Unknown model"));
        int target = add_target(p, clear, ACT_CLEAR_MODEL, tip);
        COLORREF color = hovered(p, target) ? raised : blend(surface, primary, 15);
        round_box(p, clear, 5, color, color);
        label(p, clear, L"Clear model filter", 11, primary, true, DT_CENTER);
        if (focused(p, target))
            focus_ring(p, clear);
    }
    if (a->model_count == 0) {
        label(p, box(left, card.top + 31, width - 2 * pad, 19),
              a->ready ? L"No models recorded in this period" : L"Model rankings unavailable",
              12, muted, false, DT_LEFT);
        p->view->modelScroll = 0;
        return;
    }
    bool short_list = card.bottom - card.top < 112;
    int row_height = short_list ? 22 : 35;
    int split = short_list ? 0 : clamp(width / 4, 82, 164);
    draw_donut(p, (RECT){left - 3, card.top + 32, left + (split ? split : 44), card.bottom - 4}, a);
    left += split ? split : 50;
    if (split)
        line(p, left - 1, card.top + 36, left - 1, card.bottom - 12, edge);
    left += 10;
    int total = a->model_count * row_height;
    RECT area = {left - 5, card.top + 32, card.right - 5, card.bottom - 5};
    if (short_list) {
        int rows = (area.bottom - area.top) / row_height;
        if (rows > 0)
            area.bottom = area.top + rows * row_height;
    }
    RECT clip = physical(p, area), previous = p->clip;
    if (!IntersectRect(&p->layout->modelArea, &clip, &p->clip)) {
        p->view->modelScroll = 0;
        return;
    }
    int maximum = larger(0, total - (area.bottom - area.top));
    p->layout->modelMax = maximum;
    p->layout->modelRowHeight = row_height;
    p->view->modelScroll = clamp(p->view->modelScroll, 0, maximum);
    if (maximum > 0)
        right -= 5;
    int list_width = right - left;
    int cost_width = list_width < 275 ? 56 : 82;
    int tokens_width = list_width < 275 ? 48 : 65;
    int tokens_right = right - cost_width - 10;
    int name_width = tokens_right - tokens_width - left - 19;
    label(p, box(tokens_right - tokens_width, card.top + 6, tokens_width, 22), L"Tokens", 11, muted, false, DT_RIGHT);
    label(p, box(right - cost_width, card.top + 6, cost_width, 22),
          list_width < 275 ? L"Est. cost" : L"Est. API cost", 11, muted, false, DT_RIGHT);
    line(p, left, area.top, right, area.top, edge);

    int saved = SaveDC(p->dc);
    if (!saved)
        return;
    p->clip = p->layout->modelArea;
    IntersectClipRect(p->dc, p->clip.left, p->clip.top, p->clip.right, p->clip.bottom);
    for (int i = p->view->modelScroll / row_height; i < a->model_count; ++i) {
        int y = area.top - p->view->modelScroll + i * row_height;
        if (y >= area.bottom)
            break;
        const Model *model = &a->models[i];
        const Provider *provider = &p->snapshot->providers[model->usage->provider];
        int kind = provider_kind(provider);
        const wchar_t *name = model_name(model->usage), *source = provider_name(provider, kind);
        RECT row = {left - 4, y + 1, right + 4, y + row_height};
        wchar_t tokens[36], cost[40];
        compact_number(tokens, COUNT(tokens), token_magnitude(token_count(&model->total)));
        cost_text(cost, COUNT(cost), &model->total, true);
        int target = model_target(p, row, a, i);
        if (hovered(p, target) || a->selected == i) {
            COLORREF color = a->selected == i ? blend(surface, primary, 15) : raised;
            round_box(p, row, 5, color, color);
        }
        dot(p, left, y + (short_list ? 7 : 8), 8, model_color(i));
        label(p, box(left + 13, y + (short_list ? 0 : 2), name_width, short_list ? row_height : 16),
              name, 12, white, true, DT_LEFT);
        if (!short_list)
            label(p, box(left + 13, y + 17, name_width, 14), source, 11, muted, false, DT_LEFT);
        number_label(p, box(tokens_right - tokens_width, y, tokens_width, row_height),
                     tokens, 12, white, true, DT_RIGHT);
        number_label(p, box(right - cost_width, y, cost_width, row_height), cost, 12,
                     model->total.priced < model->total.rows ? amber : secondary, false, DT_RIGHT);
        if (focused(p, target))
            focus_ring(p, row);
        if (i + 1 < a->model_count)
            line(p, left, y + row_height, right, y + row_height, grid);
    }
    RestoreDC(p->dc, saved);
    p->clip = previous;
    draw_scrollbar(p, area, total, p->view->modelScroll, maximum);
}

static void draw_quota_only(Painter *p, RECT card, int kind)
{
    int left = card.left + 19;
    int top = card.top + 18;
    int width = card.right - left - 16;
    round_box(p, card, 11, surface, edge);
    bool google = kind == GOOGLE;
    COLORREF tint = blend(surface, provider_color(kind), 15);
    round_box(p, box(left, top, 33, 33), 8, tint, tint);
    icon(p, ICON_CLAUDE + kind, left + 16, top + 16, provider_color(kind));
    label(p, box(left, top + 44, width, 31), google ? L"Quota only" : L"Credits only", 24, white, true, DT_LEFT);
    label(p, box(left, top + 79, width, 19), google ? L"Antigravity quota is shown alongside this panel." :
          L"Credits, limits and spending are shown alongside this panel.",
          13, secondary, false, DT_LEFT);
    label(p, box(left, top + 101, width, 19), google ? L"Track future AGY tokens in Settings > Connections." :
          L"AiUsage does not collect OpenRouter token history.",
          13, secondary, false, DT_LEFT);
    p->view->modelScroll = 0;
}

static void draw_coverage(Painter *p, RECT footer, const Analytics *a, int quota_only)
{
    wchar_t text[120], start[48], end[48], cost[170], tip[1024];
    const Snapshot *s = p->snapshot;
    bool google_enabled = false;
    for (int i = 0; i < provider_count(s); ++i)
        if ((p->view->filter < 0 || p->view->filter == i) && provider_kind(&s->providers[i]) == GOOGLE)
            google_enabled = true;
    if (quota_only == GOOGLE)
        FORMAT(text, L"Google Antigravity  ·  Quota only");
    else if (quota_only == OPENROUTER)
        FORMAT(text, L"OpenRouter  ·  Credits only");
    else if (a->days == 1)
        FORMAT(text, a->recorded ? L"Local history  ·  Today" : L"Local history  ·  No usage today");
    else
        FORMAT(text, L"Local history  ·  %d of %d days with data", a->recorded, a->days);

    date_text(a->start, L"MMM d, yyyy", start, COUNT(start));
    date_text(a->start + a->days - 1, L"MMM d, yyyy", end, COUNT(end));
    cost_detail(cost, COUNT(cost), &a->total);
    if (quota_only == OPENROUTER)
        FORMAT(tip, L"OpenRouter reports credits, limits and spending.\nAiUsage does not collect its token history.");
    else if (quota_only == GOOGLE)
        FORMAT(tip, L"Google Antigravity quota is available separately.\nTrack future AGY tokens in Settings > Connections.");
    else
        FORMAT(tip, L"%ls – %ls\n%d of %d selected days have local usage.\n%ls%ls%ls",
               start, end, a->recorded, a->days,
               a->total.priced < a->total.rows ? cost : L"Counts reflect usage recorded by local tools.",
               google_enabled ? L"\n" : L"", google_enabled ? (a->google_history ?
               L"Antigravity history contains usage recorded since tracking began." :
               L"Antigravity is quota only. Track future AGY tokens in Settings > Connections.") : L"");
    for (int i = 0; i < provider_count(s); ++i) {
        const Provider *provider = &s->providers[i];
        if ((p->view->filter >= 0 && p->view->filter != i) || !*provider->note)
            continue;
        const wchar_t *name = provider_name(provider, provider_kind(provider));
        size_t used = wcslen(tip);
        int limit = p->view->filter < 0 ? 160 : 550;
        format(tip + used, COUNT(tip) - used, L"\n\n%ls\n%.*ls%ls", name, limit, provider->note,
               wcslen(provider->note) > (size_t)limit ? L"…" : L"");
    }

    RECT info = box(footer.right - 108, footer.top, 108, footer.bottom - footer.top);
    int target = add_target(p, info, ACT_NONE, tip);
    label(p, box(footer.left, footer.top, info.left - footer.left - 8, footer.bottom - footer.top),
          text, 11, muted, false, DT_LEFT);
    icon(p, ICON_INFO, info.left + 9, (info.top + info.bottom) / 2, hovered(p, target) ? white : secondary);
    label(p, box(info.left + 20, info.top, 88, info.bottom - info.top), L"Coverage notes",
          11, hovered(p, target) ? white : secondary, false, DT_LEFT);
}

static void draw_overview(Painter *p, int width, int height)
{
    int margin = width < 750 ? 17 : 24, gap = width < 750 ? 15 : 20;
    int quota_width = clamp((width - margin * 2) * 32 / 100, 205, 294);
    int analytics_left = margin + quota_width + gap, right = width - margin;
    int section = TITLE_HEIGHT + 12;
    int top = section + 35, bottom = height - 38;
    int all_width = quota_width < 240 ? 79 : 86;
    RECT all = box(margin + quota_width - all_width, section + 1, all_width, 26);
    label(p, box(margin + 2, section, quota_width - all_width - 7, 28), L"Quota remaining",
          quota_width < 245 ? 14 : 17, white, true, DT_LEFT);
    int target = add_target(p, all, ACT_ALL, L"Show analytics for all enabled providers");
    bool selected = p->view->filter == -1;
    COLORREF all_color = selected ? blend(surface, primary, 16) : hovered(p, target) ? raised : surface;
    round_box(p, all, 6, all_color, selected ? all_color : edge);
    label(p, all, L"All providers", 11, selected ? primary : secondary, true, DT_CENTER);
    if (focused(p, target))
        focus_ring(p, all);

    int kind = -1;
    wchar_t heading_text[64] = L"Token analytics";
    if (p->view->filter >= 0) {
        const Provider *provider = &p->snapshot->providers[p->view->filter];
        kind = provider_kind(provider);
        FORMAT(heading_text, L"%ls analytics", provider_name(provider, kind));
    }
    label(p, box(analytics_left + 2, section, right - analytics_left - 161, 28),
          heading_text, 17, white, true, DT_LEFT);
    draw_periods(p, box(right - 153, section + 1, 153, 26));

    draw_quota(p, (RECT){margin, top, margin + quota_width, bottom});
    Analytics a = collect_analytics(p);
    /* The provider to describe in place of empty analytics, or -1. */
    int quota_only = kind == OPENROUTER || (kind == GOOGLE && !a.google_history) ? kind : -1;
    int body = bottom - top;
    if (body >= 176) {
        RECT region = {analytics_left, top, right, bottom};
        if (quota_only >= 0) {
            draw_quota_only(p, region, quota_only);
        } else {
            int summary_height = body < 360 ? 42 : 49;
            int gap_height = body < 360 ? 7 : 9;
            int chart_height = clamp(body * 49 / 100, 186, 278);
            if (a.days == 1) {
                int rows = *p->view->modelProvider ? 1 : smaller(LEADING_MODELS, a.model_count);
                chart_height = smaller(chart_height, 122 + larger(1, rows) * 23);
            }
            chart_height = smaller(chart_height, larger(127, body - summary_height - gap_height * 2 - 61));
            int summary_top = top + chart_height + gap_height;
            int models_top = summary_top + summary_height + gap_height;
            draw_chart(p, box(analytics_left, top, right - analytics_left, chart_height), &a);
            draw_summary(p, box(analytics_left, summary_top, right - analytics_left, summary_height), &a.total);
            if (bottom - models_top >= 52)
                draw_models(p, (RECT){analytics_left, models_top, right, bottom}, &a);
            else
                p->view->modelScroll = 0;
        }
    } else {
        p->view->modelScroll = 0;
    }
    draw_coverage(p, box(margin + 2, height - 30, right - margin - 3, 26), &a, quota_only);
    free(a.models);
}

void draw_dashboard(HDC dc, int width, int height, int dpi, const Snapshot *s,
                    View *v, Layout *layout)
{
    layout->count = layout->quotaMax = layout->modelMax = layout->modelRowHeight = 0;
    SetRectEmpty(&layout->quotaArea);
    SetRectEmpty(&layout->modelArea);
    if (width <= 0 || height <= 0)
        return;
    if (dpi <= 0)
        dpi = 96;
    if (font_dpi != dpi) {
        free_drawing();
        font_dpi = dpi;
    }
    if (v->days != 1 && v->days != 7 && v->days != 30)
        v->days = 7;
    if (v->filter < -1 || v->filter >= provider_count(s))
        v->filter = -1;

    HDC memory = CreateCompatibleDC(dc);
    HBITMAP bitmap = memory ? CreateCompatibleBitmap(dc, width, height) : NULL;
    HGDIOBJ original = bitmap ? SelectObject(memory, bitmap) : NULL;
    bool buffered = original && original != HGDI_ERROR;
    HDC dest = buffered ? memory : dc;
    int saved = SaveDC(dest);
    if (saved || buffered) {
        RECT client = box(0, 0, width, height);
        Painter p = {dest, dpi, client, s, v, layout, now_utc()};
        int w = MulDiv(width, 96, dpi), h = MulDiv(height, 96, dpi);
        SetBkMode(dest, TRANSPARENT);
        fill_pixels(dest, client, ink);
        draw_title(&p, w);
        if (v->compact) {
            v->modelScroll = 0;
            label(&p, box(14, TITLE_HEIGHT + 4, 142, 24), L"Quota remaining", 13, white, true, DT_LEFT);
            freshness(&p, box(w - 176, TITLE_HEIGHT + 4, 160, 24));
            draw_quota(&p, (RECT){13, WIDGET_TOP, w - 13, h - 12});
        } else {
            draw_overview(&p, w, h);
        }
        SetDCBrushColor(dest, edge);
        FrameRect(dest, &client, GetStockObject(DC_BRUSH));
        if (saved)
            RestoreDC(dest, saved);
        if (buffered)
            BitBlt(dc, 0, 0, width, height, memory, 0, 0, SRCCOPY);
    }
    if (buffered)
        SelectObject(memory, original);
    if (memory)
        DeleteDC(memory);
    if (bitmap)
        DeleteObject(bitmap);
}
