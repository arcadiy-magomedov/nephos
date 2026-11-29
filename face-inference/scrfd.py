"""Pure NumPy/OpenCV SCRFD-10G-KPS face detector (InsightFace ONNX format)."""

from __future__ import annotations

from dataclasses import dataclass

import cv2
import numpy as np

STRIDES = (8, 16, 32)
NUM_ANCHORS = 2
DEFAULT_INPUT_SIZE = 640
DEFAULT_SCORE_THRESHOLD = 0.50
DEFAULT_NMS_THRESHOLD = 0.40


@dataclass(frozen=True)
class ScrfdDetection:
    x1: float
    y1: float
    x2: float
    y2: float
    score: float
    keypoints: np.ndarray  # shape (5, 2) in original image pixel coordinates


def _anchor_centers(height: int, width: int, stride: int, num_anchors: int = NUM_ANCHORS) -> np.ndarray:
    grid_y, grid_x = np.mgrid[:height, :width]
    centers = np.stack([grid_x, grid_y], axis=-1).astype(np.float32) * float(stride)
    centers = centers.reshape(-1, 2)
    if num_anchors > 1:
        centers = np.stack([centers] * num_anchors, axis=1).reshape(-1, 2)
    return centers


def decode_distance_boxes(centers: np.ndarray, distances: np.ndarray) -> np.ndarray:
    x1 = centers[:, 0] - distances[:, 0]
    y1 = centers[:, 1] - distances[:, 1]
    x2 = centers[:, 0] + distances[:, 2]
    y2 = centers[:, 1] + distances[:, 3]
    return np.stack([x1, y1, x2, y2], axis=-1)


def decode_distance_keypoints(centers: np.ndarray, distances: np.ndarray) -> np.ndarray:
    points = []
    for index in range(0, distances.shape[1], 2):
        px = centers[:, 0] + distances[:, index]
        py = centers[:, 1] + distances[:, index + 1]
        points.append(np.stack([px, py], axis=-1))
    return np.stack(points, axis=1)


def nms(boxes: np.ndarray, scores: np.ndarray, threshold: float = DEFAULT_NMS_THRESHOLD) -> list[int]:
    if len(boxes) == 0:
        return []
    x1, y1, x2, y2 = boxes[:, 0], boxes[:, 1], boxes[:, 2], boxes[:, 3]
    areas = np.maximum(0.0, x2 - x1 + 1.0) * np.maximum(0.0, y2 - y1 + 1.0)
    order = scores.argsort()[::-1]
    keep: list[int] = []
    while order.size > 0:
        i = int(order[0])
        keep.append(i)
        if order.size == 1:
            break
        rest = order[1:]
        xx1 = np.maximum(x1[i], x1[rest])
        yy1 = np.maximum(y1[i], y1[rest])
        xx2 = np.minimum(x2[i], x2[rest])
        yy2 = np.minimum(y2[i], y2[rest])
        inter = np.maximum(0.0, xx2 - xx1 + 1.0) * np.maximum(0.0, yy2 - yy1 + 1.0)
        iou = inter / np.maximum(areas[i] + areas[rest] - inter, 1e-6)
        order = rest[iou <= threshold]
    return keep


def prepare_letterbox(rgb_image: np.ndarray, input_size: int = DEFAULT_INPUT_SIZE) -> tuple[np.ndarray, float]:
    """Letterbox an RGB uint8 image into a square float32 NCHW tensor for SCRFD."""
    height, width = rgb_image.shape[:2]
    scale = float(input_size) / float(max(height, width))
    new_w = max(1, min(input_size, round(width * scale)))
    new_h = max(1, min(input_size, round(height * scale)))
    resized = cv2.resize(rgb_image, (new_w, new_h), interpolation=cv2.INTER_LINEAR)
    canvas = np.zeros((input_size, input_size, 3), dtype=np.uint8)
    canvas[:new_h, :new_w, :] = resized
    tensor = (canvas.astype(np.float32) - 127.5) / 128.0
    tensor = np.transpose(tensor, (2, 0, 1))[np.newaxis, ...]
    return np.ascontiguousarray(tensor, dtype=np.float32), scale


def decode_scrfd_outputs(
    outputs: list[np.ndarray],
    *,
    input_size: int,
    scale: float,
    image_width: int,
    image_height: int,
    score_threshold: float = DEFAULT_SCORE_THRESHOLD,
    nms_threshold: float = DEFAULT_NMS_THRESHOLD,
) -> list[ScrfdDetection]:
    """Decode SCRFD-10G-KPS 9-output FPN tensors into NMS-filtered image-space detections."""
    if len(outputs) != 9:
        raise ValueError(f"Expected 9 SCRFD outputs, got {len(outputs)}")
    fmc = len(STRIDES)
    all_boxes: list[np.ndarray] = []
    all_scores: list[np.ndarray] = []
    all_kps: list[np.ndarray] = []
    for idx, stride in enumerate(STRIDES):
        scores = outputs[idx].reshape(-1)
        bbox_preds = outputs[idx + fmc].reshape(-1, 4) * float(stride)
        kps_preds = outputs[idx + fmc * 2].reshape(-1, 10) * float(stride)
        pos = np.where(scores >= score_threshold)[0]
        if pos.size == 0:
            continue
        feat_size = input_size // stride
        centers = _anchor_centers(feat_size, feat_size, stride, NUM_ANCHORS)
        boxes = decode_distance_boxes(centers[pos], bbox_preds[pos]) / scale
        kps = decode_distance_keypoints(centers[pos], kps_preds[pos]) / scale
        all_boxes.append(boxes)
        all_scores.append(scores[pos])
        all_kps.append(kps)
    if not all_boxes:
        return []
    boxes_cat = np.concatenate(all_boxes, axis=0)
    scores_cat = np.concatenate(all_scores, axis=0)
    kps_cat = np.concatenate(all_kps, axis=0)
    keep = nms(boxes_cat, scores_cat, threshold=nms_threshold)
    detections: list[ScrfdDetection] = []
    for idx in keep:
        x1 = float(np.clip(boxes_cat[idx, 0], 0.0, float(image_width)))
        y1 = float(np.clip(boxes_cat[idx, 1], 0.0, float(image_height)))
        x2 = float(np.clip(boxes_cat[idx, 2], 0.0, float(image_width)))
        y2 = float(np.clip(boxes_cat[idx, 3], 0.0, float(image_height)))
        if x2 <= x1 or y2 <= y1:
            continue
        detections.append(
            ScrfdDetection(
                x1=x1,
                y1=y1,
                x2=x2,
                y2=y2,
                score=float(scores_cat[idx]),
                keypoints=kps_cat[idx].astype(np.float32),
            )
        )
    detections.sort(key=lambda det: (det.x1, det.y1))
    return detections


def detect_faces(
    session,
    rgb_image: np.ndarray,
    *,
    input_size: int = DEFAULT_INPUT_SIZE,
    score_threshold: float = DEFAULT_SCORE_THRESHOLD,
    nms_threshold: float = DEFAULT_NMS_THRESHOLD,
) -> list[ScrfdDetection]:
    height, width = rgb_image.shape[:2]
    tensor, scale = prepare_letterbox(rgb_image, input_size=input_size)
    input_name = session.get_inputs()[0].name
    outputs = session.run(None, {input_name: tensor})
    return decode_scrfd_outputs(
        outputs,
        input_size=input_size,
        scale=scale,
        image_width=width,
        image_height=height,
        score_threshold=score_threshold,
        nms_threshold=nms_threshold,
    )
