"""Tests for builds.py (self-learning phase 3: the builds store and the live pointer). Temp folders only."""
import contextlib
import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
import unittest.mock
from pathlib import Path

import builds
import learning


class BuildsTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder = Path(tmp.name)
        self.profile = learning.load_profile(self.folder, learning.load_settings(self.folder))
        self.store = builds.Builds(self.folder, self.profile)
        self.root = self.folder / "builds" / "gemma-4-e2b"

    def make(self, night: int = 1, ready: bool = True) -> str:
        build_id, path = self.store.stage(night)
        (path / "adapter.gguf").write_bytes(b"adapter " + build_id.encode())
        if ready:
            self.store.ready(build_id, {"exam": {"hidden": 50}, "night": night})
        return build_id

    def live_id(self):
        live = self.store.live()
        return live["build_id"] if live else None

    def test_promote_and_rollback(self):
        a, b = self.make(1), self.make(2)
        self.assertIsNone(self.store.live())  # nothing promoted: the base GGUF alone
        self.store.promote(a)
        self.assertEqual(self.live_id(), a)
        self.store.promote(b)
        live = self.store.live()
        self.assertEqual((live["build_id"], live["parent"]), (b, a))
        self.assertEqual(live["adapter"], str(self.root / b / "adapter.gguf"))
        self.assertEqual(json.loads((self.root / "live.json").read_text(encoding="utf-8"))["history"], [a, None])
        self.store.rollback()
        self.assertEqual(self.live_id(), a)
        self.store.rollback()  # a was promoted over the base: its parent is the base
        self.assertIsNone(self.store.live())
        self.store.rollback(b)
        self.assertEqual(self.live_id(), b)
        self.store.rollback(None)
        self.assertIsNone(self.store.live())
        self.assertEqual([(x["build_id"], x["live"]) for x in self.store.list()], [(b, False), (a, False)])

    def test_prune_keeps_live_and_parent(self):
        old_staging = self.make(ready=False)
        ids = [self.make(n) for n in range(8)]
        new_staging = self.make(ready=False)
        self.store.promote(ids[1])
        self.store.promote(ids[0])  # live is the oldest build, its parent the second oldest
        removed = self.store.prune(5)
        self.assertEqual(sorted(removed), sorted([ids[2], old_staging]))
        self.assertEqual([x["build_id"] for x in self.store.list()], [new_staging, *ids[3:][::-1], ids[1], ids[0]])
        self.assertEqual(self.live_id(), ids[0])
        self.assertTrue(self.store.is_ready(ids[1]))

    def test_rejected_builds_take_no_keep_places(self):
        a, b = self.make(1), self.make(2)
        self.store.promote(a)
        self.store.promote(b)
        rejected = []
        for n in range(3, 6):
            build_id = self.make(n, ready=False)
            self.store.reject(build_id, {"night": n, "gate": {"verdict": "rejected"}})
            rejected.append(build_id)
        c = self.make(6)
        self.store.promote(c)
        self.assertEqual(sorted(self.store.prune(3)), sorted(rejected[:2]))  # the newest rejected one stays
        newest = rejected[2]
        self.assertFalse((self.root / newest / "adapter.gguf").exists())
        self.assertFalse(self.store.is_ready(newest))
        with self.assertRaises(ValueError):
            self.store.promote(newest)
        listed = {x["build_id"]: x for x in self.store.list()}
        self.assertEqual((listed[newest]["rejected"], listed[newest]["ready"], listed[newest]["gate"]["verdict"]),
                         (True, False, "rejected"))
        self.store.rollback()
        self.store.rollback()  # two steps back: a is still there
        self.assertEqual(self.live_id(), a)

    def test_partial_build_without_ready_is_never_loaded(self):
        good = self.make(1)
        partial = self.make(2, ready=False)
        self.assertFalse(self.store.is_ready(partial))
        with self.assertRaises(ValueError):
            self.store.promote(partial)
        with self.assertRaises(ValueError):
            self.store.rollback(partial)
        build_id, path = self.store.stage(3)
        with self.assertRaises(ValueError):  # no adapter.gguf: never marked ready
            self.store.ready(build_id, {})
        self.assertFalse((path / "READY").exists())
        self.store.promote(good)
        (self.root / "live.json").write_text(json.dumps({"build": partial, "changed": "", "history": []}), encoding="utf-8")
        report = io.StringIO()
        with contextlib.redirect_stderr(report):
            self.assertIsNone(self.store.live())
        self.assertIn(partial, report.getvalue())
        settings = learning.load_settings(self.folder)
        with self.assertRaises(ValueError):
            learning.student_role(self.profile, settings, live_adapter=str(self.root / partial / "adapter.gguf"))

    def test_live_json_write_is_atomic(self):
        a, b = self.make(1), self.make(2)
        self.store.promote(a)
        before = (self.root / "live.json").read_bytes()
        real = os.replace

        def failing(src, dst):
            if Path(dst).name == "live.json":
                raise OSError("disk full")
            return real(src, dst)

        with unittest.mock.patch("builds.os.replace", failing), self.assertRaises(OSError):
            self.store.promote(b)
        self.assertEqual((self.root / "live.json").read_bytes(), before)
        self.store.promote(b)
        self.assertEqual(sorted(p.name for p in self.root.iterdir()), sorted([a, b, "live.json"]))
        self.assertEqual(sorted(p.name for p in (self.root / b).iterdir()), ["READY", "adapter.gguf", "manifest.json"])

    def test_student_role_serves_live_adapter(self):
        settings = learning.load_settings(self.folder)
        base = learning.student_role(self.profile, settings)
        self.assertEqual(base["auto_load"]["llama_extra_args"], ["--flash-attn", "on"])
        self.assertEqual(learning.student_role(self.profile, settings, live_adapter=None), base)
        a = self.make(1)
        self.store.promote(a)
        adapter = self.store.live()["adapter"]
        role = learning.student_role(self.profile, settings, live_adapter=adapter)
        self.assertEqual(role["auto_load"]["llama_extra_args"], ["--flash-attn", "on", "--lora", adapter])
        self.assertEqual({**role["auto_load"], "llama_extra_args": None}, {**base["auto_load"], "llama_extra_args": None})
        self.assertEqual(learning.student_role(dict(self.profile, adapter=adapter), settings), role)
        gguf = self.folder / "student.gguf"
        gguf.write_bytes(b"base")
        self.assertEqual(learning.build_id(dict(self.profile, gguf=str(gguf)), adapter)["build_id"], a)
        self.assertEqual(learning.build_id(dict(self.profile, gguf=str(gguf)))["build_id"], None)

    def test_cli_round_trip(self):
        a, b = self.make(1), self.make(2)

        def cli(*args):
            run = subprocess.run([sys.executable, builds.__file__, str(self.folder), *args],
                                 capture_output=True, text=True, timeout=60)
            self.assertEqual(len(run.stdout.splitlines()), 1, run.stdout + run.stderr)
            out = run.stdout.strip()
            return run.returncode, (json.loads(out) if run.returncode == 0 else out)

        code, listed = cli("list")
        self.assertEqual((code, listed["live"], [x["build_id"] for x in listed["builds"]]), (0, None, [b, a]))
        self.assertEqual(cli("promote", a)[1]["build"], a)
        self.assertEqual(cli("promote", b)[1]["build"], b)
        self.assertEqual(cli("rollback")[1]["build"], a)
        self.assertEqual(cli("rollback", b)[1]["build"], b)
        self.assertEqual(cli("rollback", "base")[1]["build"], None)
        self.assertIsNone(self.store.live())
        for bad in (("promote", "20990101-000000-n1"), ("promote", "..\\x"), ("frobnicate",), ()):
            code, out = cli(*bad)
            self.assertEqual(code, 1, bad)
            self.assertTrue(out.startswith("ERROR: "), out)


if __name__ == "__main__":
    unittest.main()
