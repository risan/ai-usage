"""Collect recent token usage from native WSL histories."""

import ctypes
import datetime as dt
import fcntl
from functools import lru_cache
import hashlib
import io
import json
import os
from pathlib import Path
import re
import sqlite3
import stat
import sys


SOURCES = {
    "codex": ".codex/sessions",
    "claude": ".claude/projects",
    "omp": ".omp/agent/sessions",
    "opencode": ".local/share/opencode/opencode.db",
}
PROVIDERS = ("claude", "codex", "google", "deepseek")
CODEX_MARKERS = (b'"session_meta"', b'"turn_context"', b'"token_count"')
MODEL_ID = re.compile(r"[a-zA-Z0-9][a-zA-Z0-9._:/+@-]{0,199}")
MAX_LINE = 16 * 1024 * 1024
SCHEMA_VERSION = 2

SCHEMA = """
CREATE TABLE IF NOT EXISTS settings (version INTEGER, timezone TEXT);
CREATE TABLE IF NOT EXISTS report_cache (
    id INTEGER PRIMARY KEY CHECK (id=1), day TEXT, status TEXT, payload TEXT
);
CREATE TABLE IF NOT EXISTS files (
    source TEXT, path TEXT, signature TEXT, offset INTEGER, witness TEXT,
    state TEXT, PRIMARY KEY (source, path)
);
CREATE TABLE IF NOT EXISTS usage (
    source TEXT, path TEXT, event TEXT, day TEXT, provider TEXT, model TEXT,
    input INTEGER, output INTEGER, cache_read INTEGER, cache_write INTEGER,
    utc_hour INTEGER, long_prompt INTEGER, hour_writes INTEGER,
    PRIMARY KEY (source, path, event)
);
CREATE INDEX IF NOT EXISTS usage_day ON usage(day);
"""
INSERT_USAGE = """
INSERT INTO usage VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
ON CONFLICT (source, path, event) DO UPDATE SET
    day=excluded.day, provider=excluded.provider, model=excluded.model,
    input=excluded.input, output=excluded.output, cache_read=excluded.cache_read,
    cache_write=excluded.cache_write, utc_hour=excluded.utc_hour,
    long_prompt=excluded.long_prompt, hour_writes=excluded.hour_writes
WHERE (excluded.output, excluded.input + excluded.cache_read + excluded.cache_write,
       excluded.hour_writes)
    > (usage.output, usage.input + usage.cache_read + usage.cache_write, usage.hour_writes)
"""


def object_value(value):
    return value if isinstance(value, dict) else {}


def tokens(value):
    return value if type(value) is int and 0 < value <= 10**12 else 0


def model_id(value):
    return value if isinstance(value, str) and MODEL_ID.fullmatch(value) else None


def event_key(*values):
    return hashlib.blake2b(
        json.dumps(values, separators=(",", ":")).encode(), digest_size=16
    ).hexdigest()


def local_time(value):
    try:
        if isinstance(value, str):
            return dt.datetime.fromisoformat(value).astimezone()
        if type(value) in (int, float):
            seconds = value / 1000 if value > 10**11 else value
            return dt.datetime.fromtimestamp(seconds).astimezone()
    except (ValueError, OSError, OverflowError):
        pass
    return None


