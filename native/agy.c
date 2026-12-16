#include "agy.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <wincrypt.h>
#include <math.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

enum { INPUT_LIMIT = 64 * 1024, TEXT_LIMIT = 256, RECORD_CAP = TEXT_LIMIT + 96 };

typedef struct {
    char conversation[TEXT_LIMIT + 1];
    char session[TEXT_LIMIT + 1];
    char model[TEXT_LIMIT + 1];
    int64_t input;
    int64_t output;
    double cost;
} Sample;

typedef struct {
    const unsigned char *next;
    const unsigned char *end;
    Sample *sample;
} Json;

typedef enum {
    FIELD_IGNORE, FIELD_ROOT, FIELD_MODEL, FIELD_CONTEXT, FIELD_CONVERSATION_ID,
    FIELD_SESSION_ID, FIELD_MODEL_ID, FIELD_INPUT_TOKENS, FIELD_OUTPUT_TOKENS,
    FIELD_COST, FIELD_TOTAL_USD
} Field;

static bool digit(unsigned char c)
{
    return c >= '0' && c <= '9';
}

static void space(Json *json)
{
    while (json->next < json->end) {
        unsigned char c = *json->next;
        if (c != ' ' && c != '\t' && c != '\r' && c != '\n') break;
        ++json->next;
    }
}

static bool take(Json *json, unsigned char c)
{
    if (json->next == json->end || *json->next != c) return false;
    ++json->next;
    return true;
}

static bool literal(Json *json, const char *word, size_t length)
{
    if ((size_t)(json->end - json->next) < length ||
        memcmp(json->next, word, length) != 0) return false;
    json->next += length;
    return true;
}

static bool hex_quad(Json *json, unsigned *value)
{
    if (json->end - json->next < 4) return false;
    *value = 0;
    for (unsigned i = 0; i < 4; ++i) {
        unsigned char c = *json->next++;
        unsigned digit_value;
        if (digit(c)) digit_value = c - '0';
        else if (c >= 'a' && c <= 'f') digit_value = c - 'a' + 10;
        else if (c >= 'A' && c <= 'F') digit_value = c - 'A' + 10;
        else return false;
        *value = (*value << 4) | digit_value;
    }
    return true;
}

static bool escape(Json *json, unsigned *value)
{
    if (json->next == json->end) return false;
    switch (*json->next++) {
    case '"': *value = '"'; return true;
    case '\\': *value = '\\'; return true;
    case '/': *value = '/'; return true;
    case 'b': *value = '\b'; return true;
    case 'f': *value = '\f'; return true;
    case 'n': *value = '\n'; return true;
    case 'r': *value = '\r'; return true;
    case 't': *value = '\t'; return true;
    case 'u':
        if (!hex_quad(json, value)) return false;
        if (*value >= 0xd800 && *value <= 0xdbff) {
            unsigned low;
            if (!literal(json, "\\u", 2) || !hex_quad(json, &low) ||
                low < 0xdc00 || low > 0xdfff) return false;
            *value = 0x10000 + ((*value - 0xd800) << 10) + (low - 0xdc00);
        }
        return *value < 0xdc00 || *value > 0xdfff;
    default:
        return false;
    }
}

static bool read_utf8(Json *json, unsigned *value)
{
    unsigned lead = *json->next++;
    unsigned count, minimum;
    if (lead < 0x80) {
        *value = lead;
        return lead >= 0x20;
    }
    if (lead >= 0xc2 && lead <= 0xdf) {
        count = 1;
        minimum = 0x80;
        *value = lead & 0x1f;
    } else if (lead >= 0xe0 && lead <= 0xef) {
        count = 2;
        minimum = 0x800;
        *value = lead & 0x0f;
    } else if (lead >= 0xf0 && lead <= 0xf4) {
        count = 3;
        minimum = 0x10000;
        *value = lead & 0x07;
    } else {
        return false;
    }
    if (json->end - json->next < count) return false;
    for (unsigned i = 0; i < count; ++i) {
        unsigned c = *json->next++;
        if ((c & 0xc0) != 0x80) return false;
        *value = (*value << 6) | (c & 0x3f);
    }
    return *value >= minimum && *value <= 0x10ffff &&
           (*value < 0xd800 || *value > 0xdfff);
}

