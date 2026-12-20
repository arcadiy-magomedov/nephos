"""Private CPU ONNX Runtime face inference (SCRFD-10G + CVLFace DFA + AdaFace ViT-B KP-RPE)."""

from __future__ import annotations

import hashlib
import json
import logging
import os
import sys
from dataclasses import dataclass
from pathlib import Path

os.environ.setdefault("OPENBLAS_NUM_THREADS", "1")
os.environ.setdefault("OMP_NUM_THREADS", "1")

import cv2
import numpy as np
import onnxruntime as ort
from align import MIN_FACE_SIDE_USABLE, align_with_dfa, classify_quality
from decoder import MAX_BYTES, ImageRejected, decode_working_rgb
from model_manifest import verify_models
from scrfd import detect_faces
from worker_pool import apply_worker_limits, serve_worker

MODEL_VERSION = "scrfd10g-dfa-kprpe-vitb-wf12m-v2"
PREPROCESS_VERSION = "exif-rgb-scrfd640-dfa160-kprpe112-v2"
EMBEDDING_DIM = 512
_DEFAULT_WORKER_MEMORY_BYTES = int(2.2 * 1024**3)
cv2.setNumThreads(1)
cv2.ocl.setUseOpenCL(False)


@dataclass(frozen=True)
class LoadedModels:
    detector: ort.InferenceSession
    aligner: ort.InferenceSession
    recognizer: ort.InferenceSession


def _make_session(path: Path) -> ort.InferenceSession:
    options = ort.SessionOptions()
    options.intra_op_num_threads = max(1, min(4, int(os.environ.get("ORT_INTRA_OP_THREADS", "1"))))
    options.inter_op_num_threads = 1
    options.enable_mem_pattern = True
    options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    return ort.InferenceSession(str(path), sess_options=options, providers=["CPUExecutionProvider"])


_CACHED_MODELS: LoadedModels | None = None


def load_models(root: Path | str | None = None) -> LoadedModels:
    base, manifest, _ = verify_models(root)
    models_dir = base / "models"
    return LoadedModels(
        detector=_make_session(models_dir / manifest["detector"]["file"]),
        aligner=_make_session(models_dir / manifest["aligner"]["file"]),
        recognizer=_make_session(models_dir / manifest["recognizer"]["file"]),
    )


def _default_models() -> LoadedModels:
    global _CACHED_MODELS
    if _CACHED_MODELS is None:
        _CACHED_MODELS = load_models()
    return _CACHED_MODELS


def _extract_embedding(
    recognizer: ort.InferenceSession, rgb_112: np.ndarray, keypoints_norm: np.ndarray
) -> tuple[list[float], float]:
    tensor = (rgb_112.astype(np.float32) / 255.0 - 0.5) / 0.5
    tensor = np.ascontiguousarray(np.transpose(tensor, (2, 0, 1))[np.newaxis, ...], dtype=np.float32)
    kps = np.ascontiguousarray(keypoints_norm.astype(np.float32)[np.newaxis, ...])
    inputs = recognizer.get_inputs()
    raw = recognizer.run(None, {inputs[0].name: tensor, inputs[1].name: kps})[0].reshape(-1)
    if raw.shape != (EMBEDDING_DIM,) or not np.isfinite(raw).all():
        raise ValueError("invalid_embedding")
    norm = float(np.linalg.norm(raw))
    if norm <= 0.0:
        raise ValueError("invalid_embedding")
    return (raw / norm).astype(np.float32).tolist(), norm


def analyze(data: bytes, models: LoadedModels | None = None) -> dict:
    if not data or len(data) > MAX_BYTES:
        raise ImageRejected("payload_limit")
    loaded = _default_models() if models is None else models
    working, original_dimensions = decode_working_rgb(data)
    try:
        rgb = np.array(working, dtype=np.uint8, copy=True)
    finally:
        working.close()

    height, width = rgb.shape[:2]
    detections = detect_faces(loaded.detector, rgb)
    if len(detections) > 64:
        raise ValueError("face_count_limit")

    faces: list[dict] = []
    for det in detections:
        box_w = det.x2 - det.x1
        box_h = det.y2 - det.y1
        min_side = min(box_w, box_h)
        if min_side < MIN_FACE_SIDE_USABLE:
            faces.append(
                {
                    "x": det.x1 / width,
                    "y": det.y1 / height,
                    "width": box_w / width,
                    "height": box_h / height,
                    "confidence": det.score,
                    "quality": "too_small",
                    "qualityScore": 0.0,
                    "embeddingNorm": None,
                    "poseScore": None,
                    "embedding": None,
                }
            )
            continue

        aligned = align_with_dfa(loaded.aligner, rgb, det.x1, det.y1, det.x2, det.y2, det.keypoints)
        embedding, embedding_norm = _extract_embedding(loaded.recognizer, aligned.rgb_112, aligned.keypoints_norm)
        quality, quality_score = classify_quality(
            min_side_px=min_side,
            det_confidence=det.score,
            dfa_score=aligned.dfa_score,
            pose_score=aligned.pose_score,
            sharpness=aligned.sharpness,
            embedding_norm=embedding_norm,
        )
        faces.append(
            {
                "x": det.x1 / width,
                "y": det.y1 / height,
                "width": box_w / width,
                "height": box_h / height,
                "confidence": det.score,
                "quality": quality,
                "qualityScore": quality_score,
                "embeddingNorm": round(embedding_norm, 6),
                "poseScore": round(aligned.pose_score, 6),
                "embedding": embedding if quality in ("anchor", "usable") else None,
            }
        )

    return {
        "modelVersion": MODEL_VERSION,
        "preprocessVersion": PREPROCESS_VERSION,
        "sourceSha256": hashlib.sha256(data).hexdigest(),
        "width": original_dimensions[0],
        "height": original_dimensions[1],
        "coordinateSpace": "exif-normalized",
        "faces": faces,
    }


def _handle_worker_request(data: bytes, models: LoadedModels) -> tuple[bool, bytes]:
    try:
        return True, json.dumps(analyze(data, models=models), allow_nan=False).encode("utf-8")
    except ImageRejected as error:
        return False, json.dumps({"error": str(error)}).encode("utf-8")


if __name__ == "__main__":
    if "--worker" in sys.argv[1:]:
        apply_worker_limits(default_bytes=_DEFAULT_WORKER_MEMORY_BYTES)
        hot_models = load_models()
        serve_worker(
            lambda payload: _handle_worker_request(payload, hot_models),
            error_payload=b'{"error":"inference_rejected"}',
        )
    else:
        try:
            if sys.platform == "linux":
                import resource

                resource.setrlimit(resource.RLIMIT_CPU, (85, 85))
                resource.setrlimit(resource.RLIMIT_AS, (_DEFAULT_WORKER_MEMORY_BYTES, _DEFAULT_WORKER_MEMORY_BYTES))
            print(json.dumps(analyze(sys.stdin.buffer.read(MAX_BYTES + 1)), allow_nan=False))
        except ImageRejected as error:
            print(json.dumps({"error": str(error)}))
            sys.exit(1)
        except Exception as error:
            logging.error("Inference failed (%s)", type(error).__name__)
            print('{"error":"inference_rejected"}')
            sys.exit(1)
