#include "app.h"
#include "agy.h"
#include "worker.h"

#include <commctrl.h>
#include <shellapi.h>
#include <stdio.h>
#include <windowsx.h>

enum {
    WM_TRAY = WM_APP + 1,
    ID_SHOW = 1, ID_REFRESH, ID_UPDATE, ID_SETTINGS, ID_EXIT,
    TIMER_CLOCK = 1, TIMER_REFRESH, TIMER_TIP, TIMER_TRAY,
    /* Flags, so several can wait for the running job. Higher values go first. */
    JOB_COLLECT = 1, JOB_CHECK = 2, JOB_INSTALL = 4,
    /* Exit codes from Updates.cs. */
    UPDATE_NOT_WRITABLE = 3, UPDATE_CURRENT = 4
};

static const wchar_t window_class[] = L"AiUsage.Native.Dashboard";
static const wchar_t instance_name[] = L"Local\\AiUsage.Native.Instance";
static const wchar_t show_name[] = L"Local\\AiUsage.Native.Show";
static Snapshot snapshot;
static Layout layout;
static View view = { .days = 7, .filter = -1, .hover = -1, .focus = -1 };

static struct {
    HWND window, tooltip;
    HICON icon, small_icon;
    HCURSOR arrow;
    UINT taskbar_created;
    int dpi;
    RECT expanded;
    POINT position, pointer;
    int pressed;
    bool tracking, tip_visible, tray_added;
    bool exit_queued, relaunch, pin_pending, restore_snapshot_view;
    ULONGLONG refresh_due;
    wchar_t directory[1024], snapshot_path[1024], state_path[1024], temp_path[1024];
    wchar_t update_path[1024];
    ULONGLONG version;
    wchar_t tip[ARRAYSIZE(layout.targets[0].tip)];
    TOOLINFOW tool;
    HANDLE thread, settings;
    int job, queued;
    wchar_t view_args[96];
    bool settings_invoked;
} app = { .dpi = 96, .position = { NO_POSITION, NO_POSITION } };

static int clamp(int value, int low, int high)
{
    if (value < low) return low;
    if (value > high) return high;
    return value;
}

static int px(int logical)
{
    return MulDiv(logical, app.dpi, 96);
}

static void init_paths(void)
{
    DWORD length = GetEnvironmentVariableW(L"LOCALAPPDATA", app.directory,
                                           ARRAYSIZE(app.directory));
    if (!length || length + 32 >= ARRAYSIZE(app.directory)) {
        app.directory[0] = 0;
        return;
    }
    wcscat(app.directory, L"\\AiUsage");
    wcscpy(app.snapshot_path, app.directory);
    wcscat(app.snapshot_path, L"\\dashboard.tsv");
    wcscpy(app.state_path, app.directory);
    wcscat(app.state_path, L"\\dashboard.view");
    wcscpy(app.temp_path, app.state_path);
    wcscat(app.temp_path, L".tmp");
    wcscpy(app.update_path, app.directory);
    wcscat(app.update_path, L"\\update.txt");
}

static ULONGLONG own_version(void)
{
    /* VS_FIXEDFILEINFO follows a fixed header, the key, and padding to 40 bytes. */
    HRSRC resource = FindResourceW(NULL, MAKEINTRESOURCEW(1), (LPCWSTR)RT_VERSION);
    HGLOBAL data = resource ? LoadResource(NULL, resource) : NULL;
    const BYTE *bytes = data ? LockResource(data) : NULL;
    if (!bytes || SizeofResource(NULL, resource) < 40 + sizeof(VS_FIXEDFILEINFO)) return 0;
    const VS_FIXEDFILEINFO *info = (const VS_FIXEDFILEINFO *)(bytes + 40);
    if (info->dwSignature != 0xFEEF04BD) return 0;
    return (ULONGLONG)info->dwFileVersionMS << 32 | info->dwFileVersionLS;
}

static void version_text(wchar_t *out)
{
    wsprintfW(out, L"%d.%d.%d", (int)(app.version >> 48), (int)(app.version >> 32 & 0xffff),
              (int)(app.version >> 16 & 0xffff));
}

