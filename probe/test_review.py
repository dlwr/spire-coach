"""review.py のテスト。

    .venv\\Scripts\\python.exe -I probe/test_review.py
"""
from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from review import Review  # noqa: E402


class ReviewTest(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.log = Path(self.dir.name) / "review.jsonl"
        self.review = Review(self.log)

    def tearDown(self):
        self.dir.cleanup()

    def lines(self) -> list[dict]:
        return [json.loads(x) for x in self.log.read_text(encoding="utf-8").splitlines()]

    def test_the_next_located_path_tells_which_candidate_was_taken(self):
        self.review.decided({"kind": "CARD_REWARD", "labels": ["拿 A", "拿 B", "Skip"]}, path=[0])
        self.review.located([0, 1, 0])
        self.assertEqual(self.lines()[0]["chosen"], "拿 B")

    def test_the_next_save_tells_which_map_node_was_entered(self):
        self.review.decided({"kind": "MAP", "labels": ["→ (0,2) Shop", "→ (1,2) Unknown"]}, path=[])
        self.review.saved({"visited_map_coords": [{"col": 0, "row": 1}, {"col": 1, "row": 2}]})
        self.assertEqual(self.lines()[0]["chosen"], "→ (1,2) Unknown")

    def test_a_decision_that_cannot_be_traced_is_logged_without_a_choice(self):
        self.review.decided({"kind": "SHOP", "labels": ["买 A (50)", "离开"]}, path=[])
        self.review.saved({"visited_map_coords": [{"col": 0, "row": 3}]})
        self.assertIsNone(self.lines()[0]["chosen"])

    def test_reevaluating_the_same_decision_does_not_log_it(self):
        self.review.decided({"kind": "EVENT", "labels": ["A", "B"]}, path=[2])
        self.review.located([2])
        self.assertFalse(self.log.exists())


if __name__ == "__main__":
    unittest.main()
