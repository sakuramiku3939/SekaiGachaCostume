"""Offline geometry regressions; no game assets or Unity Editor required."""
import struct
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "web_host"))
import hair_swap_processor as hp


def face(triangle):
    right = np.asarray(triangle, dtype=np.float64) / 1000.0
    points = np.vstack([right, right * [-1, 1, 1]])
    skin = hp.ExtractedSubMesh("skin", "face", np.arange(6), None, None)
    return hp.ExtractedMesh("Face", points, np.zeros((6, 2)), np.ones(6), [skin])


class HairFitTest(unittest.TestCase):
    def setUp(self):
        self.src = face([[28, 75, 0], [30, 62, 0], [30, 83, 0]])
        self.dst = face([[28, 53, 0], [28, 97, 0], [45, 75, 0]])
        self.hair = self.src.positions_unity[[0, 3]]
        self.metrics = {"browY": 0.1, "yMin": 0.01}

    def seam(self, target):
        return hp._fit_ear_seam(self.hair, self.hair.copy(), np.ones(2), self.src,
                                target, self.metrics, self.metrics)

    def test_projection_clamps_and_handles_collapsed_edges(self):
        edges = np.array([[[0, 0, 0], [4, 0, 0]], [[8, 0, 0], [8, 0, 0]]])
        p, d = hp._nearest_border(np.array([[2, 1, 0], [5, 0, 0], [8, 0, 0]]), edges)
        np.testing.assert_allclose(p, [[2, 0, 0], [4, 0, 0], [8, 0, 0]])
        np.testing.assert_allclose(d, [1, 1, 0])

    def test_sparse_boundary_has_better_alternative(self):
        result = self.seam(self.dst)
        self.assertGreater(result.gap_mm, 3)
        self.assertLess(result.alternative_gap_mm, result.gap_mm - 0.5)
        np.testing.assert_allclose(result.alternative[0], result.alternative[1] * [-1, 1, 1])
        self.assertIsNone(self.seam(self.src).alternative)

    def test_missing_border_skips_correction(self):
        self.dst.submeshes.clear()
        result = self.seam(self.dst)
        self.assertIsNone(result.gap_mm)
        np.testing.assert_array_equal(result.positions, self.hair)

    def test_pushout_rejects_extra_clipping_and_masks_both_counts(self):
        v = self.src.positions_unity.copy()
        ear = hp._EarFit(np.array([0]), v, 5.0, v + 0.001, 1.0)
        def clip(*depths):
            return np.array([*depths, 0, 0, 0, 0], dtype=np.float32)

        for depth, accepted in [(0.0, True), (0.4, False)]:
            with self.subTest(depth=depth), patch.object(hp, "_fit_ear_seam", return_value=ear), \
                    patch.object(hp, "_measure_head_clipping_mm", side_effect=[clip(9, 2), clip(8, 0), clip(7, depth)]):
                result = hp.compute_hair_fit_delta(self.src, self.src, self.dst)
                metrics = result["metrics"]
                self.assertEqual(metrics["earSeamProjected"], accepted)
                self.assertEqual(metrics["earSeamMaxMm"], 1.0 if accepted else 5.0)
                self.assertEqual((metrics["clipBeforeCount"], metrics["clipAfterCount"]), (1, 0))
                self.assertEqual(metrics["clipBeforeMaxMm"], 2.0)
                self.assertEqual(struct.unpack_from("<III", result["deltaBytes"]), (hp.SHFD_MAGIC, 1, 6))
                self.assertEqual(len(result["deltaBytes"]), 24 + 12 * 6)


if __name__ == "__main__":
    unittest.main()
