# Trainer (self-learning phase 3)

The engine never imports a trainer. `training.train()` (standard library only) runs a sidecar script as a subprocess in
the training environment's own Python and reads back files. Every trainer meets the same contract, so a rented-GPU
trainer or llama.cpp's native trainer can replace `unsloth_sidecar.py` without changes elsewhere.

## Contract

**Input.** Command line:

```
<trainer_python> <sidecar> --profile <out>\profile.json --dataset <file.jsonl> --out <out> --llama-cpp <dir> --max-idle-gb <GB>
```

- `profile.json`: the student profile (`recipe` with `r`, `alpha`, `learning_rate`, `epochs`; `weights_path`, the frozen
  base in Hugging Face form; `chat_template`). `train()` writes it into `<out>`.
- The dataset: JSONL, one `{"messages": [{"role": ..., "content": ...}, ...]}` per line. Only the replies are trained.
- `<out>`: a staging folder. The working folder is `<out>` too. Nothing in it is a build until the caller makes it one.

**Output** in `<out>`:

- `adapter.gguf`: a fresh LoRA from the frozen base, f16 GGUF, loaded with `llama-server -m <base gguf> --lora adapter.gguf`
  (the route phase 0 chose).
- `train.json`: metrics: `steps`, `final_loss`, `peak_memory_gb`, `seconds`, `versions`, `recipe` (the sidecar adds
  others).
- Progress lines on stdout/stderr, which `train()` appends to the log.

**Exit codes.** 0 = done (both files must exist). 3 = refused: more than `--max-idle-gb` of video memory was already in
use; nothing trained. Anything else = failed. `train()` also stops the whole process tree after `trainer_timeout_minutes`.
Every failure comes back as `{"ok": false, "error": ...}`: the night ends, the live build stays, the error goes into the
report.

## The Unsloth sidecar

`unsloth_sidecar.py`: Unsloth `FastModel` 16-bit LoRA, `train_on_responses_only` with the Gemma 4 turn markers, max
sequence 1024, batch 2, gradient accumulation 4, `adamw_8bit`, seed 3407. Saves the adapter to `<out>\adapter_hf`
(safetensors), then runs `<llama-cpp>\convert_lora_to_gguf.py <out>\adapter_hf --base <weights_path> --outtype f16
--outfile <out>\adapter.gguf`.

### Environment (pins measured in phase 0)

| Package | Version |
| --- | --- |
| Python | 3.12 |
| torch | 2.11.0+cu128 |
| unsloth | 2026.11.12 |
| transformers | 5.17.0 |
| trl | 1.15.0 |
| gguf-py | llama.cpp tag b12686, installed editable from the llama.cpp clone |

```
py -3.12 -m venv <venv>
<venv>\Scripts\python -m pip install torch==2.11.0 torchvision --index-url https://download.pytorch.org/whl/cu128
<venv>\Scripts\python -m pip install unsloth==2026.11.12 transformers==5.17.0 trl==1.15.0 sentencepiece protobuf
git clone https://github.com/ggml-org/llama.cpp <llama.cpp> && git -C <llama.cpp> checkout b12686
<venv>\Scripts\python -m pip install --no-deps -e <llama.cpp>\gguf-py
```

Then set the learning settings `trainer_python` = `<venv>\Scripts\python.exe` and `trainer_llama_cpp` = `<llama.cpp>`.
Empty settings mean "training runtime not installed", a failed night.

### Running it by hand

```
<venv>\Scripts\python trainer\unsloth_sidecar.py --profile profile.json --dataset data.jsonl --out <out> --llama-cpp <llama.cpp>
```
