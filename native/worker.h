#ifndef AI_USAGE_NATIVE_WORKER_H
#define AI_USAGE_NATIVE_WORKER_H

#include <windows.h>

enum {
    WORKER_INVALID_ARGS = -1,
    WORKER_STAGE_FAILED = -2,
    WORKER_LAUNCH_FAILED = -3,
    WORKER_TIMED_OUT = -4,
    WORKER_WAIT_FAILED = -5
};

/* Blocks until the worker exits or its deadline passes. On normal exit the
   worker's exit code is returned. owner is used only for --settings. */
int run_worker(const wchar_t *args, HWND owner);

#endif
