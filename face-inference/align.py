"""CVLFace DFA alignment, Umeyama similarity transform, pose scoring, and two-tier quality gating."""

from __future__ import annotations

import math
from dataclasses import dataclass

import cv2
import numpy as np

# Canonical 112x112 5-point ArcFace/CVLFace reference landmarks (left eye, right eye, nose, left mouth, right mouth).
REFERENCE_LANDMARKS = np.array(
    [
        [38.29459953, 51.69630051],
        [73.53179932, 51.50139999],
        [56.02519989, 71.73660278],
        [41.54930115, 92.36550140],
        [70.72990036, 92.20410156],
    ],
    dtype=np.float32,
)

DFA_INPUT_SIZE = 160
ALIGNED_SIZE = 112
CROP_EXPANSION = 1.5
MIN_FACE_SIDE_USABLE = 32.0
MIN_FACE_SIDE_ANCHOR = 48.0
MIN_EMBEDDING_NORM_USABLE = 1.0
MIN_SHARPNESS_USABLE = 0.005
MIN_SHARPNESS_ANCHOR = 0.08
MIN_CONFIDENCE_ANCHOR = 0.65
MIN_DFA_SCORE_USABLE = 0.25
MIN_DFA_SCORE_ANCHOR = 0.50
MIN_POSE_SCORE_ANCHOR = 0.45


@dataclass(frozen=True)
class AlignedFace:
    rgb_112: np.ndarray  # shape (112, 112, 3) uint8 RGB
    keypoints_norm: np.ndarray  # shape (5, 2) float32 in [0, 1]
    dfa_score: float
    pose_score: float
    sharpness: float


def estimate_similarity_transform(src: np.ndarray, dst: np.ndarray = REFERENCE_LANDMARKS) -> np.ndarray:
    """Closed-form Umeyama 2D similarity transform (matching skimage.transform.SimilarityTransform)."""
    src_f = np.asarray(src, dtype=np.float64)
    dst_f = np.asarray(dst, dtype=np.float64)
    if src_f.shape != (5, 2) or dst_f.shape != (5, 2):
        raise ValueError("Expected (5, 2) landmark arrays")
    src_mean = src_f.mean(axis=0)
    dst_mean = dst_f.mean(axis=0)
    src_demean = src_f - src_mean
    dst_demean = dst_f - dst_mean
    cov = (dst_demean.T @ src_demean) / 5.0
    u, singular, vt = np.linalg.svd(cov)
    d = np.ones(2, dtype=np.float64)
    if np.linalg.det(cov) < 0:
        d[1] = -1.0
    rot = u @ np.diag(d) @ vt
    var_src = float(np.mean(np.sum(src_demean**2, axis=1)))
    if var_src <= 1e-12:
        raise ValueError("Degenerate landmarks")
    scale = float(np.sum(singular * d)) / var_src
    trans = dst_mean - scale * (rot @ src_mean)
    matrix = np.zeros((2, 3), dtype=np.float64)
    matrix[:, :2] = scale * rot
    matrix[:, 2] = trans
    return matrix.astype(np.float32)


def extract_square_context_crop(
    rgb_image: np.ndarray,
    x1: float,
    y1: float,
    x2: float,
    y2: float,
    *,
    expansion: float = CROP_EXPANSION,
) -> tuple[np.ndarray, tuple[int, int, int]]:
    """Extract a zero-padded square context crop centered on the detected face box."""
    img_h, img_w = rgb_image.shape[:2]
    bw = max(1.0, x2 - x1)
    bh = max(1.0, y2 - y1)
    cx = (x1 + x2) * 0.5
    cy = (y1 + y2) * 0.5
    side = max(16, round(max(bw, bh) * expansion))
    left = round(cx - side * 0.5)
    top = round(cy - side * 0.5)
    right = left + side
    bottom = top + side

    crop = np.zeros((side, side, 3), dtype=np.uint8)
    src_x1 = max(0, left)
    src_y1 = max(0, top)
    src_x2 = min(img_w, right)
    src_y2 = min(img_h, bottom)
    if src_x2 > src_x1 and src_y2 > src_y1:
        dst_x1 = src_x1 - left
        dst_y1 = src_y1 - top
        crop[dst_y1 : dst_y1 + (src_y2 - src_y1), dst_x1 : dst_x1 + (src_x2 - src_x1)] = rgb_image[
            src_y1:src_y2, src_x1:src_x2
        ]
    return crop, (left, top, side)


