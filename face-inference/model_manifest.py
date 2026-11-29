"""Model manifest and ONNX checksum verification (stdlib-only; usable without ML runtime)."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def verify_models(root: Path | str | None = None) -> tuple[Path, dict, dict]:
    """Verify pinned detector SHA-256 and manifest-bound exported ONNX checksums."""
    base = Path(__file__).resolve().parent if root is None else Path(root)
    manifest_path = base / "models.json"
    manifest = json.loads(manifest_path.read_text())
    manifest_sha = _sha256_file(manifest_path)

    models_dir = base / "models"
    detector = manifest["detector"]
    det_path = models_dir / detector["file"]
    if (
        not det_path.exists()
        or det_path.stat().st_size != detector["bytes"]
        or _sha256_file(det_path) != detector["sha256"]
    ):
        raise RuntimeError("Model checksum failed for detector")

    exported_path = models_dir / "exported.json"
    if not exported_path.exists():
        raise RuntimeError("Model checksum manifest exported.json is missing")
    exported = json.loads(exported_path.read_text())
    if exported.get("manifestSha256") != manifest_sha:
        raise RuntimeError("Model checksum manifest mismatch against models.json")

    by_file = {entry["file"]: entry for entry in exported.get("models", [])}
    required_files = (
        detector["file"],
        manifest["aligner"]["file"],
        manifest["recognizer"]["file"],
    )
    for filename in required_files:
        entry = by_file.get(filename)
        if entry is None:
            raise RuntimeError(f"Model checksum missing entry for {filename}")
        path = models_dir / filename
        if not path.exists() or path.stat().st_size != entry["bytes"] or _sha256_file(path) != entry["sha256"]:
            raise RuntimeError(f"Model checksum failed for {filename}")
    return base, manifest, exported