static void read_update(void)
{
    view.update[0] = 0;
    if (!app.version || !app.update_path[0]) return;
    HANDLE file = CreateFileW(app.update_path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
                              NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return;
    char text[ARRAYSIZE(view.update)] = "";
    DWORD bytes;
    BOOL read = ReadFile(file, text, sizeof(text) - 1, &bytes, NULL);
    CloseHandle(file);
    if (read && newer_version(text, app.version))
        MultiByteToWideChar(CP_UTF8, 0, text, -1, view.update, ARRAYSIZE(view.update));
}

/* This state takes precedence over the view settings in a cached snapshot. */
typedef struct SavedView {
    DWORD version, flags;
    POINT position;
} SavedView;

enum { SAVED_PIN = 1, SAVED_COMPACT = 2, SAVED_PIN_PENDING = 4 };

static bool read_view(void)
{
    if (!app.state_path[0]) return false;
    HANDLE file = CreateFileW(app.state_path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
                              NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return false;
    SavedView saved;
    DWORD bytes;
    BOOL read = ReadFile(file, &saved, sizeof(saved), &bytes, NULL);
    CloseHandle(file);
    if (!read || bytes != sizeof(saved) || saved.version != 1) return false;
    app.pin_pending = (saved.flags & SAVED_PIN_PENDING) != 0;
    if (!app.pin_pending) view.pinned = (saved.flags & SAVED_PIN) != 0;
    view.compact = (saved.flags & SAVED_COMPACT) != 0;
    app.position = saved.position;
    return true;
}

static void save_view(void)
{
    app.restore_snapshot_view = false;
    if (!app.state_path[0]) return;
    CreateDirectoryW(app.directory, NULL);
    DWORD flags = (view.pinned ? SAVED_PIN : 0) | (view.compact ? SAVED_COMPACT : 0) |
                  (app.pin_pending ? SAVED_PIN_PENDING : 0);
    SavedView saved = { 1, flags, app.position };
    HANDLE file = CreateFileW(app.temp_path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS,
                              FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return;
    DWORD bytes;
    BOOL written = WriteFile(file, &saved, sizeof(saved), &bytes, NULL);
    CloseHandle(file);
    if (!written || bytes != sizeof(saved) ||
        !MoveFileExW(app.temp_path, app.state_path, MOVEFILE_REPLACE_EXISTING))
        DeleteFileW(app.temp_path);
}

static RECT work_area(const RECT *bounds)
{
    POINT point = { 0, 0 };
    HMONITOR monitor;
    if (bounds) {
        monitor = MonitorFromRect(bounds, MONITOR_DEFAULTTONEAREST);
    } else {
        GetCursorPos(&point);
        monitor = MonitorFromPoint(point, MONITOR_DEFAULTTOPRIMARY);
    }
    MONITORINFO info = { .cbSize = sizeof(info) };
    if (GetMonitorInfoW(monitor, &info)) return info.rcWork;
    RECT work = { 0, 0, GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN) };
    SystemParametersInfoW(SPI_GETWORKAREA, 0, &work, 0);
    return work;
}

static RECT fit_window(RECT bounds, RECT work)
{
    int w = clamp(bounds.right - bounds.left, 1, work.right - work.left);
    int h = clamp(bounds.bottom - bounds.top, 1, work.bottom - work.top);
    bounds.left = clamp(bounds.left, work.left, work.right - w);
    bounds.top = clamp(bounds.top, work.top, work.bottom - h);
    bounds.right = bounds.left + w;
    bounds.bottom = bounds.top + h;
    return bounds;
}

static RECT initial_bounds(void)
{
    bool positioned = app.position.x != NO_POSITION && app.position.y != NO_POSITION;
    RECT anchor = { app.position.x, app.position.y, app.position.x, app.position.y };
    RECT work = work_area(positioned ? &anchor : NULL);
    int w = px(view.compact ? 325 : 980);
    int h = px(view.compact ? widget_height(&snapshot) : 680);
    int x = positioned ? app.position.x : work.left + (work.right - work.left - w) / 2;
    int y = positioned ? app.position.y : work.top + (work.bottom - work.top - h) / 2;
    /* Clamp the saved origin before adding dimensions. */
    x = clamp(x, work.left, work.right);
    y = clamp(y, work.top, work.bottom);
    return fit_window((RECT){ x, y, x + w, y + h }, work);
}

static void place_window(RECT bounds)
{
    SetWindowPos(app.window, NULL, bounds.left, bounds.top, bounds.right - bounds.left,
                 bounds.bottom - bounds.top, SWP_NOACTIVATE | SWP_NOZORDER);
    app.position = (POINT){ bounds.left, bounds.top };
}

static void update_bounds(bool switching)
{
    if (IsIconic(app.window)) return;
    RECT bounds;
    if (!GetWindowRect(app.window, &bounds)) return;
    RECT current = bounds;
    RECT work = work_area(&bounds);
    if (view.compact) {
        int w = px(325);
        if (switching) {
            app.expanded = bounds;
            bounds.left = bounds.right - w;
        }
        bounds.right = bounds.left + w;
        bounds.bottom = bounds.top + px(widget_height(&snapshot));
    } else if (switching) {
        int w = IsRectEmpty(&app.expanded) ? px(980) : app.expanded.right - app.expanded.left;
        int h = IsRectEmpty(&app.expanded) ? px(680) : app.expanded.bottom - app.expanded.top;
        bounds.left = bounds.right - w;
        bounds.bottom = bounds.top + h;
    }
    RECT fitted = fit_window(bounds, work);
    if (!EqualRect(&fitted, &current)) place_window(fitted);
}

static void apply_pin(void)
{
    SetWindowPos(app.window, view.pinned ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
                 SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
}

static int hit_test(POINT p, bool clickable)
{
    for (int i = layout.count - 1; i >= 0; --i) {
        Target *target = &layout.targets[i];
        if ((!clickable || target->action != ACT_NONE) && PtInRect(&target->rect, p))
            return i;
    }
    return -1;
}

static int action_at(int index)
{
    return index >= 0 && index < layout.count ? layout.targets[index].action : ACT_NONE;
}

static int index_of(int action)
{
    if (action != ACT_NONE) {
        for (int i = 0; i < layout.count; ++i)
            if (layout.targets[i].action == action) return i;
    }
    return -1;
}

static void redraw(void)
{
    InvalidateRect(app.window, NULL, FALSE);
}

static void stop_tip(void)
{
    KillTimer(app.window, TIMER_TIP);
    if (app.tip_visible) {
        SendMessageW(app.tooltip, TTM_TRACKACTIVATE, FALSE, (LPARAM)&app.tool);
        app.tip_visible = false;
    }
    app.tip[0] = 0;
}

static void set_hover(int index)
{
    if (view.hover != index) {
        view.hover = index;
        redraw();
    }
    const wchar_t *tip = index >= 0 ? layout.targets[index].tip : L"";
    if (wcscmp(tip, app.tip) == 0) return;
    stop_tip();
    if (app.tooltip && tip[0] && app.pressed == ACT_NONE && IsWindowEnabled(app.window)) {
        wcscpy(app.tip, tip);
        SetTimer(app.window, TIMER_TIP, 450, NULL);
    }
}

static void tip_timer(void)
{
    if (app.tip_visible) {
        SendMessageW(app.tooltip, TTM_TRACKACTIVATE, FALSE, (LPARAM)&app.tool);
        app.tip_visible = false;
        KillTimer(app.window, TIMER_TIP);
        return;
    }
    if (!app.tracking || !IsWindowEnabled(app.window)) {
        stop_tip();
        return;
    }
    POINT p = { app.pointer.x + px(12), app.pointer.y + px(19) };
    ClientToScreen(app.window, &p);
    SendMessageW(app.tooltip, TTM_UPDATETIPTEXTW, 0, (LPARAM)&app.tool);
    SendMessageW(app.tooltip, TTM_TRACKPOSITION, 0, MAKELPARAM(p.x, p.y));
    SendMessageW(app.tooltip, TTM_TRACKACTIVATE, TRUE, (LPARAM)&app.tool);
    app.tip_visible = true;
    SetTimer(app.window, TIMER_TIP, 15000, NULL);
}

static void make_tooltip(HINSTANCE instance)
{
    InitCommonControls();
    app.tooltip = CreateWindowExW(WS_EX_TOPMOST, TOOLTIPS_CLASSW, NULL,
                                   WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX,
                                   0, 0, 0, 0, app.window, NULL, instance, NULL);
    if (!app.tooltip) return;
    app.tool = (TOOLINFOW){ .cbSize = sizeof(app.tool), .uFlags = TTF_TRACK | TTF_ABSOLUTE,
                           .hwnd = app.window, .uId = 1, .lpszText = app.tip };
    SendMessageW(app.tooltip, TTM_ADDTOOLW, 0, (LPARAM)&app.tool);
    SendMessageW(app.tooltip, TTM_SETMAXTIPWIDTH, 0, px(380));
}

static bool load_latest(void)
{
    wchar_t id[ARRAYSIZE(snapshot.providers[0].id)];
    bool model_focused = action_at(view.focus) >= ACT_MODEL;
    if (view.filter >= 0) wcscpy(id, snapshot.providers[view.filter].id);
    /* The parser only writes its output after successfully reading the file. */
    if (!app.snapshot_path[0] || !load_snapshot(app.snapshot_path, &snapshot)) return false;
    if (view.filter >= 0) {
        int found = -1;
        for (int i = 0; i < snapshot.providerCount; ++i)
            if (wcscmp(id, snapshot.providers[i].id) == 0) found = i;
        if (found < 0) view.modelScroll = 0;
        view.filter = found;
    }
    if (*view.modelProvider) {
        bool found = false;
        for (int i = 0; i < snapshot.providerCount; ++i)
            if (wcscmp(view.modelProvider, snapshot.providers[i].id) == 0)
                found = true;
        if (!found)
            select_analytics_model(&view, &snapshot, ACT_CLEAR_MODEL);
    }
    if (model_focused)
        view.focus = -1;
    if (app.pressed >= ACT_MODEL)
        app.pressed = ACT_NONE;
    return true;
}

static void arm_refresh_timer(void)
{
    ULONGLONG now = GetTickCount64();
    ULONGLONG delay = app.refresh_due > now ? app.refresh_due - now : 1;
    SetTimer(app.window, TIMER_REFRESH,
             delay > USER_TIMER_MAXIMUM ? USER_TIMER_MAXIMUM : (UINT)delay, NULL);
}

static void schedule_refresh(void)
{
    KillTimer(app.window, TIMER_REFRESH);
    if (snapshot.interval > 0) {
        app.refresh_due = GetTickCount64() + (ULONGLONG)snapshot.interval * 60000;
        arm_refresh_timer();
    }
}

static NOTIFYICONDATAW tray_icon(void)
{
    NOTIFYICONDATAW tray = { .cbSize = sizeof(tray), .hWnd = app.window, .uID = 1,
                             .uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                             .uCallbackMessage = WM_TRAY, .hIcon = app.small_icon };
    tray_summary(&snapshot, tray.szTip, ARRAYSIZE(tray.szTip));
    return tray;
}

static void add_tray(void)
{
    NOTIFYICONDATAW tray = tray_icon();
    app.tray_added = Shell_NotifyIconW(NIM_ADD, &tray) != FALSE;
    if (app.tray_added) KillTimer(app.window, TIMER_TRAY);
    else SetTimer(app.window, TIMER_TRAY, 5000, NULL);
}

static void update_tray(void)
{
    NOTIFYICONDATAW tray = tray_icon();
    if (app.tray_added) Shell_NotifyIconW(NIM_MODIFY, &tray);
}

static DWORD WINAPI worker_thread(void *args)
{
    return (DWORD)run_worker(args, NULL);
}

static DWORD WINAPI settings_thread(void *unused)
{
    (void)unused;
    int result = run_worker(app.view_args, NULL);
    if (result != 0) return (DWORD)result;
    app.settings_invoked = true;
    return (DWORD)run_worker(L"--settings", app.window);
}

static int message(const wchar_t *text, UINT type)
{
    return MessageBoxW(app.window, text, L"AiUsage", type);
}

static int pending_jobs(void)
{
    return app.queued | (app.thread ? app.job : 0);
}

static void show_jobs(void)
{
    int jobs = pending_jobs();
    view.busy = app.thread && app.job == JOB_COLLECT;
    view.activity = jobs & JOB_INSTALL ? L"Installing update…"
                  : jobs & JOB_CHECK ? L"Checking for updates…" : NULL;
    redraw();
}

static void start_job(int job)
{
    if (app.thread) {
        app.queued |= job;
    } else {
        const wchar_t *args = job == JOB_INSTALL ? L"--install-update"
                            : job == JOB_CHECK ? L"--check-update" : L"--collect";
        app.job = job;
        app.thread = CreateThread(NULL, 0, worker_thread, (void *)args, 0, NULL);
        if (app.thread) {
            KillTimer(app.window, TIMER_REFRESH);
        } else {
            view.failed = view.failed || job == JOB_COLLECT;
            schedule_refresh();
        }
    }
    show_jobs();
}

static void start_refresh(void)
{
    if (!app.thread) start_job(JOB_COLLECT);
}

static void show_window(void)
{
    if (IsIconic(app.window)) ShowWindow(app.window, SW_RESTORE);
    else ShowWindow(app.window, SW_SHOW);
    update_bounds(false);
    SetForegroundWindow(IsWindowEnabled(app.window) ? app.window : GetLastActivePopup(app.window));
}

static void hide_window(void)
{
    ShowWindow(app.window, app.tray_added ? SW_HIDE : SW_MINIMIZE);
}

static void open_settings(void)
{
    show_window();
    /* A dialog is already open, or an update is about to restart the app. */
    if (!IsWindowEnabled(app.window) || (pending_jobs() & JOB_INSTALL)) return;
    stop_tip();
    wsprintfW(app.view_args, L"--view %d %d %d %d", (int)view.pinned, (int)view.compact,
              (int)app.position.x, (int)app.position.y);
    EnableWindow(app.window, FALSE);
    app.settings_invoked = false;
    app.settings = CreateThread(NULL, 0, settings_thread, NULL, 0, NULL);
    if (!app.settings) {
        EnableWindow(app.window, TRUE);
        message(L"Settings could not be started.", MB_OK | MB_ICONERROR);
    }
}

static void settings_finished(void)
{
    DWORD code = 1;
    GetExitCodeThread(app.settings, &code);
    CloseHandle(app.settings);
    app.settings = NULL;
    bool invoked = app.settings_invoked;
    EnableWindow(app.window, TRUE);
    if (invoked && code == 0) {
        app.pin_pending = true;
        save_view();
    }
    if (app.exit_queued) {
        DestroyWindow(app.window);
        return;
    }
    /* A refresh that is still running may have read the old settings, so queue another. */
    start_job(JOB_COLLECT);
    if (code != 0)
        message(invoked ? L"Settings could not be opened or saved."
                        : L"Window preferences could not be shared with Settings.", MB_OK | MB_ICONERROR);
}

static void offer_update(void)
{
    if (!view.update[0] || !IsWindowEnabled(app.window) || (pending_jobs() & JOB_INSTALL)) return;
    stop_tip();
    wchar_t current[24], text[320];
    version_text(current);
    wsprintfW(text, L"Install AiUsage %ls?\n\nYou have %ls. AiUsage will download the new version from "
              L"GitHub, verify its SHA-256 digest, and restart.", view.update, current);
    if (message(text, MB_YESNO | MB_ICONQUESTION) == IDYES) start_job(JOB_INSTALL);
}

static void check_finished(DWORD code)
{
    wchar_t current[24], text[96];
    if (code != 0) {
        message(L"GitHub could not be reached. Check your connection and try again.", MB_OK | MB_ICONWARNING);
    } else if (view.update[0]) {
        offer_update();
    } else {
        version_text(current);
        wsprintfW(text, L"AiUsage %ls is the latest version.", current);
        message(text, MB_OK | MB_ICONINFORMATION);
    }
}

static void install_failed(DWORD code)
{
    if (code == UPDATE_CURRENT) {
        message(L"The latest version is already installed. Restart AiUsage to use it.", MB_OK | MB_ICONINFORMATION);
        return;
    }
    const wchar_t *text = code == UPDATE_NOT_WRITABLE
        ? L"AiUsage can't write to its own folder, so it could not update itself.\n\nOpen the download page?"
        : L"The update could not be downloaded and verified. Your current version is unchanged.\n\n"
          L"Open the download page?";
    if (message(text, MB_YESNO | MB_ICONWARNING) == IDYES)
        ShellExecuteW(app.window, L"open", L"https://github.com/risan/ai-usage/releases/latest",
                      NULL, NULL, SW_SHOWNORMAL);
}

static void collect_finished(DWORD code)
{
    view.failed = code != 0 || !load_latest();
    if (view.failed) return;
    if (app.restore_snapshot_view) {
        view.pinned = snapshot.pinned;
        view.compact = snapshot.compact;
        app.position = (POINT){ snapshot.x, snapshot.y };
        if (!IsIconic(app.window)) place_window(initial_bounds());
        app.restore_snapshot_view = false;
        apply_pin();
    } else if (app.pin_pending && !(app.queued & JOB_COLLECT)) {
        view.pinned = snapshot.pinned;
        app.pin_pending = false;
        apply_pin();
        save_view();
    }
    update_bounds(false);
    update_tray();
}

static void worker_finished(void)
{
    DWORD code = 1;
    int job = app.job;
    GetExitCodeThread(app.thread, &code);
    CloseHandle(app.thread);
    app.thread = NULL;
    if (job == JOB_COLLECT) collect_finished(code);
    if (job == JOB_INSTALL && (code == 0 || app.exit_queued)) {
        app.relaunch = !app.exit_queued;
        DestroyWindow(app.window);
        return;
    }

    read_update();
    int next = JOB_INSTALL;
    while (next && !(app.queued & next)) next >>= 1;
    app.queued &= ~next;
    if (next) {
        start_job(next);
    } else {
        schedule_refresh();
        show_jobs();
    }
    if (job == JOB_CHECK) check_finished(code);
    if (job == JOB_INSTALL) install_failed(code);
}

static bool scroll_at(POINT point, int delta, bool page)
{
    bool quota = PtInRect(&layout.quotaArea, point);
    if (!quota && !PtInRect(&layout.modelArea, point)) {
        if (!page) return false;
        quota = layout.quotaMax > 0;
    }
    int *offset = quota ? &view.quotaScroll : &view.modelScroll;
    int max = quota ? layout.quotaMax : layout.modelMax;
    RECT area = quota ? layout.quotaArea : layout.modelArea;
    int visible = MulDiv(area.bottom - area.top, 96, app.dpi);
    if (!quota && max > 0 && delta && visible < 2 * layout.modelRowHeight) {
        delta = delta < 0 ? -layout.modelRowHeight : layout.modelRowHeight;
    } else if (page) {
        int step = visible - 29;
        delta *= step < 24 ? 24 : step;
    }
    int next = clamp(*offset + delta, 0, max);
    if (*offset != next) {
        *offset = next;
        stop_tip();
        redraw();
    }
    return true;
}

static void filter_view(int filter, int days)
{
    if (view.filter == filter && view.days == days) return;
    if (view.filter != filter)
        select_analytics_model(&view, &snapshot, ACT_CLEAR_MODEL);
    view.filter = filter;
    view.days = days;
    view.modelScroll = 0;
    stop_tip();
    redraw();
}

static void activate(int action)
{
    if (select_analytics_model(&view, &snapshot, action)) {
        stop_tip();
        redraw();
        return;
    }
    if (action >= ACT_PROVIDER && action < ACT_PROVIDER + snapshot.providerCount) {
        int filter = action - ACT_PROVIDER;
        filter_view(view.filter == filter ? -1 : filter, view.days);
        return;
    }
    switch (action) {
    case ACT_REFRESH: start_refresh(); break;
    case ACT_PIN:
        view.pinned = !view.pinned;
        app.pin_pending = false;
        apply_pin();
        save_view();
        redraw();
        break;
    case ACT_COMPACT:
        view.compact = !view.compact;
        view.quotaScroll = view.modelScroll = 0;
        update_bounds(true);
        save_view();
        redraw();
        break;
    case ACT_SETTINGS: open_settings(); break;
    case ACT_UPDATE: offer_update(); break;
    case ACT_MINIMIZE: ShowWindow(app.window, SW_MINIMIZE); break;
    case ACT_HIDE: hide_window(); break;
    case ACT_ALL:
        if (view.filter == -1 && select_analytics_model(&view, &snapshot, ACT_CLEAR_MODEL)) {
            stop_tip();
            redraw();
        } else {
            filter_view(-1, view.days);
        }
        break;
    case ACT_TODAY: filter_view(view.filter, 1); break;
    case ACT_WEEK: filter_view(view.filter, 7); break;
    case ACT_MONTH: filter_view(view.filter, 30); break;
    case ACT_GROUP_PROVIDERS:
    case ACT_GROUP_MODELS:
        view.groupModels = action == ACT_GROUP_MODELS;
        stop_tip();
        redraw();
        break;
    }
}

static void tab_focus(bool backward)
{
    int count = layout.count;
    int step = backward ? -1 : 1;
    int at = view.focus < 0 && backward ? 0 : view.focus;
    for (int i = 0; i < count; ++i) {
        at = (at + step + count) % count;
        if (action_at(at) != ACT_NONE) {
            if (view.focus != at) {
                view.focus = at;
                redraw();
            }
            return;
        }
    }
}

static LRESULT nonclient_hit(HWND window, LPARAM param)
{
    POINT point = { GET_X_LPARAM(param), GET_Y_LPARAM(param) };
    ScreenToClient(window, &point);
    RECT client;
    GetClientRect(window, &client);
    if (!PtInRect(&client, point)) return HTNOWHERE;
    if (!view.compact) {
        int edge = px(5);
        bool left = point.x < edge;
        bool right = point.x >= client.right - edge;
        if (point.y < edge) return left ? HTTOPLEFT : right ? HTTOPRIGHT : HTTOP;
        if (point.y >= client.bottom - edge)
            return left ? HTBOTTOMLEFT : right ? HTBOTTOMRIGHT : HTBOTTOM;
        if (left || right) return left ? HTLEFT : HTRIGHT;
    }
    if (point.y < px(TITLE_HEIGHT) && hit_test(point, false) < 0) return HTCAPTION;
    return HTCLIENT;
}

static void paint(HWND window)
{
    PAINTSTRUCT paint;
    HDC dc = BeginPaint(window, &paint);
    RECT client;
    GetClientRect(window, &client);
    if (dc && client.right > 0 && client.bottom > 0) {
        int focused = action_at(view.focus);
        draw_dashboard(dc, client.right, client.bottom, app.dpi, &snapshot, &view, &layout);
        int next = action_at(view.focus) == focused ? view.focus : index_of(focused);
        if (view.focus != next) {
            view.focus = next;
            redraw();
        }
        if (app.tracking) set_hover(hit_test(app.pointer, false));
    }
    EndPaint(window, &paint);
}

static void tray_menu(void)
{
    HMENU menu = CreatePopupMenu();
    if (!menu) return;
    wchar_t update[64] = L"Check for updates…";
    if (view.update[0]) wsprintfW(update, L"Update to %ls…", view.update);
    bool updating = (pending_jobs() & (JOB_CHECK | JOB_INSTALL)) != 0;
    AppendMenuW(menu, MF_STRING, ID_SHOW, L"Open");
    SetMenuDefaultItem(menu, ID_SHOW, FALSE);
    AppendMenuW(menu, MF_STRING, ID_REFRESH, L"Refresh now");
    AppendMenuW(menu, MF_STRING, ID_SETTINGS, L"Settings");
    AppendMenuW(menu, updating || !IsWindowEnabled(app.window) ? MF_GRAYED : MF_STRING, ID_UPDATE, update);
    AppendMenuW(menu, MF_SEPARATOR, 0, NULL);
    AppendMenuW(menu, MF_STRING, ID_EXIT, L"Exit");
    POINT cursor = { 0, 0 };
    GetCursorPos(&cursor);
    SetForegroundWindow(app.window);
    UINT command = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON,
                                  cursor.x, cursor.y, 0, app.window, NULL);
    DestroyMenu(menu);
    PostMessageW(app.window, WM_NULL, 0, 0);
    switch (command) {
    case ID_SHOW: show_window(); break;
    case ID_REFRESH: start_refresh(); break;
    case ID_UPDATE:
        show_window();
        if (view.update[0]) offer_update();
        else start_job(JOB_CHECK);
        break;
    case ID_SETTINGS: open_settings(); break;
    case ID_EXIT:
        /* Never stop the installer while it swaps the executable. */
        if (app.settings || (app.thread && app.job == JOB_INSTALL)) app.exit_queued = true;
        else DestroyWindow(app.window);
        break;
    }
}

static void clock_visible(bool visible)
{
    if (visible) {
        SetTimer(app.window, TIMER_CLOCK, 60000, NULL);
        redraw();
    } else {
        KillTimer(app.window, TIMER_CLOCK);
        app.tracking = false;
        view.hover = -1;
        stop_tip();
    }
}

static LRESULT CALLBACK window_proc(HWND window, UINT msg, WPARAM wp, LPARAM lp)
{
    if (msg == app.taskbar_created && msg != 0) {
        add_tray();
        return 0;
    }
    switch (msg) {
    case WM_NCCALCSIZE: return 0;
    case WM_NCHITTEST: return nonclient_hit(window, lp);
    case WM_NCLBUTTONDBLCLK:
        if (wp == HTCAPTION) return 0;
        break;
    case WM_SYSCOMMAND:
        if ((wp & 0xfff0) == SC_MAXIMIZE || (view.compact && (wp & 0xfff0) == SC_SIZE))
            return 0;
        break;
    case WM_GETMINMAXINFO: {
        if (view.compact) break;
        RECT bounds = { 0, 0, 0, 0 };
        GetWindowRect(window, &bounds);
        RECT work = work_area(&bounds);
        MINMAXINFO *limits = (MINMAXINFO *)lp;
        limits->ptMaxTrackSize = (POINT){ work.right - work.left, work.bottom - work.top };
        limits->ptMinTrackSize = (POINT){
            clamp(px(620), 1, limits->ptMaxTrackSize.x),
            clamp(px(475), 1, limits->ptMaxTrackSize.y)
        };
        return 0;
    }
    case WM_EXITSIZEMOVE: {
        POINT before = app.position;
        update_bounds(false);
        RECT bounds;
        if (GetWindowRect(window, &bounds)) {
            POINT at = { bounds.left, bounds.top };
            if (at.x != before.x || at.y != before.y || app.restore_snapshot_view) {
                app.position = at;
                save_view();
            }
        }
        return 0;
    }
    case WM_DISPLAYCHANGE:
    case WM_SETTINGCHANGE:
        if (app.window && (msg == WM_DISPLAYCHANGE || wp == SPI_SETWORKAREA))
            update_bounds(false);
        break;
    case WM_ERASEBKGND: return 1;
    case WM_PAINT: paint(window); return 0;
    case WM_SHOWWINDOW:
        if (app.window) clock_visible(wp && !IsIconic(window));
        break;
    case WM_SIZE:
        if (app.window) clock_visible(wp != SIZE_MINIMIZED && IsWindowVisible(window));
        return 0;
    case WM_MOUSEMOVE: {
        app.pointer = (POINT){ GET_X_LPARAM(lp), GET_Y_LPARAM(lp) };
        if (!app.tracking) {
            TRACKMOUSEEVENT tracking = { sizeof(tracking), TME_LEAVE, window, 0 };
            app.tracking = TrackMouseEvent(&tracking) != FALSE;
        }
        set_hover(hit_test(app.pointer, false));
        return 0;
    }
    case WM_MOUSELEAVE:
        app.tracking = false;
        set_hover(-1);
        return 0;
    case WM_SETCURSOR:
        if (LOWORD(lp) == HTCLIENT) {
            POINT p;
            GetCursorPos(&p);
            ScreenToClient(window, &p);
            SetCursor(hit_test(p, true) < 0 ? app.arrow : LoadCursorW(NULL, IDC_HAND));
            return TRUE;
        }
        break;
    case WM_LBUTTONDOWN:
        if (view.focus >= 0) {
            view.focus = -1;
            redraw();
        }
        stop_tip();
        app.pressed = action_at(hit_test((POINT){ GET_X_LPARAM(lp), GET_Y_LPARAM(lp) }, true));
        if (app.pressed != ACT_NONE) SetCapture(window);
        return 0;
    case WM_LBUTTONUP: {
        int index = hit_test((POINT){ GET_X_LPARAM(lp), GET_Y_LPARAM(lp) }, true);
        int action = action_at(index) == app.pressed ? app.pressed : ACT_NONE;
        app.pressed = ACT_NONE;
        if (GetCapture() == window) ReleaseCapture();
        activate(action);
        return 0;
    }
    case WM_CAPTURECHANGED: app.pressed = ACT_NONE; return 0;
    case WM_MOUSEWHEEL: {
        POINT p = { GET_X_LPARAM(lp), GET_Y_LPARAM(lp) };
        ScreenToClient(window, &p);
        if (scroll_at(p, -GET_WHEEL_DELTA_WPARAM(wp) * 58 / WHEEL_DELTA, false)) return 0;
        break;
    }
    case WM_KEYDOWN:
        switch (wp) {
        case VK_TAB: tab_focus(GetKeyState(VK_SHIFT) < 0); return 0;
        case VK_RETURN:
        case VK_SPACE: if (!(lp & (1L << 30))) activate(action_at(view.focus)); return 0;
        case VK_F5: start_refresh(); return 0;
        case VK_PRIOR:
        case VK_NEXT: {
            POINT p;
            GetCursorPos(&p);
            ScreenToClient(window, &p);
            scroll_at(p, wp == VK_NEXT ? 1 : -1, true);
            return 0;
        }
        }
        break;
    case WM_KILLFOCUS:
        stop_tip();
        break;
    case WM_TIMER:
        switch (wp) {
        case TIMER_CLOCK: redraw(); break;
        case TIMER_REFRESH:
            KillTimer(window, TIMER_REFRESH);
            if (!app.thread && snapshot.interval > 0) {
                if (GetTickCount64() >= app.refresh_due) start_refresh();
                else arm_refresh_timer();
            }
            break;
        case TIMER_TIP: tip_timer(); break;
        case TIMER_TRAY: add_tray(); break;
        }
        return 0;
    case WM_TRAY:
        if (lp == WM_LBUTTONUP) show_window();
        else if (lp == WM_RBUTTONUP || lp == WM_CONTEXTMENU) tray_menu();
        return 0;
    case WM_CLOSE: hide_window(); return 0;
    case WM_DESTROY: {
        NOTIFYICONDATAW tray = { .cbSize = sizeof(tray), .hWnd = window, .uID = 1 };
        Shell_NotifyIconW(NIM_DELETE, &tray);
        free_drawing();
        PostQuitMessage(0);
        return 0;
    }
    }
    return DefWindowProcW(window, msg, wp, lp);
}

static bool create_dashboard(HINSTANCE instance)
{
    HDC screen = GetDC(NULL);
    if (screen) {
        app.dpi = GetDeviceCaps(screen, LOGPIXELSX);
        if (app.dpi <= 0) app.dpi = 96;
        ReleaseDC(NULL, screen);
    }
    app.icon = LoadIconW(instance, MAKEINTRESOURCEW(1));
    if (!app.icon) app.icon = LoadIconW(NULL, IDI_APPLICATION);
    app.small_icon = LoadImageW(instance, MAKEINTRESOURCEW(1), IMAGE_ICON,
                                GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON),
                                LR_SHARED);
    if (!app.small_icon) app.small_icon = app.icon;
    app.arrow = LoadCursorW(NULL, IDC_ARROW);
    app.taskbar_created = RegisterWindowMessageW(L"TaskbarCreated");
    WNDCLASSEXW cls = { .cbSize = sizeof(cls), .lpfnWndProc = window_proc, .hInstance = instance,
                        .hIcon = app.icon, .hIconSm = app.small_icon, .hCursor = app.arrow,
                        .lpszClassName = window_class };
    if (!RegisterClassExW(&cls)) return false;
    RECT r = initial_bounds();
    app.position = (POINT){ r.left, r.top };
    DWORD ex = WS_EX_APPWINDOW | (view.pinned ? WS_EX_TOPMOST : 0);
    app.window = CreateWindowExW(ex, window_class, L"AiUsage",
                                 WS_POPUP | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX,
                                 r.left, r.top, r.right - r.left, r.bottom - r.top,
                                 NULL, NULL, instance, NULL);
    if (!app.window) return false;
    make_tooltip(instance);
    add_tray();
    ShowWindow(app.window, SW_SHOWNORMAL);
    start_refresh();
    return true;
}

static int message_loop(HANDLE show)
{
    for (;;) {
        HANDLE handles[3] = { show };
        DWORD count = 1;
        if (app.thread) handles[count++] = app.thread;
        if (app.settings) handles[count++] = app.settings;
        DWORD ready = MsgWaitForMultipleObjectsEx(count, handles, INFINITE, QS_ALLINPUT,
                                                   MWMO_INPUTAVAILABLE);
        if (ready == WAIT_OBJECT_0) show_window();
        else if (ready < WAIT_OBJECT_0 + count) {
            if (handles[ready - WAIT_OBJECT_0] == app.thread) worker_finished();
            else settings_finished();
        } else if (ready != WAIT_OBJECT_0 + count) return 1;
        MSG msg;
        while (PeekMessageW(&msg, NULL, 0, 0, PM_REMOVE)) {
            if (msg.message == WM_QUIT) return (int)msg.wParam;
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}

/* The installer keeps the path and replaces the file behind it. */
static bool relaunch(void)
{
    wchar_t path[1024], command[1028];
    DWORD length = GetModuleFileNameW(NULL, path, ARRAYSIZE(path));
    if (!length || length >= ARRAYSIZE(path)) return false;
    swprintf(command, ARRAYSIZE(command), L"\"%ls\"", path);
    STARTUPINFOW startup = { .cb = sizeof(startup) };
    PROCESS_INFORMATION process;
    if (!CreateProcessW(path, command, NULL, NULL, FALSE, 0, NULL, NULL, &startup, &process)) return false;
    AllowSetForegroundWindow(process.dwProcessId);
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return true;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR args, int show_cmd)
{
    (void)previous;
    (void)args;
    (void)show_cmd;
    int argc;
    wchar_t **argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    bool diagnose = false, claude_status = false, agy = false;
    if (!argv) return 1;
    for (int i = 1; i < argc; ++i) {
        if (wcscmp(argv[i], L"--diagnose") == 0) diagnose = true;
        if (wcscmp(argv[i], L"--claude-status") == 0) claude_status = true;
        if (wcscmp(argv[i], L"--agy-status") == 0) agy = true;
    }
    LocalFree(argv);
    if (agy) return agy_status();
    if (claude_status) return run_worker(L"--claude-status", NULL);
    if (diagnose) return run_worker(L"--diagnose", NULL);

    HANDLE show = CreateEventW(NULL, FALSE, FALSE, show_name);
    if (!show) return 1;
    HANDLE mutex = CreateMutexW(NULL, FALSE, instance_name);
    DWORD exists = GetLastError();
    if (!mutex) {
        CloseHandle(show);
        return 1;
    }
    if (exists == ERROR_ALREADY_EXISTS) {
        DWORD pid = 0;
        HWND existing = FindWindowW(window_class, NULL);
        if (existing) GetWindowThreadProcessId(existing, &pid);
        if (pid) AllowSetForegroundWindow(pid);
        SetEvent(show);
        CloseHandle(mutex);
        CloseHandle(show);
        return 0;
    }

    SetProcessDPIAware();
    snapshot.interval = 10;
    bool loaded = false;
    init_paths();
    app.version = own_version();
    read_update();
    if (load_latest()) {
        view.pinned = snapshot.pinned;
        view.compact = snapshot.compact;
        app.position = (POINT){ snapshot.x, snapshot.y };
        loaded = true;
    }
    app.restore_snapshot_view = !read_view() && !loaded;
    int result = 1;
    if (create_dashboard(instance)) result = message_loop(show);
    else MessageBoxW(NULL, L"The dashboard window could not be opened.", L"AiUsage",
                     MB_OK | MB_ICONERROR);
    if (app.thread) CloseHandle(app.thread);
    if (app.settings) CloseHandle(app.settings);
    CloseHandle(mutex);
    CloseHandle(show);
    if (app.relaunch && !relaunch())
        MessageBoxW(NULL, L"The update is installed. Open AiUsage again to use it.", L"AiUsage",
                    MB_OK | MB_ICONINFORMATION);
    return result;
}