def compute_pose_score(keypoints: np.ndarray) -> float:
    """Estimate geometric frontality in [0, 1] from 5 landmarks (eyes, nose, mouth corners)."""
    pts = np.asarray(keypoints, dtype=np.float64)
    if pts.shape != (5, 2) or not np.isfinite(pts).all():
        return 0.0
    left_eye, right_eye, nose, left_mouth, right_mouth = pts
    eye_vec = right_eye - left_eye
    eye_dist = float(np.linalg.norm(eye_vec))
    if eye_dist < 1e-3:
        return 0.0
    # Horizontal yaw symmetry: compare nose projection along eye axis to eye midpoint.
    eye_mid = (left_eye + right_eye) * 0.5
    eye_unit = eye_vec / eye_dist
    nose_offset = abs(float(np.dot(nose - eye_mid, eye_unit))) / (eye_dist * 0.5)
    yaw_score = max(0.0, 1.0 - min(1.0, nose_offset))

    # Mouth-eye horizontal consistency (catches severe 3/4 profile distortion).
    mouth_mid = (left_mouth + right_mouth) * 0.5
    mouth_dist = float(np.linalg.norm(right_mouth - left_mouth))
    mouth_ratio = min(mouth_dist, eye_dist) / max(mouth_dist, eye_dist)
    mouth_score = max(0.0, min(1.0, mouth_ratio / 0.75))

    # Pitch balance: nose vertical position between eye midpoint and mouth midpoint.
    face_axis = mouth_mid - eye_mid
    face_len = float(np.linalg.norm(face_axis))
    if face_len < 1e-3:
        return 0.0
    vertical_pos = float(np.dot(nose - eye_mid, face_axis / face_len)) / face_len
    pitch_penalty = abs(vertical_pos - 0.50) * 2.0
    pitch_score = max(0.0, 1.0 - min(1.0, pitch_penalty))

    return float(max(0.0, min(1.0, 0.55 * yaw_score + 0.25 * pitch_score + 0.20 * mouth_score)))


def compute_sharpness(rgb_112: np.ndarray) -> float:
    """Contrast-normalized Laplacian variance on 112x112 face crop (separates blur from dark lighting)."""
    gray = cv2.cvtColor(rgb_112, cv2.COLOR_RGB2GRAY)
    std = float(np.std(gray))
    if std < 1.0:
        return 0.0
    normalized = (gray.astype(np.float32) - float(np.mean(gray))) / std
    return float(cv2.Laplacian(normalized, cv2.CV_32F).var())