static size_t encode_utf8(unsigned value, unsigned char bytes[4])
{
    if (value < 0x80) {
        bytes[0] = (unsigned char)value;
        return 1;
    }
    if (value < 0x800) {
        bytes[0] = (unsigned char)(0xc0 | (value >> 6));
        bytes[1] = (unsigned char)(0x80 | (value & 0x3f));
        return 2;
    }
    if (value < 0x10000) {
        bytes[0] = (unsigned char)(0xe0 | (value >> 12));
        bytes[1] = (unsigned char)(0x80 | ((value >> 6) & 0x3f));
        bytes[2] = (unsigned char)(0x80 | (value & 0x3f));
        return 3;
    }
    bytes[0] = (unsigned char)(0xf0 | (value >> 18));
    bytes[1] = (unsigned char)(0x80 | ((value >> 12) & 0x3f));
    bytes[2] = (unsigned char)(0x80 | ((value >> 6) & 0x3f));
    bytes[3] = (unsigned char)(0x80 | (value & 0x3f));
    return 4;
}

static bool single_line(unsigned value)
{
    return value >= 0x20 && (value < 0x7f || value > 0x9f) &&
           (value < 0x2028 || value > 0x202e) &&
           (value < 0x2066 || value > 0x2069);
}

/* Validate every string, including skipped values. A capture is usable only
   when the entire decoded string fits and is safe as single-line text. */
static bool json_string(Json *json, char *out, size_t capacity)
{
    size_t length = 0;
    bool capture = out != NULL;
    ++json->next; /* opening quote */
    while (json->next < json->end) {
        if (take(json, '"')) {
            if (out) out[capture ? length : 0] = '\0';
            return true;
        }
        const unsigned char *start = json->next;
        bool escaped = take(json, '\\');
        unsigned value;
        if (escaped ? !escape(json, &value) : !read_utf8(json, &value)) return false;
        if (capture) {
            unsigned char encoded[4];
            if (escaped) start = encoded;
            size_t size = escaped ? encode_utf8(value, encoded) : (size_t)(json->next - start);
            capture = single_line(value) && size < capacity - length;
            if (capture) {
                memcpy(out + length, start, size);
                length += size;
            }
        }
    }
    return false;
}

static bool json_number(Json *json, int64_t *tokens, double *cost)
{
    const unsigned char *number_start = json->next;
    bool integer = !take(json, '-');
    const unsigned char *start = json->next;
    if (!take(json, '0')) {
        while (json->next < json->end && digit(*json->next)) ++json->next;
        if (json->next == start) return false;
    }
    const unsigned char *end = json->next;
    if (take(json, '.')) {
        integer = false;
        const unsigned char *fraction = json->next;
        while (json->next < json->end && digit(*json->next)) ++json->next;
        if (json->next == fraction) return false;
    }
    if (take(json, 'e') || take(json, 'E')) {
        integer = false;
        if (!take(json, '+')) take(json, '-');
        const unsigned char *exponent = json->next;
        while (json->next < json->end && digit(*json->next)) ++json->next;
        if (json->next == exponent) return false;
    }
    if (tokens && integer) {
        int64_t number = 0;
        for (const unsigned char *p = start; p < end; ++p) {
            int d = *p - '0';
            if (number > (INT64_MAX - d) / 10) return true;
            number = number * 10 + d;
        }
        *tokens = number;
    }
    if (cost) {
        char *number_end;
        double value = strtod((const char *)number_start, &number_end);
        if (value == 0 && *number_start == '-') {
            /* Accept negative zero, and reject negative values that underflow. */
            const char *mantissa = (const char *)number_start + 1;
            while (*mantissa == '0' || *mantissa == '.') ++mantissa;
            if (mantissa != number_end && *mantissa != 'e' && *mantissa != 'E') return true;
        }
        if ((const unsigned char *)number_end == json->next && isfinite(value) &&
            value >= 0) *cost = value == 0 ? 0.0 : value;
    }
    return true;
}

static Field member(Field object, const char *key)
{
    switch (object) {
    case FIELD_ROOT:
        if (strcmp(key, "conversation_id") == 0) return FIELD_CONVERSATION_ID;
        if (strcmp(key, "session_id") == 0) return FIELD_SESSION_ID;
        if (strcmp(key, "model") == 0) return FIELD_MODEL;
        if (strcmp(key, "context_window") == 0) return FIELD_CONTEXT;
        if (strcmp(key, "cost") == 0) return FIELD_COST;
        break;
    case FIELD_MODEL:
        if (strcmp(key, "id") == 0) return FIELD_MODEL_ID;
        break;
    case FIELD_CONTEXT:
        if (strcmp(key, "total_input_tokens") == 0) return FIELD_INPUT_TOKENS;
        if (strcmp(key, "total_output_tokens") == 0) return FIELD_OUTPUT_TOKENS;
        break;
    case FIELD_COST:
        if (strcmp(key, "total_usd") == 0) return FIELD_TOTAL_USD;
        break;
    default:
        break;
    }
    return FIELD_IGNORE;
}

static bool json_value(Json *json, Field field, unsigned depth);

