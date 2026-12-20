"""Download checksum-pinned upstream SOTA face weights and export deterministic ONNX models."""

from __future__ import annotations

import hashlib
import json
import shutil
import tempfile
import urllib.request
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
MANIFEST_PATH = ROOT / "models.json"
MODELS_DIR = ROOT / "models"


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def download_verified(url: str, destination: Path, *, expected_bytes: int, expected_sha256: str) -> Path:
    if (
        destination.exists()
        and destination.stat().st_size == expected_bytes
        and sha256_file(destination) == expected_sha256
    ):
        return destination
    destination.parent.mkdir(parents=True, exist_ok=True)
    tmp = destination.with_suffix(destination.suffix + ".tmp")
    digest = hashlib.sha256()
    total = 0
    try:
        with urllib.request.urlopen(url, timeout=300) as response, tmp.open("wb") as out:
            while True:
                chunk = response.read(1024 * 1024)
                if not chunk:
                    break
                total += len(chunk)
                if total > expected_bytes:
                    raise RuntimeError(f"Download exceeded pinned size for {destination.name}")
                digest.update(chunk)
                out.write(chunk)
        if total != expected_bytes or digest.hexdigest() != expected_sha256:
            raise RuntimeError(
                f"Checksum/length mismatch for {destination.name}: got {total} bytes / {digest.hexdigest()}"
            )
        tmp.replace(destination)
    finally:
        if tmp.exists():
            tmp.unlink()
    return destination


def extract_detector(manifest: dict, cache_dir: Path) -> dict:
    detector = manifest["detector"]
    output = MODELS_DIR / detector["file"]
    if output.exists() and output.stat().st_size == detector["bytes"] and sha256_file(output) == detector["sha256"]:
        print(f"{detector['file']}: verified cached {detector['sha256']}")
        return {"file": detector["file"], "bytes": detector["bytes"], "sha256": detector["sha256"]}
    archive = download_verified(
        detector["archiveUrl"],
        cache_dir / "buffalo_l.zip",
        expected_bytes=detector["archiveBytes"],
        expected_sha256=detector["archiveSha256"],
    )
    with zipfile.ZipFile(archive) as zf:
        raw = zf.read(detector["member"])
    if len(raw) != detector["bytes"] or hashlib.sha256(raw).hexdigest() != detector["sha256"]:
        raise RuntimeError("Extracted SCRFD detector checksum/length mismatch")
    output.write_bytes(raw)
    print(f"{detector['file']}: extracted and verified {detector['sha256']} ({detector['license']})")
    return {"file": detector["file"], "bytes": len(raw), "sha256": detector["sha256"]}


def _strip_prefix(state_dict: dict, prefix: str) -> dict:
    return {k[len(prefix) :] if k.startswith(prefix) else k: v for k, v in state_dict.items()}


