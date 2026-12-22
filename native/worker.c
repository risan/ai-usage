#ifndef UNICODE
#define UNICODE
#endif

#include "worker.h"

#include <errno.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#define WORKER_RESOURCE_ID 101
#define WORKER_PREFIX L"worker-"
#define WORKER_SUFFIX L".exe"
#define COUNT_OF(array) (sizeof(array) / sizeof((array)[0]))

typedef struct Stage {
    wchar_t directory[MAX_PATH];
    wchar_t executable[MAX_PATH];
    HANDLE directories[MAX_PATH / 2];
    size_t directory_count;
    HANDLE lock;
    HANDLE image;
} Stage;

typedef struct ChildStartup {
    STARTUPINFOEXW info;
    HANDLE streams[3];
    BOOL attributes_initialized;
} ChildStartup;

typedef struct WorkerDesktop {
    wchar_t name[40];
    HDESK handle;
} WorkerDesktop;

static const wchar_t host_variable[] = L"AIUSAGE_HOST_PATH";

static BOOL view_arguments(const wchar_t *args)
{
    for (int i = 0; i < 2; ++i) {
        if (*args++ != L' ' || (*args != L'0' && *args != L'1'))
            return FALSE;
        ++args;
    }
    for (int i = 0; i < 2; ++i) {
        if (*args++ != L' ')
            return FALSE;
        const wchar_t *digit = args;
        if (*digit == L'-' || *digit == L'+')
            ++digit;
        if (*digit < L'0' || *digit > L'9')
            return FALSE;
        wchar_t *end;
        errno = 0;
        wcstol(args, &end, 10);
        if (errno == ERANGE)
            return FALSE;
        args = end;
    }
    return *args == L'\0';
}

static BOOL background_job(const wchar_t *args)
{
    return wcscmp(args, L"--diagnose") == 0 || wcscmp(args, L"--collect") == 0 ||
           wcscmp(args, L"--check-update") == 0 || wcscmp(args, L"--install-update") == 0;
}

static DWORD worker_timeout(const wchar_t *args)
{
    if (wcscmp(args, L"--settings") == 0)
        return INFINITE;
    if (wcscmp(args, L"--claude-status") == 0 ||
        (wcsncmp(args, L"--view ", 7) == 0 && view_arguments(args + 6)))
        return 15000;
    if (background_job(args))
        return 240000; /* WSL history can take up to three minutes. */
    return 0;
}

static BOOL pin_directory(Stage *stage, const wchar_t *path, BOOL create)
{
    if (create && !CreateDirectoryW(path, NULL) && GetLastError() != ERROR_ALREADY_EXISTS)
        return FALSE;

    HANDLE directory = CreateFileW(path, FILE_READ_ATTRIBUTES,
                                   FILE_SHARE_READ | (create ? 0 : FILE_SHARE_WRITE),
                                   NULL, OPEN_EXISTING,
                                   FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                                   NULL);
    if (directory == INVALID_HANDLE_VALUE)
        return FALSE;

    BY_HANDLE_FILE_INFORMATION info;
    if (!GetFileInformationByHandle(directory, &info) ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) !=
            FILE_ATTRIBUTE_DIRECTORY) {
        CloseHandle(directory);
        return FALSE;
    }
    stage->directories[stage->directory_count++] = directory;
    return TRUE;
}

static BOOL stage_directory(Stage *stage)
{
    wchar_t *path = stage->directory;
    const wchar_t suffix[] = L"\\AiUsage\\Worker";
    DWORD length = GetEnvironmentVariableW(L"LOCALAPPDATA", path, MAX_PATH);
    if (length < 4 || length >= MAX_PATH || path[1] != L':' || path[2] != L'\\' ||
        wcspbrk(path + 3, L"/:\"*?<>|") != NULL)
        return FALSE;
    if (path[length - 1] == L'\\')
        path[--length] = L'\0';
    if (length + COUNT_OF(suffix) > MAX_PATH)
        return FALSE;

    const wchar_t drive[] = {path[0], L':', L'\\', L'\0'};
    if (GetDriveTypeW(drive) != DRIVE_FIXED)
        return FALSE;

    /* Inspect each component before using it as a parent. Keep the handles
       open without delete sharing until Windows has opened the image. */
    wchar_t *component = path + 3;
    for (wchar_t *end = component; ; ++end) {
        if (*end != L'\\' && *end != L'\0')
            continue;
        if (end == component || end[-1] == L'.' || end[-1] == L' ')
            return FALSE;
        wchar_t separator = *end;
        *end = L'\0';
        if (!pin_directory(stage, path, FALSE))
            return FALSE;
        *end = separator;
        if (!separator)
            break;
        component = end + 1;
    }

    wcscpy(path + length, L"\\AiUsage");
    if (!pin_directory(stage, path, TRUE))
        return FALSE;
    wcscpy(path + length, suffix);
    return pin_directory(stage, path, TRUE);
}