def usage_record(key, timestamp, provider, model, inp, out, read, write, hour_writes=0):
    if not any((inp, out, read, write)):
        return None
    stamp = local_time(timestamp)
    if stamp is None:
        return None
    hour = int(stamp.timestamp() // 3600) * 3600 if provider == "deepseek" else 0
    threshold = {"codex": 272000, "claude": 100000}.get(provider)
    long_prompt = threshold is not None and inp + read + write > threshold
    return (
        key, stamp.date().isoformat(), provider, model, inp, out, read, write,
        hour, long_prompt, min(write, hour_writes),
    )


def codex_record(row, state):
    payload = object_value(row.get("payload"))
    kind = row.get("type")
    if kind == "session_meta":
        boundary = payload.get("subagent_history_start_ordinal")
        if type(boundary) is int:
            state["boundary"] = boundary
        return None
    if kind == "turn_context":
        state["model"] = model_id(payload.get("model"))
        return None
    if kind != "event_msg" or payload.get("type") != "token_count":
        return None

    info = object_value(payload.get("info"))
    keys = (
        "input_tokens", "output_tokens", "cached_input_tokens",
        "cache_write_input_tokens", "reasoning_output_tokens", "total_tokens",
    )
    total_values = object_value(info.get("total_token_usage"))
    total = [tokens(total_values.get(key)) for key in keys]
    last = object_value(info.get("last_token_usage"))
    previous = state.get("total")
    if total_values:
        if total == previous:
            return None
        state["total"] = total
    if last:
        values = [tokens(last.get(key)) for key in keys]
    elif total_values:
        if previous and all(new >= old for new, old in zip(total, previous)):
            values = [new - old for new, old in zip(total, previous)]
        else:
            values = total
    else:
        return None

    ordinal = row.get("ordinal")
    if type(ordinal) is int and ordinal < state.get("boundary", 0):
        return None
    inp, out, read, write, reasoning, combined = values
    includes_reasoning = info.get("last_usage_includes_reasoning")
    if includes_reasoning is False or (
        includes_reasoning is None and combined == inp + out + reasoning
    ):
        out += reasoning
    timestamp = row.get("timestamp")
    return usage_record(
        event_key(timestamp, total, values), timestamp, "codex",
        state.get("model") or "unknown", max(0, inp - read - write), out, read, write,
    )


def assistant_record(source, row):
    message = object_value(row.get("message"))
    if message.get("role") != "assistant":
        return None
    model = model_id(message.get("model"))
    usage = object_value(message.get("usage"))
    if not usage or not model:
        return None

    if source == "claude":
        if row.get("type") != "assistant":
            return None
        identity = message.get("id") or row.get("requestId") or row.get("uuid")
        creation = object_value(usage.get("cache_creation"))
        hour_writes = tokens(creation.get("ephemeral_1h_input_tokens"))
        write = usage.get("cache_creation_input_tokens")
        if write is None:
            write = hour_writes + tokens(creation.get("ephemeral_5m_input_tokens"))
        return usage_record(
            event_key(identity or row.get("timestamp")), row.get("timestamp"),
            "claude", model, tokens(usage.get("input_tokens")),
            tokens(usage.get("output_tokens")), tokens(usage.get("cache_read_input_tokens")),
            tokens(write), hour_writes,
        )

    if row.get("type") != "message":
        return None
    provider = message.get("provider")
    if not isinstance(provider, str):
        return None
    if model.startswith("claude-"):
        group = "claude"
    elif model.startswith(("gemini-", "google/gemini-")):
        group = "google"
    elif model.startswith(("deepseek-", "deepseek/")) or provider == "deepseek":
        group = "deepseek"
    elif provider in ("openai", "openai-codex") or model.startswith(("gpt-", "codex-")):
        group = "codex"
    else:
        return None
    timestamp = message.get("timestamp") or row.get("timestamp")
    identity = message.get("responseId") or row.get("id") or timestamp
    inp, out, read, write = (
        tokens(usage.get(name)) for name in ("input", "output", "cacheRead", "cacheWrite")
    )
    reasoning = tokens(usage.get("reasoningTokens"))
    if tokens(usage.get("totalTokens")) == inp + out + read + write + reasoning:
        out += reasoning
    return usage_record(
        event_key(provider, model, identity), timestamp, group, model,
        inp, out, read, write,
    )


def signature(info):
    return (
        info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns
    )


def native_stat(home, path, device):
    current = home
    parts = path.relative_to(home).parts
    for index, part in enumerate(parts):
        current /= part
        info = current.lstat()
        if info.st_dev != device or stat.S_ISLNK(info.st_mode):
            raise FileNotFoundError(path)
        if index < len(parts) - 1 and not stat.S_ISDIR(info.st_mode):
            raise FileNotFoundError(path)
    return info


def log_files(root, device, suffixes):
    pending = [root]
    while pending:
        with os.scandir(pending.pop()) as entries:
            for entry in entries:
                if entry.is_symlink():
                    continue
                try:
                    if entry.is_dir(follow_symlinks=False):
                        if entry.stat(follow_symlinks=False).st_dev == device:
                            pending.append(entry.path)
                    elif entry.name.endswith(suffixes):
                        info = entry.stat(follow_symlinks=False)
                        if info.st_dev == device and stat.S_ISREG(info.st_mode):
                            yield entry.path, info
                except FileNotFoundError:
                    continue


class ZstdBuffer(ctypes.Structure):
    _fields_ = [("data", ctypes.c_void_p), ("size", ctypes.c_size_t), ("pos", ctypes.c_size_t)]


@lru_cache(maxsize=1)
def zstd_library():
    try:
        library = ctypes.CDLL("libzstd.so.1")
        pointer, size = ctypes.c_void_p, ctypes.c_size_t
        buffer_pointer = ctypes.POINTER(ZstdBuffer)
        for name, result, arguments in (
            ("ZSTD_createDStream", pointer, []),
            ("ZSTD_initDStream", size, [pointer]),
            ("ZSTD_freeDStream", size, [pointer]),
            ("ZSTD_decompressStream", size, [pointer, buffer_pointer, buffer_pointer]),
            ("ZSTD_isError", ctypes.c_uint, [size]),
        ):
            function = getattr(library, name)
            function.restype, function.argtypes = result, arguments
        return library
    except (OSError, AttributeError):
        return None


class ZstdReader(io.RawIOBase):
    def __init__(self, stream, library):
        self.stream = stream
        self.library = library
        self.buffer = ctypes.create_string_buffer(128 * 1024)
        self.input = ZstdBuffer(ctypes.addressof(self.buffer), 0, 0)
        self.remaining = 0
        self.decoder = library.ZSTD_createDStream()
        if not self.decoder or library.ZSTD_isError(library.ZSTD_initDStream(self.decoder)):
            self.close()
            raise OSError("Zstandard decoder initialization failed")

    def readable(self):
        return True

    def close(self):
        if self.decoder:
            self.library.ZSTD_freeDStream(self.decoder)
            self.decoder = None
        super().close()

    def readinto(self, target):
        if not target:
            return 0
        buffer = (ctypes.c_char * len(target)).from_buffer(target)
        output = ZstdBuffer(ctypes.addressof(buffer), len(target), 0)
        while not output.pos:
            eof = False
            if self.input.pos == self.input.size:
                self.input.size = self.stream.readinto(self.buffer)
                self.input.pos = 0
                eof = self.input.size == 0
                if eof and self.remaining == 0:
                    return 0
            self.remaining = self.library.ZSTD_decompressStream(
                self.decoder, ctypes.byref(output), ctypes.byref(self.input)
            )
            if self.library.ZSTD_isError(self.remaining):
                raise OSError("Invalid Zstandard rollout")
            if eof and not output.pos and self.remaining:
                raise OSError("Incomplete Zstandard rollout")
        return output.pos


def witness(stream, offset):
    stream.seek(0)
    start = stream.read(min(offset, 4096))
    stream.seek(max(0, offset - 4096))
    end = stream.read(min(offset, 4096))
    return hashlib.blake2b(start + end, digest_size=16).hexdigest()


def read_line(stream, remaining):
    limit = MAX_LINE + 1 if remaining is None else min(MAX_LINE + 1, remaining)
    line = stream.readline(limit)
    length = len(line)
    if len(line) <= MAX_LINE:
        return line, length, line.endswith(b"\n")
    while not line.endswith(b"\n") and (remaining is None or length < remaining):
        limit = MAX_LINE + 1 if remaining is None else min(MAX_LINE + 1, remaining - length)
        line = stream.readline(limit)
        if not line:
            break
        length += len(line)
    return None, length, line.endswith(b"\n")


def scan_records(db, source, path, stream, state, offset, end, first_day):
    batch = []
    while end is None or offset < end:
        line, length, complete = read_line(stream, None if end is None else end - offset)
        if not complete:
            break
        offset += length
        if line is None:
            state["skipped"] = state.get("skipped", 0) + 1
            continue
        if source == "codex":
            if not any(marker in line for marker in CODEX_MARKERS):
                continue
        elif b'"usage"' not in line or b'"assistant"' not in line:
            continue
        try:
            row = object_value(json.loads(line))
        except (ValueError, RecursionError):
            state["skipped"] = state.get("skipped", 0) + 1
            continue
        if source == "codex":
            record = codex_record(row, state)
        else:
            record = assistant_record(source, row)
        if record and first_day <= record[1]:
            batch.append((source, path, *record))
            if len(batch) == 512:
                db.executemany(INSERT_USAGE, batch)
                batch.clear()
    db.executemany(INSERT_USAGE, batch)
    return offset


def scan_log(db, source, path, info, previous, first_day, compression):
    old_signature, offset, old_witness, old_state = previous or ("[]", 0, "", "{}")
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with os.fdopen(fd, "rb", buffering=256 * 1024) as stream:
        opened = os.fstat(stream.fileno())
        current = signature(opened)
        if current[:2] != signature(info)[:2] or not stat.S_ISREG(opened.st_mode):
            raise OSError("History log changed during discovery")
        old = json.loads(old_signature)
        append = not compression and old and tuple(old[:2]) == current[:2] and old[2] < current[2]
        if append and witness(stream, offset) == old_witness:
            state = json.loads(old_state)
        else:
            db.execute("DELETE FROM usage WHERE source=? AND path=?", (source, path))
            offset, state = 0, {}

        stream.seek(offset)
        if compression:
            with io.BufferedReader(ZstdReader(stream, compression), 256 * 1024) as decoded:
                scan_records(db, source, path, decoded, state, 0, None, first_day)
            mark = ""
        else:
            offset = scan_records(db, source, path, stream, state, offset, current[2], first_day)
            mark = witness(stream, offset)
        db.execute("INSERT OR REPLACE INTO files VALUES (?, ?, ?, ?, ?, ?)", (
            source, path, json.dumps(current), offset, mark, json.dumps(state),
        ))
    return state.get("skipped", 0)


def scan_logs(db, source, root, device, first_day, oldest):
    previous = {
        path: (sig, offset, mark, state)
        for path, sig, offset, mark, state in db.execute(
            "SELECT path,signature,offset,witness,state FROM files WHERE source=?", (source,)
        )
    }
    problems, skipped, unavailable = 0, 0, 0
    suffixes = (".jsonl", ".zst") if source == "codex" else (".jsonl",)
    try:
        for path, info in log_files(root, device, suffixes):
            if info.st_mtime < oldest:
                continue
            entry = previous.pop(path, None)
            if entry and signature(info) == tuple(json.loads(entry[0])):
                skipped += json.loads(entry[3]).get("skipped", 0)
                continue
            compression = None
            if path.endswith(".zst"):
                compression = zstd_library()
                if compression is None:
                    unavailable += 1
                    continue
            db.execute("SAVEPOINT reading_log")
            try:
                skipped += scan_log(db, source, path, info, entry, first_day, compression)
            except OSError:
                db.execute("ROLLBACK TO reading_log")
                problems += 1
            finally:
                db.execute("RELEASE reading_log")
    except OSError:
        return "Some logs could not be read"

    db.executemany("DELETE FROM usage WHERE source=? AND path=?", (
        (source, path) for path in previous
    ))
    db.executemany("DELETE FROM files WHERE source=? AND path=?", (
        (source, path) for path in previous
    ))
    if unavailable:
        return "Compressed rollouts skipped because libzstd is unavailable"
    if problems:
        return "Some logs could not be read"
    if skipped:
        return "Some malformed or oversized records skipped"
    return None


OPENCODE_QUERIES = {
    "session_message": """
        SELECT id, time_created, json_extract(data, '$.time.created'),
            json_extract(data, '$.model.id'), json_extract(data, '$.tokens')
        FROM session_message
        WHERE type='assistant' AND time_created>=? AND json_valid(data)
            AND json_extract(data, '$.model.providerID')='deepseek'
    """,
    "message": """
        SELECT id, time_created, json_extract(data, '$.time.created'),
            json_extract(data, '$.modelID'), json_extract(data, '$.tokens')
        FROM message
        WHERE time_created>=? AND json_valid(data)
            AND json_extract(data, '$.role')='assistant'
            AND json_extract(data, '$.providerID')='deepseek'
    """,
}


def opencode_rows(connection, tables, oldest, first_day):
    for table, query in OPENCODE_QUERIES.items():
        if table not in tables:
            continue
        # Migrated message IDs are preserved across the two schemas.
        if table == "message" and "session_message" in tables:
            query += " AND NOT EXISTS (SELECT 1 FROM session_message s WHERE s.id=message.id)"
        for _, created, message_time, model, raw in connection.execute(query, (oldest * 1000,)):
            model = model_id(model)
            if not model or not isinstance(raw, str):
                continue
            usage = object_value(json.loads(raw))
            cache = object_value(usage.get("cache"))
            inp, out, reasoning = (tokens(usage.get(name)) for name in (
                "input", "output", "reasoning"
            ))
            read, write = tokens(cache.get("read")), tokens(cache.get("write"))
            if not usage.get("total") or usage["total"] == inp + out + reasoning + read + write:
                out += reasoning
            timestamp = message_time or created
            if any((inp, out, read, write)):
                # Forked messages can have new row IDs but retain their original time and usage.
                key = event_key(timestamp, model, inp, out, read, write)
                record = usage_record(key, timestamp, "deepseek", model, inp, out, read, write)
                if record and record[1] >= first_day:
                    yield ("opencode", "", *record)


def scan_opencode(db, path, info, device, first_day, oldest):
    signatures = [signature(info)]
    for sidecar in (path.with_name(path.name + "-wal"), path.with_name(path.name + "-shm")):
        try:
            side_info = sidecar.lstat()
        except FileNotFoundError:
            if sidecar.name.endswith("-wal"):
                signatures.append(None)
            continue
        if side_info.st_dev != device or not stat.S_ISREG(side_info.st_mode):
            raise OSError("OpenCode sidecar is outside the native history")
        if sidecar.name.endswith("-wal"):
            signatures.append(signature(side_info))

    mark = json.dumps(signatures)
    previous = db.execute("SELECT signature FROM files WHERE source='opencode'").fetchone()
    if previous == (mark,):
        return None
    connection = sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=1)
    try:
        connection.execute("BEGIN")
        tables = {name for name, in connection.execute(
            "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('message','session_message')"
        )}
        if not tables:
            return "Unsupported message schema"
        db.execute("DELETE FROM usage WHERE source='opencode'")
        db.executemany(INSERT_USAGE, opencode_rows(connection, tables, oldest, first_day))
        db.execute("INSERT OR REPLACE INTO files VALUES ('opencode','',?,0,'','{}')", (mark,))
    finally:
        connection.close()
    return None


