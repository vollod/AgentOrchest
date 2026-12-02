"""Self-learning, phase 2: the memory store. What the user has said about themselves, kept so the model can be told.

<folder>/memory.db holds items (fact | preference | decision | wording), an FTS5 index over them and a meta table.
Every add, edit and delete bumps memory_version in meta, so a personal LoRA trained on an older version is out of date.
Standard library only.

CLI: python memory.py <folder> list | add <kind> <text> | edit <id> <text> | delete <id>
"""
from __future__ import annotations

import json
import sqlite3
import sys
import time
from pathlib import Path

import learning
from learning import _jaccard, _words

KINDS = ("fact", "preference", "decision", "wording")

EXTRACT_PROMPT = """You keep a long-term memory about the user. Below is the user's last message. Pick out only durable things worth remembering in later conversations:
- fact: something true about the user (who they are, what they have, where they work, what they work on).
- preference: how the user likes things done.
- decision: a choice the user made; keep the reason the user gave, in their words.
- wording: a short verbatim sample of how the user writes (their phrasing, copied exactly).
Nothing transient (today's mood, the current question, one-off tasks) and nothing about the assistant.
Reply with ONLY a JSON array, no other text:
[{"kind": "fact|preference|decision|wording", "text": "...", "reason": "..."}]
Reply [] when there is nothing durable. The user's message follows.
"""


class Memory:
    """Items the user would want remembered, searchable with FTS5."""

    COLUMNS = ("id", "kind", "text", "reason", "created", "updated")

    def __init__(self, folder: Path):
        self.settings = learning.load_settings(folder)
        self.db = sqlite3.connect(str(Path(folder) / "memory.db"))
        self.db.executescript("""
            CREATE TABLE IF NOT EXISTS items (id INTEGER PRIMARY KEY, kind TEXT, text TEXT, reason TEXT, created REAL,
                updated REAL);
            CREATE VIRTUAL TABLE IF NOT EXISTS items_fts USING fts5(text, reason);
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT);""")
        self.db.commit()

    def close(self) -> None:
        self.db.close()

    def version(self) -> int:
        row = self.db.execute("SELECT value FROM meta WHERE key = 'memory_version'").fetchone()
        return int(row[0]) if row else 0

    def _bump(self) -> None:
        self.db.execute("INSERT OR REPLACE INTO meta VALUES ('memory_version', ?)", (str(self.version() + 1),))

    def _get(self, item_id: int) -> dict:
        row = self.db.execute("SELECT * FROM items WHERE id = ?", (item_id,)).fetchone()
        if row is None:
            raise KeyError(f"no memory item {item_id}")
        return dict(zip(self.COLUMNS, row))

    def items(self) -> list[dict]:
        return [dict(zip(self.COLUMNS, r)) for r in self.db.execute("SELECT * FROM items ORDER BY id")]

    def add(self, kind: str, text: str, reason: str = "") -> int | None:
        """The new item's id, or None when it copies an existing item (word Jaccard >= memory_dup_jaccard)."""
        text = text.strip()
        if kind not in KINDS:
            raise ValueError(f"kind must be one of {', '.join(KINDS)}, not {kind!r}")
        if not text:
            raise ValueError("empty text")
        words = _words(text)
        # ponytail: scans every item; an FTS prefilter if the store ever holds many thousands
        if any(_jaccard(words, _words(t)) >= self.settings["memory_dup_jaccard"]
               for (t,) in self.db.execute("SELECT text FROM items")):
            return None
        now = time.time()
        item_id = self.db.execute("INSERT INTO items (kind, text, reason, created, updated) VALUES (?, ?, ?, ?, ?)",
                                  (kind, text, reason, now, now)).lastrowid
        self.db.execute("INSERT INTO items_fts (rowid, text, reason) VALUES (?, ?, ?)", (item_id, text, reason))
        self._bump()
        self.db.commit()
        return item_id

    def edit(self, item_id: int, text: str, reason: str | None = None) -> None:
        """Replace an item's text (and its reason, unless reason is None)."""
        text = text.strip()
        if not text:
            raise ValueError("empty text")
        reason = self._get(item_id)["reason"] if reason is None else reason
        self.db.execute("UPDATE items SET text = ?, reason = ?, updated = ? WHERE id = ?",
                        (text, reason, time.time(), item_id))
        self.db.execute("UPDATE items_fts SET text = ?, reason = ? WHERE rowid = ?", (text, reason, item_id))
        self._bump()
        self.db.commit()

    def delete(self, item_id: int) -> None:
        self._get(item_id)
        self.db.execute("DELETE FROM items WHERE id = ?", (item_id,))
        self.db.execute("DELETE FROM items_fts WHERE rowid = ?", (item_id,))
        self._bump()
        self.db.commit()

    def search(self, query: str, limit: int) -> list[dict]:
        """Items matching any search term of query (learning.search_terms), best first. Each word is quoted, so FTS
        syntax in query is literal."""
        words = learning.search_terms(query, self.settings)
        if not words:
            return []
        match = " OR ".join(f'"{w}"' for w in words)
        cols = ", ".join("items." + c for c in self.COLUMNS)
        rows = self.db.execute(f"SELECT {cols} FROM items_fts JOIN items ON items.id = items_fts.rowid "
                               "WHERE items_fts MATCH ? ORDER BY rank LIMIT ?", (match, limit))
        return [dict(zip(self.COLUMNS, r)) for r in rows]