static BOOL ordinary_file(HANDLE file)
{
    BY_HANDLE_FILE_INFORMATION info;
    return GetFileType(file) == FILE_TYPE_DISK && GetFileInformationByHandle(file, &info) &&
           !(info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) &&
           info.nNumberOfLinks == 1;
}

static BOOL lock_stage(Stage *stage)
{
    wchar_t path[MAX_PATH];
    if (swprintf(path, COUNT_OF(path), L"%ls\\stage.lock", stage->directory) < 0)
        return FALSE;

    ULONGLONG start = GetTickCount64();
    for (;;) {
        stage->lock = CreateFileW(path, GENERIC_READ, 0, NULL, OPEN_ALWAYS,
                                  FILE_FLAG_OPEN_REPARSE_POINT, NULL);
        if (stage->lock != INVALID_HANDLE_VALUE)
            return ordinary_file(stage->lock);
        if (GetLastError() != ERROR_SHARING_VIOLATION || GetTickCount64() - start >= 5000)
            return FALSE;
        Sleep(20);
    }
}

static BOOL bytes_match(HANDLE file, const BYTE *bytes, DWORD size)
{
    LARGE_INTEGER length;
    if (!GetFileSizeEx(file, &length) || length.QuadPart != size)
        return FALSE;

    BYTE buffer[8192];
    while (size != 0) {
        DWORD count = size < sizeof(buffer) ? size : sizeof(buffer);
        DWORD read;
        if (!ReadFile(file, buffer, count, &read, NULL) || read != count ||
            memcmp(buffer, bytes, count) != 0)
            return FALSE;
        bytes += count;
        size -= count;
    }
    return TRUE;
}

