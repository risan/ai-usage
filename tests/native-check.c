#define WIN32_LEAN_AND_MEAN
#include "../native/app.h"

#include <psapi.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

enum { DRAW_WIDTH = 980, DRAW_HEIGHT = 680, COMPACT_WIDTH = 325, DRAW_ITERATIONS = 400 };

typedef struct Canvas {
    HDC dc;
    HBITMAP bitmap;
    HGDIOBJ prior;
    void *pixels;
    int width, height;
} Canvas;

static wchar_t *path_join(const wchar_t *root, const wchar_t *leaf)
{
    size_t length = wcslen(root) + wcslen(leaf) + 2;
    wchar_t *path = malloc(length * sizeof(*path));
    if (path)
        swprintf(path, length, L"%ls\\%ls", root, leaf);
    return path;
}

static bool make_date(int days_ago, unsigned *year, unsigned *month, unsigned *day)
{
    SYSTEMTIME local, date;
    FILETIME filetime;
    ULARGE_INTEGER ticks;
    GetLocalTime(&local);
    local.wHour = 12;
    local.wMinute = local.wSecond = local.wMilliseconds = 0;
    if (!SystemTimeToFileTime(&local, &filetime))
        return false;
    ticks.LowPart = filetime.dwLowDateTime;
    ticks.HighPart = filetime.dwHighDateTime;
    ticks.QuadPart -= (uint64_t)days_ago * 86400ULL * 10000000ULL;
    filetime.dwLowDateTime = ticks.LowPart;
    filetime.dwHighDateTime = ticks.HighPart;
    if (!FileTimeToSystemTime(&filetime, &date))
        return false;
    *year = date.wYear;
    *month = date.wMonth;
    *day = date.wDay;
    return true;
}

static bool write_usage(FILE *file, const char *provider, int days_ago, const char *model,
                        uint64_t input, uint64_t output, uint64_t read, uint64_t write,
                        double cost)
{
    unsigned year, month, day;
    if (!make_date(days_ago, &year, &month, &day))
        return false;
    char price[40] = "-";
    if (cost >= 0)
        snprintf(price, sizeof(price), "%.5f", cost);
    return fprintf(file, "H\t%s\t%04u-%02u-%02u\t%s\t%llu\t%llu\t%llu\t%llu\t%s\n",
                   provider, year, month, day, model,
                   (unsigned long long)input, (unsigned long long)output,
                   (unsigned long long)read, (unsigned long long)write, price) > 0;
}

