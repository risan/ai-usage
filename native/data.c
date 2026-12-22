#include "app.h"

#include <errno.h>
#include <locale.h>
#include <math.h>
#include <stdlib.h>
#include <string.h>

#define COUNT_OF(array) (sizeof(array) / sizeof((array)[0]))

enum {
    MAX_FILE_BYTES = 8 * 1024 * 1024,
    MAX_LINE_CHARS = 32768,
    MAX_FIELDS = 9
};

static const int64_t filetime_epoch = 11644473600LL;
static const uint64_t ticks_per_second = 10000000;
static const int month_start[] = {0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334, 365};

static bool leap_year(int year)
{
    return year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
}

static int civil_day(int year, int month, int day)
{
    int prior_years = year - 1;
    int prior_days = prior_years * 365 + prior_years / 4 - prior_years / 100 + prior_years / 400;
    return prior_days + month_start[month - 1] + (month > 2 && leap_year(year)) + day - 1 - 719162;
}

int64_t now_utc(void)
{
    FILETIME time;
    ULARGE_INTEGER ticks;
    GetSystemTimeAsFileTime(&time);
    ticks.LowPart = time.dwLowDateTime;
    ticks.HighPart = time.dwHighDateTime;
    return (int64_t)(ticks.QuadPart / ticks_per_second) - filetime_epoch;
}

int local_day(int64_t utc)
{
    /* FILETIME needs nonnegative ticks in its signed 64-bit valid range. */
    if (utc >= -filetime_epoch && utc <= INT64_MAX / (int64_t)ticks_per_second - filetime_epoch) {
        ULARGE_INTEGER ticks;
        ticks.QuadPart = (uint64_t)(utc + filetime_epoch) * ticks_per_second;
        FILETIME time = {ticks.LowPart, ticks.HighPart};
        SYSTEMTIME universal, local;
        if (FileTimeToSystemTime(&time, &universal)
            && SystemTimeToTzSpecificLocalTimeEx(NULL, &universal, &local))
            return civil_day(local.wYear, local.wMonth, local.wDay);
    }

    int64_t day = utc / 86400 - (utc % 86400 < 0);
    if (day < INT_MIN)
        return INT_MIN;
    if (day > INT_MAX)
        return INT_MAX;
    return (int)day;
}

static bool digit(wchar_t c)
{
    return c >= L'0' && c <= L'9';
}

static bool read_date(const wchar_t *date, int *out)
{
    if (wcslen(date) != 10 || date[4] != L'-' || date[7] != L'-')
        return false;

    int year = 0;
    for (int i = 0; i < 4; ++i) {
        if (!digit(date[i]))
            return false;
        year = year * 10 + (date[i] - L'0');
    }
    if (!digit(date[5]) || !digit(date[6]) || !digit(date[8]) || !digit(date[9]))
        return false;

    int month = (date[5] - L'0') * 10 + (date[6] - L'0');
    int day = (date[8] - L'0') * 10 + (date[9] - L'0');
    if (year == 0 || month < 1 || month > 12 || day < 1)
        return false;

    int days_in_month = month_start[month] - month_start[month - 1];
    if (month == 2 && leap_year(year))
        ++days_in_month;
    if (day > days_in_month)
        return false;

    *out = civil_day(year, month, day);
    return true;
}

static bool missing(const wchar_t *field)
{
    return field[0] == L'-' && field[1] == L'\0';
}

static bool read_integer(const wchar_t *field, int64_t minimum, int64_t maximum, int64_t *out)
{
    const wchar_t *number = field;
    if (*number == L'-')
        ++number;
    if (!digit(*number))
        return false;

    while (digit(*number))
        ++number;
    if (*number)
        return false;

    errno = 0;
    int64_t value = wcstoll(field, NULL, 10);
    if (errno == ERANGE || value < minimum || value > maximum)
        return false;
    *out = value;
    return true;
}

static bool read_timestamp(const wchar_t *field, int64_t *out)
{
    if (missing(field)) {
        *out = 0;
        return true;
    }
    /* Match the calendar range of the producer's timestamps. */
    return read_integer(field, -62135596800LL, 253402300799LL, out);
}

static bool read_optional_int(const wchar_t *field, int minimum, int fallback, int *out)
{
    if (missing(field)) {
        *out = fallback;
        return true;
    }

    int64_t value;
    if (!read_integer(field, minimum, INT_MAX, &value))
        return false;
    *out = (int)value;
    return true;
}

static bool read_flag(const wchar_t *field, bool *out)
{
    if ((field[0] != L'0' && field[0] != L'1') || field[1] != L'\0')
        return false;
    *out = field[0] == L'1';
    return true;
}

