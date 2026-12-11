"""
Trains SSNS-1. Made for free Google Colab: it saves its progress every few minutes to the
checkpoint folder (on Google Drive), and when you run it again it carries on from there.

    python train.py --data /content/data --out /content/drive/MyDrive/SSNS/run1 --hours 2.5

Each run trains for --hours (or until the total --steps is reached), then stops cleanly.
"""
import argparse
import math
import time
from pathlib import Path

import torch

from data import DATA_VERSION, Examples, mix
from features import features, stft
from model import SSNS, export_onnx


def loss_fn(mask, noisy_spec, clean_spec, c=0.3, alpha=0.3, overcut=1.0):
    # overcut can be one number or one per band (513), e.g. from band_overcut().
    """
    Compares the cleaned sound with the real voice using 'compressed' loudness (power 0.3), which is
    closer to how ears hear: quiet details count, not just the loud parts. Mixes a part that cares
    about phase too (alpha) with a part that only cares about loudness. Scaled per example so loud
    and quiet examples count the same.

    overcut > 1 makes cutting voice cost more than leaving a little noise (SSNS-2: fuller voice).
    """
    out = mask * noisy_spec
    mo, mc = out.abs().clamp(min=1e-8), clean_spec.abs().clamp(min=1e-8)
    co, cc = mo ** c, mc ** c
    complex_err = (co * out / mo - cc * clean_spec / mc).abs() ** 2
    diff = co - cc  # below zero: voice was cut; above zero: noise was left
    mag_err = torch.where(diff < 0, overcut * diff ** 2, diff ** 2)
    norm = (noisy_spec.abs().clamp(min=1e-8) ** (2 * c)).mean(dim=(1, 2), keepdim=True)
    return ((alpha * complex_err + (1 - alpha) * mag_err) / norm).mean()


def band_overcut(overcut: float, low: float | None, dev):
    """How much cutting voice costs in each of the 513 bands: 'low' in the lower voice (500-1500 Hz)."""
    w = torch.full((513,), overcut, device=dev)
    if low is not None:
        f = torch.arange(513, device=dev) * 48000 / 1024
        w[(f >= 500) & (f < 1500)] = low
    return w


