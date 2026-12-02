"""Self-learning, phase 3: the student's builds and which one is live.

<learning>/builds/<student>/<build_id>/ holds adapter.gguf, manifest.json, train.log and READY, written last: a folder
without READY is a build still being made (or a failed one) and is never promoted or loaded; one the gate rejected keeps
its manifest and a REJECTED marker but no adapter. <student>/live.json names
the live build ({"build": id or null, "changed", "history"}); null is the base GGUF alone, which is always loadable.
Standard library only.
"""
from __future__ import annotations

import json
import os
import re
import shutil
import sys
import time
from datetime import datetime
from pathlib import Path

import learning

BUILD_ID = re.compile(r"\d{8}-\d{6}-n\d+")  # the stamp is unique per student, so ids sort oldest to newest


def slug(name: str) -> str:
    return re.sub(r"[^a-z0-9]+", "-", name.lower()).strip("-")


def _now() -> str:
    return datetime.now().isoformat(timespec="seconds")


def _write_json(path: Path, data: dict) -> None:
    """Write via a temp file and os.replace, so a reader sees the old file or the new one, never half of one."""
    tmp = path.with_name(path.name + ".tmp")
    try:
        tmp.write_text(json.dumps(data, indent=2), encoding="utf-8")
        os.replace(tmp, path)
    finally:
        tmp.unlink(missing_ok=True)