static bool write_fixture(const wchar_t *path)
{
    FILE *file = _wfopen(path, L"wb");
    if (!file)
        return false;

    int64_t now = now_utc();
    bool ok = fprintf(file, "V\t1\t%lld\t300\t0\t0\t-\t-\n",
                      (long long)now) > 0
        && fprintf(file, "P\tclaude\tSigned in\t5-hour and weekly quotas\t%lld\t1\tSynthetic fixture\n",
                   (long long)now) > 0
        && fprintf(file, "M\tclaude\t5-hour window\t25%% remaining\t75.5\t%lld\n",
                   (long long)(now + 3600)) > 0
        && fprintf(file, "M\tclaude\tWeekly window\t61%% remaining\t61.25\t%lld\n",
                   (long long)(now + 86400)) > 0
        && fprintf(file, "P\tcodex\tSigned in\tWeekly account usage\t%lld\t1\tSynthetic fixture\n",
                   (long long)now) > 0
        && fprintf(file, "M\tcodex\tWeekly limit\t38%% used\t62.5\t%lld\n",
                   (long long)(now + 172800)) > 0
        && fprintf(file, "P\tgoogle\tConnected\tAI Premium credits\t%lld\t1\tSynthetic fixture\n",
                   (long long)now) > 0
        && fprintf(file, "M\tgoogle\tAI Premium\t45%% remaining\t45.75\t%lld\n",
                   (long long)(now + 604800)) > 0
        && fprintf(file, "P\tdeepseek\tConnected\tAvailable balance\t%lld\t1\tSynthetic fixture\n",
                   (long long)now) > 0
        && fprintf(file, "M\tdeepseek\tBalance\t$12.72\t-\t-\n") > 0
        && fprintf(file, "P\topenrouter\tOpenRouter credits\tThis API key only\t%lld\t1\t\n",
                   (long long)now) > 0
        && fprintf(file, "M\topenrouter\tCredits\t74.75 USD\t-\t-\n") > 0
        && fprintf(file, "M\topenrouter\tMonthly key limit\t81.31 USD of 100.00 USD left\t81.31\t%lld\n",
                   (long long)(now + 864000)) > 0
        && fprintf(file, "M\topenrouter\tSpent today\t0.0042 USD\t-\t-\n") > 0
        && write_usage(file, "claude", 0, "claude-sonnet-4-5", 1011, 2022, 3033, 4044, 0.01234)
        && write_usage(file, "codex", 0, "gpt-5.1-codex", 1101, 2202, 3303, 4404, 0.05678)
        && write_usage(file, "google", 1, "gemini-3-pro", 1201, 2302, 3403, 4504, 0.06789)
        && write_usage(file, "claude", 3, "claude-haiku-4-5", 1301, 2303, 3405, 4507, 0.07891)
        && write_usage(file, "codex", 10, "gpt-5-codex-mini", 1401, 2403, 3405, 4407, 0.08912)
        && write_usage(file, "claude", 35, "claude-opus-4-5", 1501, 2503, 3505, 4507, 0.09123);
    for (int day = 0; ok && day < 30; ++day) {
        unsigned volume = (unsigned)(day * 17 % 29) * 4400;
        ok = write_usage(file, "claude", day, "claude-sonnet", 30000 + volume, 5000, 20400, 0, 0.18)
            && write_usage(file, "codex", day, "gpt-5.2", 24000 + volume / 3, 32100, 23000, 0, 0.24)
            && write_usage(file, "google", day, "gemini-flash-preview", 7100 + volume / 4, 4100, 0, 0, -1)
            && write_usage(file, "deepseek", day, "deepseek-chat", 4600 + volume / 6, 2500, 0, 0, 0.03);
    }
    for (int i = 0; ok && i < 9; ++i) {
        char model[126];
        snprintf(model, sizeof(model), "experimental-model-%02d-with-a-long-local-name-for-testing-ellipsis", i + 1);
        ok = write_usage(file, "codex", 0, model, 18000 - (unsigned)i * 1300, 6400, 600, 0, -1);
    }

    if (fclose(file) != 0)
        ok = false;
    return ok;
}

static Usage *find_row(Snapshot *snapshot, const wchar_t *model)
{
    for (int i = 0; i < snapshot->rowCount; ++i)
        if (wcscmp(snapshot->rows[i].model, model) == 0)
            return &snapshot->rows[i];
    return NULL;
}

static bool row_matches(Snapshot *snapshot, const wchar_t *model, int provider, int days_ago,
                        int64_t input, int64_t output, int64_t read, int64_t write, double cost)
{
    Usage *row = find_row(snapshot, model);
    int today = local_day(now_utc());
    return row && row->provider == provider && row->day == today - days_ago
        && row->input == input && row->output == output && row->read == read && row->write == write
        && row->cost > 0 && row->cost == cost;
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
    unsigned char bytes[2] = {(unsigned char)value, (unsigned char)(value >> 8)};
    return fwrite(bytes, sizeof(bytes), 1, file) == 1;
}

