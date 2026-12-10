"""mirror.py のテスト。probe/alphadefect-mirror.patch を当ててビルドしたエンジンが要る。

    .venv\\Scripts\\python.exe -I probe/test_mirror.py
"""
from __future__ import annotations

import json

import numpy as np
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from mirror import Mirror, loose_equal, match_labels, match_optional, open_engine, parse, rpc  # noqa: E402

BASE = {"mode": "run", "character": "IRONCLAD", "ascension": 0, "labels": True, "route_summary": True, "obs_format": 28}


def reach_after_combat_save(env, seed: str) -> tuple[dict, bytes]:
    """アクション 0 で進め、戦闘勝利時のセーブが書かれた直後のフレームとそのセーブを返す。"""
    raw = rpc(env, dict(BASE, op="reset", seed=seed))
    last = None
    while True:
        sv = rpc(env, {"op": "save", "last": True}).decode()
        if sv != last:
            last = sv
            if parse(raw).decision.name == "REWARDS":
                return json.loads(sv), raw
        raw = rpc(env, {"op": "step", "action": 0})


class MatchLabelsTest(unittest.TestCase):
    def test_maps_each_label_to_the_engine_candidate_in_order(self):
        self.assertEqual(match_labels(["选 B", "选 A", "选 A"], ["选 A", "选 B", "选 A", "确认"]), [1, 0, 2])

    def test_fails_when_a_label_is_missing(self):
        self.assertIsNone(match_labels(["选 A", "选 A"], ["选 A", "选 B"]))

    def test_optional_labels_take_unused_candidates_or_none(self):
        self.assertEqual(match_optional([1], ["用 X", "丢弃 X", "用 X"], ["买 A", "离开", "丢弃 X", "用 X"]), [1, 3, 2, None])


class MirrorTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.game, cls.engine = open_engine(), open_engine()
        cls.save, cls.root = reach_after_combat_save(cls.game, "MT1")
        cls.card_reward = rpc(cls.game, {"op": "step", "action": 0})
        assert parse(cls.card_reward).decision.name == "CARD_REWARD"
        cls.mirror = Mirror(cls.engine, BASE)

    @classmethod
    def tearDownClass(cls):
        cls.game.close()
        cls.engine.close()

    def setUp(self):
        self.mirror.load(self.save)

    def test_locate_finds_the_frame_right_after_the_save(self):
        self.assertEqual(self.mirror.locate(self.root), [])

    def test_loose_equal_ignores_relic_counters_left_over_from_combat(self):
        a, b = parse(self.card_reward), parse(self.card_reward)
        relic = int(np.flatnonzero(b.tok_ints[:, 0] == 5)[0])
        b.tok_feats[relic, 0] += 1
        self.assertTrue(loose_equal(a, b))
        b.tok_feats[relic, 1] += 1
        self.assertFalse(loose_equal(a, b))

    def test_loose_equal_does_not_ignore_other_tokens(self):
        a, b = parse(self.card_reward), parse(self.card_reward)
        other = int(np.flatnonzero(b.tok_ints[:, 0] != 5)[0])
        b.tok_feats[other, 0] += 1
        self.assertFalse(loose_equal(a, b))

    def test_locate_follows_out_of_combat_actions_from_the_save(self):
        self.assertEqual(self.mirror.locate(self.card_reward), [0])

    def test_locate_labels_finds_the_screen_and_maps_the_candidates(self):
        labels = parse(self.card_reward).labels
        self.assertEqual(self.mirror.locate_labels("CARD_REWARD", [labels[-1], labels[0]]), [len(labels) - 1, 0])
        self.assertEqual(self.mirror.path, [0])

    def test_locate_labels_tells_same_screens_apart_by_the_player(self):
        game = open_engine()
        try:
            reach_after_combat_save(game, "MT1")
            rpc(game, {"op": "step", "action": 0})
            rewards = parse(rpc(game, {"op": "step", "action": 1}))
            player = json.loads(rpc(game, {"op": "player"}))["snapshot"]
        finally:
            game.close()
        self.mirror.locate_labels(rewards.decision.name, list(rewards.labels), player)
        self.assertEqual(self.mirror.path, [0, 1])

    def test_locate_labels_gives_up_when_no_screen_has_the_labels(self):
        self.assertIsNone(self.mirror.locate_labels("CARD_REWARD", ["拿 NO_SUCH_CARD"]))

    def test_locate_gives_up_on_a_frame_from_another_run(self):
        other = open_engine()
        try:
            _, frame = reach_after_combat_save(other, "MT2")
        finally:
            other.close()
        self.assertIsNone(self.mirror.locate(frame))

    def test_branches_give_one_frame_per_candidate_and_salt(self):
        self.mirror.locate(self.card_reward)
        base, children = self.mirror.branches([1, 2, 3])
        self.assertEqual((len(base), [len(c) for c in children]), (3, [3] * len(children)))


if __name__ == "__main__":
    unittest.main()