def about_block(mem: Memory, settings: dict) -> str:
    """ABOUT THE USER: the newest preference and fact items, at most memory_block_chars in all; "" when none."""
    block = ""
    for item in sorted((i for i in mem.items() if i["kind"] in ("preference", "fact")),
                       key=lambda i: (i["updated"], i["id"]), reverse=True):
        longer = (block or "ABOUT THE USER") + "\n- " + item["text"]
        if len(longer) > settings["memory_block_chars"]:
            break
        block = longer
    return block


def relevant_block(mem: Memory, query: str, settings: dict) -> str:
    """RELEVANT MEMORY: the top memory_lookup items matching query; "" when none."""
    found = mem.search(query, settings["memory_lookup"])
    lines = [f"- ({i['kind']}) {i['text']}" + (f" (reason: {i['reason']})" if i["reason"] else "") for i in found]
    return "\n".join(["RELEVANT MEMORY", *lines]) if lines else ""


def parse_extracted(reply: str) -> list[dict]:
    """The last JSON array in reply, keeping entries with a known kind and non-empty text; [] when there is none."""
    decoder, last, pos = json.JSONDecoder(), None, 0
    while (pos := reply.find("[", pos)) != -1:
        try:
            value, end = decoder.raw_decode(reply, pos)
        except ValueError:
            pos += 1
            continue
        if isinstance(value, list):
            last = value
        pos = end
    kept = []
    for entry in last or []:
        if (isinstance(entry, dict) and entry.get("kind") in KINDS and isinstance(entry.get("text"), str)
                and entry["text"].strip()):
            reason = entry.get("reason")
            kept.append({"kind": entry["kind"], "text": entry["text"].strip(),
                         "reason": reason if isinstance(reason, str) else ""})
    return kept


def save_extracted(mem: Memory, items: list[dict]) -> int:
    """Adds each item; how many were saved (copies are skipped)."""
    return sum(mem.add(i["kind"], i["text"], i.get("reason", "")) is not None for i in items)


def _cli(argv: list[str]) -> dict:
    if len(argv) < 2:
        raise ValueError("usage: python memory.py <folder> list | add <kind> <text> | edit <id> <text> | delete <id>")
    mem = Memory(Path(argv[0]))
    try:
        command, args = argv[1], argv[2:]
        if command == "list" and not args:
            return {"items": mem.items(), "version": mem.version()}
        if command == "add" and len(args) >= 2:
            return {"id": mem.add(args[0], " ".join(args[1:]))}
        if command == "edit" and len(args) >= 2:
            mem.edit(int(args[0]), " ".join(args[1:]))
            return {"ok": True, "version": mem.version()}
        if command == "delete" and len(args) == 1:
            mem.delete(int(args[0]))
            return {"ok": True, "version": mem.version()}
        raise ValueError(f"unknown command or wrong arguments: {' '.join(argv[1:])}")
    finally:
        mem.close()


if __name__ == "__main__":
    try:
        print(json.dumps(_cli(sys.argv[1:])))
    except (ValueError, KeyError, OSError, sqlite3.Error) as e:
        print(f"ERROR: {e.args[0] if isinstance(e, KeyError) else e}")
        sys.exit(1)