static bool read_optional_double(const wchar_t *field, _locale_t locale, double *out)
{
    if (missing(field)) {
        *out = -1;
        return true;
    }

    /* Accept decimal notation and exponents from invariant formatting. */
    const wchar_t *end = field;
    while (digit(*end))
        ++end;
    bool has_digits = end != field;
    if (*end == L'.') {
        const wchar_t *fraction = ++end;
        while (digit(*end))
            ++end;
        has_digits |= end != fraction;
    }
    if (!has_digits)
        return false;
    if (*end == L'e' || *end == L'E') {
        ++end;
        if (*end == L'+' || *end == L'-')
            ++end;
        if (!digit(*end))
            return false;
        while (digit(*end))
            ++end;
    }
    if (*end)
        return false;

    wchar_t *parsed_end;
    errno = 0;
    double value = _wcstod_l(field, &parsed_end, locale);
    if (errno == ERANGE || parsed_end != end || !isfinite(value) || value < 0)
        return false;
    *out = value;
    return true;
}

static void copy_display_text(wchar_t *out, size_t capacity, const wchar_t *text)
{
    size_t length = wcslen(text);
    if (length >= capacity) {
        length = capacity - 2;
        if (length && text[length - 1] >= 0xd800 && text[length - 1] <= 0xdbff)
            --length;
        wmemcpy(out, text, length);
        out[length++] = L'\x2026';
        out[length] = L'\0';
        return;
    }
    wmemcpy(out, text, length + 1);
}

static int provider_index(const Snapshot *snapshot, const wchar_t *id)
{
    for (int i = 0; i < snapshot->providerCount; ++i) {
        if (wcscmp(snapshot->providers[i].id, id) == 0)
            return i;
    }
    return -1;
}

static bool read_header(Snapshot *snapshot, wchar_t *const *fields)
{
    return wcscmp(fields[1], L"1") == 0
        && read_timestamp(fields[2], &snapshot->captured)
        && read_optional_int(fields[3], 0, 0, &snapshot->interval)
        && read_flag(fields[4], &snapshot->pinned)
        && read_flag(fields[5], &snapshot->compact)
        && read_optional_int(fields[6], INT_MIN, NO_POSITION, &snapshot->x)
        && read_optional_int(fields[7], INT_MIN, NO_POSITION, &snapshot->y);
}

static bool read_provider(Snapshot *snapshot, wchar_t *const *fields)
{
    if ((size_t)snapshot->providerCount >= COUNT_OF(snapshot->providers))
        return false;
    Provider *provider = &snapshot->providers[snapshot->providerCount];
    size_t id_length = wcslen(fields[1]);
    if (id_length == 0 || id_length >= COUNT_OF(provider->id)
        || provider_index(snapshot, fields[1]) >= 0
        || !read_timestamp(fields[4], &provider->updated)
        || !read_flag(fields[5], &provider->success))
        return false;

    wmemcpy(provider->id, fields[1], id_length + 1);
    copy_display_text(provider->status, COUNT_OF(provider->status), fields[2]);
    copy_display_text(provider->detail, COUNT_OF(provider->detail), fields[3]);
    copy_display_text(provider->note, COUNT_OF(provider->note), fields[6]);
    ++snapshot->providerCount;
    return true;
}

static bool read_meter(Provider *provider, wchar_t *const *fields, _locale_t locale)
{
    if ((size_t)provider->meterCount >= COUNT_OF(provider->meters))
        return false;
    Meter *meter = &provider->meters[provider->meterCount];
    if (!read_optional_double(fields[4], locale, &meter->remaining)
        || meter->remaining > 100
        || !read_timestamp(fields[5], &meter->reset))
        return false;

    copy_display_text(meter->label, COUNT_OF(meter->label), fields[2]);
    copy_display_text(meter->value, COUNT_OF(meter->value), fields[3]);
    ++provider->meterCount;
    return true;
}

static bool read_usage(Snapshot *snapshot, int provider, wchar_t *const *fields, _locale_t locale)
{
    if ((size_t)snapshot->rowCount >= COUNT_OF(snapshot->rows))
        return false;
    Usage *row = &snapshot->rows[snapshot->rowCount];
    size_t model_length = wcslen(fields[3]);
    if (model_length >= COUNT_OF(row->model)
        || !read_date(fields[2], &row->day)
        || !read_integer(fields[4], 0, INT64_MAX, &row->input)
        || !read_integer(fields[5], 0, INT64_MAX, &row->output)
        || !read_integer(fields[6], 0, INT64_MAX, &row->read)
        || !read_integer(fields[7], 0, INT64_MAX, &row->write)
        || !read_optional_double(fields[8], locale, &row->cost))
        return false;

    row->provider = provider;
    wmemcpy(row->model, fields[3], model_length + 1);
    ++snapshot->rowCount;
    return true;
}

