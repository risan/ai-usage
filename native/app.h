#ifndef AI_USAGE_NATIVE_APP_H
#define AI_USAGE_NATIVE_APP_H

#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif

#include <windows.h>
#include <stdint.h>
#include <wchar.h>
#include <stdbool.h>
#include <limits.h>

typedef struct Meter {
    wchar_t label[128], value[128];
    double remaining;
    int64_t reset;
} Meter;

typedef struct Provider {
    wchar_t id[24], status[96], detail[512], note[768];
    int64_t updated;
    bool success;
    int meterCount;
    Meter meters[64];
} Provider;

typedef struct Usage {
    int provider, day;
    wchar_t model[128];
    int64_t input, output, read, write;
    double cost;
} Usage;

typedef struct Snapshot {
    int64_t captured;
    int interval;
    bool pinned, compact;
    int x, y;
    int providerCount;
    Provider providers[5];
    int rowCount;
    Usage rows[2048];
} Snapshot;

typedef struct View {
    bool busy, pinned, compact, failed, groupModels;
    int days, filter, quotaScroll, modelScroll, hover, focus;
    wchar_t modelProvider[24], modelFilter[128];
    wchar_t update[24];      /* A newer released version, or empty. */
    const wchar_t *activity; /* Update work in progress, or NULL. */
} View;

#define NO_POSITION INT_MIN

enum { TITLE_HEIGHT = 36 };

enum {
    ACT_NONE = 0,
    ACT_REFRESH = 1,
    ACT_PIN,
    ACT_COMPACT,
    ACT_SETTINGS,
    ACT_MINIMIZE,
    ACT_HIDE,
    ACT_ALL,
    ACT_TODAY,
    ACT_WEEK,
    ACT_MONTH,
    ACT_GROUP_PROVIDERS,
    ACT_GROUP_MODELS,
    ACT_CLEAR_MODEL,
    ACT_UPDATE,
    ACT_PROVIDER = 20,
    ACT_MODEL = 32
};

typedef struct Target {
    RECT rect;
    int action;
    wchar_t tip[1024];
} Target;

typedef struct Layout {
    int count;
    Target targets[256];
    RECT quotaArea, modelArea;
    int quotaMax, modelMax, modelRowHeight;
} Layout;

/* Layout rectangles use physical pixels. Scroll positions and heights use
   logical pixels. View hover and focus are target indices, or -1. */
bool load_snapshot(const wchar_t *path, Snapshot *out);
/* Accepts only major.minor.patch. current packs four 16-bit parts, highest first. */
bool newer_version(const char *text, unsigned long long current);
int64_t now_utc(void);
int local_day(int64_t utc);
int widget_height(const Snapshot *s);
void tray_summary(const Snapshot *s, wchar_t *out, size_t size);
bool select_analytics_model(View *v, const Snapshot *s, int action);
void draw_dashboard(HDC dc, int width, int height, int dpi, const Snapshot *s,
                    View *v, Layout *layout);
void free_drawing(void);

#endif
