"""実機に追従するヘッドレスエンジン（ミラー）。

実機が書いたランのセーブ（部屋に入るとき・戦闘に勝ったとき）を読み込み、そこから局外の候補を幅優先でたどって、
MOD が送ってきた観測フレームとバイト単位で一致する局面を探す。戦闘の操作は記録しなくてよい（戦闘が終わると必ずセーブが書かれる）。
ΔV 用には、一致した局面で見えない未来を branch（AlphaDefect の公平な重設）で入れ替えた世界をいくつか作り、候補ごとに一歩進めたフレームを返す。
実機と同じシードの未来をそのまま覗くと、本当の結果に引っ張られた評価になるため。
"""
from __future__ import annotations

import sys
from collections import deque
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from mirror_check import diff  # noqa: E402
from offcombat import AD_DEFAULT, dotnet_root  # noqa: E402

GAME = AD_DEFAULT / "game-v0.114.0"
sys.path.insert(0, str(GAME / "python"))
from sts2env import env as envmod  # noqa: E402
from sts2env.protocol import parse  # noqa: E402

STOP = {"COMBAT", "GAME_OVER"}


def open_engine() -> envmod.Sts2Env:
    envmod.DOTNET = dotnet_root() / "dotnet"
    return envmod.Sts2Env(labels=True)


def rpc(env: envmod.Sts2Env, req: dict) -> bytes:
    env._proc.send(req)
    raw = env._proc.recv()
    if raw[:4] == b"\xff\xff\xff\xff":
        raise envmod.EngineError(raw[4:].decode("utf-8", "replace"))
    return raw


def key(frame: bytes) -> bytes:
    return frame[:48] + bytes(8) + frame[56:]


class Mirror:
    def __init__(self, env: envmod.Sts2Env, base: dict, max_nodes: int = 2000):
        self.env, self.base, self.max_nodes = env, base, max_nodes
        self.path: list[int] | None = None

    def load(self, save: dict) -> None:
        rpc(self.env, dict(self.base, op="reset", save=save, snapshot=0))
        self.path = []

    def frame(self, path: list[int], **extra) -> bytes:
        return rpc(self.env, {"op": "restore", "slot": 0, "replay": path, **extra})

    def locate(self, target: bytes) -> list[int] | None:
        """直前に一致した局面から局外の候補をたどり、target と一致する局面への手順を返す（見つからなければ None）。"""
        if self.path is None:
            return None
        seen: set[bytes] = set()
        queue = deque([self.path])
        while queue and len(seen) < self.max_nodes:
            path = queue.popleft()
            raw = self.frame(path)
            if key(raw) in seen:
                continue
            seen.add(key(raw))
            if not diff(raw, target):
                self.path = path
                return path
            o = parse(raw)
            if o.decision.name not in STOP or not path:
                queue.extend(path + [i] for i in range(o.num_actions))
        return None

    def branches(self, salts: list[int]) -> tuple[list[bytes], list[list[bytes]]]:
        """一致した局面の、salt ごとの見えない未来を入れ替えた世界でのフレームと、各候補を一歩進めたフレーム。"""
        assert self.path is not None
        n = parse(self.frame(self.path)).num_actions
        base = [self.frame(self.path, branch=s) for s in salts]
        children = [[self.frame(self.path, branch=s, first=i) for s in salts] for i in range(n)]
        return base, children