static bool decode_fields(const char *bytes, int length, wchar_t *line, int capacity,
                          wchar_t **fields, int expected)
{
    int decoded = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, bytes, length,
                                      line, capacity - 1);
    if (decoded <= 0)
        return false;
    line[decoded] = L'\0';

    int count = 1;
    fields[0] = line;
    for (int i = 0; i < decoded; ++i) {
        if (line[i] == L'\r')
            return false;
        if (line[i] == L'\t') {
            if (count == expected)
                return false;
            line[i] = L'\0';
            fields[count++] = line + i + 1;
        }
    }
    return count == expected && line[1] == L'\0';
}

static bool parse_snapshot(const char *bytes, DWORD size, Snapshot *snapshot,
                           wchar_t *line, int capacity, _locale_t locale)
{
    const char *limit = bytes + size;
    const char *records = NULL;
    wchar_t *fields[MAX_FIELDS];

    /* Resolve provider references against P record order, even across interleaved records. */
    for (int pass = 0; pass < 2; ++pass) {
        const char *cursor = pass == 0 ? bytes : records;
        while (cursor < limit) {
            const char *newline = memchr(cursor, '\n', (size_t)(limit - cursor));
            const char *end = newline ? newline : limit;
            if (newline && end > cursor && end[-1] == '\r')
                --end;
            const char *start = cursor;
            cursor = newline ? newline + 1 : limit;

            if (end - start < 2 || start[1] != '\t')
                return false;
            int length = (int)(end - start);
            char kind = start[0];
            if (start == bytes) {
                if (kind != 'V' || !decode_fields(start, length, line, capacity, fields, 8)
                    || !read_header(snapshot, fields))
                    return false;
                records = cursor;
                continue;
            }

            switch (kind) {
            case 'P':
                if (pass == 0 && (!decode_fields(start, length, line, capacity, fields, 7)
                    || !read_provider(snapshot, fields)))
                    return false;
                break;
            case 'M':
            case 'H':
                if (pass == 1) {
                    int expected = kind == 'M' ? 6 : 9;
                    if (!decode_fields(start, length, line, capacity, fields, expected))
                        return false;
                    int provider = provider_index(snapshot, fields[1]);
                    if (provider < 0)
                        return false;
                    if (kind == 'M') {
                        if (!read_meter(&snapshot->providers[provider], fields, locale))
                            return false;
                    } else if (!read_usage(snapshot, provider, fields, locale)) {
                        return false;
                    }
                }
                break;
            default:
                return false;
            }
        }
    }
    return true;
}

static char *read_file(const wchar_t *path, DWORD *size)
{
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
                              NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
                              NULL);
    if (file == INVALID_HANDLE_VALUE)
        return NULL;

    LARGE_INTEGER length;
    char *bytes = NULL;
    if (GetFileSizeEx(file, &length) && length.QuadPart > 0 && length.QuadPart <= MAX_FILE_BYTES) {
        bytes = malloc((size_t)length.QuadPart);
        if (bytes && (!ReadFile(file, bytes, (DWORD)length.QuadPart, size, NULL)
            || *size != (DWORD)length.QuadPart || memchr(bytes, '\0', *size))) {
            free(bytes);
            bytes = NULL;
        }
    }
    CloseHandle(file);
    return bytes;
}

bool load_snapshot(const wchar_t *path, Snapshot *out)
{
    if (!path || !out)
        return false;

    DWORD size;
    char *bytes = read_file(path, &size);
    if (!bytes)
        return false;

    int capacity = size < MAX_LINE_CHARS ? (int)size + 1 : MAX_LINE_CHARS;
    wchar_t *line = malloc((size_t)capacity * sizeof(*line));
    Snapshot *snapshot = calloc(1, sizeof(*snapshot));
    _locale_t locale = _create_locale(LC_NUMERIC, "C");
    bool loaded = line && snapshot && locale && parse_snapshot(bytes, size, snapshot, line, capacity, locale);
    if (loaded)
        memcpy(out, snapshot, sizeof(*out));

    if (locale)
        _free_locale(locale);
    free(snapshot);
    free(line);
    free(bytes);
    return loaded;
}

bool newer_version(const char *text, unsigned long long current)
{
    unsigned long long version = 0;
    for (int part = 0; part < 3; ++part) {
        int value = 0, digits = 0;
        for (; *text >= '0' && *text <= '9' && digits < 4; ++digits)
            value = value * 10 + *text++ - '0';
        if (!digits || *text != (part < 2 ? '.' : '\0'))
            return false;
        ++text;
        version = version << 16 | (unsigned)value;
    }
    return version << 16 > current;
}