def export_cvlface_models(manifest: dict, cache_dir: Path) -> list[dict]:
    import numpy as np
    import onnx
    import onnxruntime as ort
    import torch
    from cvlface_arch import DfaMobilenetAligner, VisionTransformerWithKPRPE
    from safetensors.torch import load_file

    torch.manual_seed(0)
    exported: list[dict] = []

    # 1. Export CVLFace DFA MobileNet aligner
    aligner_spec = manifest["aligner"]
    aligner_out = MODELS_DIR / aligner_spec["file"]
    aligner_src = download_verified(
        aligner_spec["url"],
        cache_dir / "cvlface_dfa_mobilenet.safetensors",
        expected_bytes=aligner_spec["sourceBytes"],
        expected_sha256=aligner_spec["sourceSha256"],
    )
    aligner = DfaMobilenetAligner(image_size=160).eval()
    aligner_weights = _strip_prefix(load_file(str(aligner_src), device="cpu"), "model.net.")
    aligner.load_state_dict(aligner_weights, strict=True)

    dummy_crop = torch.randn(1, 3, 160, 160, dtype=torch.float32)
    with torch.no_grad():
        ref_agg = aligner(dummy_crop).numpy()
    torch.onnx.export(
        aligner,
        (dummy_crop,),
        str(aligner_out),
        input_names=["rgb_crop"],
        output_names=["agg"],
        opset_version=17,
        do_constant_folding=True,
        dynamo=False,
    )
    onnx.checker.check_model(str(aligner_out))
    sess_dfa = ort.InferenceSession(str(aligner_out), providers=["CPUExecutionProvider"])
    ort_agg = sess_dfa.run(None, {"rgb_crop": dummy_crop.numpy()})[0]
    max_diff = float(np.max(np.abs(ref_agg - ort_agg)))
    if max_diff >= 1e-3:
        raise RuntimeError(f"DFA ONNX parity failed: max_diff={max_diff}")
    aligner_sha = sha256_file(aligner_out)
    exported.append({"file": aligner_spec["file"], "bytes": aligner_out.stat().st_size, "sha256": aligner_sha})
    print(f"{aligner_spec['file']}: exported and verified parity (max_diff={max_diff:.2e}, sha256={aligner_sha})")

    # 2. Export CVLFace AdaFace ViT-Base KP-RPE (WebFace12M)
    rec_spec = manifest["recognizer"]
    rec_out = MODELS_DIR / rec_spec["file"]
    rec_src = download_verified(
        rec_spec["url"],
        cache_dir / "cvlface_kprpe_vitb_webface12m.safetensors",
        expected_bytes=rec_spec["sourceBytes"],
        expected_sha256=rec_spec["sourceSha256"],
    )
    recognizer = VisionTransformerWithKPRPE().eval()
    rec_weights = _strip_prefix(load_file(str(rec_src), device="cpu"), "model.net.")
    recognizer.load_state_dict(rec_weights, strict=True)

    dummy_face = torch.randn(1, 3, 112, 112, dtype=torch.float32)
    dummy_kp = torch.tensor(
        [[[0.34, 0.46], [0.66, 0.46], [0.50, 0.64], [0.37, 0.82], [0.63, 0.82]]], dtype=torch.float32
    )
    with torch.no_grad():
        ref_emb = recognizer(dummy_face, dummy_kp).numpy()[0]
    torch.onnx.export(
        recognizer,
        (dummy_face, dummy_kp),
        str(rec_out),
        input_names=["rgb_aligned", "keypoints"],
        output_names=["embedding"],
        opset_version=17,
        do_constant_folding=True,
        dynamo=False,
    )
    onnx.checker.check_model(str(rec_out))
    sess_rec = ort.InferenceSession(str(rec_out), providers=["CPUExecutionProvider"])
    ort_emb = sess_rec.run(None, {"rgb_aligned": dummy_face.numpy(), "keypoints": dummy_kp.numpy()})[0][0]
    cosine = float(np.dot(ref_emb, ort_emb) / (np.linalg.norm(ref_emb) * np.linalg.norm(ort_emb)))
    norm_diff = abs(float(np.linalg.norm(ref_emb)) - float(np.linalg.norm(ort_emb)))
    if cosine < 0.99999 or norm_diff > 1e-3:
        raise RuntimeError(f"KP-RPE ONNX parity failed: cosine={cosine}, norm_diff={norm_diff}")
    rec_sha = sha256_file(rec_out)
    exported.append({"file": rec_spec["file"], "bytes": rec_out.stat().st_size, "sha256": rec_sha})
    print(
        f"{rec_spec['file']}: exported and verified parity "
        f"(cosine={cosine:.7f}, norm_diff={norm_diff:.2e}, sha256={rec_sha})"
    )
    return exported


def main() -> None:
    manifest = json.loads(MANIFEST_PATH.read_text())
    manifest_sha = sha256_file(MANIFEST_PATH)
    MODELS_DIR.mkdir(parents=True, exist_ok=True)
    exported_path = MODELS_DIR / "exported.json"
    if exported_path.exists():
        existing = json.loads(exported_path.read_text())
        if existing.get("manifestSha256") == manifest_sha and all(
            (MODELS_DIR / item["file"]).exists()
            and (MODELS_DIR / item["file"]).stat().st_size == item["bytes"]
            and sha256_file(MODELS_DIR / item["file"]) == item["sha256"]
            for item in existing.get("models", [])
        ):
            print("All SOTA ONNX models already exported and checksum-verified.")
            return

    cache_env = Path(tempfile.gettempdir()) / "nephos-sota-model-cache"
    cache_dir = cache_env
    cache_dir.mkdir(parents=True, exist_ok=True)
    try:
        entries = [extract_detector(manifest, cache_dir)]
        entries.extend(export_cvlface_models(manifest, cache_dir))
    finally:
        # Remove raw upstream downloads from Docker build layers while keeping exported ONNX artifacts.
        if shutil.which("docker") is None and cache_dir.exists():
            shutil.rmtree(cache_dir, ignore_errors=True)

    exported_path.write_text(
        json.dumps(
            {
                "manifestSha256": manifest_sha,
                "pipelineModelVersion": manifest["pipelineModelVersion"],
                "preprocessVersion": manifest["preprocessVersion"],
                "models": entries,
            },
            indent=2,
        )
        + "\n"
    )
    print(f"Wrote verified ONNX manifest to {exported_path}")


if __name__ == "__main__":
    main()
