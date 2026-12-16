using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AiUsage
{
    internal static partial class History
    {
        private sealed partial class HistoryScan
        {
            private const int MaxLineBytes = 8 * 1024 * 1024;
            private readonly System.Web.Script.Serialization.JavaScriptSerializer logJson = Serializer();

            public void ReadLogs(string root, bool codex)
            {
                string id = codex ? "codex" : "claude";
                var pending = new Stack<string>();
                if (Directory.Exists(root))
                    pending.Push(root);
                while (pending.Count != 0)
                {
                    string folder = pending.Pop();
                    try
                    {
                        foreach (string child in Directory.EnumerateDirectories(folder))
                            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                                pending.Push(child);
                        foreach (string path in Directory.EnumerateFiles(folder, codex ? "rollout-*.jsonl*" : "*.jsonl"))
                        {
                            var info = new FileInfo(path);
                            if (info.LastWriteTimeUtc < firstUtc.AddDays(-1))
                                continue;
                            if (codex && path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
                            {
                                if (seen.Add(Hash(id + "|" + info.FullName.ToUpperInvariant()))) compressed++;
                            }
                            else if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                                ReadLog(info, id);
                        }
                    }
                    catch (IOException) { Warn(id); }
                    catch (UnauthorizedAccessException) { Warn(id); }
                }
            }

            private void ReadLog(FileInfo info, string id)
            {
                string key = Hash(id + "|" + info.FullName.ToUpperInvariant());
                if (!seen.Add(key))
                    return;
                try
                {
                    long modified = info.LastWriteTimeUtc.Ticks;
                    long length = info.Length;
                    SourceIndex source;
                    Index.TryGetValue(key, out source);
                    if (source != null && source.LastModified == modified && source.Length == length)
                    {
                        Changed |= source.Events.RemoveAll(item => item.UtcTicks < firstUtc.AddDays(-1).Ticks) != 0;
                        return;
                    }

                    using (var file = new FileStream(info.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan))
                    {
                        length = Math.Min(length, file.Length);
                        if (source == null || source.Offset == 0 || source.Unterminated || length <= source.Length
                            || source.Prefix != Fingerprint(file, 0, (int)Math.Min(256, source.Offset))
                            || source.Anchor != Fingerprint(file, Math.Max(0, source.Offset - 128), (int)Math.Min(128, source.Offset)))
                            source = new SourceIndex { Provider = id, Model = UnknownModel };
                        else
                        {
                            // A failed or interrupted read leaves the previous checkpoint intact.
                            var next = new SourceIndex
                            {
                                Provider = source.Provider, Model = source.Model, Total = source.Total,
                                Offset = source.Offset, Skipped = source.Skipped, Approximate = source.Approximate,
                                AlternateProvider = source.AlternateProvider
                            };
                            next.Events.AddRange(source.Events);
                            source = next;
                        }
                        source.Events.RemoveAll(item => item.UtcTicks < firstUtc.AddDays(-1).Ticks);
                        ScanLines(file, length, source);
                        source.Prefix = Fingerprint(file, 0, (int)Math.Min(256, source.Offset));
                        source.Anchor = Fingerprint(file, Math.Max(0, source.Offset - 128), (int)Math.Min(128, source.Offset));
                        source.LastModified = modified;
                        source.Length = length;
                    }
                    Index[key] = source;
                    Changed = true;
                }
                catch (IOException) { Warn(id); }
                catch (UnauthorizedAccessException) { Warn(id); }
            }

            private static string Fingerprint(FileStream file, long position, int count)
            {
                var bytes = new byte[count];
                file.Position = position;
                int read = file.Read(bytes, 0, count);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    return Convert.ToBase64String(sha.ComputeHash(bytes, 0, read));
            }

            private void ScanLines(FileStream file, long end, SourceIndex source)
            {
                var chunk = new byte[64 * 1024];
                long position = source.Offset;
                file.Position = position;
                using (var line = new MemoryStream())
                {
                    bool oversized = false;
                    while (position < end)
                    {
                        int read = file.Read(chunk, 0, (int)Math.Min(chunk.Length, end - position));
                        if (read == 0)
                            break;
                        int start = 0;
                        while (start < read)
                        {
                            int newline = Array.IndexOf(chunk, (byte)'\n', start, read - start);
                            int limit = newline < 0 ? read : newline;
                            oversized |= line.Length + limit - start > MaxLineBytes;
                            if (!oversized)
                                line.Write(chunk, start, limit - start);
                            if (newline < 0)
                                break;
                            if (oversized)
                                source.Skipped++;
                            else
                                ReadLine(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), source);
                            oversized = false;
                            line.SetLength(0);
                            source.Offset = position + newline + 1;
                            start = newline + 1;
                        }
                        position += read;
                    }
                    // Preserve a valid final line without a newline. Rebuild only if
                    // the file later changes after that already parsed line.
                    if (line.Length != 0 && !oversized)
                        source.Unterminated = ReadLine(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), source, true);
                }
            }

            private bool ReadLine(string line, SourceIndex source, bool finalLine = false)
            {
                bool claude = source.Provider == "claude";
                if (claude)
                {
                    if (line.IndexOf("\"cache_read_input_tokens\"", StringComparison.Ordinal) < 0
                        && line.IndexOf("\"input_tokens\"", StringComparison.Ordinal) < 0)
                        return false;
                }
                else if (line.IndexOf("\"token_count\"", StringComparison.Ordinal) < 0
                    && line.IndexOf("\"token_usage_record\"", StringComparison.Ordinal) < 0
                    && line.IndexOf("\"turn_context\"", StringComparison.Ordinal) < 0
                    && line.IndexOf("\"session_meta\"", StringComparison.Ordinal) < 0)
                    return false;

                try
                {
                    var record = logJson.DeserializeObject(line.TrimStart('\uFEFF')) as IDictionary<string, object>;
                    if (claude)
                        ReadClaude(record, source);
                    else
                        ReadCodex(record, source);
                    return record != null;
                }
                catch (ArgumentException) { if (!finalLine) source.Skipped++; }
                catch (InvalidOperationException) { if (!finalLine) source.Skipped++; }
                return false;
            }

            private void ReadClaude(IDictionary<string, object> record, SourceIndex source)
            {
                if (StringAt(record, "type") != "assistant")
                    return;
                var message = ObjectAt(record, "message");
                var usage = ObjectAt(message, "usage");
                DateTimeOffset? time = Timestamp(record, "timestamp");
                string key = StringAt(message, "id") ?? StringAt(record, "requestId") ?? StringAt(record, "uuid");
                if (usage == null || !time.HasValue || time.Value.UtcDateTime < firstUtc.AddDays(-1)
                    || String.IsNullOrEmpty(key))
                    return;
                var tokens = new TokenCounts
                {
                    Input = NumberAt(usage, "input_tokens"), Output = NumberAt(usage, "output_tokens"),
                    CacheRead = NumberAt(usage, "cache_read_input_tokens"),
                    CacheWrite = NumberAt(usage, "cache_creation_input_tokens")
                };
                var cache = ObjectAt(usage, "cache_creation");
                long hourly = NumberAt(cache, "ephemeral_1h_input_tokens");
                long fiveMinutes = NumberAt(cache, "ephemeral_5m_input_tokens");
                bool knownSplit = hourly <= tokens.CacheWrite && fiveMinutes == tokens.CacheWrite - hourly;
                AddEvent(source, Hash(key), null, time.Value.UtcDateTime, SafeModel(StringAt(message, "model")),
                    tokens, false, false, knownSplit ? hourly : (long?)null);
            }

            private void ReadCodex(IDictionary<string, object> record, SourceIndex source)
            {
                string type = StringAt(record, "type");
                var payload = ObjectAt(record, "payload");
                if (type == "session_meta")
                {
                    string provider = StringAt(payload, "model_provider");
                    source.AlternateProvider = !String.IsNullOrEmpty(provider) && provider != "openai";
                    return;
                }
                if (type == "turn_context")
                {
                    source.Model = SafeModel(StringAt(payload, "model"));
                    return;
                }

                bool legacy = type == "event_msg" && StringAt(payload, "type") == "token_count";
                if (!legacy && type != "token_usage_record")
                    return;
                DateTimeOffset? time = Timestamp(record, "timestamp");
                if (!time.HasValue)
                    return;
                var info = ObjectAt(payload, "info");
                TokenCounts total = CodexTokens(legacy ? ObjectAt(info, "total_token_usage") : ObjectAt(payload, "thread_token_usage"));
                TokenCounts last = CodexTokens(legacy ? ObjectAt(info, "last_token_usage") : ObjectAt(payload, "usage"));
                if (legacy && total != null && total.Same(source.Total))
                    return;

                TokenCounts delta = total == null ? null : total.Since(source.Total);
                if (total != null)
                    source.Total = total;
                TokenCounts tokens = last ?? delta;
                if (time.Value.UtcDateTime < firstUtc.AddDays(-1))
                    return;
                if (tokens == null)
                {
                    source.Approximate |= total != null;
                    return;
                }
                if (legacy && delta != null && !delta.Same(tokens))
                    source.Approximate = true;

                string model = StringAt(payload, "model");
                string response = !legacy ? StringAt(payload, "response_id") : null;
                string mirror = total == null ? null : total.Signature();
                string key = !String.IsNullOrEmpty(response) ? "response|" + response
                    : String.Format(Invariant, "{0}|{1}|{2}|{3}", type, time.Value.UtcDateTime.Ticks, tokens.Signature(), mirror);
                AddEvent(source, Hash(key), mirror, time.Value.UtcDateTime,
                    String.IsNullOrEmpty(model) ? source.Model : SafeModel(model), tokens, legacy,
                    source.AlternateProvider || (last == null && legacy), null);
            }

            private static TokenCounts CodexTokens(IDictionary<string, object> usage)
            {
                if (usage == null)
                    return null;
                long inclusiveInput = NumberAt(usage, "input_tokens");
                long read = Math.Min(inclusiveInput, NumberAt(usage, "cached_input_tokens"));
                long write = Math.Min(inclusiveInput - read, NumberAt(usage, "cache_write_input_tokens"));
                long output = NumberAt(usage, "output_tokens");
                long reasoning = NumberAt(usage, "reasoning_output_tokens");
                long total = NumberAt(usage, "total_tokens");
                // Some old compatible providers reported reasoning outside output.
                if (reasoning > 0 && total > 0 && total - inclusiveInput - output == reasoning)
                    output += reasoning;
                return new TokenCounts { Input = inclusiveInput - read - write, Output = output, CacheRead = read, CacheWrite = write };
            }

            private static void AddEvent(SourceIndex source, string key, string mirror, DateTime time, string model,
                TokenCounts tokens, bool legacy, bool unpriced, long? hourWrites)
            {
                if (!tokens.Empty)
                    source.Events.Add(new IndexedUsage
                    {
                        Key = key, Mirror = mirror, UtcTicks = time.Ticks, Model = model, Tokens = tokens,
                        Legacy = legacy, Unpriced = unpriced, HourWrites = hourWrites
                    });
            }
        }
    }
}