static bool json_object(Json *json, Field field, unsigned depth)
{
    unsigned seen = 0;
    ++json->next; /* opening brace */
    space(json);
    if (take(json, '}')) return true;
    do {
        char key[32];
        space(json);
        if (json->next == json->end || *json->next != '"' ||
            !json_string(json, key, sizeof(key))) return false;
        Field child = member(field, key);
        if (child != FIELD_IGNORE) {
            unsigned bit = 1u << child;
            if (seen & bit) return false;
            seen |= bit;
        }
        space(json);
        if (!take(json, ':') || !json_value(json, child, depth + 1)) return false;
        space(json);
    } while (take(json, ','));
    return take(json, '}');
}

static bool json_value(Json *json, Field field, unsigned depth)
{
    space(json);
    if (depth > 32 || json->next == json->end) return false;
    switch (*json->next) {
    case '{':
        return json_object(json, field, depth);
    case '[':
        ++json->next;
        space(json);
        if (take(json, ']')) return true;
        do {
            if (!json_value(json, FIELD_IGNORE, depth + 1)) return false;
            space(json);
        } while (take(json, ','));
        return take(json, ']');
    case '"': {
        char *out = NULL;
        if (field == FIELD_CONVERSATION_ID) out = json->sample->conversation;
        if (field == FIELD_SESSION_ID) out = json->sample->session;
        if (field == FIELD_MODEL_ID) out = json->sample->model;
        return json_string(json, out, TEXT_LIMIT + 1);
    }
    case 't': return literal(json, "true", 4);
    case 'f': return literal(json, "false", 5);
    case 'n': return literal(json, "null", 4);
    default: {
        int64_t *tokens = NULL;
        double *cost = NULL;
        if (field == FIELD_INPUT_TOKENS) tokens = &json->sample->input;
        if (field == FIELD_OUTPUT_TOKENS) tokens = &json->sample->output;
        if (field == FIELD_TOTAL_USD) cost = &json->sample->cost;
        return json_number(json, tokens, cost);
    }
    }
}

static bool read_sample(Sample *sample)
{
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    DWORD type = GetFileType(input);
    if (type != FILE_TYPE_PIPE && type != FILE_TYPE_DISK) return false;

    unsigned char data[INPUT_LIMIT + 1];
    DWORD used = 0;
    while (used < sizeof(data)) {
        DWORD count;
        if (!ReadFile(input, data + used, (DWORD)sizeof(data) - used, &count, NULL)) {
            if (GetLastError() != ERROR_BROKEN_PIPE) return false;
            break;
        }
        if (!count) break;
        used += count;
    }
    if (used > INPUT_LIMIT) return false;
    data[used] = '\0';

    Json json = {data, data + used, sample};
    space(&json);
    if (json.next == json.end || *json.next != '{' ||
        !json_object(&json, FIELD_ROOT, 0)) return false;
    space(&json);
    return json.next == json.end && sample->input >= 0 && sample->output >= 0;
}

static bool hash_id(const char *id, BYTE digest[32])
{
    HCRYPTPROV provider;
    HCRYPTHASH hash;
    DWORD length = 32;
    bool ok = false;
    if (!CryptAcquireContextW(&provider, NULL, MS_ENH_RSA_AES_PROV_W,
                              PROV_RSA_AES, CRYPT_VERIFYCONTEXT)) return false;
    if (CryptCreateHash(provider, CALG_SHA_256, 0, 0, &hash)) {
        ok = CryptHashData(hash, (const BYTE *)id, (DWORD)strlen(id), 0) &&
             CryptGetHashParam(hash, HP_HASHVAL, digest, &length, 0) && length == 32;
        CryptDestroyHash(hash);
    }
    CryptReleaseContext(provider, 0);
    return ok;
}

static HANDLE open_session(const char *id)
{
    BYTE digest[32];
    if (!hash_id(id, digest)) return INVALID_HANDLE_VALUE;

    wchar_t path[MAX_PATH];
    const wchar_t hex[] = L"0123456789abcdef";
    const wchar_t app_dir[] = L"\\AiUsage";
    const wchar_t agy_dir[] = L"\\agy";
    DWORD length = GetEnvironmentVariableW(L"LOCALAPPDATA", path, MAX_PATH);
    if (!length || length >= MAX_PATH) return INVALID_HANDLE_VALUE;
    if (path[length - 1] == L'\\' || path[length - 1] == L'/') --length;
    size_t suffix_length = wcslen(app_dir) + wcslen(agy_dir) + 1 + 2 * sizeof(digest) + 4;
    if (length + suffix_length >= MAX_PATH) return INVALID_HANDLE_VALUE;
    wcscpy(path + length, app_dir);
    if (!CreateDirectoryW(path, NULL) && GetLastError() != ERROR_ALREADY_EXISTS)
        return INVALID_HANDLE_VALUE;
    length += (DWORD)wcslen(app_dir);
    wcscpy(path + length, agy_dir);
    if (!CreateDirectoryW(path, NULL) && GetLastError() != ERROR_ALREADY_EXISTS)
        return INVALID_HANDLE_VALUE;
    length += (DWORD)wcslen(agy_dir);
    path[length++] = L'\\';
    for (size_t i = 0; i < sizeof(digest); ++i) {
        path[length++] = hex[digest[i] >> 4];
        path[length++] = hex[digest[i] & 0xf];
    }
    wcscpy(path + length, L".tsv");
    return CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                       NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
}

