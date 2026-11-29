"""Deterministic model-free unit tests for SCRFD decoding, Umeyama alignment, pose scoring, and quality tiers."""

import unittest

import numpy as np
from align import (
    ALIGNED_SIZE,
    REFERENCE_LANDMARKS,
    classify_quality,
    compute_pose_score,
    estimate_similarity_transform,
    extract_square_context_crop,
)
from scrfd import decode_scrfd_outputs, nms, prepare_letterbox


class ScrfdAndAlignTests(unittest.TestCase):
    def test_letterbox_preserves_aspect_ratio_and_range(self):
        img = np.full((320, 640, 3), 255, dtype=np.uint8)
        tensor, scale = prepare_letterbox(img, input_size=640)
        self.assertEqual((1, 3, 640, 640), tensor.shape)
        self.assertAlmostEqual(1.0, scale, places=6)
        self.assertGreater(float(tensor[0, 0, 10, 10]), 0.9)
        self.assertLess(float(tensor[0, 0, 500, 10]), -0.9)

    def test_nms_suppresses_overlapping_lower_scoring_boxes(self):
        boxes = np.array([[10, 10, 110, 110], [12, 12, 112, 112], [200, 200, 300, 300]], dtype=np.float32)
        scores = np.array([0.85, 0.95, 0.70], dtype=np.float32)
        self.assertEqual([1, 2], nms(boxes, scores, threshold=0.4))

    def test_scrfd_decode_maps_stride_anchor_back_to_image_space(self):
        outputs = [
            np.zeros((12800, 1), dtype=np.float32),
            np.zeros((3200, 1), dtype=np.float32),
            np.zeros((800, 1), dtype=np.float32),
            np.zeros((12800, 4), dtype=np.float32),
            np.zeros((3200, 4), dtype=np.float32),
            np.zeros((800, 4), dtype=np.float32),
            np.zeros((12800, 10), dtype=np.float32),
            np.zeros((3200, 10), dtype=np.float32),
            np.zeros((800, 10), dtype=np.float32),
        ]
        # Stride 32 feature map is 20x20, 2 anchors per cell -> cell (row=5, col=4) => center (128, 160).
        idx = (5 * 20 + 4) * 2
        outputs[2][idx, 0] = 0.92
        outputs[5][idx] = [2.0, 2.0, 2.0, 2.0]  # 64px in each direction -> [64, 96, 192, 224]
        outputs[8][idx] = [-0.5, -0.5, 0.5, -0.5, 0.0, 0.0, -0.4, 0.6, 0.4, 0.6]
        dets = decode_scrfd_outputs(outputs, input_size=640, scale=0.5, image_width=1280, image_height=960)
        self.assertEqual(1, len(dets))
        det = dets[0]
        self.assertAlmostEqual(128.0, det.x1, places=3)
        self.assertAlmostEqual(192.0, det.y1, places=3)
        self.assertAlmostEqual(384.0, det.x2, places=3)
        self.assertAlmostEqual(448.0, det.y2, places=3)
        self.assertAlmostEqual(0.92, det.score, places=5)
        self.assertEqual((5, 2), det.keypoints.shape)

    def test_umeyama_similarity_transform_recovers_exact_scale_and_rotation(self):
        angle = np.deg2rad(15.0)
        rot = np.array([[np.cos(angle), -np.sin(angle)], [np.sin(angle), np.cos(angle)]], dtype=np.float32)
        src = (REFERENCE_LANDMARKS * 1.8) @ rot.T + np.array([[30.0, 40.0]], dtype=np.float32)
        mat = estimate_similarity_transform(src, REFERENCE_LANDMARKS)
        projected = np.hstack([src, np.ones((5, 1), dtype=np.float32)]) @ mat.T
        np.testing.assert_allclose(REFERENCE_LANDMARKS, projected, atol=1e-3)

    def test_square_context_crop_handles_border_padding_cleanly(self):
        img = np.full((100, 100, 3), 200, dtype=np.uint8)
        crop, (left, top, side) = extract_square_context_crop(img, 0.0, 0.0, 40.0, 40.0, expansion=1.5)
        self.assertEqual((side, side, 3), crop.shape)
        self.assertLess(left, 0)
        self.assertLess(top, 0)
        self.assertEqual(0, int(crop[0, 0, 0]))
        self.assertEqual(200, int(crop[side // 2, side // 2, 0]))

    def test_pose_score_distinguishes_frontal_from_extreme_profile(self):
        frontal = compute_pose_score(REFERENCE_LANDMARKS)
        profile_pts = REFERENCE_LANDMARKS.copy()
        profile_pts[2, 0] = profile_pts[1, 0] + 5.0  # nose shifted past right eye
        profile = compute_pose_score(profile_pts)
        self.assertGreater(frontal, 0.90)
        self.assertLess(profile, 0.45)

    def test_quality_tiers_gate_small_blurry_usable_and_anchor_faces(self):
        q_small, s_small = classify_quality(
            min_side_px=24.0, det_confidence=0.95, dfa_score=0.9, pose_score=0.9, sharpness=0.8, embedding_norm=20.0
        )
        self.assertEqual(("too_small", 0.0), (q_small, s_small))

        q_low, s_low = classify_quality(
            min_side_px=64.0, det_confidence=0.90, dfa_score=0.8, pose_score=0.8, sharpness=0.002, embedding_norm=20.0
        )
        self.assertEqual(("low_quality", 0.0), (q_low, s_low))

        q_usable, s_usable = classify_quality(
            min_side_px=40.0, det_confidence=0.75, dfa_score=0.7, pose_score=0.6, sharpness=0.03, embedding_norm=16.0
        )
        self.assertEqual("usable", q_usable)
        self.assertGreater(s_usable, 0.0)

        q_anchor, s_anchor = classify_quality(
            min_side_px=96.0, det_confidence=0.92, dfa_score=0.99, pose_score=0.92, sharpness=0.6, embedding_norm=16.0
        )
        self.assertEqual("anchor", q_anchor)
        self.assertGreater(s_anchor, s_usable)
        self.assertEqual(112, ALIGNED_SIZE)


if __name__ == "__main__":
    unittest.main()