static bool write_u32(FILE *file, uint32_t value)
{
    unsigned char bytes[4] = {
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
    bool ok = write_u16(file, 0x4d42) && write_u32(file, 54 + image_bytes)
        && write_u16(file, 0) && write_u16(file, 0) && write_u32(file, 54)
        && write_u32(file, 40) && write_u32(file, (uint32_t)canvas->width)
        && write_u32(file, (uint32_t)-canvas->height) && write_u16(file, 1)
        && write_u16(file, 32) && write_u32(file, BI_RGB) && write_u32(file, image_bytes)
        && write_u32(file, 2835) && write_u32(file, 2835) && write_u32(file, 0) && write_u32(file, 0)
        && fwrite(canvas->pixels, image_bytes, 1, file) == 1;
    if (fclose(file) != 0)
        ok = false;
    return ok;
}

static void draw_view(Canvas *canvas, Snapshot *snapshot, Layout *layout, View *view)
{
    memset(layout, 0, sizeof(*layout));
    draw_dashboard(canvas->dc, canvas->width, canvas->height, 96, snapshot, view, layout);
}

static void draw_case(Canvas *canvas, Snapshot *snapshot, Layout *layout,
                      int days, int filter, bool compact)
{
    View view = {.days = days, .filter = filter, .compact = compact, .hover = -1, .focus = -1};
    draw_view(canvas, snapshot, layout, &view);
}

static bool has_action(const Layout *layout, int action)
{
    for (int i = 0; i < layout->count; ++i)
        if (layout->targets[i].action == action)
            return true;
    return false;
}

static int target_with_tip(const Layout *layout, const wchar_t *text)
{
    for (int i = 0; i < layout->count; ++i)
        if (wcsstr(layout->targets[i].tip, text))
            return i;
    return -1;
}

static bool has_tip(const Layout *layout, const wchar_t *text)
{
    return target_with_tip(layout, text) >= 0;
}

static bool save_case(const wchar_t *directory, const wchar_t *name, const Canvas *canvas)
{
    wchar_t *path = path_join(directory, name);
    bool saved = path && save_bmp(path, canvas);
    free(path);
    return saved;
}

static bool dpi_aware(void)
{
    if (!IsProcessDPIAware())
        SetProcessDPIAware();
    return IsProcessDPIAware() != FALSE;
}

#define REQUIRE(test, message) do { \
    if (!(test)) { \
        fprintf(report, "FAIL: %s\n", message); \
        result = 1; \
        goto cleanup; \
    } \
} while (0)

