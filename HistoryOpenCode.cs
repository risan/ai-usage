using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AiUsage
{
    internal static partial class History
    {
        private sealed partial class HistoryScan
        {
            private const string OpenCodeV2 = @"
SELECT m.time_created, json_extract(m.data, '$.model.id'),
       json_extract(m.data, '$.tokens.input'), json_extract(m.data, '$.tokens.output'),
       json_extract(m.data, '$.tokens.reasoning'), json_extract(m.data, '$.tokens.cache.read'),
       json_extract(m.data, '$.tokens.cache.write'), NULL
FROM session_message AS m JOIN session_v2 AS s ON s.id = m.session_id
WHERE m.time_created >= ?1 AND m.type = 'assistant'
  AND (s.fork_session_id IS NULL OR m.time_created >= s.time_created)
  AND json_valid(m.data) AND json_type(m.data, '$.tokens') = 'object'
  AND (lower(json_extract(m.data, '$.model.id')) LIKE 'deepseek-%'
       OR lower(json_extract(m.data, '$.model.id')) LIKE 'deepseek/deepseek-%')";

            private const string OpenCodeV1 = @"
SELECT m.time_created, json_extract(m.data, '$.modelID'),
       json_extract(m.data, '$.tokens.input'), json_extract(m.data, '$.tokens.output'),
       json_extract(m.data, '$.tokens.reasoning'), json_extract(m.data, '$.tokens.cache.read'),
       json_extract(m.data, '$.tokens.cache.write'), json_extract(m.data, '$.tokens.total')
FROM message AS m JOIN session AS s ON s.id = m.session_id
WHERE m.time_created >= ?1 AND m.time_created >= s.time_created
  AND json_valid(m.data) AND json_extract(m.data, '$.role') = 'assistant'
  AND json_type(m.data, '$.tokens') = 'object'
  AND (lower(json_extract(m.data, '$.modelID')) LIKE 'deepseek-%'
       OR lower(json_extract(m.data, '$.modelID')) LIKE 'deepseek/deepseek-%')";

            public void ReadRegisteredCodex(string codexHome)
            {
                string dbPath = Path.Combine(codexHome, "state_5.sqlite");
                if (!File.Exists(dbPath))
                    return;
                const string id = "codex";
                try
                {
                    using (var db = new HistoryDatabase(dbPath))
                    {
                        db.Query("SELECT rollout_path FROM threads WHERE updated_at >= ?1",
                            (firstUtc.Ticks - Epoch.Ticks) / TimeSpan.TicksPerSecond, row =>
                        {
                            string path = HistoryDatabase.Text(row, 0, 32768);
                            if (String.IsNullOrEmpty(path) || !Path.IsPathRooted(path)
                                || !Path.GetFileName(path).StartsWith("rollout-", StringComparison.OrdinalIgnoreCase))
                                return;
                            if (!File.Exists(path))
                                return;
                            if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                                ReadLog(new FileInfo(path), id);
                            else if (path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)
                                && seen.Add(Hash(id + "|" + Path.GetFullPath(path).ToUpperInvariant())))
                                compressed++;
                        });
                    }
                }
                catch (IOException) { Warn(id); }
                catch (UnauthorizedAccessException) { Warn(id); }
                catch (DllNotFoundException) { Warn(id); }
                catch (EntryPointNotFoundException) { Warn(id); }
            }

            public void ReadOpenCode(string profile)
            {
                string data = ConfigDirectory("XDG_DATA_HOME", Path.Combine(profile, ".local", "share"));
                string path = ConfigDirectory("OPENCODE_DB", Path.Combine(data, "opencode", "opencode.db"));
                if (!File.Exists(path))
                    return;
                const string id = "deepseek";
                string key = Hash(id + "|" + path.ToUpperInvariant());
                seen.Add(key);
                try
                {
                    string stamp = DatabaseStamp(path);
                    SourceIndex previous;
                    if (Index.TryGetValue(key, out previous) && previous.Stamp == stamp)
                    {
                        Changed |= previous.Events.RemoveAll(item => item.UtcTicks < firstUtc.Ticks) != 0;
                        return;
                    }
                    var source = new SourceIndex { Provider = id, Stamp = stamp };
                    long cutoff = (firstUtc.Ticks - Epoch.Ticks) / TimeSpan.TicksPerMillisecond;
                    using (var db = new HistoryDatabase(path))
                    {
                        bool modern = db.HasTable("session_message") && db.HasTable("session_v2");
                        bool legacy = db.HasTable("message") && db.HasTable("session");
                        if (!modern && !legacy)
                            source.Skipped++;
                        if (modern)
                            ReadOpenCodeRows(db, OpenCodeV2, cutoff, source, false);
                        if (legacy)
                            ReadOpenCodeRows(db, OpenCodeV1, cutoff, source, true);
                    }
                    Index[key] = source;
                    Changed = true;
                }
                catch (IOException) { Warn(id); }
                catch (UnauthorizedAccessException) { Warn(id); }
                catch (DllNotFoundException) { Warn(id); }
                catch (EntryPointNotFoundException) { Warn(id); }
            }

            private static string DatabaseStamp(string path)
            {
                var main = new FileInfo(path);
                var wal = new FileInfo(path + "-wal");
                string walStamp = "";
                if (wal.Exists)
                {
                    using (var file = new FileStream(wal.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                        walStamp = String.Format(Invariant, "{0}/{1}/{2}", wal.Length, wal.LastWriteTimeUtc.Ticks,
                            Fingerprint(file, 0, (int)Math.Min(32, file.Length)));
                }
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    return String.Format(Invariant, "{0}/{1}/{2}/{3}", main.Length, main.LastWriteTimeUtc.Ticks,
                        Fingerprint(file, 0, (int)Math.Min(100, file.Length)), walStamp);
            }

            private static void ReadOpenCodeRows(HistoryDatabase db, string sql, long cutoff, SourceIndex source, bool legacy)
            {
                db.Query(sql, cutoff, statement =>
                {
                    long milliseconds = HistoryDatabase.Integer(statement, 0);
                    if (milliseconds < cutoff || milliseconds > (DateTime.MaxValue.Ticks - Epoch.Ticks) / TimeSpan.TicksPerMillisecond)
                        return;
                    string model = SafeModel(HistoryDatabase.Text(statement, 1));
                    long usageInput = HistoryDatabase.Integer(statement, 2);
                    long usageOutput = HistoryDatabase.Integer(statement, 3);
                    long reasoning = HistoryDatabase.Integer(statement, 4);
                    long cacheRead = HistoryDatabase.Integer(statement, 5);
                    long cacheWrite = HistoryDatabase.Integer(statement, 6);
                    long total = HistoryDatabase.Integer(statement, 7);
                    // V2 stores disjoint buckets. Some V1 adapters stored inclusive
                    // input/output totals; only adjust those rows when their total proves it.
                    if (legacy && total > 0)
                    {
                        if (cacheRead + cacheWrite > 0 && usageInput >= cacheRead + cacheWrite
                            && (total == usageInput + usageOutput + reasoning || total == usageInput + usageOutput))
                            usageInput -= cacheRead + cacheWrite;
                        if (reasoning > 0 && usageOutput >= reasoning
                            && total == usageInput + cacheRead + cacheWrite + usageOutput)
                            reasoning = 0;
                    }
                    var tokens = new TokenCounts
                    {
                        Input = usageInput, Output = usageOutput + reasoning, CacheRead = cacheRead, CacheWrite = cacheWrite
                    };
                    // Migrated and forked records can have a new message ID but retain
                    // their original time, model, and usage counts.
                    string signature = String.Format(Invariant, "{0}|{1}|{2}", milliseconds, model, tokens.Signature());
                    AddEvent(source, Hash(signature), null, Epoch.AddMilliseconds(milliseconds), model, tokens, false, false, null);
                });
            }
        }

        private sealed class HistoryDatabase : IDisposable
        {
            private const string Library = "winsqlite3.dll";
            private IntPtr handle;

            public HistoryDatabase(string path)
            {
                int status = sqlite3_open_v2(Utf8(path), out handle, 1, IntPtr.Zero);
                if (status != 0)
                {
                    Dispose();
                    throw new IOException("OpenCode SQLite database could not be opened read-only.");
                }
            }

            public bool HasTable(string table)
            {
                bool exists = false;
                // The caller supplies fixed schema names.
                Query("SELECT 1 FROM sqlite_master WHERE type='table' AND name='" + table + "'", null,
                    unused => exists = true);
                return exists;
            }

            public void Query(string sql, long? parameter, Action<IntPtr> row)
            {
                IntPtr statement;
                int status = sqlite3_prepare_v2(handle, Utf8(sql), -1, out statement, IntPtr.Zero);
                try
                {
                    if (status != 0 || (parameter.HasValue && sqlite3_bind_int64(statement, 1, parameter.Value) != 0))
                        throw new IOException("OpenCode SQLite query unavailable.");
                    while ((status = sqlite3_step(statement)) == 100)
                        row(statement);
                    if (status != 101)
                        throw new IOException("OpenCode SQLite query did not finish.");
                }
                finally
                {
                    if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                }
            }

            public static long Integer(IntPtr statement, int column)
            {
                return Math.Max(0, sqlite3_column_int64(statement, column));
            }

            public static string Text(IntPtr statement, int column, int maximumBytes = 256)
            {
                IntPtr pointer = sqlite3_column_text(statement, column);
                if (pointer == IntPtr.Zero) return null;
                int size = sqlite3_column_bytes(statement, column);
                if (size > maximumBytes) return null;
                var bytes = new byte[size];
                Marshal.Copy(pointer, bytes, 0, size);
                return Encoding.UTF8.GetString(bytes);
            }

            public void Dispose()
            {
                if (handle == IntPtr.Zero) return;
                sqlite3_close(handle);
                handle = IntPtr.Zero;
            }

            private static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes(value + "\0"); }

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);
            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_step(IntPtr statement);
            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern long sqlite3_column_int64(IntPtr statement, int column);
            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_column_bytes(IntPtr statement, int column);
            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_finalize(IntPtr statement);
            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_close(IntPtr db);
        }
    }
}
