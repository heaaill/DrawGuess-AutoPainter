import argparse
import os
import random
import sys
import traceback
from pathlib import Path

MODEL_ID = "IDEA-CCNL/Taiyi-Stable-Diffusion-1B-Chinese-v0.1"
MODEL_REVISION = "4e773638b266e88e3a18d6a4ecff91cdb472da6f"

def log(message):
    print(message, flush=True)

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--prompt", required=True)
    parser.add_argument("--style", choices=["color", "lineart"], default="color")
    parser.add_argument("--output", required=True)
    args = parser.parse_args()

    import torch
    from diffusers import StableDiffusionPipeline
    from huggingface_hub import snapshot_download

    root = Path(os.environ.get("LOCALAPPDATA", str(Path.home() / "AppData" / "Local")))
    app_root = root / "DrawGuessAutoPainter"
    model_dir = app_root / "Models" / "Taiyi-Stable-Diffusion-1B-Chinese"
    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    model_dir.mkdir(parents=True, exist_ok=True)

    if not (model_dir / "model_index.json").exists():
        log("正在下载中文 Taiyi 文生图模型（约 5.4GB），可断点续传...")
        snapshot_download(
            repo_id=MODEL_ID,
            revision=MODEL_REVISION,
            local_dir=str(model_dir),
            ignore_patterns=["*.ckpt", "*.md", "*.png", "*.jpg", "*.jpeg", "*.gif"],
        )
    else:
        log("已检测到本地模型文件。")

    is_cuda = torch.cuda.is_available()
    dtype = torch.float16 if is_cuda else torch.float32
    log("正在加载模型..." + ("（NVIDIA GPU / FP16）" if is_cuda else "（CPU 模式）"))

    def create_pipeline():
        pipe = StableDiffusionPipeline.from_pretrained(
            str(model_dir),
            torch_dtype=dtype,
            safety_checker=None,
            requires_safety_checker=False,
            local_files_only=True,
        )
        pipe.set_progress_bar_config(disable=True)
        pipe.enable_attention_slicing("max")
        pipe.enable_vae_slicing()
        return pipe

    prompt = args.prompt.strip()
    if args.style == "lineart":
        prompt += "，黑白漫画线稿，干净清晰的外轮廓，简洁流畅的线条，白色背景"
    else:
        prompt += "，高质量彩色插画，主体清晰，构图完整，色彩自然，背景简洁"
    negative = "模糊，低质量，变形，重复主体，多余肢体，文字，水印，杂乱背景"

    generator_device = "cuda" if is_cuda else "cpu"
    seed = random.SystemRandom().randint(0, 2**31 - 1)
    generator = torch.Generator(device=generator_device).manual_seed(seed)
    pipe = create_pipeline()

    try:
        if is_cuda:
            pipe.to("cuda")
        else:
            pipe.to("cpu")
        log("模型加载完成，正在生成 512×512 预设...")
        result = pipe(
            prompt,
            negative_prompt=negative,
            num_inference_steps=24,
            guidance_scale=7.5,
            width=512,
            height=512,
            generator=generator,
        ).images[0]
    except torch.cuda.OutOfMemoryError:
        if not is_cuda:
            raise
        log("显存紧张，自动切换低显存分层卸载模式后重试...")
        del pipe
        torch.cuda.empty_cache()
        pipe = create_pipeline()
        pipe.enable_sequential_cpu_offload()
        generator = torch.Generator(device="cpu").manual_seed(seed)
        result = pipe(
            prompt,
            negative_prompt=negative,
            num_inference_steps=24,
            guidance_scale=7.5,
            width=512,
            height=512,
            generator=generator,
        ).images[0]

    result.save(output)
    log("预设图片已生成：" + str(output))

if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        log("文生图失败：" + str(exc))
        traceback.print_exc()
        sys.exit(1)
