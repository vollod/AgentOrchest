"""Tests for training.py (self-learning phase 3, the trainer contract). Fake sidecar scripts run with this Python: no GPU."""
import json
import subprocess
import sys
import tempfile
import time
import unittest
import unittest.mock
from pathlib import Path

import training

PROFILE = {"name": "test", "chat_template": "gemma-4", "weights_path": "W:\\base",
           "recipe": {"method": "LoRA", "r": 8, "alpha": 8, "learning_rate": 2e-4, "epochs": 1, "trainer": "unsloth"}}

CONTRACT = """
import argparse, json
from pathlib import Path
p = argparse.ArgumentParser()
for name in ("--profile", "--dataset", "--out", "--llama-cpp", "--max-idle-gb", "--idle-wait-seconds"):
    p.add_argument(name, required=True)
a = p.parse_args()
profile = json.loads(Path(a.profile).read_text(encoding="utf-8"))
print("step 1/1 loss 1.5")
out = Path(a.out)
(out / "adapter.gguf").write_bytes(b"GGUF")
(out / "train.json").write_text(json.dumps({"steps": 1, "final_loss": 1.5, "recipe": profile["recipe"], "args": vars(a)}))
"""
CRASH = "import sys\nprint('Traceback: CUDA out of memory')\nsys.exit(1)\n"
BUSY = "import sys\nprint('15.3GB of video memory is already in use (limit 2.0GB): unload other models first.')\nsys.exit(3)\n"
SILENT = "print('done')\n"
# The sidecar starts a grandchild that writes a marker after 3 seconds, then sleeps: only a tree kill stops the marker.
SLEEPER = """
import subprocess, sys, time
from pathlib import Path
marker = str(Path(__file__).with_name("grandchild-survived"))
subprocess.Popen([sys.executable, "-c", "import time, sys; time.sleep(3); open(sys.argv[1], 'w').close()", marker])
time.sleep(60)
"""


class TrainerContract(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.dataset = self.root / "data.jsonl"
        self.dataset.write_text(json.dumps({"messages": [{"role": "user", "content": "q"},
                                                         {"role": "assistant", "content": "a"}]}) + "\n", encoding="utf-8")
        self.out = self.root / "staging"
        self.log = self.root / "train.log"
        self.settings = {"trainer_python": sys.executable, "trainer_llama_cpp": str(self.root),
                         "trainer_max_idle_gb": 2.0, "trainer_timeout_minutes": 1}

    def run_script(self, source: str, **settings) -> dict:
        script = self.root / "sidecar.py"
        script.write_text(source, encoding="utf-8")
        return training.train(PROFILE, self.dataset, self.out, self.log, {**self.settings, **settings}, sidecar=script)

    def test_trainer_contract_outputs(self):
        result = self.run_script(CONTRACT)
        self.assertTrue(result["ok"], result)
        self.assertIsNone(result["error"])
        self.assertEqual(Path(result["adapter"]), self.out / "adapter.gguf")
        self.assertEqual(result["metrics"]["recipe"], PROFILE["recipe"])
        args = result["metrics"]["args"]
        self.assertEqual(Path(args["dataset"]), self.dataset)
        self.assertEqual(Path(args["llama_cpp"]), self.root)
        self.assertEqual(float(args["max_idle_gb"]), 2.0)
        self.assertGreaterEqual(result["seconds"], 0)
        self.assertIn("step 1/1 loss 1.5", self.log.read_text(encoding="utf-8"))
        self.assertEqual(sorted(p.name for p in self.out.iterdir()), ["adapter.gguf", "profile.json", "train.json"])

        fake_out = self.root / "fake"
        fake = training.FakeTrainer()(PROFILE, self.dataset, fake_out, self.log, self.settings)
        self.assertEqual(set(fake), set(result))
        self.assertTrue(fake["ok"])
        self.assertEqual(Path(fake["adapter"]), fake_out / "adapter.gguf")
        self.assertTrue((fake_out / "adapter.gguf").exists())
        self.assertEqual(json.loads((fake_out / "train.json").read_text(encoding="utf-8")), fake["metrics"])
        self.assertEqual(fake["metrics"]["recipe"], PROFILE["recipe"])
        self.assertEqual(sorted(p.name for p in fake_out.iterdir()), ["adapter.gguf", "train.json"])

    def test_trainer_crash_is_failed_result(self):
        result = self.run_script(CRASH)
        self.assertFalse(result["ok"])
        self.assertIsNone(result["adapter"])
        self.assertIn("exit code 1", result["error"])
        self.assertIn("out of memory", result["error"])
        self.assertFalse(training.FakeTrainer(fail="crash")(PROFILE, self.dataset, self.root / "f", self.log, self.settings)["ok"])

    def test_trainer_missing_adapter_is_failed_result(self):
        self.out.mkdir()
        (self.out / "adapter.gguf").write_bytes(b"stale build from an earlier night")
        result = self.run_script(SILENT)
        self.assertFalse(result["ok"])
        self.assertIn("adapter.gguf", result["error"])

    def test_trainer_timeout_is_failed_result(self):
        start = time.time()
        result = self.run_script(SLEEPER, trainer_timeout_minutes=0.03)
        self.assertLess(time.time() - start, 30)
        self.assertFalse(result["ok"])
        self.assertIn("timed out", result["error"])
        time.sleep(4)
        self.assertFalse((self.root / "grandchild-survived").exists(), "the trainer's child process outlived the timeout")
        self.assertFalse(training.FakeTrainer(fail="timeout")(PROFILE, self.dataset, self.root / "f", self.log, self.settings)["ok"])

    def test_interrupted_trainer_is_stopped(self):
        """Anything raised while waiting (Ctrl+C here) stops the trainer before it propagates."""
        procs, original = [], subprocess.Popen.wait

        def wait(proc, timeout=None):
            if timeout is not None and not procs:
                procs.append(proc)
                raise KeyboardInterrupt
            return original(proc, timeout)
        with unittest.mock.patch.object(subprocess.Popen, "wait", wait), self.assertRaises(KeyboardInterrupt):
            self.run_script(SLEEPER)
        self.addCleanup(lambda: procs[0].poll() is None and training._kill_tree(procs[0]))
        self.assertIsNotNone(procs[0].poll(), "the trainer outlived the interrupt")

    def test_trainer_refused_on_busy_gpu_is_failed_night(self):
        result = self.run_script(BUSY)
        self.assertFalse(result["ok"])
        self.assertIn("memory", result["error"])
        self.assertIn("busy", result["error"])
        busy = training.FakeTrainer(fail="busy")(PROFILE, self.dataset, self.root / "f", self.log, self.settings)
        self.assertFalse(busy["ok"])
        self.assertIn("memory", busy["error"])

    def test_missing_runtime_is_failed_result(self):
        for python in ("", str(self.root / "no-such-python.exe")):
            result = self.run_script(CONTRACT, trainer_python=python)
            self.assertFalse(result["ok"])
            self.assertIn("training runtime not installed", result["error"])
        self.assertIn("training runtime not installed", self.run_script(CONTRACT, trainer_llama_cpp="")["error"])


if __name__ == "__main__":
    unittest.main()