def refresh(db, home, first_day, oldest):
    status = {}
    device = home.stat().st_dev
    for source, relative in SOURCES.items():
        path = home / relative
        try:
            info = native_stat(home, path, device)
            is_expected = stat.S_ISREG if source == "opencode" else stat.S_ISDIR
            if not is_expected(info.st_mode):
                raise FileNotFoundError(path)
        except FileNotFoundError:
            db.execute("DELETE FROM usage WHERE source=?", (source,))
            db.execute("DELETE FROM files WHERE source=?", (source,))
            status[source] = "History unavailable"
            continue
        except OSError:
            status[source] = "History could not be accessed"
            continue
        try:
            db.execute("SAVEPOINT reading_source")
            if source == "opencode":
                status[source] = scan_opencode(db, path, info, device, first_day, oldest)
            else:
                status[source] = scan_logs(db, source, path, device, first_day, oldest)
        except (OSError, sqlite3.Error, ValueError):
            db.execute("ROLLBACK TO reading_source")
            status[source] = "History could not be read"
        finally:
            db.execute("RELEASE reading_source")
    return status


def report(db, status, first_day, today, cache_note=None):
    rows = []
    for row in db.execute("""
            WITH ranked AS (
                SELECT *, row_number() OVER (
                    PARTITION BY source, event
                    ORDER BY output DESC, input + cache_read + cache_write DESC,
                        hour_writes DESC, day, path
                ) AS copy
                FROM usage WHERE day BETWEEN ? AND ?
            )
            SELECT provider, model, day, sum(input), sum(output), sum(cache_read), sum(cache_write),
                utc_hour, long_prompt, sum(hour_writes)
            FROM ranked WHERE copy=1 GROUP BY provider, model, day, utc_hour, long_prompt
            ORDER BY day DESC, provider, model, utc_hour, long_prompt
        """, (first_day, today)):
        names = (
            "Id", "Model", "Day", "Input", "Output", "CacheRead", "CacheWrite",
            "UtcHour", "LongPrompt", "HourWrites",
        )
        entry = dict(zip(names, row))
        entry["LongPrompt"] = bool(entry["LongPrompt"])
        rows.append(entry)
    coverage = {
        "codex": (("codex", "Codex sessions"), ("omp", "Oh My Pi")),
        "claude": (("claude", "Claude projects"), ("omp", "Oh My Pi")),
        "google": (("omp", "Oh My Pi Gemini"),),
        "deepseek": (("opencode", "OpenCode DeepSeek"), ("omp", "Oh My Pi")),
    }
    counts = {
        (source, provider) for source, provider in db.execute(
            "SELECT DISTINCT source, provider FROM usage WHERE day BETWEEN ? AND ?",
            (first_day, today),
        )
    }
    notes = {}
    for provider, sources in coverage.items():
        details = []
        for source, label in sources:
            note = status.get(source)
            if not note:
                note = "30-day usage" if (source, provider) in counts else "no usage in 30 days"
            details.append(f"{label} ({note.lower()})")
        if provider == "codex" and any(row["Id"] == provider and row["Model"] == "unknown" for row in rows):
            details.append("some Codex records have no model")
        if cache_note:
            details.append(cache_note)
        notes[provider] = "WSL " + ", ".join(details) + "."
    return {"Rows": rows, "Notes": notes}