static BOOL publish_image(const wchar_t *pending, const wchar_t *destination,
                          const BYTE *bytes, DWORD size)
{
    HANDLE file = CreateFileW(pending, GENERIC_WRITE | DELETE, 0, NULL, CREATE_NEW,
                              FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    if (file == INVALID_HANDLE_VALUE)
        return FALSE;

    /* Rename the handle we wrote, within the same directory and volume. */
    union {
        FILE_RENAME_INFO info;
        BYTE buffer[offsetof(FILE_RENAME_INFO, FileName) + MAX_PATH * sizeof(wchar_t)];
    } rename = {0};
    size_t name_size = wcslen(destination) * sizeof(wchar_t);
    rename.info.ReplaceIfExists = TRUE;
    rename.info.FileNameLength = (DWORD)name_size;
    memcpy(rename.buffer + offsetof(FILE_RENAME_INFO, FileName), destination,
           name_size + sizeof(wchar_t));

    DWORD written;
    BOOL published = WriteFile(file, bytes, size, &written, NULL) && written == size &&
                     FlushFileBuffers(file) &&
                     SetFileInformationByHandle(file, FileRenameInfo, &rename.info,
                         (DWORD)(offsetof(FILE_RENAME_INFO, FileName) + name_size + sizeof(wchar_t)));
    if (!published) {
        FILE_DISPOSITION_INFO remove = {TRUE};
        SetFileInformationByHandle(file, FileDispositionInfo, &remove, sizeof(remove));
    }
    CloseHandle(file);
    return published;
}

static BOOL worker_filename(const wchar_t *name)
{
    size_t prefix = COUNT_OF(WORKER_PREFIX) - 1;
    return wcslen(name) == prefix + 16 + COUNT_OF(WORKER_SUFFIX) - 1 &&
           wcsncmp(name, WORKER_PREFIX, prefix) == 0 &&
           wcsspn(name + prefix, L"0123456789abcdef") == 16 &&
           wcscmp(name + prefix + 16, WORKER_SUFFIX) == 0;
}

static void prune_workers(const Stage *stage, const wchar_t *keep)
{
    wchar_t path[MAX_PATH];
    if (swprintf(path, COUNT_OF(path), L"%ls\\worker-*.exe", stage->directory) < 0)
        return;

    WIN32_FIND_DATAW entry;
    HANDLE search = FindFirstFileW(path, &entry);
    if (search == INVALID_HANDLE_VALUE)
        return;

    do {
        if (!(entry.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) &&
            worker_filename(entry.cFileName) && wcscmp(entry.cFileName, keep) != 0 &&
            swprintf(path, COUNT_OF(path), L"%ls\\%ls", stage->directory, entry.cFileName) >= 0)
            DeleteFileW(path); /* A running older image will be retried on the next call. */
    } while (FindNextFileW(search, &entry));
    FindClose(search);
}

static BOOL stage_worker(Stage *stage)
{
    HRSRC resource = FindResourceW(NULL, MAKEINTRESOURCEW(WORKER_RESOURCE_ID), RT_RCDATA);
    if (!resource)
        return FALSE;
    DWORD size = SizeofResource(NULL, resource);
    HGLOBAL data = LoadResource(NULL, resource);
    const BYTE *bytes = data ? LockResource(data) : NULL;
    if (!bytes || !size || !stage_directory(stage) || !lock_stage(stage))
        return FALSE;

    /* The fingerprint selects a cache name. The byte comparison decides trust. */
    uint64_t fingerprint = UINT64_C(14695981039346656037);
    for (DWORD i = 0; i < size; ++i)
        fingerprint = (fingerprint ^ bytes[i]) * UINT64_C(1099511628211);

    wchar_t name[32], pending[MAX_PATH];
    if (swprintf(name, COUNT_OF(name), WORKER_PREFIX L"%016llx" WORKER_SUFFIX,
                 (unsigned long long)fingerprint) < 0 ||
        swprintf(stage->executable, COUNT_OF(stage->executable), L"%ls\\%ls", stage->directory, name) < 0 ||
        swprintf(pending, COUNT_OF(pending), L"%ls\\stage.pending", stage->directory) < 0)
        return FALSE;

    /* Recover the one scratch name after a crash. DeleteFile removes a link
       itself if present. The scratch name is never used to start a process. */
    DeleteFileW(pending);
    for (int attempt = 0; attempt < 2; ++attempt) {
        stage->image = CreateFileW(stage->executable, GENERIC_READ, FILE_SHARE_READ, NULL,
                                   OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, NULL);
        if (stage->image != INVALID_HANDLE_VALUE) {
            if (!ordinary_file(stage->image))
                return FALSE;
            if (bytes_match(stage->image, bytes, size)) {
                prune_workers(stage, name);
                return TRUE;
            }
            CloseHandle(stage->image);
            stage->image = INVALID_HANDLE_VALUE;
        } else if (GetLastError() != ERROR_FILE_NOT_FOUND) {
            return FALSE;
        }
        if (attempt || !publish_image(pending, stage->executable, bytes, size))
            return FALSE;
    }
    return FALSE;
}

static void close_stage(Stage *stage)
{
    if (stage->image != INVALID_HANDLE_VALUE)
        CloseHandle(stage->image);
    if (stage->lock != INVALID_HANDLE_VALUE)
        CloseHandle(stage->lock);
    while (stage->directory_count != 0)
        CloseHandle(stage->directories[--stage->directory_count]);
}

static wchar_t *worker_environment(void)
{
    wchar_t host[32768];
    DWORD length = GetModuleFileNameW(NULL, host, COUNT_OF(host));
    if (length == 0 || length >= COUNT_OF(host))
        return NULL;

    wchar_t *environment = GetEnvironmentStringsW();
    if (!environment)
        return NULL;
    const wchar_t *end = environment;
    while (*end)
        end += wcslen(end) + 1;

    size_t capacity = (size_t)(end - environment) + 1 + COUNT_OF(host_variable) + length + 1;
    wchar_t *block = HeapAlloc(GetProcessHeap(), 0, capacity * sizeof(*block));
    if (block) {
        wchar_t *out = block;
        BOOL added = FALSE;
        for (const wchar_t *entry = environment; ; entry += wcslen(entry) + 1) {
            const wchar_t *separator = *entry ? wcschr(entry + 1, L'=') : NULL;
            int position = separator ?
                CompareStringOrdinal(entry, (int)(separator - entry), host_variable,
                                     COUNT_OF(host_variable) - 1, TRUE) : CSTR_GREATER_THAN;
            if (!added && position != CSTR_LESS_THAN) {
                wcscpy(out, host_variable);
                out += COUNT_OF(host_variable) - 1;
                *out++ = L'=';
                wcscpy(out, host);
                out += length + 1;
                added = TRUE;
            }
            if (!*entry)
                break;
            if (position != CSTR_EQUAL) {
                size_t count = wcslen(entry) + 1;
                memcpy(out, entry, count * sizeof(*out));
                out += count;
            }
        }
        *out = L'\0';
    }
    FreeEnvironmentStringsW(environment);
    return block;
}

static BOOL redirect_streams(ChildStartup *startup)
{
    const DWORD identifiers[] = {STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE};
    SECURITY_ATTRIBUTES inherited = {sizeof(inherited), NULL, TRUE};
    HANDLE self = GetCurrentProcess();
    for (size_t i = 0; i < COUNT_OF(identifiers); ++i) {
        HANDLE handle = GetStdHandle(identifiers[i]);
        if (!handle || handle == INVALID_HANDLE_VALUE) {
            handle = CreateFileW(L"NUL", i == 0 ? GENERIC_READ : GENERIC_WRITE,
                                 FILE_SHARE_READ | FILE_SHARE_WRITE, &inherited,
                                 OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
            if (handle == INVALID_HANDLE_VALUE)
                return FALSE;
            startup->streams[i] = handle;
        } else if (!DuplicateHandle(self, handle, self, &startup->streams[i], 0, TRUE,
                                    DUPLICATE_SAME_ACCESS)) {
            return FALSE;
        }
    }

    SIZE_T size = 0;
    InitializeProcThreadAttributeList(NULL, 1, 0, &size);
    if (!size)
        return FALSE;
    startup->info.lpAttributeList = HeapAlloc(GetProcessHeap(), 0, size);
    if (!startup->info.lpAttributeList ||
        !InitializeProcThreadAttributeList(startup->info.lpAttributeList, 1, 0, &size))
        return FALSE;
    startup->attributes_initialized = TRUE;
    if (!UpdateProcThreadAttribute(startup->info.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                                   startup->streams, sizeof(startup->streams), NULL, NULL))
        return FALSE;

    startup->info.StartupInfo.cb = sizeof(startup->info);
    startup->info.StartupInfo.dwFlags |= STARTF_USESTDHANDLES;
    startup->info.StartupInfo.hStdInput = startup->streams[0];
    startup->info.StartupInfo.hStdOutput = startup->streams[1];
    startup->info.StartupInfo.hStdError = startup->streams[2];
    return TRUE;
}

static void close_startup(ChildStartup *startup)
{
    if (startup->attributes_initialized)
        DeleteProcThreadAttributeList(startup->info.lpAttributeList);
    if (startup->info.lpAttributeList)
        HeapFree(GetProcessHeap(), 0, startup->info.lpAttributeList);
    for (size_t i = 0; i < COUNT_OF(startup->streams); ++i) {
        if (startup->streams[i])
            CloseHandle(startup->streams[i]);
    }
}

static HANDLE worker_job(void)
{
    HANDLE job = CreateJobObjectW(NULL, NULL);
    if (!job)
        return NULL;
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = {0};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits))) {
        CloseHandle(job);
        return NULL;
    }
    return job;
}

