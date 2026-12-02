"""The trainer contract (self-learning phase 3). Standard library only: the trainer itself runs in its own Python.

train() takes a student profile, a dataset file (JSONL rows with "messages") and an output folder, and runs a sidecar
script in the training environment (settings["trainer_python"]). The sidecar must leave adapter.gguf (the LoRA adapter
llama-server loads with --lora) and train.json (its metrics) in the output folder. A missing runtime, a crash, an
out-of-memory error, a timeout, a refusal because the GPU is busy, or a missing output is a failed result, never an
exception: the night ends and the live build stays. The output folder is staging only; making it a build is the caller's.
trainer/README.md has the contract and the environment.
"""
import json
import os
import subprocess
import time
from pathlib import Path

SIDECAR = Path(__file__).resolve().parent.parent / "trainer" / "unsloth_sidecar.py"
GPU_BUSY_EXIT = 3  # the sidecar's exit code when more video memory is in use than trainer_max_idle_gb
OUTPUTS = ("adapter.gguf", "train.json")
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def _result(t0: float, error: str | None = None, adapter: Path | None = None, metrics: dict | None = None) -> dict:
    return {"ok": error is None, "adapter": str(adapter) if adapter else None, "metrics": metrics or {},
            "error": error, "seconds": round(time.time() - t0, 1)}


def _last_line(log: Path) -> str:
    lines = log.read_text(encoding="utf-8", errors="replace").strip().splitlines() if log.exists() else []
    return lines[-1].strip()[:300] if lines else "(no output)"


def _kill_tree(proc: subprocess.Popen) -> None:
    if os.name == "nt":
        subprocess.run(["taskkill", "/F", "/T", "/PID", str(proc.pid)], capture_output=True, creationflags=NO_WINDOW)
    else:
        proc.kill()  # ponytail: no process group on POSIX; the app runs on Windows
    proc.wait()


def train(profile: dict, dataset: Path, out: Path, log: Path, settings: dict, sidecar: Path = SIDECAR) -> dict:
    """Train one adapter. Returns {"ok", "adapter", "metrics", "error", "seconds"}; the sidecar's output is appended to log."""
    t0 = time.time()
    python, llama_cpp = settings.get("trainer_python") or "", settings.get("trainer_llama_cpp") or ""
    if not python or not Path(python).is_file() or not llama_cpp or not Path(llama_cpp).is_dir():
        return _result(t0, "training runtime not installed (set trainer_python and trainer_llama_cpp)")
    out, log = Path(out), Path(log)
    out.mkdir(parents=True, exist_ok=True)
    for name in OUTPUTS:  # a stale output from an earlier run must not pass for this run's
        (out / name).unlink(missing_ok=True)
    (out / "profile.json").write_text(json.dumps(profile, indent=2), encoding="utf-8")
    args = [python, str(sidecar), "--profile", str(out / "profile.json"), "--dataset", str(Path(dataset).resolve()),
            "--out", str(out.resolve()), "--llama-cpp", llama_cpp, "--max-idle-gb", str(settings["trainer_max_idle_gb"]),
            "--idle-wait-seconds", str(settings.get("trainer_idle_wait_seconds", 60))]
    minutes = settings["trainer_timeout_minutes"]
    env = {**os.environ, "PYTHONUNBUFFERED": "1", "PYTHONIOENCODING": "utf-8"}
    log.parent.mkdir(parents=True, exist_ok=True)
    with open(log, "ab") as sink:
        # cwd=out: Unsloth writes its compiled cache to the working folder
        proc = subprocess.Popen(args, stdout=sink, stderr=subprocess.STDOUT, cwd=out, env=env, creationflags=NO_WINDOW)
        try:
            code = proc.wait(timeout=minutes * 60)
        except subprocess.TimeoutExpired:
            _kill_tree(proc)
            return _result(t0, f"trainer timed out after {minutes:g} minutes and was stopped")
        except BaseException:  # Ctrl+C, the app closing: the trainer must not keep the GPU
            _kill_tree(proc)
            raise
    if code == GPU_BUSY_EXIT:
        return _result(t0, f"trainer refused, GPU busy: {_last_line(log)}")
    if code != 0:
        return _result(t0, f"trainer failed with exit code {code}: {_last_line(log)}")
    missing = [name for name in OUTPUTS if not (out / name).is_file()]
    if missing:
        return _result(t0, f"trainer finished but wrote no {', '.join(missing)}")
    return _result(t0, adapter=out / "adapter.gguf", metrics=json.loads((out / "train.json").read_text(encoding="utf-8")))


class FakeTrainer:
    """Stands in for train() in tests: same call shape, no GPU. fail is None, "crash", "timeout" or "busy"."""

    ERRORS = {"crash": "trainer failed with exit code 1: fake crash",
              "timeout": "trainer timed out after 60 minutes and was stopped",
              "busy": "trainer refused, GPU busy: 15.0GB of video memory is already in use (limit 2.0GB)"}

    def __init__(self, fail: str | None = None):
        self.fail = fail

    def __call__(self, profile: dict, dataset: Path, out: Path, log: Path, settings: dict) -> dict:
        t0 = time.time()
        if self.fail:
            return _result(t0, self.ERRORS[self.fail])
        out = Path(out)
        out.mkdir(parents=True, exist_ok=True)
        (out / "adapter.gguf").write_bytes(b"GGUF fake adapter")
        metrics = {"steps": 1, "final_loss": 1.0, "peak_memory_gb": 0.0, "seconds": 0.0, "versions": {"fake": "1"},
                   "recipe": profile["recipe"]}
        (out / "train.json").write_text(json.dumps(metrics), encoding="utf-8")
        return _result(t0, adapter=out / "adapter.gguf", metrics=metrics)