def timezone_key():
    try:
        zone = signature(Path("/etc/localtime").stat())
    except OSError:
        zone = None
    return json.dumps((os.environ.get("TZ"), zone))


def collect(db, home, cache_note=None):
    today = dt.date.today()
    first = today - dt.timedelta(days=29)
    oldest = int(dt.datetime.combine(first, dt.time.min).timestamp())
    if db.execute("PRAGMA user_version").fetchone() != (SCHEMA_VERSION,):
        db.executescript(
            "DROP TABLE IF EXISTS usage; DROP TABLE IF EXISTS files; "
            "DROP TABLE IF EXISTS settings; DROP TABLE IF EXISTS report_cache;"
            f"PRAGMA user_version={SCHEMA_VERSION};"
        )
    db.executescript(SCHEMA)
    version = (SCHEMA_VERSION, timezone_key())
    if db.execute("SELECT version,timezone FROM settings").fetchone() != version:
        with db:
            db.execute("DELETE FROM usage")
            db.execute("DELETE FROM files")
            db.execute("DELETE FROM settings")
            db.execute("DELETE FROM report_cache")
            db.execute("INSERT INTO settings VALUES (?,?)", version)
    first_day, last_day = first.isoformat(), today.isoformat()
    with db:
        db.execute("BEGIN")
        before = db.total_changes
        status = refresh(db, home, first_day, oldest)
        status_key = json.dumps((status, cache_note), sort_keys=True)
        previous = db.execute("SELECT day,status,payload FROM report_cache WHERE id=1").fetchone()
        if previous and previous[:2] == (last_day, status_key) and db.total_changes == before:
            return previous[2]
        if not previous or previous[0] != last_day:
            db.execute("DELETE FROM usage WHERE day < ?", (first_day,))
        payload = json.dumps(
            report(db, status, first_day, last_day, cache_note),
            ensure_ascii=False, separators=(",", ":"),
        )
        db.execute("INSERT OR REPLACE INTO report_cache VALUES (1,?,?,?)", (
            last_day, status_key, payload,
        ))
        return payload