class Builds:
    def __init__(self, folder: Path, profile: dict):
        self.profile = profile
        self.root = Path(folder) / "builds" / slug(profile["name"])

    def _dir(self, build_id: str) -> Path:
        if not isinstance(build_id, str) or not BUILD_ID.fullmatch(build_id):
            raise ValueError(f"not a build id: {build_id!r}")
        return self.root / build_id

    def _ids(self) -> list[str]:
        """Every build folder, READY or not, newest first."""
        if not self.root.is_dir():
            return []
        return sorted((p.name for p in self.root.iterdir() if p.is_dir() and BUILD_ID.fullmatch(p.name)), reverse=True)

    def _state(self) -> dict:
        path = self.root / "live.json"
        return json.loads(path.read_text(encoding="utf-8")) if path.exists() else {"build": None, "changed": None,
                                                                                     "history": []}

    def _manifest(self, build_id: str) -> dict:
        return json.loads((self._dir(build_id) / "manifest.json").read_text(encoding="utf-8"))

    def stage(self, night: int) -> tuple[str, Path]:
        """A new, empty build folder (no READY). The id's stamp moves on a second until no build of this student has it."""
        self.root.mkdir(parents=True, exist_ok=True)
        stamps = {i[:15] for i in self._ids()}
        t = time.time()
        while datetime.fromtimestamp(t).strftime("%Y%m%d-%H%M%S") in stamps:
            t += 1
        build_id = f"{datetime.fromtimestamp(t).strftime('%Y%m%d-%H%M%S')}-n{int(night)}"
        path = self._dir(build_id)
        path.mkdir()
        return build_id, path

    def ready(self, build_id: str, manifest: dict) -> None:
        """Write manifest.json, then READY last. The adapter must already be in the folder."""
        path = self._dir(build_id)
        if not (path / "adapter.gguf").is_file():
            raise ValueError(f"build {build_id} has no adapter.gguf")
        _write_json(path / "manifest.json", {"created": _now(), "parent": None, **manifest, "build_id": build_id,
                                             "student": self.profile["name"]})
        _write_json(path / "READY", {"ready": _now()})

    def reject(self, build_id: str, manifest: dict) -> None:
        """A build the gate rejected: its manifest (with the gate's report) and REJECTED stay for diagnosis; its adapter
        goes, and with no READY it can never be promoted or loaded."""
        path = self._dir(build_id)
        _write_json(path / "manifest.json", {"created": _now(), "parent": None, **manifest, "build_id": build_id,
                                             "student": self.profile["name"]})
        _write_json(path / "REJECTED", {"rejected": _now()})
        (path / "adapter.gguf").unlink(missing_ok=True)

    def is_rejected(self, build_id: str) -> bool:
        return (self._dir(build_id) / "REJECTED").is_file()

    def is_ready(self, build_id: str) -> bool:
        path = self._dir(build_id)
        return all((path / name).is_file() for name in ("READY", "manifest.json", "adapter.gguf"))

    def live(self) -> dict | None:
        """The live build's manifest with its path and adapter, or None for the base GGUF. A live.json naming a build
        that is not READY is reported and served as the base: it is never loaded."""
        build_id = self._state().get("build")
        if build_id is None:
            return None
        if not (BUILD_ID.fullmatch(str(build_id)) and self.is_ready(build_id)):
            print(f"live.json names build {build_id}, which is not READY: serving the base GGUF", file=sys.stderr)
            return None
        path = self._dir(build_id)
        return {**self._manifest(build_id), "path": str(path), "adapter": str(path / "adapter.gguf")}

    def _set_live(self, build_id: str | None) -> dict:
        if build_id is not None and not self.is_ready(build_id):
            raise ValueError(f"build {build_id} is not READY")
        state = self._state()
        history = state.get("history", [])
        if state.get("build") != build_id:
            history = [state.get("build"), *history]
        state = {"build": build_id, "changed": _now(),
                 "history": [i for i in history if i is None or (self.root / str(i)).is_dir()]}
        _write_json(self.root / "live.json", state)
        return state

    def promote(self, build_id: str) -> dict:
        """Make a READY build live; its manifest records the build it replaced as its parent."""
        if not self.is_ready(build_id):
            raise ValueError(f"build {build_id} is not READY")
        previous = self._state().get("build")
        if previous != build_id:
            _write_json(self._dir(build_id) / "manifest.json", {**self._manifest(build_id), "parent": previous})
        return self._set_live(build_id)

    def rollback(self, to: str | None = "parent") -> dict:
        """Make the live build's parent live (the base when it has none), or a named READY build, or None: the base."""
        if to == "parent":
            live = self.live()
            to = live.get("parent") if live else None
        return self._set_live(to)

    def prune(self, keep: int) -> list[str]:
        """Delete all but the newest `keep` READY builds, always keeping the live build and its parent, all but the newest
        rejected build and all but the newest unfinished folder (both kept for diagnosis). Rejected and unfinished
        folders never take one of the `keep` places. Returns the deleted ids."""
        ids = self._ids()
        ready = [i for i in ids if self.is_ready(i)]
        rejected = [i for i in ids if i not in ready and self.is_rejected(i)]
        staging = [i for i in ids if i not in ready and i not in rejected]
        live = self._state().get("build")
        kept = set(ready[:max(keep, 0)]) | set(rejected[:1]) | set(staging[:1]) | {live}
        if live in ready:
            kept.add(self._manifest(live).get("parent"))
        removed = [i for i in ids if i not in kept]
        for build_id in removed:
            shutil.rmtree(self._dir(build_id))
        return removed

    def list(self) -> list[dict]:
        """Every build folder, newest first, with whether it is READY, rejected by the gate, and live."""
        live = self._state().get("build")
        out = []
        for build_id in self._ids():
            ready, rejected = self.is_ready(build_id), self.is_rejected(build_id)
            out.append({**(self._manifest(build_id) if ready or rejected else {"build_id": build_id}), "ready": ready,
                        "rejected": rejected, "live": ready and build_id == live})
        return out


# ---- command line (the launcher reads one JSON line back)

def main(argv: list[str]) -> object:
    if len(argv) < 2:
        raise ValueError("usage: python builds.py <learning_folder> list | rollback [build_id|base] | promote <build_id>")
    folder, command, rest = Path(argv[0]), argv[1], argv[2:]
    store = Builds(folder, learning.load_profile(folder, learning.load_settings(folder)))
    if command == "list" and not rest:
        live = store.live()
        return {"live": live["build_id"] if live else None, "builds": store.list()}
    if command == "rollback" and len(rest) <= 1:
        target = rest[0] if rest else "parent"
        return store.rollback(None if target == "base" else target)
    if command == "promote" and len(rest) == 1:
        return store.promote(rest[0])
    raise ValueError(f"unknown command or wrong arguments: {' '.join(argv[1:])}")


if __name__ == "__main__":
    try:
        print(json.dumps(main(sys.argv[1:])))
    except Exception as exc:
        print(f"ERROR: {exc}")
        sys.exit(1)
