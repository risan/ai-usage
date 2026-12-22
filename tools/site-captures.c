#define WIN32_LEAN_AND_MEAN
#include "..\native\app.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { DPI = 192, SCALE = DPI / 96, DASHBOARD_WIDTH = 980, DASHBOARD_HEIGHT = 680,
       WIDGET_WIDTH = 325, HISTORY_DAYS = 30 };

typedef struct Canvas {
    HDC dc;
    HBITMAP bitmap;
    HGDIOBJ prior;
    void *pixels;
    int width, height;
} Canvas;

typedef struct ModelFixture {
    int provider;
    const char *name;
    unsigned input, output, read, write;
    double input_rate, output_rate, read_rate, write_rate;
    unsigned load[7];
} ModelFixture;

static const char *const provider_ids[] = {"claude", "codex", "google", "deepseek", "openrouter"};
static SYSTEMTIME fixture_date;

static const struct {
    const char *status, *detail;
    int age_seconds;
} providers[] = {
    {"Claude Code", "Claude subscription quotas", 90},
    {"Codex CLI", "Codex plan quotas and local history", 45},
    {"Antigravity", "Google model-group quotas", 20},
    {"OpenCode", "DeepSeek API credit balance", 35},
    {"OpenRouter credits", "OpenRouter credits and key limit", 30}
};

static const struct {
    int provider;
    const char *label, *value;
    double remaining;
    int reset_minutes;
} meters[] = {
    {0, "5-hour", "-", 68, 145},
    {0, "Weekly", "-", 44, 3260},
    {1, "5-hour", "-", 81, 235},
    {1, "Weekly", "-", 57, 5920},
    {2, "Gemini Models 5-hour", "-", 73, 205},
    {2, "Gemini Models Weekly", "-", 51, 4470},
    {3, "Balance", "$18.42 USD", -1, 0},
    {4, "Credits", "$36.80 USD", -1, 0},
    {4, "Monthly key limit", "-", 64, 13260}
};

/* Costs follow models with rates in HistoryPricing.cs. Google history is
   intentionally unpriced: Antigravity costs are reported deltas, not token estimates. */
static const ModelFixture models[] = {
    {0, "claude-sonnet-4-6", 18000, 3800, 132000, 16000, 3, 15, .30, 3.75,
        {7, 15, 12, 22, 6, 19, 14}},
    {0, "claude-haiku-4-5", 8500, 1700, 54000, 8000, 1, 5, .10, 1.25,
        {3, 6, 4, 8, 3, 7, 5}},
    {1, "gpt-6.3-astra", 26000, 6500, 180000, 0, 8, 40, .40, 0,
        {12, 8, 17, 7, 14, 6, 15}},
    {1, "gpt-5.3-codex", 22000, 4500, 72000, 0, 1.75, 14, .175, 0,
        {5, 4, 8, 3, 6, 3, 7}},
    {2, "gemini-3-pro-preview", 31000, 6800, 118000, 0, -1, 0, 0, 0,
        {7, 4, 9, 3, 12, 5, 8}},
    {2, "gemini-3-flash", 14000, 3200, 28000, 0, -1, 0, 0, 0,
        {5, 3, 6, 2, 8, 4, 6}},
    {3, "deepseek-v4-pro", 27000, 7100, 48000, 0, 1.32, 3.96, .044, 0,
        {3, 7, 4, 13, 2, 8, 5}},
    {3, "deepseek-v4-flash", 12500, 2900, 18000, 0, .30, 1.20, .006, 0,
        {5, 3, 6, 2, 4, 3, 7}}
};

static wchar_t *path_join(const wchar_t *root, const wchar_t *leaf)
{
    size_t length = wcslen(root) + wcslen(leaf) + 2;
    wchar_t *path = malloc(length * sizeof(*path));
    if (path)
        swprintf(path, length, L"%ls\\%ls", root, leaf);
    return path;
}

static bool write_usage(FILE *file, const char *provider, int days_ago, const char *model,
                        unsigned input, unsigned output, unsigned read, unsigned write,
                        double cost, bool priced)
{
    SYSTEMTIME date;
    FILETIME filetime;
    ULARGE_INTEGER ticks;
    if (!SystemTimeToFileTime(&fixture_date, &filetime))
        return false;
    ticks.LowPart = filetime.dwLowDateTime;
    ticks.HighPart = filetime.dwHighDateTime;
    ticks.QuadPart -= (uint64_t)days_ago * 86400ULL * 10000000ULL;
    filetime.dwLowDateTime = ticks.LowPart;
    filetime.dwHighDateTime = ticks.HighPart;
    if (!FileTimeToSystemTime(&filetime, &date))
        return false;

    return fprintf(file, "H\t%s\t%04u-%02u-%02u\t%s\t%u\t%u\t%u\t%u\t",
                   provider, date.wYear, date.wMonth, date.wDay, model,
                   input, output, read, write) > 0
        && (priced ? fprintf(file, "%.6f\n", cost) > 0 : fprintf(file, "-\n") > 0);
}