static bool seek(HANDLE file, LONGLONG offset)
{
    LARGE_INTEGER position;
    position.QuadPart = offset;
    return SetFilePointerEx(file, position, NULL, FILE_BEGIN) != 0;
}

static void append_if_changed(HANDLE file, const Sample *sample)
{
    char tail[2 * RECORD_CAP];
    LARGE_INTEGER size;
    DWORD count;
    if (!GetFileSizeEx(file, &size)) return;
    DWORD length = size.QuadPart < (LONGLONG)sizeof(tail) ? (DWORD)size.QuadPart : (DWORD)sizeof(tail);
    LONGLONG offset = size.QuadPart - length;
    if (!seek(file, offset) ||
        (length && (!ReadFile(file, tail, length, &count, NULL) || count != length))) return;

    DWORD end = length;
    while (end && tail[end - 1] != '\n') --end;
    /* Drop an incomplete append left by a terminated writer. */
    if (length - end >= RECORD_CAP || (!end && offset)) return;
    LONGLONG append_at = offset + end;
    if (end != length && (!seek(file, append_at) || !SetEndOfFile(file))) return;

    const char *model = sample->model[0] ? sample->model : "unknown";
    char fields[RECORD_CAP];
    int field_length;
    if (sample->cost >= 0) {
        field_length = snprintf(fields, sizeof(fields), "%lld\t%lld\t%s\t%.17g\n",
                                (long long)sample->input, (long long)sample->output,
                                model, sample->cost);
    } else {
        field_length = snprintf(fields, sizeof(fields), "%lld\t%lld\t%s\n",
                                (long long)sample->input, (long long)sample->output, model);
    }
    if (field_length < 0 || (size_t)field_length >= sizeof(fields)) return;
    if (end) {
        DWORD start = end - 1;
        while (start && tail[start - 1] != '\n') --start;
        const char *tab = memchr(tail + start, '\t', end - start);
        if (tab && (start || !offset) && tail + end - (tab + 1) == field_length &&
            memcmp(tab + 1, fields, (size_t)field_length) == 0) return;
    }

    FILETIME time;
    GetSystemTimeAsFileTime(&time);
    uint64_t ticks = ((uint64_t)time.dwHighDateTime << 32) | time.dwLowDateTime;
    int64_t utc = (int64_t)(ticks / 10000000) - INT64_C(11644473600);
    char record[RECORD_CAP];
    int record_length = snprintf(record, sizeof(record), "%lld\t%s", (long long)utc, fields);
    if (record_length < 0 || (size_t)record_length >= sizeof(record) ||
        !seek(file, append_at)) return;
    if ((!WriteFile(file, record, (DWORD)record_length, &count, NULL) ||
         count != (DWORD)record_length) && seek(file, append_at)) SetEndOfFile(file);
}

int agy_status(void)
{
    Sample sample = {.input = -1, .output = -1, .cost = -1};
    if (!read_sample(&sample)) return 0;

    if (sample.conversation[0] && sample.session[0] &&
        strcmp(sample.conversation, sample.session) != 0) return 0;
    const char *id = sample.conversation[0] ? sample.conversation : sample.session;
    if (!id[0]) return 0;

    char summary[80];
    int length = snprintf(summary, sizeof(summary), "AGY tokens %lld in / %lld out\n",
                          (long long)sample.input, (long long)sample.output);
    DWORD written;
    if (length > 0 && (size_t)length < sizeof(summary))
        WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), summary, (DWORD)length, &written, NULL);

    HANDLE file = open_session(id);
    if (file != INVALID_HANDLE_VALUE) {
        /* Writers serialize on a byte far beyond the data readers access. */
        OVERLAPPED lock = {0};
        lock.OffsetHigh = 0x40000000;
        if (LockFileEx(file, LOCKFILE_EXCLUSIVE_LOCK, 0, 1, 0, &lock)) {
            append_if_changed(file, &sample);
            UnlockFileEx(file, 0, 1, 0, &lock);
        }
        CloseHandle(file);
    }
    return 0;
}
