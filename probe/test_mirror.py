"""mirror.py のテスト。probe/alphadefect-mirror.patch を当ててビルドしたエンジンが要る。

    .venv\\Scripts\\python.exe -I probe/test_mirror.py
"""
from __future__ import annotations

import json
import os

import numpy as np
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from mirror import Mirror, combat_diff, extra_picks, loose_equal, match_labels, match_optional, open_engine, parse, rpc  # noqa: E402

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

    def test_a_card_already_picked_is_an_extra_pick_on_the_engine_side(self):
        self.assertTrue(extra_picks(["选 A", "选 B", "确认"], ["选 A", "选 A", "选 B"]))

    def test_same_cards_are_no_extra_pick_whatever_else_the_engine_offers(self):
        self.assertFalse(extra_picks(["选 B", "选 A"], ["选 A", "选 B", "确认", "用 X"]))

    def test_optional_labels_take_unused_candidates_or_none(self):
        self.assertEqual(match_optional([1], ["用 X", "丢弃 X", "用 X"], ["买 A", "离开", "丢弃 X", "用 X"]), [1, 3, 2, None])


class OpenEngineTest(unittest.TestCase):
    def test_the_engine_starts_under_the_environment_inherited_from_the_game(self):
        lib = Path("C:/Program Files (x86)/Steam/steamapps/common/Slay the Spire 2/libsentry.windows.release.x86_64.dll")
        if not lib.exists():
            self.skipTest("ゲームが入っていない")
        os.environ["SENTRY_GODOT_LIB_PATH"] = str(lib)
        engine = open_engine()
        try:
            self.assertEqual(parse(rpc(engine, dict(BASE, op="reset", seed="MT1"))).decision.name, "EVENT")
        finally:
            engine.close()


class EventCombatSaveTest(unittest.TestCase):

    def test_a_save_after_a_rewardless_event_combat_resumes_the_event(self):
        save = json.loads((Path(__file__).parent / "fixtures/event-combat-won.save.json").read_text(encoding="utf-8"))
        engine = open_engine(Path(os.environ["SPIRE_COACH_ENGINE"]) if "SPIRE_COACH_ENGINE" in os.environ else None)
        try:
            mirror = Mirror(engine, {"mode": "run", "labels": True, "route_summary": True, "obs_format": 28, "auto_gold": False, "auto_relics": False})
            mirror.load(save)
            self.assertEqual(mirror.locate_labels("REWARDS", ["离开", "丢弃 ENERGY_POTION"]), [0, 2])
        finally:
            engine.close()


class HookChoiceTest(unittest.TestCase):

    def test_a_choice_at_turn_start_opens_after_the_rest_of_the_turn_start(self):
        """Choices Paradox の選択画面が開く時点で、リビングシールドの Rampart はもうタレット操作員にブロックを付けている。"""
        save = json.loads((Path(__file__).parent / "fixtures/choices-paradox-rampart.save.json").read_text(encoding="utf-8"))
        engine = open_engine(Path(os.environ["SPIRE_COACH_ENGINE"]) if "SPIRE_COACH_ENGINE" in os.environ else None)
        try:
            mirror = Mirror(engine, {"mode": "run", "labels": True, "route_summary": True, "obs_format": 28, "auto_gold": False, "auto_relics": False})
            mirror.load(save)
            mirror.frame([])
            state = json.loads(rpc(engine, {"op": "state"}))
            self.assertEqual((state["decision"], [e["block"] for e in state["enemies"]]), ("CardSelect", [0, 25]))
        finally:
            engine.close()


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

    def test_loose_equal_ignores_a_relic_used_this_combat_flag_left_over_from_combat(self):
        a, b = parse(self.card_reward), parse(self.card_reward)
        relic = int(np.flatnonzero(b.tok_ints[:, 0] == 5)[0])
        b.tok_feats[relic, 6] = 1
        self.assertTrue(loose_equal(a, b))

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