static bool write_fixture(const wchar_t *path)
{
    FILE *file = _wfopen(path, L"wb");
    if (!file)
        return false;

    int64_t now = now_utc();
    GetLocalTime(&fixture_date);
    fixture_date.wHour = 12;
    fixture_date.wMinute = fixture_date.wSecond = fixture_date.wMilliseconds = 0;
    bool ok = fprintf(file, "V\t1\t%lld\t300\t0\t0\t-\t-\n", (long long)now) > 0;
    for (int i = 0; i < (int)(sizeof(providers) / sizeof(providers[0])); ++i) {
        ok = fprintf(file, "P\t%s\t%s\t%s\t%lld\t1\tSynthetic sample only; no account data\n",
            provider_ids[i], providers[i].status, providers[i].detail,
            (long long)(now - providers[i].age_seconds)) > 0 && ok;
    }
    for (unsigned i = 0; i < sizeof(meters) / sizeof(meters[0]); ++i) {
        char remaining[32] = "-", reset[32] = "-";
        if (meters[i].remaining >= 0)
            snprintf(remaining, sizeof(remaining), "%.2f", meters[i].remaining);
        if (meters[i].reset_minutes > 0)
            snprintf(reset, sizeof(reset), "%lld", (long long)(now + meters[i].reset_minutes * 60LL));
        ok = fprintf(file, "M\t%s\t%s\t%s\t%s\t%s\n", provider_ids[meters[i].provider],
            meters[i].label, meters[i].value, remaining, reset) > 0 && ok;
    }

    /* The last 7 days use each load as written. Earlier days vary it. */
    for (int days_ago = HISTORY_DAYS - 1; days_ago >= 0; --days_ago) {
        for (unsigned i = 0; i < sizeof(models) / sizeof(models[0]); ++i) {
            const ModelFixture *model = &models[i];
            unsigned count = days_ago < 7 ? model->load[6 - days_ago]
                : model->load[(days_ago * 3 + i) % 7] * (3 + days_ago * 7 % 11) / 8 + 1;
            unsigned input = model->input * count, output = model->output * count;
            unsigned read = model->read * count, write = model->write * count;
            bool priced = model->input_rate >= 0;
            double cost = priced ? (input * model->input_rate + output * model->output_rate
                + read * model->read_rate + write * model->write_rate) / 1000000.0 : 0;
            ok = write_usage(file, provider_ids[model->provider], days_ago, model->name,
                input, output, read, write, cost, priced) && ok;
        }
    }

    if (fclose(file) != 0)
        ok = false;
    return ok;
}

static bool canvas_create(Canvas *canvas, int width, int height)
{
    BITMAPINFO info;
    memset(canvas, 0, sizeof(*canvas));
    memset(&info, 0, sizeof(info));
    info.bmiHeader.biSize = sizeof(info.bmiHeader);
    info.bmiHeader.biWidth = width;
    info.bmiHeader.biHeight = -height;
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = 32;
    info.bmiHeader.biCompression = BI_RGB;
    canvas->dc = CreateCompatibleDC(NULL);
    if (!canvas->dc)
        return false;
    canvas->bitmap = CreateDIBSection(canvas->dc, &info, DIB_RGB_COLORS,
                                      &canvas->pixels, NULL, 0);
    if (!canvas->bitmap || !canvas->pixels)
        return false;
    canvas->prior = SelectObject(canvas->dc, canvas->bitmap);
    if (!canvas->prior || canvas->prior == HGDI_ERROR)
        return false;
    canvas->width = width;
    canvas->height = height;
    return true;
}

static void canvas_destroy(Canvas *canvas)
{
    if (canvas->dc && canvas->prior && canvas->prior != HGDI_ERROR)
        SelectObject(canvas->dc, canvas->prior);
    if (canvas->dc)
        DeleteDC(canvas->dc);
    if (canvas->bitmap)
        DeleteObject(canvas->bitmap);
    memset(canvas, 0, sizeof(*canvas));
}

static bool write_u16(FILE *file, uint16_t value)
{
    unsigned char bytes[] = {(unsigned char)value, (unsigned char)(value >> 8)};
    return fwrite(bytes, sizeof(bytes), 1, file) == 1;
}

static bool write_u32(FILE *file, uint32_t value)
{
    unsigned char bytes[] = {
        (unsigned char)value, (unsigned char)(value >> 8),
        (unsigned char)(value >> 16), (unsigned char)(value >> 24)
    };
    return fwrite(bytes, sizeof(bytes), 1, file) == 1;
}