int wmain(int argc, wchar_t **argv)
{
    FILE *report = NULL;
    int result = 0;
    wchar_t *report_path = NULL, *fixture_path = NULL;
    wchar_t *full_image_path = NULL, *compact_image_path = NULL;
    Snapshot *snapshot = NULL, *compact_snapshot = NULL;
    Layout *layout = NULL;
    Canvas full = {0}, compact = {0}, narrow = {0};
    PROCESS_MEMORY_COUNTERS_EX counters;
    DWORD gdi_steady = 0;
    int full_height = 0, compact_height = 0;

    result = 1;
    if (argc != 2)
        return 2;
    report_path = path_join(argv[1], L"native-check.txt");
    fixture_path = path_join(argv[1], L"dashboard.tsv");
    full_image_path = path_join(argv[1], L"dashboard-full.bmp");
    compact_image_path = path_join(argv[1], L"dashboard-compact.bmp");
    if (!report_path || !fixture_path || !full_image_path || !compact_image_path)
        goto cleanup;
    report = _wfopen(report_path, L"w");
    if (!report)
        goto cleanup;

    fprintf(report, "native-check: synthetic fixture; no local user data\n");
    fprintf(report, "dpi_aware=%s\n", dpi_aware() ? "yes" : "no");
    REQUIRE(IsProcessDPIAware(), "process DPI awareness is unavailable");
    REQUIRE(write_fixture(fixture_path), "could not write the temporary dashboard.tsv fixture");

    snapshot = calloc(1, sizeof(*snapshot));
    REQUIRE(snapshot != NULL, "could not allocate Snapshot");
    REQUIRE(load_snapshot(fixture_path, snapshot), "load_snapshot rejected the generated TSV");
    REQUIRE(snapshot->providerCount == 5, "provider record count does not match fixture");
    REQUIRE(snapshot->rowCount == 135, "usage record count does not match fixture");
    REQUIRE(wcscmp(snapshot->providers[0].id, L"claude") == 0
            && wcscmp(snapshot->providers[1].id, L"codex") == 0
            && wcscmp(snapshot->providers[2].id, L"google") == 0
            && wcscmp(snapshot->providers[3].id, L"deepseek") == 0
            && wcscmp(snapshot->providers[4].id, L"openrouter") == 0,
            "provider records were reordered or mapped incorrectly");
    REQUIRE(snapshot->providers[0].meterCount == 2
            && snapshot->providers[1].meterCount == 1
            && snapshot->providers[2].meterCount == 1
            && snapshot->providers[3].meterCount == 1
            && snapshot->providers[4].meterCount == 3,
            "quota records were assigned to the wrong provider");
    REQUIRE(snapshot->providers[0].meters[0].remaining == 75.5
            && snapshot->providers[0].meters[1].remaining == 61.25
            && snapshot->providers[1].meters[0].remaining == 62.5
            && snapshot->providers[2].meters[0].remaining == 45.75,
            "quota values were swapped or parsed incorrectly");
    REQUIRE(row_matches(snapshot, L"claude-sonnet-4-5", 0, 0, 1011, 2022, 3033, 4044, 0.01234)
            && row_matches(snapshot, L"gpt-5.1-codex", 1, 0, 1101, 2202, 3303, 4404, 0.05678)
            && row_matches(snapshot, L"gemini-3-pro", 2, 1, 1201, 2302, 3403, 4504, 0.06789)
            && row_matches(snapshot, L"claude-haiku-4-5", 0, 3, 1301, 2303, 3405, 4507, 0.07891)
            && row_matches(snapshot, L"gpt-5-codex-mini", 1, 10, 1401, 2403, 3405, 4407, 0.08912)
            && row_matches(snapshot, L"claude-opus-4-5", 0, 35, 1501, 2503, 3505, 4507, 0.09123),
            "usage fields were zeroed, swapped, or mapped to the wrong provider/day");
    fprintf(report, "fixture=providers:%d meters:8 usage_rows:%d\n",
            snapshot->providerCount, snapshot->rowCount);

    full_height = widget_height(snapshot);
    compact_snapshot = malloc(sizeof(*compact_snapshot));
    REQUIRE(compact_snapshot != NULL, "could not allocate compact Snapshot");
    memcpy(compact_snapshot, snapshot, sizeof(*compact_snapshot));
    compact_snapshot->compact = true;
    compact_height = widget_height(compact_snapshot);
    REQUIRE(full_height >= 80 && full_height <= 2400, "widget_height returned an implausible full height");
    REQUIRE(compact_height >= 60 && compact_height <= full_height,
            "widget_height returned an implausible compact height");
    fprintf(report, "widget_height_full=%d\nwidget_height_compact=%d\n", full_height, compact_height);

    layout = malloc(sizeof(*layout));
    REQUIRE(layout != NULL, "could not allocate Layout");
    REQUIRE(canvas_create(&full, DRAW_WIDTH, DRAW_HEIGHT), "could not create full dashboard bitmap DC");
    REQUIRE(canvas_create(&compact, COMPACT_WIDTH, compact_height), "could not create compact dashboard bitmap DC");
    REQUIRE(canvas_create(&narrow, 620, 475), "could not create minimum size dashboard bitmap DC");

    static const int days_values[] = {1, 7, 30};
    for (size_t d = 0; d < sizeof(days_values) / sizeof(days_values[0]); ++d) {
        for (int filter = -1; filter < snapshot->providerCount; ++filter) {
            draw_case(&full, snapshot, layout, days_values[d], filter, false);
            REQUIRE(layout->count > 0 && layout->count <= 256,
                    "draw_dashboard did not return a valid full Layout");
            draw_case(&compact, compact_snapshot, layout, days_values[d], filter, true);
            REQUIRE(layout->count >= 0 && layout->count <= 256,
                    "draw_dashboard returned an invalid compact Layout");
        }
    }

    draw_case(&full, snapshot, layout, 7, -1, false);
    REQUIRE(has_action(layout, ACT_ALL) && has_action(layout, ACT_TODAY)
            && has_action(layout, ACT_WEEK) && has_action(layout, ACT_MONTH),
            "full Layout is missing an all/today/week/month filter action");
    for (int provider = 0; provider < snapshot->providerCount; ++provider)
        REQUIRE(has_action(layout, ACT_PROVIDER + provider), "full Layout is missing a provider filter action");
    REQUIRE(has_action(layout, ACT_GROUP_PROVIDERS) && has_action(layout, ACT_GROUP_MODELS)
            && has_tip(layout, L"Claude · ") && has_tip(layout, L"Partial estimate"),
            "weekly chart is missing provider stack details, grouping, or partial pricing");
    int legend_top = -1, legend_count = 0;
    for (int i = 0; i < layout->count; ++i) {
        if (!wcsstr(layout->targets[i].tip, L"Select to toggle this provider filter"))
            continue;
        if (legend_count++ == 0)
            legend_top = layout->targets[i].rect.top;
        REQUIRE(layout->targets[i].rect.top == legend_top, "provider legend wraps at production width");
    }
    REQUIRE(legend_count == 4, "provider legend did not show the four providers with usage");
    REQUIRE(save_bmp(full_image_path, &full), "could not write the full dashboard BMP");
    View provider_hover = {.days = 7, .filter = -1, .hover = target_with_tip(layout, L"\nClaude · "), .focus = -1};
    REQUIRE(provider_hover.hover >= 0 && wcsstr(layout->targets[provider_hover.hover].tip, L"\nDeepSeek · "),
            "weekly hover does not include exact per-provider token counts");
    draw_view(&full, snapshot, layout, &provider_hover);
    REQUIRE(save_case(argv[1], L"dashboard-stack-hover.bmp", &full), "could not write the hovered chart BMP");

    draw_case(&compact, compact_snapshot, layout, 30, 0, true);
    REQUIRE(!has_action(layout, ACT_GROUP_MODELS), "compact dashboard exposes hidden analytics");
    REQUIRE(save_bmp(compact_image_path, &compact), "could not write the compact dashboard BMP");
    fprintf(report, "image_full=%ls\nimage_compact=%ls\n", full_image_path, compact_image_path);

    draw_case(&full, snapshot, layout, 7, 4, false);
    REQUIRE(has_tip(layout, L"AiUsage does not collect its token history") && !has_action(layout, ACT_GROUP_MODELS),
            "OpenRouter shows empty analytics");
    REQUIRE(save_case(argv[1], L"dashboard-openrouter.bmp", &full), "could not write the OpenRouter BMP");

    draw_case(&full, snapshot, layout, 7, -1, false);
    REQUIRE(!has_action(layout, ACT_UPDATE), "update button is visible without an update");
    View update = {.days = 7, .filter = -1, .update = L"9.8.7", .hover = -1, .focus = -1};
    draw_view(&full, snapshot, layout, &update);
    REQUIRE(has_action(layout, ACT_UPDATE) && has_tip(layout, L"AiUsage 9.8.7 is available"),
            "dashboard does not offer the available update");
    REQUIRE(save_case(argv[1], L"dashboard-update.bmp", &full), "could not write the update BMP");
    update.compact = true;
    draw_view(&compact, compact_snapshot, layout, &update);
    REQUIRE(has_action(layout, ACT_UPDATE) && has_action(layout, ACT_REFRESH),
            "compact widget does not offer the available update");
    REQUIRE(save_case(argv[1], L"dashboard-compact-update.bmp", &compact), "could not write the compact update BMP");
    update.activity = L"Installing update…";
    draw_view(&compact, compact_snapshot, layout, &update);
    REQUIRE(!has_action(layout, ACT_UPDATE), "update can be started twice");

    const unsigned long long installed = 0x0000000200010000ull; /* 0.2.1.0 */
    REQUIRE(newer_version("0.2.2", installed) && newer_version("0.10.0", installed)
            && newer_version("1.0.0", installed), "newer release was not recognized");
    REQUIRE(!newer_version("0.2.1", installed) && !newer_version("0.1.9", installed),
            "current or older release was offered as an update");
    REQUIRE(!newer_version("", installed) && !newer_version("9", installed) && !newer_version("9.9", installed)
            && !newer_version("9.9.9.9", installed) && !newer_version("9.9.9\n", installed)
            && !newer_version("v9.9.9", installed) && !newer_version("99999.0.0", installed),
            "malformed release version was accepted");

    wchar_t summary[128];
    tray_summary(snapshot, summary, sizeof(summary) / sizeof(summary[0]));
    REQUIRE(wcscmp(summary, L"AiUsage\nClaude 61%\nCodex 63%\nGoogle 46%\nDeepSeek $12.72\nOpenRouter 81%") == 0,
            "tray summary does not list each provider's tightest limit");
    Provider *router = &snapshot->providers[4];
    int router_meters = router->meterCount;
    router->meterCount = 1;
    tray_summary(snapshot, summary, sizeof(summary) / sizeof(summary[0]));
    REQUIRE(wcsstr(summary, L"\nOpenRouter 74.75 USD"), "tray summary does not show the credit balance");
    Meter credits = router->meters[0];
    router->meters[0] = router->meters[2];
    tray_summary(snapshot, summary, sizeof(summary) / sizeof(summary[0]));
    REQUIRE(!wcsstr(summary, L"OpenRouter"), "tray summary shows spending as a balance");
    router->meters[0] = credits;
    router->meterCount = router_meters;
    tray_summary(snapshot, summary, 24);
    REQUIRE(wcscmp(summary, L"AiUsage\nClaude 61%") == 0, "tray summary did not stop at the size limit");

    View analytics = {.days = 30, .filter = -1, .groupModels = true, .hover = -1, .focus = -1};
    draw_view(&full, snapshot, layout, &analytics);
    REQUIRE(has_tip(layout, L"Other models") && has_tip(layout, L"Model mix\n"),
            "model stacks or the model mix are missing");
    REQUIRE(save_case(argv[1], L"dashboard-month-models.bmp", &full), "could not write the model stacks BMP");
    draw_view(&narrow, snapshot, layout, &analytics);
    REQUIRE(has_tip(layout, L"Other models") && layout->modelMax > 0,
            "minimum size dashboard hides the model legend or cannot scroll");
    analytics.modelScroll = INT_MAX;
    draw_view(&narrow, snapshot, layout, &analytics);
    REQUIRE(analytics.modelScroll == layout->modelMax, "model scroll was not clamped");
    REQUIRE(layout->modelArea.bottom - layout->modelArea.top >= layout->modelRowHeight,
            "minimum size dashboard cannot show one full model row");
    REQUIRE(save_case(argv[1], L"dashboard-narrow.bmp", &narrow), "could not write the narrow dashboard BMP");
    canvas_destroy(&narrow);

    analytics.days = 1;
    analytics.modelScroll = 0;
    draw_view(&full, snapshot, layout, &analytics);
    REQUIRE(!has_action(layout, ACT_GROUP_MODELS) && has_tip(layout, L"Select to filter analytics to this model"),
            "Today is missing ranked model actions or exposes the time-series grouping control");
    REQUIRE(save_case(argv[1], L"dashboard-today.bmp", &full), "could not write the Today dashboard BMP");

    REQUIRE(select_analytics_model(&analytics, snapshot, ACT_MODEL), "model action did not select a model");
    REQUIRE(wcscmp(analytics.modelProvider, L"claude") == 0
            && wcscmp(analytics.modelFilter, L"claude-sonnet-4-5") == 0,
            "model action lost the model or provider identity");
    draw_view(&full, snapshot, layout, &analytics);
    REQUIRE(has_action(layout, ACT_CLEAR_MODEL) && has_tip(layout, L"10,110 local tokens"),
            "model selection did not filter the token total or expose a clear action");
    REQUIRE(save_case(argv[1], L"dashboard-model-filtered.bmp", &full), "could not write the model filter BMP");
    REQUIRE(select_analytics_model(&analytics, snapshot, ACT_MODEL) && !*analytics.modelProvider,
            "selecting the same model did not clear the filter");
    REQUIRE(select_analytics_model(&analytics, snapshot, ACT_MODEL + 4), "could not select a historic model");
    analytics.days = 7;
    draw_view(&full, snapshot, layout, &analytics);
    REQUIRE(has_action(layout, ACT_CLEAR_MODEL) && has_tip(layout, L"No local usage in this period"),
            "an out-of-period model must display an empty result with a clear action");
    REQUIRE(select_analytics_model(&analytics, snapshot, ACT_CLEAR_MODEL) && !*analytics.modelProvider,
            "the clear action did not remove the historic model filter");

    gdi_steady = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
    REQUIRE(gdi_steady != 0, "GetGuiResources returned no GDI objects");
    for (int d = 0; d < 3; ++d)
        for (int filter = -1; filter < snapshot->providerCount; ++filter) {
            draw_case(&full, snapshot, layout, days_values[d], filter, false);
            draw_case(&compact, compact_snapshot, layout, days_values[d], filter, true);
        }

    for (int i = 0; i < DRAW_ITERATIONS; ++i) {
        int days = days_values[i % 3];
        int filter = (i / 3) % (snapshot->providerCount + 1) - 1;
        View repeated = {.days = days, .filter = filter, .groupModels = i % 2 == 0, .hover = -1, .focus = -1};
        draw_view(&full, snapshot, layout, &repeated);
        draw_case(&compact, compact_snapshot, layout, days, filter, true);
        if ((i + 1) % 50 == 0) {
            DWORD current = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
            REQUIRE(current <= gdi_steady + 2,
                    "repeated draw_dashboard calls are leaking GDI objects");
        }
    }
    DWORD gdi_after_draw = GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
    REQUIRE(gdi_after_draw <= gdi_steady + 2, "GDI object count grew during repeated drawing");
    fprintf(report, "gdi_objects_warm=%lu\ngdi_objects_after=%lu\ndraw_iterations=%d\n",
            (unsigned long)gdi_steady,
            (unsigned long)gdi_after_draw, DRAW_ITERATIONS);

    canvas_destroy(&full);
    canvas_destroy(&compact);
    free(layout);
    layout = NULL;
    free(compact_snapshot);
    compact_snapshot = NULL;

    memset(&counters, 0, sizeof(counters));
    counters.cb = sizeof(counters);
    REQUIRE(GetProcessMemoryInfo(GetCurrentProcess(), (PROCESS_MEMORY_COUNTERS *)&counters,
                                 sizeof(counters)), "GetProcessMemoryInfo failed");
    REQUIRE(counters.WorkingSetSize > 0 && counters.PrivateUsage > 0,
            "GetProcessMemoryInfo returned a fake or empty memory mapping");
    fprintf(report, "memory_api=GetProcessMemoryInfo\nworking_set_bytes=%llu\nprivate_bytes=%llu\n",
            (unsigned long long)counters.WorkingSetSize,
            (unsigned long long)counters.PrivateUsage);
    fprintf(report, "working_set_under_20_mib=%s\nprivate_under_20_mib=%s\n",
            counters.WorkingSetSize < 20ULL * 1024 * 1024 ? "yes" : "no",
            counters.PrivateUsage < 20ULL * 1024 * 1024 ? "yes" : "no");
    REQUIRE(counters.WorkingSetSize < 20ULL * 1024 * 1024
            && counters.PrivateUsage < 20ULL * 1024 * 1024,
            "fixture process exceeded the 20 MiB working-set or private-bytes target");
    fprintf(report, "PASS\n");
    result = 0;

cleanup:
    free_drawing();
    canvas_destroy(&full);
    canvas_destroy(&compact);
    canvas_destroy(&narrow);
    free(layout);
    free(compact_snapshot);
    free(snapshot);
    if (report) {
        fflush(report);
        fclose(report);
    }
    free(report_path);
    free(fixture_path);
    free(full_image_path);
    free(compact_image_path);
    return result;
}
