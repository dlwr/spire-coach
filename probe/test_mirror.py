"""mirror.py のテスト。probe/alphadefect-mirror.patch を当ててビルドしたエンジンが要る。

    .venv\\Scripts\\python.exe -I probe/test_mirror.py
"""
from __future__ import annotations

import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from mirror import Mirror, open_engine, parse, rpc  # noqa: E402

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

    def test_locate_follows_out_of_combat_actions_from_the_save(self):
        self.assertEqual(self.mirror.locate(self.card_reward), [0])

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
