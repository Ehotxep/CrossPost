"""Generate deterministic CPU reference data for the optional JTP parity test only."""
import hashlib
import json
import os
from pathlib import Path
import sys

root = Path(sys.argv[1]).resolve()
os.environ["CROSSPOST_DATA"] = str(root)
sys.path.insert(0, str(Path(__file__).resolve().parents[3]))

from PIL import Image, ImageDraw
import torch
from app.tagger import jtp

torch.set_num_threads(2)
for name in jtp.FILES.values():
    path = jtp.model_dir() / name
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    print(f"::notice::JTP {name} {path.stat().st_size} {digest}", flush=True)

with (jtp.model_dir() / jtp.FILES["weights"]).open("rb") as stream:
    header = json.loads(stream.read(int.from_bytes(stream.read(8), "little")))
print("::notice::JTP tensors " + ", ".join(
    f"{name} {tensor['dtype']} {tensor['shape']}" for name, tensor in header.items()
    if name != "__metadata__" and (not name.startswith("blocks.") or name.startswith("blocks.0."))
), flush=True)

jtp.load()
model, tags, device, dtype = jtp._model
assert device == "cpu"
print(f"::notice::JTP normalization {model.blocks[0].norm1.eps} {model.attn_pool.norm.eps}", flush=True)
for name, size, background in [
    ("landscape", (384, 255), (31, 111, 160, 255)),
    ("portrait", (173, 319), (40, 91, 127, 0)),
    ("large", (675, 465), (120, 90, 10, 255)),
]:
    img = Image.new("RGBA", size, background)
    draw = ImageDraw.Draw(img)
    w, h = size
    draw.ellipse((w // 6, h // 6, 5 * w // 6, 5 * h // 6), fill=(251, 210, 100, 255))
    draw.polygon([(0, h), (w // 2, h // 3), (w, h)], fill=(99, 151, 100, 175))
    path = root / (name + ".png")
    img.save(path)
    x = jtp._prepare(path, torch)
    with torch.inference_mode():
        scores = model(x.unsqueeze(0))[0].tolist()
    indices = sorted(range(len(scores)), key=scores.__getitem__, reverse=True)[:40]
    result = {"scores": scores, "tags": [tags[i] for i in indices if scores[i] >= 0.2 and tags[i]]}
    path.with_suffix(".json").write_text(json.dumps(result), encoding="utf-8")
    print(f"Reference {name} generated", flush=True)
