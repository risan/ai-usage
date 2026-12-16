#include "app.h"

#include <math.h>
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>

#define COUNT(a) ((int)(sizeof(a) / sizeof((a)[0])))
#define FORMAT(a, ...) format(a, COUNT(a), __VA_ARGS__)

static const COLORREF ink = RGB(14, 20, 31), title = RGB(17, 25, 38);
static const COLORREF surface = RGB(20, 29, 43), raised = RGB(30, 42, 60);
static const COLORREF edge = RGB(43, 58, 80), grid = RGB(34, 47, 66);
static const COLORREF white = RGB(238, 244, 253), secondary = RGB(178, 194, 216);
static const COLORREF muted = RGB(148, 168, 195), mint = RGB(108, 232, 182);
static const COLORREF amber = RGB(255, 188, 134);
static const COLORREF accents[] = { RGB(248, 171, 139), RGB(108, 232, 182),
    RGB(135, 172, 255), RGB(190, 162, 250) };
static const wchar_t *const ids[] = { L"claude", L"codex", L"google", L"deepseek" };
static const wchar_t *const names[] = { L"Claude", L"Codex", L"Google", L"DeepSeek" };
enum { CLAUDE, CODEX, GOOGLE, DEEPSEEK };

typedef struct Painter {
    HDC dc;
    int dpi;
    RECT clip;
    const Snapshot *snapshot;
    View *view;
    Layout *layout;
    int64_t now;
} Painter;

static HFONT fonts[33][2];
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

static void gradient(Painter *p, RECT bounds, int radius, COLORREF top, COLORREF bottom)
{
    RECT r = physical(p, bounds);
    int height = r.bottom - r.top;
    int bands = smaller(height, 24);
    if (bands <= 0 || r.right <= r.left)
        return;
    int saved = SaveDC(p->dc);
    int diameter = smaller(px(p, radius * 2), smaller(r.right - r.left, height));
    HRGN region = CreateRoundRectRgn(r.left, r.top, r.right, r.bottom, diameter, diameter);
    if (!saved || !region || ExtSelectClipRgn(p->dc, region, RGN_AND) == ERROR)
        round_box(p, bounds, radius, top, top);
    else
        for (int i = 0; i < bands; ++i)
            fill_pixels(p->dc, (RECT){r.left, r.top + i * height / bands, r.right,
                                      r.top + (i + 1) * height / bands},
                        blend(top, bottom, bands == 1 ? 0 : i * 100 / (bands - 1)));
    if (saved)
        RestoreDC(p->dc, saved);
    if (region)
        DeleteObject(region);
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
    for (int size = 0; size < COUNT(fonts); ++size)
        for (int weight = 0; weight < COUNT(fonts[0]); ++weight)
            if (fonts[size][weight]) {
                DeleteObject(fonts[size][weight]);
                fonts[size][weight] = NULL;
            }
    font_dpi = 0;
}

static HGDIOBJ face(Painter *p, int size, bool strong)
{
    HFONT *font = &fonts[size][strong];
    if (!*font)
        *font = CreateFontW(-px(p, size), 0, 0, 0, strong ? FW_SEMIBOLD : FW_NORMAL,
            FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
            CLEARTYPE_QUALITY, DEFAULT_PITCH | FF_DONTCARE, L"Segoe UI");
    return *font ? (HGDIOBJ)*font : GetStockObject(DEFAULT_GUI_FONT);
}

static void label(Painter *p, RECT bounds, const wchar_t *text, int size, COLORREF color,
                  bool strong, UINT alignment)
{
    RECT r = physical(p, bounds);
    if (r.left >= r.right || r.top >= r.bottom)
        return;
    int margin = larger(2, px(p, 2));
    r.top -= margin;
    r.bottom += margin;
    HGDIOBJ previous = SelectObject(p->dc, face(p, size, strong));
    SetTextColor(p->dc, color);
    DrawTextW(p->dc, text, -1, &r,
              alignment | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS | DT_NOPREFIX);
    SelectObject(p->dc, previous);
}

static int text_width(Painter *p, const wchar_t *text, int size, bool strong)
{
    SIZE width = {0};
    HGDIOBJ previous = SelectObject(p->dc, face(p, size, strong));
    GetTextExtentPoint32W(p->dc, text, (int)wcslen(text), &width);
    SelectObject(p->dc, previous);
    return (width.cx * 96 + p->dpi - 1) / p->dpi;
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
    SetDCPenColor(p->dc, mint);
    RoundRect(p->dc, b.left, b.top, b.right, b.bottom, px(p, 10), px(p, 10));
    SelectObject(p->dc, pen);
    SelectObject(p->dc, brush);
}

