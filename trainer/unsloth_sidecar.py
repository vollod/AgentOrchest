"""Unsloth trainer sidecar (self-learning phase 3). Runs only inside the training environment, never in the engine.

Trains a fresh LoRA from the frozen base on the dataset's "messages" (responses only), saves it to <out>/adapter_hf,
converts it with llama.cpp's converter to <out>/adapter.gguf (f16) and writes <out>/train.json. Exits 3 without training
when more video memory than --max-idle-gb is in use. The contract is in README.md next to this file.
"""
import argparse
import json
import subprocess
import sys
import time
from pathlib import Path

GPU_BUSY_EXIT = 3
WEIGHTS = r"W:\.llm_models\gemma-4-E2B-it"
# Gemma 4 turn markers for train_on_responses_only (Gemma 3 used <start_of_turn>); they belong to the gemma-4 template
INSTRUCTION_PART, RESPONSE_PART = "<|turn>user\n", "<|turn>model\n"
MAX_SEQ, BATCH, GRAD_ACCUM, SEED = 1024, 2, 4, 3407


def gpu_used_gb() -> float:
    q = subprocess.run(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
                       capture_output=True, text=True, check=True)
    return int(q.stdout.split()[0]) / 1024


def main(a: argparse.Namespace) -> None:
    profile = json.loads(Path(a.profile).read_text(encoding="utf-8"))
    recipe, weights = profile["recipe"], profile.get("weights_path") or WEIGHTS
    idle, waited = gpu_used_gb(), 0
    while idle > a.max_idle_gb and waited < a.idle_wait_seconds:  # a just-stopped server frees its memory a moment later
        time.sleep(5)
        waited += 5
        idle = gpu_used_gb()
    if idle > a.max_idle_gb:
        print(f"{idle:.1f}GB of video memory is already in use (limit {a.max_idle_gb}GB): unload other models first.")
        sys.exit(GPU_BUSY_EXIT)
    t0 = time.time()
    print(f"idle video memory {idle:.2f}GB; loading {weights}")
    from unsloth import FastModel  # must come before transformers/trl
    from unsloth.chat_templates import get_chat_template, train_on_responses_only
    import torch
    import transformers
    import trl
    import unsloth
    from datasets import Dataset
    from trl import SFTConfig, SFTTrainer

    model, tokenizer = FastModel.from_pretrained(model_name=weights, max_seq_length=MAX_SEQ, load_in_4bit=False,
                                                 full_finetuning=False)
    model = FastModel.get_peft_model(model, finetune_vision_layers=False, finetune_language_layers=True,
                                     finetune_attention_modules=True, finetune_mlp_modules=True, r=recipe["r"],
                                     lora_alpha=recipe["alpha"], lora_dropout=0, bias="none", random_state=SEED)
    tokenizer = get_chat_template(tokenizer, chat_template=profile.get("chat_template") or "gemma-4")
    rows = [json.loads(line) for line in Path(a.dataset).read_text(encoding="utf-8").splitlines() if line.strip()]
    bos = tokenizer.bos_token or ""
    texts = [tokenizer.apply_chat_template(r["messages"], tokenize=False).removeprefix(bos) for r in rows]
    trainer = SFTTrainer(model=model, tokenizer=tokenizer, train_dataset=Dataset.from_dict({"text": texts}),
                         args=SFTConfig(dataset_text_field="text", max_length=MAX_SEQ, per_device_train_batch_size=BATCH,
                                        gradient_accumulation_steps=GRAD_ACCUM, warmup_steps=5,
                                        num_train_epochs=recipe["epochs"], learning_rate=recipe["learning_rate"],
                                        logging_steps=1, optim="adamw_8bit", weight_decay=0.01,
                                        lr_scheduler_type="linear", seed=SEED, output_dir=str(a.out / "trainer"),
                                        report_to="none", save_strategy="no"))
    trainer = train_on_responses_only(trainer, instruction_part=INSTRUCTION_PART, response_part=RESPONSE_PART)
    print(f"training on {len(texts)} examples")
    torch.cuda.reset_peak_memory_stats()
    t1 = time.time()
    stats = trainer.train()
    seconds_training = time.time() - t1

    adapter_hf = a.out / "adapter_hf"
    model.save_pretrained(str(adapter_hf))
    tokenizer.save_pretrained(str(adapter_hf))
    print("converting the adapter to GGUF")
    subprocess.run([sys.executable, str(a.llama_cpp / "convert_lora_to_gguf.py"), str(adapter_hf), "--base", weights,
                    "--outtype", "f16", "--outfile", str(a.out / "adapter.gguf")], check=True)
    metrics = {"steps": stats.global_step, "final_loss": stats.training_loss, "examples": len(texts),
               "idle_gb": round(idle, 2), "peak_memory_gb": round(torch.cuda.max_memory_reserved() / 2**30, 2),
               "seconds_training": round(seconds_training, 1), "seconds": round(time.time() - t0, 1),
               "versions": {"torch": torch.__version__, "unsloth": unsloth.__version__,
                            "transformers": transformers.__version__, "trl": trl.__version__},
               "recipe": recipe, "weights_path": weights, "max_seq": MAX_SEQ, "batch": BATCH, "grad_accum": GRAD_ACCUM,
               "seed": SEED}
    (a.out / "train.json").write_text(json.dumps(metrics, indent=1), encoding="utf-8")
    print(json.dumps(metrics, indent=1))


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--profile", type=Path, required=True)
    p.add_argument("--dataset", type=Path, required=True)
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--llama-cpp", type=Path, required=True)
    p.add_argument("--max-idle-gb", type=float, default=2.0)
    p.add_argument("--idle-wait-seconds", type=float, default=60)
    main(p.parse_args())
