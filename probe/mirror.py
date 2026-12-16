"""実機に追従するヘッドレスエンジン（ミラー）。

実機が書いたランのセーブ（部屋に入るとき・戦闘に勝ったとき）を読み込み、そこから局外の候補を幅優先でたどって、
MOD が送ってきた観測フレームとバイト単位で一致する局面を探す。戦闘の操作は記録しなくてよい（戦闘が終わると必ずセーブが書かれる）。
ΔV 用には、一致した局面で見えない未来を branch（AlphaDefect の公平な重設）で入れ替えた世界をいくつか作り、候補ごとに一歩進めたフレームを返す。
実機と同じシードの未来をそのまま覗くと、本当の結果に引っ張られた評価になるため。
"""
from __future__ import annotations

import json
import os
import sys

import numpy as np
import time
from collections import Counter, deque
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from mirror_check import diff  # noqa: E402
from offcombat import AD_DEFAULT, dotnet_root  # noqa: E402

GAME = AD_DEFAULT / "game-v0.115.0"
sys.path.insert(0, str(GAME / "python"))
from sts2env import env as envmod  # noqa: E402
from sts2env.protocol import parse  # noqa: E402

RELIC_TOKEN = 5
LEFT_OVER_RELIC_FEATS = [0, 6]
SELECTED_CARD = 13

STOP = {"COMBAT", "GAME_OVER"}


def open_engine(dll: Path | None = None) -> envmod.Sts2Env:
    envmod.DOTNET = dotnet_root() / "dotnet"
    # ゲームから起動されるとこの変数を引き継ぎ、エンジンが Godot の外で Sentry の拡張を読み込んでアクセス違反で落ちる
    os.environ.pop("SENTRY_GODOT_LIB_PATH", None)
    return envmod.Sts2Env(**({"dll": dll} if dll else {}), labels=True)


def rpc(env: envmod.Sts2Env, req: dict) -> bytes:
    env._proc.send(req)
    raw = env._proc.recv()
    if raw[:4] == b"\xff\xff\xff\xff":
        raise envmod.EngineError(raw[4:].decode("utf-8", "replace"))
    return raw


def match_labels(mine: list[str], theirs: list[str]) -> list[int] | None:
    """mine の各ラベルを、theirs の同じラベルに前から順に割り当てた添字（割り当てられないものがあれば None）。"""
    used: set[int] = set()
    out = []
    for lb in mine:
        i = next((j for j, t in enumerate(theirs) if t == lb and j not in used), None)
        if i is None:
            return None
        used.add(i)
        out.append(i)
    return out


def extra_picks(mine: list[str], theirs: list[str]) -> bool:
    """エンジンには選べる札が mine より多く残っているか。札を何枚か選ぶ画面で、選ぶ前の局面に一致させないために使う。"""
    def picks(labels):
        return Counter(lb for lb in labels if lb.startswith("选 "))
    return picks(theirs) != picks(mine)


def match_optional(pick: list[int], optional: list[str], theirs: list[str]) -> list[int | None]:
    """pick の後ろに、optional の各ラベルを theirs のまだ使っていない同じラベルに割り当てた添字（無ければ None）を足す。"""
    used = set(pick)
    out: list[int | None] = list(pick)
    for lb in optional:
        i = next((j for j, t in enumerate(theirs) if t == lb and j not in used), None)
        if i is not None:
            used.add(i)
        out.append(i)
    return out


HIDDEN = {"decision", "over", "won", "rng_counters", "choices"}


def combat_diff(mine: dict, theirs: dict) -> list[str]:
    """戦闘の状態（エンジンの {"op":"state"} の形）で食い違う項目。プレイヤーに見えない乱数の進みと抽牌堆の順は比べない。"""
    def norm(d: dict) -> dict:
        d = {k: v for k, v in d.items() if k not in HIDDEN}
        if "draw" in d:
            d["draw"] = sorted(d["draw"], key=lambda c: json.dumps(c, sort_keys=True))
        return d
    a, b = norm(mine), norm(theirs)
    return sorted(k for k in a.keys() | b.keys() if a.get(k) != b.get(k))


def loose_equal(a, b) -> bool:
    """二つの観測が、ヘッダーの手数・勝利数と、遺物のカウンター（DisplayAmount）・「この戦闘で発動済み」を除いて同じか。
    レターオープナーのカウンターやパーマフロストの発動済みは戦闘が終わっても前の値が残るが、セーブには残らないので読み直すと 0 になる。"""
    for name, va in vars(a).items():
        vb = getattr(b, name)
        if name == "header":
            va, vb = np.delete(va, [12, 13]), np.delete(vb, [12, 13])
        elif name == "tok_feats":
            if va.shape != vb.shape:
                return False
            relic = (a.tok_ints[:, 0] == RELIC_TOKEN)[:, None] & np.isin(np.arange(va.shape[1]), LEFT_OVER_RELIC_FEATS)[None, :]
            va, vb = np.where(relic, 0, va), np.where(relic, 0, vb)
        elif name in ("steps", "combats_won"):
            continue
        if isinstance(va, np.ndarray) or isinstance(vb, np.ndarray):
            if not (np.shape(va) == np.shape(vb) and np.array_equal(va, vb)):
                return False
        elif va != vb:
            return False
    return True