def align_with_dfa(
    dfa_session,
    rgb_image: np.ndarray,
    x1: float,
    y1: float,
    x2: float,
    y2: float,
    scrfd_keypoints: np.ndarray,
) -> AlignedFace:
    """Run DFA MobileNet refinement on a padded crop, then warp to 112x112 RGB + normalized keypoints."""
    crop, (left, top, side) = extract_square_context_crop(rgb_image, x1, y1, x2, y2)
    resized = cv2.resize(crop, (DFA_INPUT_SIZE, DFA_INPUT_SIZE), interpolation=cv2.INTER_LINEAR)
    dfa_input = (resized.astype(np.float32) / 255.0 - 0.5) / 0.5
    dfa_input = np.ascontiguousarray(np.transpose(dfa_input, (2, 0, 1))[np.newaxis, ...], dtype=np.float32)

    input_name = dfa_session.get_inputs()[0].name
    agg = dfa_session.run(None, {input_name: dfa_input})[0][0]  # shape (16,): [bbox(4), cls(2), ldmk(10)]
    cls_logits = agg[4:6].astype(np.float64)
    cls_shift = cls_logits - np.max(cls_logits)
    probs = np.exp(cls_shift) / np.sum(np.exp(cls_shift))
    dfa_score = float(probs[1])
    dfa_ldmks_crop = agg[6:16].reshape(5, 2).astype(np.float32) * float(side)

    # Validate DFA landmarks stay near the face crop; otherwise fall back to SCRFD 5-point landmarks.
    scrfd_crop = np.asarray(scrfd_keypoints, dtype=np.float32) - np.array([[float(left), float(top)]], dtype=np.float32)
    dfa_in_bounds = bool(
        np.isfinite(dfa_ldmks_crop).all()
        and np.all(dfa_ldmks_crop >= -0.15 * side)
        and np.all(dfa_ldmks_crop <= 1.15 * side)
    )
    use_dfa = dfa_in_bounds and dfa_score >= MIN_DFA_SCORE_USABLE
    chosen_ldmks = dfa_ldmks_crop if use_dfa else scrfd_crop

    matrix = estimate_similarity_transform(chosen_ldmks, REFERENCE_LANDMARKS)
    aligned_rgb = cv2.warpAffine(
        crop,
        matrix,
        (ALIGNED_SIZE, ALIGNED_SIZE),
        flags=cv2.INTER_LINEAR,
        borderMode=cv2.BORDER_CONSTANT,
        borderValue=(0, 0, 0),
    )
    ones = np.ones((5, 1), dtype=np.float32)
    projected = np.hstack([chosen_ldmks, ones]) @ matrix.T
    keypoints_norm = np.clip(projected / float(ALIGNED_SIZE), 0.0, 1.0).astype(np.float32)
    pose_score = compute_pose_score(projected)
    sharpness = compute_sharpness(aligned_rgb)
    return AlignedFace(
        rgb_112=aligned_rgb,
        keypoints_norm=keypoints_norm,
        dfa_score=dfa_score,
        pose_score=pose_score,
        sharpness=sharpness,
    )


def classify_quality(
    *,
    min_side_px: float,
    det_confidence: float,
    dfa_score: float,
    pose_score: float,
    sharpness: float,
    embedding_norm: float | None,
) -> tuple[str, float]:
    """Classify face into too_small / low_quality / usable / anchor and compute qualityScore in [0, 1]."""
    if min_side_px < MIN_FACE_SIDE_USABLE:
        return "too_small", 0.0
    if embedding_norm is None or not math.isfinite(embedding_norm) or embedding_norm < MIN_EMBEDDING_NORM_USABLE:
        return "low_quality", 0.0
    if dfa_score < MIN_DFA_SCORE_USABLE or not math.isfinite(sharpness) or sharpness < MIN_SHARPNESS_USABLE:
        return "low_quality", 0.0

    # Combine contrast-normalized sharpness, pose frontality, face pixel size, and detector/aligner confidence.
    sharp_factor = max(0.0, min(1.0, math.log1p(sharpness / 0.05) / math.log1p(12.0)))
    size_factor = max(0.0, min(1.0, (min_side_px - MIN_FACE_SIDE_USABLE) / 64.0))
    conf_factor = max(0.0, min(1.0, (det_confidence - 0.50) / 0.45))
    dfa_factor = max(0.0, min(1.0, (dfa_score - MIN_DFA_SCORE_USABLE) / 0.65))
    raw_quality = 0.35 * sharp_factor + 0.30 * pose_score + 0.15 * size_factor + 0.10 * conf_factor + 0.10 * dfa_factor
    quality_score = float(max(0.0, min(1.0, raw_quality)))

    is_anchor = (
        min_side_px >= MIN_FACE_SIDE_ANCHOR
        and det_confidence >= MIN_CONFIDENCE_ANCHOR
        and dfa_score >= MIN_DFA_SCORE_ANCHOR
        and pose_score >= MIN_POSE_SCORE_ANCHOR
        and sharpness >= MIN_SHARPNESS_ANCHOR
    )
    return ("anchor" if is_anchor else "usable"), round(quality_score, 6)