@torch.no_grad()
def measure_stats(model, batches, device, g):
    """Typical loudness per band, so every band enters the model at a similar size."""
    feats = []
    for clean, noise in batches:
        noisy, _ = mix(clean.to(device), noise.to(device), g)
        feats.append(features(stft(noisy)).reshape(-1, 513))
    f = torch.cat(feats)
    model.mean.copy_(f.mean(0))
    model.std.copy_(f.std(0).clamp(min=0.1))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--data", required=True)
    ap.add_argument("--out", required=True, help="checkpoint folder (keep it on Google Drive)")
    ap.add_argument("--hours", type=float, default=2.5, help="stop this run after this long")
    ap.add_argument("--steps", type=int, default=150_000, help="total training steps over all runs")
    ap.add_argument("--batch", type=int, default=32)
    ap.add_argument("--hidden", type=int, default=384)
    ap.add_argument("--lr", type=float, default=1e-3)
    ap.add_argument("--overcut", type=float, default=1.0, help="how much more cutting voice costs than leaving noise")
    ap.add_argument("--overcut-low", type=float, help="overcut for the lower voice (500-1500 Hz), if different")
    ap.add_argument("--init-from", help="start from this trained model (best.pt) instead of from scratch")
    ap.add_argument("--mine-share", type=float, default=0.3, help="share of examples using your own recordings, if any")
    ap.add_argument("--name", default="ssns-1", help="name of the exported model file")
    args = ap.parse_args()

    dev = "cuda" if torch.cuda.is_available() else "cpu"
    if dev == "cpu":
        print("No graphics card found! In Colab: Runtime > Change runtime type > T4 GPU.")
    oc = band_overcut(args.overcut, args.overcut_low, dev)
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    ck_path = out / "checkpoint.pt"

    model = SSNS(args.hidden).to(dev)
    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    scaler = torch.amp.GradScaler(enabled=dev == "cuda")
    step, best = 0, float("inf")
    g = torch.Generator(device=dev)
    g.manual_seed(0)

    loader = torch.utils.data.DataLoader(
        Examples(args.data, "train", seed=int(time.time()), mine_share=args.mine_share), batch_size=args.batch,
        num_workers=2, pin_memory=True, persistent_workers=True)
    batches = iter(loader)

    # A fixed set of examples the model never trains on, to see if it's really getting better.
    val_loader = torch.utils.data.DataLoader(Examples(args.data, "val", seed=99), batch_size=32)
    # Mixed on the CPU with a fixed seed, so the check examples are exactly the same on a CPU
    # runtime and on a GPU (each has its own random numbers) and scores can be compared.
    vg = torch.Generator()
    vg.manual_seed(99)
    val = []
    vi = iter(val_loader)
    for _ in range(4):
        c, n = next(vi)
        noisy, target = mix(c, n, vg)
        val.append((noisy.to(dev), target.to(dev)))

    if ck_path.exists():
        ck = torch.load(ck_path, map_location=dev)
        model.load_state_dict(ck["model"])
        opt.load_state_dict(ck["opt"])
        # A CPU session saves no fp16 scaler settings; then the GPU just starts that part fresh.
        if ck.get("scaler") and scaler.is_enabled():
            scaler.load_state_dict(ck["scaler"])
        step, best = ck["step"], ck["best"]
        if ck.get("data_version", 1) != DATA_VERSION:
            # The examples are mixed differently now, so old check scores can't be compared.
            best = float("inf")
            print(f"Carrying on from step {step}. The training examples changed, so 'best' starts over.")
        else:
            print(f"Carrying on from step {step} (best check score so far {best:.4f})")
    elif args.init_from:
        sd = torch.load(args.init_from, map_location=dev)
        model.load_state_dict(sd["model"] if "model" in sd else sd)
        print(f"Starting from {args.init_from} ({model.parameters_count() / 1e6:.2f}M numbers)")
    else:
        print(f"New model: {model.parameters_count() / 1e6:.2f}M numbers. Measuring the data first...")
        measure_stats(model, [next(batches) for _ in range(20)], dev, g)

    def save():
        tmp = out / "checkpoint.tmp"
        torch.save({"model": model.state_dict(), "opt": opt.state_dict(), "scaler": scaler.state_dict(),
                    "step": step, "best": best, "hidden": args.hidden,
                    "data_version": DATA_VERSION}, tmp)
        tmp.replace(ck_path)

    @torch.no_grad()
    def check():
        model.eval()
        total = 0.0
        for noisy, target in val:
            ns, ts = stft(noisy), stft(target)
            total += loss_fn(model(features(ns)), ns, ts, overcut=oc).item()
        model.train()
        return total / len(val)

    start = last_save = last_print = time.time()
    running, count, last_step = 0.0, 0, step
    model.train()
    while step < args.steps:
        clean, noise = next(batches)
        noisy, target = mix(clean.to(dev, non_blocking=True), noise.to(dev, non_blocking=True), g)
        ns, ts = stft(noisy), stft(target)
        feat = features(ns)
        # Learning speed: short warm-up, then slowly lower it (cosine) until the last step.
        lr = args.lr * min(1.0, (step + 1) / 1000) * (0.05 + 0.95 * 0.5 * (1 + math.cos(math.pi * step / args.steps)))
        for pg in opt.param_groups:
            pg["lr"] = lr
        with torch.autocast(dev, dtype=torch.float16, enabled=dev == "cuda"):
            mask = model(feat)
        loss = loss_fn(mask.float(), ns, ts, overcut=oc)
        opt.zero_grad(set_to_none=True)
        scaler.scale(loss).backward()
        scaler.unscale_(opt)
        torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
        scaler.step(opt)
        scaler.update()
        step += 1
        lv = loss.item()
        if math.isfinite(lv):
            running, count = running + lv, count + 1

        now = time.time()
        if now - last_print > 60:
            print(f"step {step:>7}/{args.steps}  training score {running / max(1, count):.4f}"
                  f"  ({(step - last_step) / (now - last_print):.1f} steps/s)", end="")
            running, count, last_step = 0.0, 0, step
            last_print = now
            if now - last_save > 600:
                score = check()
                print(f"  check score {score:.4f}", end="")
                if score < best:
                    best = score
                    torch.save(model.state_dict(), out / "best.pt")
                    print("  (new best!)", end="")
                save()
                last_save = now
            print(flush=True)
        if now - start > args.hours * 3600:
            break

    score = check()
    if score < best:
        best = score
        torch.save(model.state_dict(), out / "best.pt")
    save()
    print(f"Stopped at step {step}. Check score now {score:.4f}, best {best:.4f}.")

    # Always leave a ready-to-try model file next to the checkpoint.
    if (out / "best.pt").exists():
        model.load_state_dict(torch.load(out / "best.pt", map_location=dev))
    export_onnx(model, str(out / f"{args.name}.onnx"))
    print(f"Saved {out / (args.name + '.onnx')}")


if __name__ == "__main__":
    main()