static bool save_bmp(const wchar_t *path, const Canvas *canvas)
{
    FILE *file = _wfopen(path, L"wb");
    if (!file)
        return false;
    uint32_t image_bytes = (uint32_t)canvas->width * (uint32_t)canvas->height * 4;
    uint32_t pixels_per_meter = (uint32_t)(DPI / 0.0254 + 0.5);
    bool ok = write_u16(file, 0x4d42) && write_u32(file, 54 + image_bytes)
        && write_u16(file, 0) && write_u16(file, 0) && write_u32(file, 54)
        && write_u32(file, 40) && write_u32(file, (uint32_t)canvas->width)
        && write_u32(file, (uint32_t)-canvas->height) && write_u16(file, 1)
        && write_u16(file, 32) && write_u32(file, BI_RGB) && write_u32(file, image_bytes)
        && write_u32(file, pixels_per_meter) && write_u32(file, pixels_per_meter)
        && write_u32(file, 0) && write_u32(file, 0)
        && fwrite(canvas->pixels, image_bytes, 1, file) == 1;
    if (fclose(file) != 0)
        ok = false;
    return ok;
}

static bool has_action(const Layout *layout, int action)
{
    for (int i = 0; i < layout->count; ++i)
        if (layout->targets[i].action == action)
            return true;
    return false;
}

static bool render(const wchar_t *root, const wchar_t *name, int logical_width,
                   int logical_height, Snapshot *snapshot, bool compact,
                   int days, bool group_models)
{
    Canvas canvas = {0};
    Layout *layout = calloc(1, sizeof(*layout));
    wchar_t *path = path_join(root, name);
    View view = {.pinned = compact, .compact = compact, .days = days,
                 .filter = -1, .hover = -1, .focus = -1, .groupModels = group_models};
    bool ok = layout && path && canvas_create(&canvas, logical_width * SCALE,
                                               logical_height * SCALE);
    if (ok) {
        draw_dashboard(canvas.dc, canvas.width, canvas.height, DPI, snapshot, &view, layout);
        GdiFlush();
        ok = layout->count > 0 && layout->quotaMax == 0 && save_bmp(path, &canvas);
        if (ok && !compact && days == 1)
            ok = has_action(layout, ACT_TODAY);
        if (ok && !compact && days != 1)
            ok = has_action(layout, ACT_TODAY) && has_action(layout, ACT_GROUP_MODELS);
        if (ok)
            wprintf(L"%ls: %dx%d px at %d dpi, quota overflow=%d, model scroll=%d\n",
                    name, canvas.width, canvas.height, DPI, layout->quotaMax, layout->modelMax);
    }
    canvas_destroy(&canvas);
    free(path);
    free(layout);
    return ok;
}

int wmain(int argc, wchar_t **argv)
{
    if (argc != 2)
        return 2;
    SetProcessDPIAware();
    wchar_t *fixture_path = path_join(argv[1], L"synthetic.tsv");
    Snapshot *snapshot = calloc(1, sizeof(*snapshot));
    bool ok = fixture_path && snapshot && write_fixture(fixture_path)
        && load_snapshot(fixture_path, snapshot)
        && snapshot->providerCount == 5
        && snapshot->rowCount == HISTORY_DAYS * (int)(sizeof(models) / sizeof(models[0]));
    if (ok) {
        wprintf(L"Verified synthetic fixture: %d providers, %d rows\n",
                snapshot->providerCount, snapshot->rowCount);
        ok = render(argv[1], L"dashboard-7d.bmp", DASHBOARD_WIDTH, DASHBOARD_HEIGHT,
                    snapshot, false, 7, false)
            && render(argv[1], L"widget.bmp", WIDGET_WIDTH, widget_height(snapshot),
                      snapshot, true, 7, false)
            && render(argv[1], L"dashboard-today.bmp", DASHBOARD_WIDTH, DASHBOARD_HEIGHT,
                      snapshot, false, 1, false)
            && render(argv[1], L"dashboard-models.bmp", DASHBOARD_WIDTH, DASHBOARD_HEIGHT,
                      snapshot, false, 7, true)
            && render(argv[1], L"dashboard-30d.bmp", DASHBOARD_WIDTH, DASHBOARD_HEIGHT,
                      snapshot, false, 30, false)
            && render(argv[1], L"dashboard-30d-models.bmp", DASHBOARD_WIDTH, DASHBOARD_HEIGHT,
                      snapshot, false, 30, true);
    }
    free_drawing();
    free(snapshot);
    free(fixture_path);
    return ok ? 0 : 1;
}
