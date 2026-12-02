"""Tests for memory.py (self-learning phase 2, the memory store). Temp folders only: no network or GPU."""
import json
import os
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

import learning
import memory

from tests import ENGINE as HERE


class MemoryTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.folder = Path(self._tmp.name)
        self.addCleanup(self._tmp.cleanup)
        self.settings = dict(learning.DEFAULTS)

    def memory(self) -> "memory.Memory":
        mem = memory.Memory(self.folder)
        self.addCleanup(mem.close)
        return mem

    def test_add_search_edit_delete(self):
        mem = self.memory()
        a = mem.add("fact", "Sam lives in Leeds and works nights", "said so")
        b = mem.add("decision", "Use SQLite for the memory store", "it is in the standard library")
        self.assertIsInstance(a, int)
        self.assertEqual([i["text"] for i in mem.search("where does he live? Leeds", 5)],
                         ["Sam lives in Leeds and works nights"])
        mem.edit(a, "Sam lives in York")
        self.assertEqual(mem.search("Leeds", 5), [])
        found = mem.search("York", 5)
        self.assertEqual((found[0]["id"], found[0]["reason"]), (a, "said so"))
        mem.edit(b, "Use SQLite with FTS5 for the memory store", "built in")
        self.assertEqual(mem.search("FTS5", 5)[0]["reason"], "built in")
        mem.delete(a)
        self.assertEqual(mem.search("York", 5), [])
        self.assertEqual([i["id"] for i in mem.items()], [b])
        with self.assertRaises(ValueError):
            mem.add("mood", "tired today")
        with self.assertRaises(KeyError):
            mem.delete(a)

    def test_delete_bumps_version_and_item_is_gone_from_blocks(self):
        mem = self.memory()
        self.assertEqual(mem.version(), 0)
        pid = mem.add("preference", "Prefers answers in plain British English")
        mem.add("fact", "Owns a cat called Biscuit")
        self.assertEqual(mem.version(), 2)
        self.assertIn("British English", memory.about_block(mem, self.settings))
        self.assertIn("British English", memory.relevant_block(mem, "British English please", self.settings))
        mem.delete(pid)
        self.assertEqual(mem.version(), 3)
        self.assertNotIn("British English", memory.about_block(mem, self.settings))
        self.assertEqual(memory.relevant_block(mem, "British English please", self.settings), "")
        mem.close()
        reopened = self.memory()
        self.assertEqual(reopened.version(), 3)

    def test_copy_is_skipped(self):
        mem = self.memory()
        self.assertIsNotNone(mem.add("fact", "Sam has two monitors on his desk"))
        version = mem.version()
        self.assertIsNone(mem.add("fact", "sam has two monitors on his desk."))
        self.assertEqual((len(mem.items()), mem.version()), (1, version))

    def test_fts_syntax_in_query_is_literal(self):
        mem = self.memory()
        mem.add("fact", "alpha beta gamma")  # words of 3+ characters: shorter ones are no search term
        self.assertEqual(len(mem.search('"alpha OR beta*" NEAR(', 5)), 1)
        self.assertEqual(mem.search("?!... ()", 5), [])
        self.assertEqual(mem.search("", 5), [])

    def test_long_query_is_capped_and_still_finds(self):
        mem = self.memory()
        mem.add("decision", "Use SQLite for the memory store")
        query = "SQLite " + " ".join(f"word{i}" for i in range(5000))
        start = time.perf_counter()
        found = mem.search(query, 5)
        self.assertLess(time.perf_counter() - start, 1.0)
        self.assertEqual([i["text"] for i in found], ["Use SQLite for the memory store"])
        mem.add("fact", "Sam keeps bees")  # its only word sits past the first search_max_terms terms: not searched
        self.assertEqual(mem.search(query + " bees", 5)[0]["text"], "Use SQLite for the memory store")
        self.assertEqual(len(mem.search(query + " bees", 5)), 1)

    def test_about_block_respects_char_cap(self):
        mem = self.memory()
        self.assertEqual(memory.about_block(mem, self.settings), "")
        for n in range(40):
            mem.add("fact", f"Numbered fact {n} item{n} " + "x" * n)
        mem.add("decision", "Decisions are not in the about block")
        settings = {**self.settings, "memory_block_chars": 200}
        block = memory.about_block(mem, settings)
        self.assertTrue(block.startswith("ABOUT THE USER"))
        self.assertLessEqual(len(block), 200)
        self.assertIn("item39", block)
        self.assertNotIn("item0 ", block)
        self.assertNotIn("Decisions", block)

    def test_extractor_garbage_saves_nothing(self):
        mem = self.memory()
        for reply in ("no json here", "[1, {", '{"kind": "fact"}', '[{"kind": "mood", "text": "sad"}, {"kind": "fact"},'
                      ' {"kind": "fact", "text": "  "}, "loose string", 3]'):
            self.assertEqual(memory.save_extracted(mem, memory.parse_extracted(reply)), 0, reply)
        self.assertEqual(mem.items(), [])
        good = memory.parse_extracted('Sure: [1, 2] then [{"kind": "decision", "text": "Ship on Friday", '
                                      '"reason": "the client asked"}]')
        self.assertEqual(good, [{"kind": "decision", "text": "Ship on Friday", "reason": "the client asked"}])

    def test_extractor_skips_reworded_copy(self):
        mem = self.memory()
        mem.add("preference", "The user prefers short answers without bullet points")
        items = memory.parse_extracted('[{"kind": "preference", "text": "User prefers short answers without bullet '
                                       'points"}, {"kind": "fact", "text": "Uses Windows 11 at home"}]')
        self.assertEqual(memory.save_extracted(mem, items), 1)
        self.assertEqual(len(mem.items()), 2)

    def test_cli_round_trip(self):
        env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}

        def run(*args):
            done = subprocess.run([sys.executable, str(HERE / "memory.py"), str(self.folder), *args],
                                  capture_output=True, text=True, cwd=str(self.folder), env=env, timeout=60)
            return done.returncode, done.stdout.strip().splitlines()

        code, out = run("add", "fact", "Likes", "strong", "tea")
        self.assertEqual(code, 0)
        new_id = json.loads(out[0])["id"]
        self.assertEqual(json.loads(run("add", "fact", "likes strong tea")[1][0]), {"id": None})
        self.assertEqual(json.loads(run("edit", str(new_id), "Likes", "green", "tea")[1][0]), {"ok": True, "version": 2})
        listed = json.loads(run("list")[1][0])
        self.assertEqual(([i["text"] for i in listed["items"]], listed["version"]), (["Likes green tea"], 2))
        self.assertEqual(json.loads(run("delete", str(new_id))[1][0]), {"ok": True, "version": 3})
        for bad in (("delete", "999"), ("add", "mood", "x"), ("frobnicate",), ("edit", "x", "y")):
            code, out = run(*bad)
            self.assertEqual(code, 1, bad)
            self.assertEqual(len(out), 1, bad)
            self.assertTrue(out[0].startswith("ERROR: "), bad)


if __name__ == "__main__":
    unittest.main()
