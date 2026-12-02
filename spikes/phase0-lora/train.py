"""SPIKE (phase 0, throwaway): train one LoRA on Gemma 4 E2B with Unsloth and record peak GPU memory and time.

Recipe defaults are the spec's "Starting recipe for Gemma 4 E2B"; every value is an option.
"""
import argparse
import json
import subprocess
import time
from pathlib import Path

HERE = Path(__file__).parent
OUT = HERE / "out"
MODELS = Path(r"W:\.llm_models\spike-phase0")


def gpu_used_gb() -> float:
    q = subprocess.run(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
                       capture_output=True, text=True, check=True)
    return int(q.stdout.split()[0]) / 1024


def conversation(row: dict) -> list[dict]:
    return [{"role": "user", "content": row["question"]}, {"role": "assistant", "content": row["solution"]}]


def main(a: argparse.Namespace) -> None:
    idle = gpu_used_gb()
    if idle > a.max_idle_gb and not a.dry_run:
        raise SystemExit(f"{idle:.1f}GB of video memory is already in use (limit {a.max_idle_gb}GB): unload other models first.")
    t0 = time.time()
    from unsloth import FastModel  # must come before transformers/trl
    from unsloth.chat_templates import get_chat_template, train_on_responses_only
    import torch
    from datasets import Dataset
    from trl import SFTConfig, SFTTrainer

    model, tokenizer = FastModel.from_pretrained(model_name=str(a.base), max_seq_length=a.max_seq,
                                                 load_in_4bit=a.load_in_4bit, full_finetuning=False)
    model = FastModel.get_peft_model(model, finetune_vision_layers=False, finetune_language_layers=True,
                                     finetune_attention_modules=True, finetune_mlp_modules=True,
                                     r=a.rank, lora_alpha=a.alpha, lora_dropout=0, bias="none", random_state=3407)
    tokenizer = get_chat_template(tokenizer, chat_template=a.template)
    rows = [json.loads(l) for l in open(OUT / "train.jsonl", encoding="utf-8")]
    bos = tokenizer.bos_token or ""
    texts = [tokenizer.apply_chat_template(conversation(r), tokenize=False).removeprefix(bos) for r in rows]
    trainer = SFTTrainer(model=model, tokenizer=tokenizer, train_dataset=Dataset.from_dict({"text": texts}),
                         args=SFTConfig(dataset_text_field="text", max_length=a.max_seq,
                                        per_device_train_batch_size=a.batch, gradient_accumulation_steps=a.grad_accum,
                                        warmup_steps=5, num_train_epochs=a.epochs, learning_rate=a.lr, logging_steps=1,
                                        optim="adamw_8bit", weight_decay=0.01, lr_scheduler_type="linear", seed=3407,
                                        output_dir=str(OUT / "trainer"), report_to="none", save_strategy="no"))
    trainer = train_on_responses_only(trainer, instruction_part=a.instruction_part, response_part=a.response_part)

    if a.dry_run:
        print("=== rendered example ===\n" + texts[0] + "\n=== end ===")
        batch = trainer.train_dataset[0]
        labels = batch["labels"]
        print(f"tokens {len(labels)}, trained (unmasked) {sum(1 for x in labels if x != -100)}")
        print("trained text:", tokenizer.decode([t for t, l in zip(batch["input_ids"], labels) if l != -100]))
        return

    sampler_log = OUT / "smi.log"
    sampler = subprocess.Popen(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits", "-lms", "1000"],
                               stdout=open(sampler_log, "w"))
    try:
        torch.cuda.reset_peak_memory_stats()
        t1 = time.time()
        stats = trainer.train()
        seconds_training = time.time() - t1
        peak_reserved = torch.cuda.max_memory_reserved() / 2**30
        peak_allocated = torch.cuda.max_memory_allocated() / 2**30
    finally:
        sampler.terminate()
        sampler.wait()
    smi = [int(x) for x in sampler_log.read_text().split() if x.isdigit()]

    model.save_pretrained(str(a.out / "adapter"))
    tokenizer.save_pretrained(str(a.out / "adapter"))
    model.save_pretrained_merged(str(a.out / "merged"), tokenizer, save_method="merged_16bit")

    import transformers, unsloth
    metrics = {"seconds_training": round(seconds_training, 1), "seconds_total": round(time.time() - t0, 1),
               "torch_peak_reserved_gb": round(peak_reserved, 2), "torch_peak_allocated_gb": round(peak_allocated, 2),
               "smi_idle_gb": round(idle, 2), "smi_peak_gb": round(max(smi) / 1024, 2),
               "smi_peak_minus_idle_gb": round(max(smi) / 1024 - idle, 2),
               "final_loss": stats.training_loss, "steps": stats.global_step,
               "recipe": {k: str(v) for k, v in vars(a).items()},
               "versions": {"torch": torch.__version__, "unsloth": unsloth.__version__,
                            "transformers": transformers.__version__}}
    (OUT / "train-metrics.json").write_text(json.dumps(metrics, indent=1))
    print(json.dumps(metrics, indent=1))


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--dry-run", action="store_true")
    p.add_argument("--base", type=Path, default=MODELS / "gemma-4-E2B-it")
    p.add_argument("--out", type=Path, default=MODELS)
    p.add_argument("--rank", type=int, default=8)
    p.add_argument("--alpha", type=int, default=8)
    p.add_argument("--lr", type=float, default=2e-4)
    p.add_argument("--epochs", type=float, default=2)
    p.add_argument("--batch", type=int, default=2)
    p.add_argument("--grad-accum", type=int, default=4)
    p.add_argument("--max-seq", type=int, default=1024)
    p.add_argument("--load-in-4bit", action="store_true")
    p.add_argument("--template", default="gemma-4")
    p.add_argument("--instruction-part", default="<|turn>user\n")  # Gemma 4 markers (Gemma 3 used <start_of_turn>)
    p.add_argument("--response-part", default="<|turn>model\n")
    p.add_argument("--max-idle-gb", type=float, default=2.0)  # desktop apps hold ~1.7GB idle here; subtracted below
    main(p.parse_args())