class CombatDiffTest(unittest.TestCase):
    STATE = {"decision": "COMBAT", "rng_counters": {"Shuffle": 1}, "round": 1,
             "player": {"hp": 70, "energy": 3}, "hand": [{"id": "BASH", "up": 0}], "draw": [{"id": "A"}, {"id": "B"}],
             "discard": [], "exhaust": [], "enemies": [{"id": "JAW_WORM", "hp": 40}], "choices": [["end_turn"]]}

    def test_ignores_what_the_player_cannot_see(self):
        mine = dict(self.STATE, decision=None, rng_counters={"Shuffle": 9}, draw=[{"id": "B"}, {"id": "A"}])
        del mine["choices"]
        self.assertEqual(combat_diff(mine, self.STATE), [])

    def test_names_the_parts_that_differ(self):
        self.assertEqual(combat_diff(dict(self.STATE, hand=[]), self.STATE), ["hand"])


def first_combat(env, seed: str) -> dict:
    """アクション 0 で進め、最初の戦闘の 1 手目になったときの、部屋に入るときのセーブを返す。"""
    raw = rpc(env, dict(BASE, op="reset", seed=seed))
    while parse(raw).decision.name != "COMBAT":
        raw = rpc(env, {"op": "step", "action": 0})
    return json.loads(rpc(env, {"op": "save", "last": True}))


class LocateCombatTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.env = open_engine()
        cls.save = first_combat(cls.env, "LOCATE1")

    def test_finds_the_turn_after_the_cards_the_player_played(self):
        rpc(self.env, dict(BASE, op="reset", save=self.save))
        raw = rpc(self.env, {"op": "step", "action": 1})
        want = json.loads(rpc(self.env, {"op": "state"}))
        labels = list(parse(raw).labels)
        mirror = Mirror(self.env, BASE)
        mirror.load(self.save)
        self.assertEqual(mirror.locate_combat(labels, want), list(range(len(labels))))
        self.assertEqual(mirror.path, [1])

    def test_selection_inside_a_combat_is_told_apart_by_the_combat_state(self):
        rpc(self.env, dict(BASE, op="reset", save=self.save))
        raw = rpc(self.env, {"op": "step", "action": 1})
        want = json.loads(rpc(self.env, {"op": "state"}))
        mirror = Mirror(self.env, BASE)
        mirror.load(self.save)
        self.assertIsNotNone(mirror.locate_labels("COMBAT", list(parse(raw).labels)[:1], state=want, combat=True))
        self.assertEqual(mirror.path, [1])

    def test_frames_after_a_match_replay_from_the_matched_position(self):
        mirror = Mirror(self.env, BASE)
        mirror.load(self.save)
        rpc(self.env, dict(BASE, op="reset", save=self.save))
        raw = rpc(self.env, {"op": "step", "action": 0})
        mirror.locate_combat(list(parse(raw).labels), json.loads(rpc(self.env, {"op": "state"})))
        self.assertEqual(mirror.anchor, [0])
        self.assertEqual(mirror.frame([0, 1]), rpc(self.env, {"op": "restore", "slot": 0, "replay": [0, 1]}))
        self.assertEqual(mirror.frame([1]), rpc(self.env, {"op": "restore", "slot": 0, "replay": [1]}))


class MinigameTest(unittest.TestCase):
    def test_the_mirror_follows_each_divination(self):
        save = json.loads((Path(__file__).parent / "fixtures/crystal-sphere.save.json").read_text(encoding="utf-8"))
        engine = open_engine(Path(os.environ["SPIRE_COACH_ENGINE"]) if "SPIRE_COACH_ENGINE" in os.environ else None)
        try:
            mirror = Mirror(engine, {"mode": "run", "labels": True, "route_summary": True, "obs_format": 28, "auto_gold": False, "auto_relics": False})
            mirror.load(save)
            for path in ([0], [0, 1], [0, 1, 0]):
                labels = list(parse(mirror.frame(path)).labels)
                self.assertEqual(mirror.locate_labels("MINIGAME", labels), list(range(len(labels))))
                self.assertEqual(mirror.path, path)
        finally:
            engine.close()


if __name__ == "__main__":
    unittest.main()
