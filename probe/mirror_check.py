"""MOD が実機で作った観測フレームと、同じシードで開局から動かしたヘッドレスエンジンのフレームをバイト単位で比べる。

serve.py が残した <frame>.json からキャラクター・Ascension・シードを読み、エンジンを reset して --replay の手順を進め、
最後のフレームと <frame>.bin を比べる。エンジン側の候補を番号付きで表示するので、それを見て --replay に手順を足していく。

    .venv\\Scripts\\python.exe -I probe/mirror_check.py out/frames/xxx-MAP.bin --format 28 --replay 0,1

実機の解放状況でランを作るには、エンジンに probe/alphadefect-unlock-state.patch を当ててビルドしておく
（AlphaDefect-Public で git apply <spire-coach>/probe/alphadefect-unlock-state.patch）。
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from offcombat import AD_DEFAULT, dotnet_root  # noqa: E402

# ヘッダー 12（プロセスが勝った戦闘数）と 13（エンジンの累計ステップ数）は実機とエンジンで数え方が違い、モデルも読まない
SKIP = {12, 13}


def diff(mine: bytes, theirs: bytes) -> list[int]:
    if len(mine) != len(theirs):
        return [-1]
    a = np.frombuffer(mine[: len(mine) // 4 * 4], np.int32)
    b = np.frombuffer(theirs[: len(theirs) // 4 * 4], np.int32)
    return [int(i) for i in np.flatnonzero(a != b) if i not in SKIP] + ([-2] if mine[len(mine) // 4 * 4:] != theirs[len(theirs) // 4 * 4:] else [])


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("frame", type=Path)
    ap.add_argument("--ad", type=Path, default=AD_DEFAULT)
    ap.add_argument("--format", type=int, required=True)
    ap.add_argument("--replay", default="", help="開局から取った候補の番号（カンマ区切り）")
    a = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    sys.path[:0] = [str(a.ad / "game-v0.114.0" / "python")]
    from sts2env import env as envmod
    from sts2env.protocol import parse

    meta = json.loads(a.frame.with_suffix(".json").read_text(encoding="utf-8"))
    envmod.DOTNET = dotnet_root() / "dotnet"
    env = envmod.Sts2Env(labels=True)
    try:
        replay = [int(x) for x in a.replay.split(",") if x]
        env._proc.send({"op": "reset", "mode": "run", "character": meta["character"], "ascension": meta["ascension"], "seed": meta["seed"],
                        "labels": True, "route_summary": True, "obs_format": a.format, "replay": replay,
                        **({"unlock_state": meta["unlock_state"]} if "unlock_state" in meta else {})})
        raw = env._proc.recv()
        o = parse(raw)
        print(f"engine: {o.decision.name} act {o.act} floor {o.floor}: " + " / ".join(f"{i}:{lb}" for i, lb in enumerate(o.labels)))
        mine = a.frame.read_bytes()
        print(f"mod:    {meta.get('labels')}")
        bad = diff(mine, raw)
        print("一致（ヘッダー 12・13 を除く）" if not bad else f"不一致: {len(mine)} / {len(raw)} バイト、違う int32 の位置 {bad[:40]}")
    finally:
        env.close()


if __name__ == "__main__":
    main()