def key(frame: bytes) -> bytes:
    return frame[:48] + bytes(8) + frame[56:]


class Mirror:
    def __init__(self, env: envmod.Sts2Env, base: dict, max_nodes: int = 2000, seconds: float = 3.0):
        self.env, self.base, self.max_nodes, self.seconds = env, base, max_nodes, seconds
        self.path: list[int] | None = None
        self.anchor: list[int] | None = None
        self.player_diff: list[str] = []
        self.mismatch: dict | None = None

    def load(self, save: dict) -> None:
        rpc(self.env, dict(self.base, op="reset", save=save, snapshot=0))
        self.path, self.anchor = [], None

    def frame(self, path: list[int], **extra) -> bytes:
        # 戦闘は手数が長くなるので、最後に一致した局面をスナップショット（槽 1）に取っておき、そこから先だけ再生する
        a = self.anchor
        if a is not None and path[:len(a)] == a:
            return rpc(self.env, {"op": "restore", "slot": 1, "replay": path[len(a):], **extra})
        return rpc(self.env, {"op": "restore", "slot": 0, "replay": path, **extra})

    def locate(self, target: bytes) -> list[int] | None:
        """直前に一致した局面から局外の候補をたどり、target と一致する局面への手順を返す（見つからなければ None）。"""
        want = parse(target)
        return self._search(lambda path, raw: path if not diff(raw, target) or loose_equal(parse(raw), want) else None)

    def locate_labels(self, kind: str, labels: list[str], player: str | None = None, combat: bool = False,
                      state: dict | None = None, picked: int = -1) -> list[int] | None:
        """種類が kind で、候補に labels がすべてある局面を探し、labels の各要素に当たる候補の添字を返す。
        MOD がフレームを作らない画面用。MOD の候補はエンジンの候補の一部でよい（ポーションや離脱などを省ける）。
        候補が同じ局面（カード報酬でどれを取っても次の報酬画面は同じ、など）は player（エンジンの {"op":"player"} と同じ形の
        プレイヤーのスナップショット）で見分ける。戦闘中の画面（手札から捨てる札を選ぶなど）は combat にして戦闘の手もたどり、
        state（エンジンの {"op":"state"} の形）で見分ける。札を何枚か選ぶ画面は、picked（選んだ枚数、分からなければ -1）か、
        それが無ければ選べる札の組み合わせで、選ぶ前と後を見分ける。"""
        self.player_diff, self.mismatch = [], None

        def match(path: list[int], raw: bytes):
            o = parse(raw)
            if o.decision.name != kind or (pick := match_labels(labels, list(o.labels))) is None:
                return None
            # 占いは掘るたびに候補が減るだけなので、掘る前の局面に一致させない
            if kind == "MINIGAME" and len(o.labels) != len(labels):
                return None
            if kind == "CARD_SELECT" and (picked >= 0 and int((o.tok_ints[:, 0] == SELECTED_CARD).sum()) != picked
                                          or picked < 0 and extra_picks(labels, list(o.labels))):
                return None
            if state is not None:
                theirs = json.loads(rpc(self.env, {"op": "state"}))
                if d := combat_diff(state, theirs):
                    if not self.player_diff or len(d) <= len(self.player_diff):
                        self.player_diff = d
                        self.mismatch = {"mine": state, "theirs": theirs, "path": path}
                    return None
            elif player is not None:
                mine, theirs = json.loads(player), json.loads(json.loads(rpc(self.env, {"op": "player"}))["snapshot"])
                if mine != theirs:
                    self.player_diff = sorted(k for k in mine.keys() | theirs.keys() if mine.get(k) != theirs.get(k))
                    return None
            return pick
        return self._search(match, stop={"GAME_OVER"} if combat else STOP)

    def locate_combat(self, labels: list[str], state: dict) -> list[int] | None:
        """戦闘中の手番で、候補に labels がすべてあり、戦闘の状態が state と同じ局面を探す。直前に一致した局面から戦闘の手もたどる。"""
        return self.locate_labels("COMBAT", labels, combat=True, state=state)

    def _search(self, match, stop: set[str] = STOP):
        if self.path is None:
            return None
        seen: set[bytes] = set()
        queue = deque([self.path])
        deadline = time.monotonic() + self.seconds
        while queue and len(seen) < self.max_nodes and time.monotonic() < deadline:
            path = queue.popleft()
            raw = self.frame(path)
            if key(raw) in seen:
                continue
            seen.add(key(raw))
            if (found := match(path, raw)) is not None:
                self.path = path
                if path != self.anchor:
                    self.frame(path, snapshot=1)
                    self.anchor = path
                return found
            o = parse(raw)
            if o.decision.name not in stop or not path:
                queue.extend(path + [i] for i in range(o.num_actions))
        return None

    def branches(self, salts: list[int]) -> tuple[list[bytes], list[list[bytes]]]:
        """一致した局面の、salt ごとの見えない未来を入れ替えた世界でのフレームと、各候補を一歩進めたフレーム。"""
        assert self.path is not None
        n = parse(self.frame(self.path)).num_actions
        base = [self.frame(self.path, branch=s) for s in salts]
        children = [[self.frame(self.path, branch=s, first=i) for s in salts] for i in range(n)]
        return base, children