static DWORD WINAPI create_worker_desktop(void *context)
{
    WorkerDesktop *desktop = context;
    static LONG sequence;
    if (swprintf(desktop->name, COUNT_OF(desktop->name), L"AU-%lx-%llx-%lx",
                 (unsigned long)GetCurrentProcessId(), (unsigned long long)GetTickCount64(),
                 (unsigned long)InterlockedIncrement(&sequence)) >= 0)
        desktop->handle = CreateDesktopW(desktop->name, NULL, NULL, 0, DESKTOP_CREATEWINDOW, NULL);
    return 0;
}

static void prepare_worker_desktop(WorkerDesktop *desktop)
{
    /* CreateDesktop can associate the calling thread with the new desktop.
       Let that thread exit before launching the worker by desktop name. */
    HANDLE thread = CreateThread(NULL, 0, create_worker_desktop, desktop, 0, NULL);
    if (thread) {
        WaitForSingleObject(thread, INFINITE);
        CloseHandle(thread);
    }
}

int run_worker(const wchar_t *args, HWND owner)
{
    enum { ARGS_CAPACITY = 80 };
    if (!args || wcslen(args) >= ARGS_CAPACITY)
        return WORKER_INVALID_ARGS;
    DWORD timeout = worker_timeout(args);
    if (!timeout)
        return WORKER_INVALID_ARGS;

    Stage stage = {.lock = INVALID_HANDLE_VALUE, .image = INVALID_HANDLE_VALUE};
    if (!stage_worker(&stage)) {
        close_stage(&stage);
        return WORKER_STAGE_FAILED;
    }

    const BOOL settings = timeout == INFINITE;
    const BOOL redirect = wcscmp(args, L"--claude-status") == 0;
    wchar_t command[MAX_PATH + ARGS_CAPACITY + 3];
    int count = settings && owner ?
        swprintf(command, COUNT_OF(command), L"\"%ls\" %ls %llu", stage.executable, args,
                 (unsigned long long)(UINT_PTR)owner) :
        swprintf(command, COUNT_OF(command), L"\"%ls\" %ls", stage.executable, args);

    wchar_t *environment = worker_environment();
    ChildStartup startup = {0};
    startup.info.StartupInfo.cb = sizeof(STARTUPINFOW);
    startup.info.StartupInfo.dwFlags = STARTF_USESHOWWINDOW;
    startup.info.StartupInfo.wShowWindow = settings ? SW_SHOWNORMAL : SW_HIDE;
    if (!settings)
        startup.info.StartupInfo.dwFlags |= STARTF_FORCEOFFFEEDBACK;
    HANDLE job = settings ? NULL : worker_job();
    DWORD flags = CREATE_UNICODE_ENVIRONMENT;
    if (!settings)
        flags |= CREATE_NO_WINDOW | CREATE_SUSPENDED;
    if (redirect)
        flags |= EXTENDED_STARTUPINFO_PRESENT;

    WorkerDesktop desktop = {0};
    PROCESS_INFORMATION process;
    BOOL started = FALSE;
    if (count >= 0 && environment && (settings || job) && (!redirect || redirect_streams(&startup))) {
        const BOOL isolate = background_job(args);
        if (isolate)
            prepare_worker_desktop(&desktop);
        /* SW_HIDE only covers the worker. Never let provider descendants
           fall back to the interactive desktop if isolation fails. */
        if (!isolate || desktop.handle) {
            startup.info.StartupInfo.lpDesktop = isolate ? desktop.name : NULL;
            started = CreateProcessW(stage.executable, command, NULL, NULL, redirect,
                                     flags, environment, NULL, &startup.info.StartupInfo, &process);
        }
    }
    close_startup(&startup);
    if (environment)
        HeapFree(GetProcessHeap(), 0, environment);
    close_stage(&stage);

    int result = WORKER_LAUNCH_FAILED;
    if (started) {
        if (job && (!AssignProcessToJobObject(job, process.hProcess) ||
                    ResumeThread(process.hThread) == (DWORD)-1)) {
            TerminateProcess(process.hProcess, (UINT)WORKER_LAUNCH_FAILED);
        } else {
            DWORD wait = WaitForSingleObject(process.hProcess, timeout);
            DWORD exit_code;
            if (wait == WAIT_OBJECT_0 && GetExitCodeProcess(process.hProcess, &exit_code))
                result = (int)exit_code;
            else
                result = wait == WAIT_TIMEOUT ? WORKER_TIMED_OUT : WORKER_WAIT_FAILED;
        }
        CloseHandle(process.hThread);
    }
    if (job)
        CloseHandle(job); /* Also terminates descendants and timed-out processes. */
    if (started) {
        if (result == WORKER_TIMED_OUT || result == WORKER_WAIT_FAILED || result == WORKER_LAUNCH_FAILED)
            WaitForSingleObject(process.hProcess, 5000);
        CloseHandle(process.hProcess);
    }
    if (desktop.handle)
        CloseDesktop(desktop.handle);
    return result;
}
