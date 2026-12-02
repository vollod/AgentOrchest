"""Install the training runtime (the Learning page's "Install training runtime" button). Standard library only.

    python trainer/install_runtime.py <learning>\\trainer-env [--dry-run]

Makes a Python 3.12 venv at <env> (py -3.12 -m venv), pip-installs Phase 0's pins (torch cu128, Unsloth, transformers,
TRL), extracts convert_lora_to_gguf.py, convert_hf_to_gguf.py and gguf-py from llama.cpp's source zip at tag b12686 into
<env>\\llama.cpp and pip-installs gguf-py from there. On success it writes trainer_python and trainer_llama_cpp into the
learning folder's settings.json (<env>'s parent), keeping every other key. About 3.5 GB, mostly torch.
--dry-run prints the plan and downloads nothing. Progress goes to stdout; the last line is one JSON object, or "ERROR: ...".
"""
from __future__ import annotations

import json
import shutil
import subprocess
import sys
import tempfile
import urllib.request
import zipfile
from pathlib import Path

LLAMA_TAG = "b12686"
LLAMA_ZIP = f"https://github.com/ggml-org/llama.cpp/archive/refs/tags/{LLAMA_TAG}.zip"
TORCH_INDEX = "https://download.pytorch.org/whl/cu128"
TORCH = ["torch==2.11.0", "torchvision"]  # as Phase 0 measured (trainer/README.md)
PACKAGES = ["unsloth==2026.11.12", "transformers==5.17.0", "trl==1.15.0", "sentencepiece", "protobuf"]
WANTED = ("convert_lora_to_gguf.py", "convert_hf_to_gguf.py", "gguf-py/", "conversion/")  # b12686's converter imports conversion/


def plan(env: Path) -> list[tuple[str, list[str] | str]]:
    """The steps: (description, command), or "download" / "settings" for the steps done in this script."""
    python = str(env / "Scripts" / "python.exe")
    llama = env / "llama.cpp"
    return [
        (f"Create a Python 3.12 venv at {env}", ["py", "-3.12", "-m", "venv", str(env)]),
        (f"Install {' '.join(TORCH)} from {TORCH_INDEX}", [python, "-m", "pip", "install", *TORCH, "--index-url", TORCH_INDEX]),
        (f"Install {' '.join(PACKAGES)}", [python, "-m", "pip", "install", *PACKAGES]),
        (f"Download {LLAMA_ZIP} and extract {', '.join(WANTED)} into {llama}", "download"),
        ("Install gguf-py", [python, "-m", "pip", "install", "--no-deps", "-e", str(llama / "gguf-py")]),
        (f"Write trainer_python and trainer_llama_cpp into {env.parent / 'settings.json'}", "settings"),
    ]


def extract_llama(zip_path: Path, target: Path) -> None:
    """Only the WANTED files, with the zip's top folder (llama.cpp-<tag>/) stripped; nothing outside target."""
    target.mkdir(parents=True, exist_ok=True)
    root = target.resolve()
    with zipfile.ZipFile(zip_path) as archive:
        for member in archive.infolist():
            rest = member.filename.split("/", 1)[1] if "/" in member.filename else ""
            if member.is_dir() or not any(rest == w if not w.endswith("/") else rest.startswith(w) for w in WANTED):
                continue
            out = (root / rest).resolve()
            if root not in out.parents:
                raise ValueError(f"unsafe path in the llama.cpp zip: {member.filename}")
            out.parent.mkdir(parents=True, exist_ok=True)
            with archive.open(member) as src, open(out, "wb") as dst:
                shutil.copyfileobj(src, dst)
    missing = [w for w in WANTED if not (target / w).exists()]
    if missing:
        raise ValueError(f"the llama.cpp zip lacks {', '.join(missing)}")


def write_settings(path: Path, values: dict) -> None:
    """Read-modify-write: only these keys change."""
    settings = json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}
    settings.update(values)
    path.write_text(json.dumps(settings, indent=2), encoding="utf-8")


def install(env: Path) -> dict:
    llama = env / "llama.cpp"
    values = {"trainer_python": str(env / "Scripts" / "python.exe"), "trainer_llama_cpp": str(llama)}
    for description, command in plan(env):
        print(description, flush=True)
        if command == "download":
            with tempfile.TemporaryDirectory() as tmp:
                zip_path = Path(tmp) / f"llama.cpp-{LLAMA_TAG}.zip"
                urllib.request.urlretrieve(LLAMA_ZIP, zip_path)
                extract_llama(zip_path, llama)
        elif command == "settings":
            write_settings(env.parent / "settings.json", values)
        else:
            subprocess.run(command, check=True)
    return {"ok": True, **values}


def main(argv: list[str]) -> dict:
    args = [a for a in argv if a != "--dry-run"]
    if len(args) != 1 or args[0].startswith("-"):
        raise ValueError("usage: python trainer/install_runtime.py <env_folder> [--dry-run]")
    env = Path(args[0]).absolute()
    if "--dry-run" in argv:
        steps = []
        for description, command in plan(env):
            steps.append(description + (f": {subprocess.list2cmdline(command)}" if isinstance(command, list) else ""))
            print(steps[-1])
        return {"dry_run": True, "steps": steps}
    return install(env)


if __name__ == "__main__":
    try:
        print(json.dumps(main(sys.argv[1:])))
    except Exception as exc:
        print(f"ERROR: {exc}")
        sys.exit(1)