enum { ICON_INFO = 100, ICON_CLAUDE, ICON_CODEX, ICON_GOOGLE, ICON_DEEPSEEK };

static void stroke_path(Painter *p, int x, int y, const POINT *offsets, int count)
{
    POINT points[16];
    for (int i = 0; i < count; ++i)
        points[i] = (POINT){px(p, x + offsets[i].x), px(p, y + offsets[i].y)};
    Polyline(p->dc, points, count);
}

static void icon(Painter *p, int type, int x, int y, COLORREF color)
{
    static const POINT pin[] = {{2,-7},{7,-2},{3,-1},{1,4},{-4,-1},{1,-3},{2,-7}};
    static const POINT gear[] = {{-2,-6},{2,-6},{3,-4},{5,-3},{6,0},{5,3},{3,4},
                                 {2,6},{-2,6},{-3,4},{-5,3},{-6,0},{-5,-3},{-3,-4},{-2,-6}};
    static const POINT chevron[] = {{-5,-4},{-1,0},{-5,4}};
    static const POINT whale[] = {{-7,0},{-5,-2},{-2,-3},{1,-2},{3,0},
                                  {5,-1},{7,-4},{5,2},{2,4},{-2,4},{-5,2},{-7,0}};
    static const POINT rays[] = {{0,-7},{4,-5},{6,-2},{6,3},{3,5},{-1,7},
                                 {-5,5},{-7,1},{-5,-3}};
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
    case ICON_INFO:
        Ellipse(p->dc, px(p, x-5), px(p, y-5), px(p, x+6), px(p, y+6));
        stroke(p, x, y, x, y+3);
        stroke(p, x, y-2, x+1, y-2);
        break;
    case ICON_CLAUDE:
        for (int i = 0; i < COUNT(rays); ++i)
            stroke(p, x, y, x + rays[i].x, y + rays[i].y);
        break;
    case ICON_CODEX:
        stroke_path(p, x, y, chevron, COUNT(chevron));
        stroke(p, x+1, y+4, x+6, y+4);
        break;
    case ICON_GOOGLE: {
        POINT spark[] = {{0,-8},{2,-2},{8,0},{2,2},{0,8},{-2,2},{-8,0},{-2,-2}};
        for (int i = 0; i < COUNT(spark); ++i)
            spark[i] = (POINT){px(p, x+spark[i].x), px(p, y+spark[i].y)};
        SelectObject(p->dc, GetStockObject(DC_BRUSH));
        SetDCBrushColor(p->dc, color);
        Polygon(p->dc, spark, COUNT(spark));
        break;
    }
    case ICON_DEEPSEEK:
        stroke_path(p, x, y, whale, COUNT(whale));
        stroke(p, x-3, y, x-2, y);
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
    return kind >= 0 ? accents[kind] : mint;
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

enum { CARD_HEADER = 29, CARD_GAP = 7 };

static int meter_height(const Meter *meter, int kind)
{
    if (has_percent(meter))
        return 25;
    if (meter->reset > 0)
        return 30;
    return kind == DEEPSEEK ? 19 : 21;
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
    return clamp(80 + quota_height(s, true) + 12, 142, 600);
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
    COLORREF color = mint;
    if (p->view->busy) {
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

static void draw_title(Painter *p, int width)
{
    bool compact = p->view->compact;
    int x = compact ? 14 : 23;
    int step = compact ? 29 : 36;
    fill(p, box(0, 0, width, 48), title);
    line(p, 0, 48, width, 48, edge);
    round_box(p, box(x, 11, 26, 26), 7, RGB(25, 53, 53), RGB(25, 53, 53));
    for (int i = 0; i < 3; ++i) {
        int height = 6 + i * 4;
        round_box(p, box(x + 6 + i * 5, 31 - height, 3, height), 1, mint, mint);
    }
    label(p, box(x + 36, 0, 90, 48), L"AiUsage", 16, white, true, DT_LEFT);
    const wchar_t *tips[] = {
        p->view->busy ? L"Refreshing data" : L"Refresh now",
        p->view->pinned ? L"Unpin window" : L"Keep window on top",
        compact ? L"Expand dashboard" : L"Open compact widget",
        L"Settings", L"Minimize", L"Hide to tray"
    };
    int first = width - x - 28 - (COUNT(tips) - 1) * step;
    for (int i = 0; i < COUNT(tips); ++i) {
        int action = ACT_REFRESH + i;
        RECT r = box(first + i * step, 10, 28, 28);
        int target = add_target(p, r, action, tips[i]);
        bool active = (action == ACT_PIN && p->view->pinned) ||
                      (action == ACT_REFRESH && p->view->busy);
        if (active || hovered(p, target) || focused(p, target)) {
            COLORREF color = action == ACT_HIDE ? RGB(68, 36, 49) : raised;
            round_box(p, r, 6, color, color);
        }
        icon(p, action, r.left + 14, 24, active ? mint : hovered(p, target) ? white : secondary);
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
    else if (remaining > 0 && remaining < 1)
        FORMAT(value, L"<1%%");
    else if (remaining > 99 && remaining < 100)
        FORMAT(value, L">99%%");
    else
        FORMAT(value, L"%.0f%%", remaining);
    if (meter->reset > 0) {
        countdown(reset, COUNT(reset), p->now, meter->reset, expires);
        datetime_text(meter->reset, date, COUNT(date));
    }
    if (percent && *reset)
        FORMAT(tail, L"%ls  ·  %ls", value, reset);
    else
        FORMAT(tail, L"%ls", value);

    int width = row.right - row.left;
    int available = smaller(width * 57 / 100, text_width(p, tail, 11, true) + 2);
    COLORREF warning = stale || (percent && remaining <= 10) ? amber : white;
    if (!percent && _wcsicmp(value, L"Disabled") == 0)
        warning = muted;
    label(p, box(row.left, row.top, width - available - 6, 16),
          meter_label(meter, kind), 12, secondary, false, DT_LEFT);
    label(p, box(row.right - available, row.top, available, 16), tail,
          11, warning, true, DT_RIGHT);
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
    } else if (kind == DEEPSEEK) {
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

    int left = card.left + 11, right = card.right - 11;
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
    round_box(p, box(left, card.top + 8, 21, 21), 5,
              blend(fill_color, accent, 15), blend(fill_color, accent, 15));
    if (kind >= 0)
        icon(p, ICON_CLAUDE + kind, left + 10, card.top + 18, accent);
    else
        dot(p, left + 8, card.top + 16, 5, accent);
    label(p, box(left + 29, card.top + 6, width - 52, 25), name, 14, white, true, DT_LEFT);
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

typedef struct Analytics {
    int days, start, recorded, model_count;
    bool google_history, ready;
    Totals total, daily[30];
    Model *models;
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

static void add_usage(Totals *t, const Usage *u)
{
    const int64_t fields[] = {u->input, u->output, u->read, u->write};
    bool priced = u->cost >= 0 && isfinite(u->cost);
    ++t->rows;
    for (int i = 0; i < COUNT(fields); ++i) {
        uint64_t n = fields[i] < 0 ? 0 : (uint64_t)fields[i];
        TokenCount count = {n / TOKENS_PER_BILLION, (unsigned)(n % TOKENS_PER_BILLION)};
        add_tokens(&t->tokens[i], count);
        if (!priced)
            add_tokens(&t->unpriced_tokens, count);
    }
    if (priced) {
        t->cost += u->cost;
        ++t->priced;
    }
}

static const wchar_t *model_name(const Usage *u)
{
    return with_default(u->model, L"Unknown model");
}

static int compare_model(const void *left, const void *right)
{
    const Usage *a = ((const Model *)left)->usage, *b = ((const Model *)right)->usage;
    int model = wcscmp(model_name(a), model_name(b));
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

static Analytics collect_analytics(const Painter *p)
{
    const Snapshot *s = p->snapshot;
    Analytics a = {0};
    a.days = p->view->days;
    a.start = local_day(p->now) - a.days + 1;
    int count = clamp(s->rowCount, 0, COUNT(s->rows));
    int providers = provider_count(s);
    int filter = p->view->filter;
    int google = -1;
    for (int i = 0; i < providers; ++i)
        if (provider_kind(&s->providers[i]) == GOOGLE)
            google = i;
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
        if (a.daily[day].rows == 0)
            ++a.recorded;
        add_usage(&a.daily[day], u);
        add_usage(&a.total, u);
        if (a.models)
            a.models[a.model_count++].usage = u;
    }
    if (a.model_count == 0)
        return a;
    qsort(a.models, (size_t)a.model_count, sizeof(a.models[0]), compare_model);
    int grouped = 0;
    for (int i = 0; i < a.model_count; ++i) {
        const Usage *u = a.models[i].usage;
        if (grouped == 0 || compare_model(&a.models[i], &a.models[grouped - 1]) != 0) {
            a.models[grouped++] = (Model){.usage = u};
        }
        add_usage(&a.models[grouped - 1].total, u);
    }
    a.model_count = grouped;
    qsort(a.models, (size_t)grouped, sizeof(a.models[0]), compare_rank);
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
            COLORREF color = selected ? blend(surface, mint, 18) : raised;
            round_box(p, r, 5, color, color);
        }
        label(p, r, captions[i], 11, selected ? mint : secondary, true, DT_CENTER);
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

static void draw_plot(Painter *p, RECT plot, const Analytics *a, COLORREF accent)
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
            label(p, box(plot.left - 47, y - 8, 39, 16), tick, 11, secondary, false, DT_RIGHT);
        }
    }

    for (int i = 0; i < a->days; ++i) {
        const Totals *day = &a->daily[i];
        int left = plot.left + i * width / a->days, right = plot.left + (i + 1) * width / a->days;
        int slot = right - left, center = left + slot / 2;
        int bar = smaller(a->days == 1 ? 64 : 34, larger(2, slot * (a->days > 7 ? 68 : 56) / 100));
        bool last = i == a->days - 1;
        wchar_t date[96], exact[48], cost[180], tip[360];
        date_text(a->start + i, L"dddd, MMMM d, yyyy", date, COUNT(date));
        exact_number(exact, COUNT(exact), token_count(day));
        cost_detail(cost, COUNT(cost), day);
        if (day->rows)
            FORMAT(tip, L"%ls\n%ls tokens\n%ls", date, exact, cost);
        else
            FORMAT(tip, L"%ls\nNo local usage recorded", date);
        int target = add_target(p, box(left, plot.top - 2, slot, height + 22), ACT_NONE, tip);
        bool hover = hovered(p, target);
        if (hover)
            round_box(p, box(left + 1, plot.top - 2, slot - 2, height + 3),
                      4, blend(surface, accent, 15), blend(surface, accent, 28));

        double tokens = token_magnitude(token_count(day));
        if (tokens > 0) {
            int tall = larger(2, (int)round(height * tokens / ceiling));
            gradient(p, box(center - bar / 2, plot.bottom - tall, bar, tall), 4,
                     blend(surface, accent, last || hover ? 100 : 88),
                     blend(surface, accent, last || hover ? 64 : 37));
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

static void draw_chart(Painter *p, RECT card, const Analytics *a, COLORREF accent)
{
    int width = card.right - card.left;
    int pad = width < 405 ? 12 : 16;
    int left = card.left + pad, right = card.right - pad, top = card.top + 8;
    int half = (right - left) / 2;
    bool short_card = card.bottom - card.top < 192;
    int hero_height = short_card ? 33 : 39;
    int hero_bottom = top + 15 + hero_height;
    wchar_t total[36], exact[48], cost[40], cost_tip[180], tip[380];
    compact_number(total, COUNT(total), token_magnitude(token_count(&a->total)));
    exact_number(exact, COUNT(exact), token_count(&a->total));
    cost_text(cost, COUNT(cost), &a->total, false);
    cost_detail(cost_tip, COUNT(cost_tip), &a->total);

    round_box(p, card, 12, surface, edge);
    gradient(p, box(card.left + 1, card.top + 1, width - 2, card.bottom - card.top - 2),
             11, RGB(25, 36, 53), surface);
    label(p, box(left, top, half, 15), L"TOTAL TOKENS", 11, secondary, true, DT_LEFT);
    RECT total_box = box(left, top + 15, half, hero_height);
    label(p, total_box, a->total.rows ? total : L"—", short_card ? 27 : 32, white, true, DT_LEFT);
    FORMAT(tip, a->total.rows ? L"%ls local tokens" : L"No local usage in this period", exact);
    add_target(p, total_box, ACT_NONE, tip);

    label(p, box(right - half, top, half, 15), L"EST. API COST", 11, secondary, true, DT_RIGHT);
    label(p, box(right - half, top + 15, half, hero_height), cost,
          short_card ? 22 : 26, white, true, DT_RIGHT);
    if (a->total.priced < a->total.rows)
        label(p, box(right - half, hero_bottom - 1, half, 15),
              a->total.priced ? L"Partial estimate" : L"Rates unavailable", 11, amber, true, DT_RIGHT);
    FORMAT(tip, L"%ls\nAPI-equivalent pricing. Subscription billing is separate.", cost_tip);
    add_target(p, box(right - half, top, half, hero_bottom + 14 - top), ACT_NONE, tip);

    label(p, box(left, hero_bottom, half, 16), L"Daily tokens", 11, secondary, true, DT_LEFT);
    RECT plot = {left + 42, hero_bottom + 25, right, card.bottom - 26};
    if (plot.bottom - plot.top > 12 && plot.right - plot.left > 55)
        draw_plot(p, plot, a, accent);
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
        label(p, box(x + pad, card.top + 20, w - 2 * pad, height - 23),
              total->rows ? amount : L"—", 15, white, true, DT_LEFT);
        FORMAT(tip, total->rows ? L"%ls · %ls tokens" : L"%ls · No local data", labels[i], exact);
        add_target(p, box(x, card.top, w, height), ACT_NONE, tip);
    }
}

static void draw_models(Painter *p, RECT card, const Analytics *a)
{
    int width = card.right - card.left;
    int pad = width < 405 ? 11 : 15;
    int left = card.left + pad, right = card.right - pad;
    int row_height = 33;
    p->layout->modelMax = 0;
    round_box(p, card, 10, surface, edge);
    label(p, box(left, card.top + 6, 80, 22), L"Models", 14, white, true, DT_LEFT);
    if (a->model_count == 0) {
        label(p, box(left, card.top + 30, width - 2 * pad, 22),
              a->ready ? L"Models appear when local usage is available" : L"Model rankings unavailable",
              12, muted, false, DT_LEFT);
        p->view->modelScroll = 0;
        return;
    }
    int total = a->model_count * row_height;
    RECT area = {card.left + 1, card.top + 32, card.right - 5, card.bottom - 5};
    RECT clip = physical(p, area), previous = p->clip;
    if (!IntersectRect(&p->layout->modelArea, &clip, &p->clip)) {
        p->view->modelScroll = 0;
        return;
    }
    int maximum = larger(0, total - (area.bottom - area.top));
    p->layout->modelMax = maximum;
    p->view->modelScroll = clamp(p->view->modelScroll, 0, maximum);
    if (maximum > 0)
        right -= 5;
    int cost_width = width < 405 ? 68 : 84;
    int tokens_width = width < 405 ? 52 : 70;
    int tokens_right = right - cost_width - 10;
    int name_width = tokens_right - tokens_width - left - 19;
    label(p, box(tokens_right - tokens_width, card.top + 6, tokens_width, 22), L"Tokens", 11, muted, false, DT_RIGHT);
    label(p, box(right - cost_width, card.top + 6, cost_width, 22), L"Est. API cost", 11, muted, false, DT_RIGHT);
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
        wchar_t tokens[36], exact[48], cost[40], cost_tip[170], tip[480];
        compact_number(tokens, COUNT(tokens), token_magnitude(token_count(&model->total)));
        exact_number(exact, COUNT(exact), token_count(&model->total));
        cost_text(cost, COUNT(cost), &model->total, true);
        cost_detail(cost_tip, COUNT(cost_tip), &model->total);
        FORMAT(tip, L"%ls · %ls\n%ls tokens\n%ls", name, source, exact, cost_tip);
        int target = add_target(p, row, ACT_NONE, tip);
        if (hovered(p, target))
            round_box(p, row, 5, raised, raised);
        dot(p, left, y + 8, 6, provider_color(kind));
        label(p, box(left + 13, y + 2, name_width, 16), name, 12, white, true, DT_LEFT);
        label(p, box(left + 13, y + 17, name_width, 14), source, 11, muted, false, DT_LEFT);
        label(p, box(tokens_right - tokens_width, y, tokens_width, row_height), tokens, 12, white, true, DT_RIGHT);
        label(p, box(right - cost_width, y, cost_width, row_height), cost, 12,
              model->total.priced < model->total.rows ? amber : secondary, false, DT_RIGHT);
        if (i + 1 < a->model_count)
            line(p, left, y + row_height, right, y + row_height, grid);
    }
    RestoreDC(p->dc, saved);
    p->clip = previous;
    draw_scrollbar(p, area, total, p->view->modelScroll, maximum);
}

static void draw_quota_only(Painter *p, RECT card)
{
    int left = card.left + 19;
    int top = card.top + 18;
    int width = card.right - left - 16;
    round_box(p, card, 11, surface, edge);
    COLORREF tint = blend(surface, accents[GOOGLE], 15);
    round_box(p, box(left, top, 33, 33), 8, tint, tint);
    icon(p, ICON_GOOGLE, left + 16, top + 16, accents[GOOGLE]);
    label(p, box(left, top + 44, width, 31), L"Quota only", 24, white, true, DT_LEFT);
    label(p, box(left, top + 79, width, 19), L"Antigravity quota is shown alongside this panel.",
          13, secondary, false, DT_LEFT);
    label(p, box(left, top + 101, width, 19), L"Track future AGY tokens in Settings > Connections.",
          13, secondary, false, DT_LEFT);
    p->view->modelScroll = 0;
}

static void draw_coverage(Painter *p, RECT footer, const Analytics *a, bool quota_only)
{
    wchar_t text[120], start[48], end[48], cost[170], tip[1024];
    const Snapshot *s = p->snapshot;
    bool google_enabled = false;
    for (int i = 0; i < provider_count(s); ++i)
        if ((p->view->filter < 0 || p->view->filter == i) && provider_kind(&s->providers[i]) == GOOGLE)
            google_enabled = true;
    if (quota_only)
        FORMAT(text, L"Google Antigravity  ·  Quota only");
    else if (a->days == 1)
        FORMAT(text, a->recorded ? L"Local history  ·  Today" : L"Local history  ·  No usage today");
    else
        FORMAT(text, L"Local history  ·  %d of %d days with data", a->recorded, a->days);

    date_text(a->start, L"MMM d, yyyy", start, COUNT(start));
    date_text(a->start + a->days - 1, L"MMM d, yyyy", end, COUNT(end));
    cost_detail(cost, COUNT(cost), &a->total);
    if (quota_only)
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
    int heading = height < 540 ? 58 : 65, section = heading + (height < 540 ? 41 : 53);
    int top = section + 35, bottom = height - 38;
    label(p, box(margin + 4, heading, width / 2, 38), L"Usage overview", 28, white, true, DT_LEFT);
    freshness(p, box(right - 196, heading + 7, 192, 24));
    int all_width = quota_width < 240 ? 79 : 86;
    RECT all = box(margin + quota_width - all_width, section + 1, all_width, 26);
    label(p, box(margin + 2, section, quota_width - all_width - 7, 28), L"Quota remaining",
          quota_width < 245 ? 14 : 17, white, true, DT_LEFT);
    int target = add_target(p, all, ACT_ALL, L"Show analytics for all enabled providers");
    bool selected = p->view->filter == -1;
    COLORREF all_color = selected ? blend(surface, mint, 16) : hovered(p, target) ? raised : surface;
    round_box(p, all, 6, all_color, selected ? all_color : edge);
    label(p, all, L"All providers", 11, selected ? mint : secondary, true, DT_CENTER);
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
    bool quota_only = kind == GOOGLE && !a.google_history;
    int body = bottom - top;
    if (body >= 176) {
        RECT region = {analytics_left, top, right, bottom};
        if (quota_only) {
            draw_quota_only(p, region);
        } else {
            int chart_height = clamp(body * 49 / 100, 144, 265);
            int summary_height = body < 360 ? 45 : 52;
            int summary_top = top + chart_height + 9;
            int models_top = summary_top + summary_height + 9;
            draw_chart(p, box(analytics_left, top, right - analytics_left, chart_height),
                       &a, provider_color(kind));
            draw_summary(p, box(analytics_left, summary_top, right - analytics_left, summary_height), &a.total);
            if (bottom - models_top >= 55)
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
    layout->count = layout->quotaMax = layout->modelMax = 0;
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
            label(&p, box(14, 54, 142, 24), L"Quota remaining", 13, white, true, DT_LEFT);
            freshness(&p, box(w - 144, 54, 128, 24));
            draw_quota(&p, (RECT){13, 80, w - 13, h - 12});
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