def main():
    home = Path.home()
    if home.resolve() != home or home.is_relative_to("/mnt"):
        result = json.dumps(
            {"Rows": [], "Notes": dict.fromkeys(PROVIDERS, "WSL native home unavailable.")},
            separators=(",", ":"),
        )
    else:
        try:
            device = home.stat().st_dev
            cache_root = home / ".cache"
            cache_root.mkdir(mode=0o700, exist_ok=True)
            native_stat(home, cache_root, device)
            cache = cache_root / "ai-usage"
            cache.mkdir(mode=0o700, exist_ok=True)
            native_stat(home, cache, device)
            lock = os.open(cache / "wsl-history.lock", os.O_CREAT | os.O_NOFOLLOW | os.O_RDWR, 0o600)
            with os.fdopen(lock, "rb") as stream:
                fcntl.flock(stream, fcntl.LOCK_EX)
                database = cache / "wsl-history.sqlite3"
                if database.exists() or database.is_symlink():
                    if not stat.S_ISREG(native_stat(home, database, device).st_mode):
                        raise OSError("History cache is not a regular file")
                db = sqlite3.connect(database)
                try:
                    result = collect(db, home)
                finally:
                    db.close()
        except (OSError, sqlite3.Error):
            db = sqlite3.connect(":memory:")
            try:
                result = collect(db, home, "persistent cache unavailable")
            finally:
                db.close()
    sys.stdout.buffer.write(result.encode("utf-8") + b"\n")


if __name__ == "__main__":
    main()
