"""Shared setup: DeepEval models served over an OpenAI-compatible API (the app's llama-server, or a hosted judge)."""
import json
import os
import urllib.request
from pathlib import Path

from dotenv import load_dotenv

load_dotenv(Path(__file__).with_name(".env"))  # gitignored; holds JUDGE_* (and the judge's key)
os.environ.setdefault("DEEPEVAL_TELEMETRY_OPT_OUT", "1")  # nothing goes to Confident AI
os.environ.setdefault("HF_HUB_OFFLINE", "1")  # benchmarks use the local Hugging Face cache only

from deepeval.models import LocalModel  # noqa: E402  (after the env vars above)


class SchemaModel(LocalModel):
    """LocalModel that asks the server for schema-constrained JSON. DeepEval's LocalModel only hopes the
    reply is JSON, which a local model's free text rarely is (llama-server and OpenRouter both honour this)."""

    def _fmt(self, schema):
        return {"type": "json_schema", "json_schema": {"name": schema.__name__, "schema": schema.model_json_schema()}}

    def generate(self, prompt, schema=None, **kw):
        if not schema:
            return super().generate(prompt, **kw)
        r = self.load_model(async_mode=False).chat.completions.create(
            model=self.name, messages=[{"role": "user", "content": prompt}], temperature=self.temperature,
            response_format=self._fmt(schema), **self.generation_kwargs)
        return schema.model_validate_json(r.choices[0].message.content), 0.0

    async def a_generate(self, prompt, schema=None, **kw):
        if not schema:
            return await super().a_generate(prompt, **kw)
        r = await self.load_model(async_mode=True).chat.completions.create(
            model=self.name, messages=[{"role": "user", "content": prompt}], temperature=self.temperature,
            response_format=self._fmt(schema), **self.generation_kwargs)
        return schema.model_validate_json(r.choices[0].message.content), 0.0


def _served_model(base_url, key):
    """The id of the model the server has loaded (llama-server serves one at a time)."""
    req = urllib.request.Request(f"{base_url}/models", headers={"Authorization": f"Bearer {key}"} if key else {})
    with urllib.request.urlopen(req, timeout=10) as r:
        return json.load(r)["data"][0]["id"]


def model(prefix="EVAL"):
    """The model under test (EVAL_*) or the judge (JUDGE_*).

    <prefix>_BASE_URL  default http://127.0.0.1:8899/v1 (the app's chat llama-server)
    <prefix>_API_KEY   only if the server needs one
    <prefix>_MODEL     default: whatever the server has loaded
    With no JUDGE_BASE_URL the judge is the model under test. Settings never mix across prefixes,
    so the local server's key is never sent to a hosted judge.
    """
    if prefix == "JUDGE" and not os.environ.get("JUDGE_BASE_URL"):
        prefix = "EVAL"
    env = lambda name, default="": os.environ.get(f"{prefix}_{name}") or default
    base_url = env("BASE_URL", "http://127.0.0.1:8899/v1").rstrip("/")
    key = env("API_KEY")
    return SchemaModel(model=env("MODEL") or _served_model(base_url, key), base_url=base_url, api_key=key or "none")
