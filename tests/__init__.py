# The engine's modules live in engine/ and import each other by bare name: put it on sys.path for every test module.
import sys
from pathlib import Path

ENGINE = Path(__file__).resolve().parent.parent / "engine"
sys.path.insert(0, str(ENGINE))
