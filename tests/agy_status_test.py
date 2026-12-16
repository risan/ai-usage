"""Run on Windows with python tests/agy_status_test.py."""

from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
import json
import os
from pathlib import Path
import struct
import subprocess
import tempfile
import time
import unittest


ROOT = Path(__file__).resolve().parents[1]
SESSION = "synthetic/../conversation"
MODEL = "Gemini 4 Argon (Medium)"


def payload(input_tokens=0, output_tokens=0, model=MODEL):
    return {
        "conversation_id": SESSION,
        "model": {"id": model},
        "context_window": {
            "total_input_tokens": input_tokens,
            "total_output_tokens": output_tokens,
        },
    }


class AgyStatusTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        build = tempfile.TemporaryDirectory()
        cls.addClassCleanup(build.cleanup)
        directory = Path(build.name)
        main = directory / "main.c"
        main.write_text(
            '#include <windows.h>\n#include "agy.h"\n'
            'int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR args, int show) {\n'
            '    (void)instance; (void)previous; (void)args; (void)show;\n'
            '    return agy_status();\n}\n',
            encoding="ascii",
        )
        cls.exe = directory / "agy-status.exe"
        subprocess.run(
            [
                str(ROOT / ".tools/ziglang/zig.exe"), "cc", "-target", "x86_64-windows-gnu",
                "-std=c99", "-municode", "-mwindows", "-Os", "-Wall", "-Wextra", "-Werror",
                "-Wno-unused-command-line-argument", "-Wl,--subsystem,windows",
                "-I", str(ROOT / "native"), str(main), str(ROOT / "native/agy.c"),
                "-lkernel32", "-ladvapi32", "-o", str(cls.exe),
            ],
            cwd=directory,
            check=True,
        )
        image = cls.exe.read_bytes()
        pe_offset = struct.unpack_from("<I", image, 0x3C)[0]
        subsystem = struct.unpack_from("<H", image, pe_offset + 24 + 68)[0]
        if subsystem != 2:
            raise RuntimeError("Expected a Windows GUI subsystem executable")

    def setUp(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        self.env = dict(os.environ, LOCALAPPDATA=data.name)
        self.output_dir = Path(data.name) / "AiUsage" / "agy"
        self.log = self.output_dir / (sha256(SESSION.encode()).hexdigest() + ".tsv")

    def run_status(self, data):
        if isinstance(data, dict):
            data = json.dumps(data, ensure_ascii=False).encode("utf-8")
        result = subprocess.run(
            [str(self.exe), "--agy-status"], input=data, capture_output=True,
            env=self.env, check=True, timeout=5,
        )
        self.assertEqual(result.stderr, b"")
        return result.stdout

    def rows(self):
        data = self.log.read_bytes()
        self.assertTrue(data.endswith(b"\n"))
        rows = []
        for line in data[:-1].decode("utf-8").split("\n"):
            utc, tokens_in, tokens_out, model = line.split("\t")
            self.assertLessEqual(abs(int(utc) - int(time.time())), 10)
            rows.append((int(tokens_in), int(tokens_out), model))
        return rows

    def test_initial_sample_aliases_changes_and_privacy(self):
        initial = payload()
        initial.update(
            session_id=SESSION,
            conversation_title='{"total_input_tokens":9000,"id":"title"}',
            workspace={"project_dir": "secret path"},
            quota={"secret bucket": {"remaining_amount": 12}},
        )
        self.assertEqual(self.run_status(initial), b"AGY tokens 0 in / 0 out\n")
        modified = self.log.stat().st_mtime_ns
        legacy = payload()
        legacy["session_id"] = legacy.pop("conversation_id")
        self.run_status(legacy)
        self.assertEqual(self.log.stat().st_mtime_ns, modified)
        self.run_status(payload(123, 7))
        self.run_status(payload(123, 7, "Gemini \u2728"))
        self.run_status(payload(123, 8, "bad\tline\nmodel"))
        self.assertEqual(self.rows(), [
            (0, 0, MODEL), (123, 7, MODEL), (123, 7, "Gemini \u2728"), (123, 8, "unknown"),
        ])
        self.assertEqual(list(self.output_dir.iterdir()), [self.log])

    def test_strict_structure_and_bounded_input(self):
        valid = json.dumps(payload()).encode()
        for data in [
            valid[:-1], valid + b"{}", b"[" + valid + b"]",
            b" " * (64 * 1024) + valid,
            valid[:-1] + b',"nested":' + b"[" * 33 + b"0" + b"]" * 33 + b"}",
            valid.replace(b"0,", b"01,", 1),
            valid.replace(b"0,", b"1e,", 1),
            valid.replace(b"0,", b"1.0,", 1),
            valid.replace(b"0,", b"-1,", 1),
            valid.replace(b"0,", b"9223372036854775808,", 1),
            valid.replace(b"0,", b'"8",', 1),
            valid.replace(b"0,", b"null,", 1),
            valid.replace(b'{"conversation_id":', b'{"conversation_id":"dupe","conversation_id":'),
            valid.replace(b"Gemini", b"\xff"),
            valid.replace(b"Gemini", b"\\ud800"),
            dict(payload(), conversation_id="", session_id=""),
            dict(payload(), session_id="conflicting-alias"),
            dict(payload(), context_window={"nested": payload()["context_window"]}),
            {"nested": payload(), "conversation_title": valid.decode()},
        ]:
            with self.subTest(data=data[:200] if isinstance(data, bytes) else data):
                self.assertEqual(self.run_status(data), b"")
                self.assertFalse(self.output_dir.exists())

    def test_decoded_keys_and_model(self):
        data = (
            br'{"convers\u0061tion_id":"synthetic\/../conversation",'
            br'"model":{"display_name":"decoy","\u0069d":"Gemini \ud83d\ude80"},'
            br'"context_window":{"current_usage":{"total_output_tokens":100},'
            br'"total_input_tokens":9223372036854775807,"total_output_tokens":1}}'
        )
        data += b" " * (64 * 1024 - len(data))
        self.run_status(data)
        self.assertEqual(self.rows(), [(9223372036854775807, 1, "Gemini \U0001f680")])

    def test_concurrent_writers_and_incomplete_append(self):
        with ThreadPoolExecutor(max_workers=12) as pool:
            list(pool.map(self.run_status, [payload(10, 2)] * 24))
        self.assertEqual(self.rows(), [(10, 2, MODEL)])
        with self.log.open("ab") as log:
            log.write(b"1234\t11\t")
        self.run_status(payload(11, 3))
        self.assertEqual(self.rows(), [(10, 2, MODEL), (11, 3, MODEL)])

    def test_optional_cost_and_duplicate_suppression(self):
        start = json.dumps(payload(12, 4)).encode()[:-1]
        for cost in (
            b', "quota":{"cost":{"total_usd":99}}, "cost":{"subagents_usd":4}}',
            b', "cost":{"total_usd":null}}',
            b', "cost":{"total_usd":"0.125"}}',
            b', "cost":{"total_usd":-0.125}}',
            b', "cost":{"total_usd":-1e-1000}}',
            b', "cost":{"total_usd":1e999}}',
            b', "cost":{"total_usd":0.125,"subagents_usd":4}}',
            b', "cost":{"total_usd":1.25e-1,"subagents_usd":9}}',
            b', "cost":{"total_usd":0.25}}',
            b', "cost":{"total_usd":-0.0e99}}',
            b', "cost":{"total_usd":0}}',
        ):
            self.assertEqual(self.run_status(start + cost), b"AGY tokens 12 in / 4 out\n")
        self.assertEqual(
            [line.split(b"\t", 1)[1] for line in self.log.read_bytes().splitlines()],
            [
                b"12\t4\tGemini 4 Argon (Medium)",
                b"12\t4\tGemini 4 Argon (Medium)\t0.125",
                b"12\t4\tGemini 4 Argon (Medium)\t0.25",
                b"12\t4\tGemini 4 Argon (Medium)\t0",
            ],
        )


if __name__ == "__main__":
    unittest.main()
