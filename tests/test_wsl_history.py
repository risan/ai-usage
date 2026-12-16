"""Run with Python 3 inside WSL."""

import datetime as dt
import json
import os
from pathlib import Path
import runpy
import sqlite3
import tempfile
import unittest


COLLECT = runpy.run_path(str(Path(__file__).resolve().parents[1] / "tools" / "wsl_history.py"))[
    "collect"
]


class CollectorTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.home = Path(temp.name)
        self.cache = sqlite3.connect(":memory:")
        self.addCleanup(self.cache.close)
        self.now = dt.datetime.now().astimezone()
        self.stamp = self.now.isoformat()

    def write(self, relative, records):
        path = self.home / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(b"".join(json.dumps(record).encode() + b"\n" for record in records))
        return path

    def rows(self):
        return json.loads(COLLECT(self.cache, self.home))["Rows"]

    def test_codex_totals_forks_and_mirrored_records(self):
        def count(timestamp, ordinal, cumulative, last):
            return {
                "timestamp": timestamp, "ordinal": ordinal, "type": "event_msg",
                "payload": {"type": "token_count", "info": {
                    "total_token_usage": cumulative, "last_token_usage": last,
                    "last_usage_includes_reasoning": True,
                }},
            }

        model = {"type": "turn_context", "payload": {"model": "gpt-test"}}
        usage = {
            "input_tokens": 272001, "output_tokens": 100, "cached_input_tokens": 200000,
            "cache_write_input_tokens": 30000, "reasoning_output_tokens": 40,
        }
        first = count(self.stamp, 2, usage, usage)
        repeated = count(self.stamp, 3, usage, usage)
        mirrored = {**first, "type": "token_usage_record"}
        self.write(".codex/sessions/parent.jsonl", [model, first, repeated, mirrored])
        boundary = {"type": "session_meta", "payload": {"subagent_history_start_ordinal": 3}}
        self.write(".codex/sessions/fork.jsonl", [boundary, model, first, repeated])
        rows = self.rows()
        self.assertEqual(len(rows), 1)
        self.assertEqual(
            tuple(rows[0][field] for field in ("Input", "Output", "CacheRead", "CacheWrite")),
            (42001, 100, 200000, 30000),
        )
        self.assertIs(rows[0]["LongPrompt"], True)

    def test_claude_duplicates_partial_append_and_rewrite(self):
        def assistant(message_id, output, timestamp=None):
            return {
                "type": "assistant", "timestamp": timestamp or self.stamp,
                "message": {"role": "assistant", "id": message_id, "model": "claude-test",
                            "usage": {"input_tokens": 5, "output_tokens": output,
                                      "cache_read_input_tokens": 100000,
                                      "cache_creation_input_tokens": 40,
                                      "cache_creation": {"ephemeral_1h_input_tokens": 25}}},
            }

        path = self.write(".claude/projects/chat.jsonl", [assistant("one", 3)])
        other = self.write(".claude/projects/fork.jsonl", [
            assistant("one", 8), assistant("old", 99, (self.now - dt.timedelta(days=30)).isoformat()),
        ])
        os.symlink(other, path.with_name("mirror.jsonl"))
        self.assertEqual(self.rows()[0]["Output"], 8)
        unchanged = self.cache.total_changes
        self.assertEqual(self.rows()[0]["Output"], 8)
        self.assertEqual(self.cache.total_changes, unchanged)
        partial = json.dumps(assistant("two", 10)).encode()
        with path.open("ab") as stream:
            stream.write(partial[:-1])
        self.assertEqual(self.rows()[0]["Output"], 8)
        with path.open("ab") as stream:
            stream.write(partial[-1:] + b"\n")
        row, = self.rows()
        self.assertEqual((row["Output"], row["CacheWrite"], row["HourWrites"]), (18, 80, 50))
        self.assertIs(row["LongPrompt"], True)
        self.write(".claude/projects/chat.jsonl", [assistant("three", 4)])
        self.assertEqual(self.rows()[0]["Output"], 12)

    def test_deepseek_hours_open_code_migration_and_reasoning(self):
        path = self.home / ".local/share/opencode/opencode.db"
        path.parent.mkdir(parents=True)
        created = int(self.now.timestamp()) // 3600 * 3600 * 1000
        with sqlite3.connect(path) as source:
            source.executescript("""
                CREATE TABLE session_message (id TEXT, type TEXT, time_created INTEGER, data TEXT);
                CREATE TABLE message (id TEXT, time_created INTEGER, data TEXT);
            """)
            usage = {"input": 5, "output": 10, "reasoning": 7, "cache": {"read": 40, "write": 3}}
            message = {"model": {"providerID": "deepseek", "id": "deepseek-test"}, "tokens": usage}
            source.execute("INSERT INTO session_message VALUES (?,?,?,?)",
                           ("same-id", "assistant", created - 1, json.dumps(message)))
            legacy = {"role": "assistant", "providerID": "deepseek", "modelID": "deepseek-test",
                      "tokens": usage}
            source.execute("INSERT INTO message VALUES (?,?,?)",
                           ("same-id", created - 1, json.dumps(legacy)))
        self.write(".omp/agent/sessions/chat.jsonl", [{
            "type": "message", "timestamp": self.stamp, "id": "entry",
            "message": {"role": "assistant", "provider": "deepseek", "model": "deepseek-test",
                        "timestamp": created, "usage": {"input": 5, "output": 10, "cacheRead": 40,
                                                       "cacheWrite": 3, "reasoningTokens": 7,
                                                       "totalTokens": 58}},
        }])
        latest, earlier = sorted(self.rows(), key=lambda row: row["UtcHour"], reverse=True)
        self.assertEqual(latest["UtcHour"], created // 1000)
        self.assertEqual(earlier["UtcHour"], created // 1000 - 3600)
        self.assertEqual((latest["Output"], earlier["Output"]), (10, 17))
        self.assertEqual((latest["CacheRead"], earlier["CacheRead"]), (40, 40))


if __name__ == "__main__":
    unittest.main()
