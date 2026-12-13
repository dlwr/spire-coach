"""AlphaDefect の重みで、戦闘外の判断について候補ごとの選択確率と価値を出す検証スクリプト。

1 ランを貪欲に進め、カード報酬・マップ・ショップ・休憩所（--kinds で変更可）の各判断で、
同じ内容の候補をまとめたうえで、まとめた候補ごとに次の 2 つを出す。
  p : 方策の確率（同じ内容の候補は合算）
  V : その候補を選び、次の戦闘外の判断まで貪欲に進めた時点での戦闘外価値ヘッドの値
      （戦闘中の V と戦闘外の V は別のヘッドなので比べない。V は勝率ではなく、整形後のリターンの推定値）

    mise exec -- .venv/bin/python -I probe/offcombat.py --character IRONCLAD --ckpt <AD>/weights/files_v6/ironclad_ema_v24782.pt --seed RT0001
    mise exec -- .venv/bin/python -I probe/offcombat.py --load-only --ckpt <重みファイル> ...
    .venv\\Scripts\\python.exe -I probe/offcombat.py --character IRONCLAD --ckpt <AD>\\weights\\files_v6\\ironclad_ema_v24782.pt  （Windows）
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
import sys
from pathlib import Path

import numpy as np

AD_DEFAULT = Path.home() / "ghq/github.com/hmty-CHEN/AlphaDefect-Public"
KINDS_DEFAULT = "CARD_REWARD,MAP,SHOP,REST_SITE"
WEIGHT_GAME = {19: "v0.111.0", 20: "v0.111.0", 23: "v0.111.0", 27: "v0.113.1", 28: "v0.113.1"}


def verify_sha256(ckpt: Path, ad: Path) -> str:
    digest = hashlib.sha256(ckpt.read_bytes()).hexdigest()
    for sums in (ad / "weights").glob("SHA256SUMS_*.txt"):
        for line in sums.read_text().splitlines():
            h, _, name = line.partition("  ")
            if name.strip() == ckpt.name:
                if h != digest:
                    sys.exit(f"SHA-256 不一致: {ckpt.name} ({sums.name} は {h[:16]}、実ファイルは {digest[:16]})")
                return digest
    sys.exit(f"{ckpt.name} は {ad / 'weights'} の SHA256SUMS_*.txt に載っていない")


def dotnet_root() -> Path:
    # sts2env.env は ~/.dotnet/dotnet を決め打ちするので、PATH 上の dotnet（mise の .NET 9）の実体に差し替える
    out = subprocess.check_output(["dotnet", "--list-runtimes"], text=True)
    m = re.search(r"Microsoft\.NETCore\.App 9\.\S+ \[(.+)\]", out)
    if not m:
        sys.exit(".NET 9 ランタイムが無い（mise.toml の dotnet = \"9\" を入れる）")
    return Path(m.group(1)).parents[1]


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--ad", type=Path, default=AD_DEFAULT, help="AlphaDefect-Public の clone")
    ap.add_argument("--ckpt", type=Path, required=True)
    ap.add_argument("--character", default="IRONCLAD")
    ap.add_argument("--seed", default="RT0001")
    ap.add_argument("--asc", type=int, default=10)
    ap.add_argument("--kinds", default=KINDS_DEFAULT)
    ap.add_argument("--worlds", type=int, default=1, help="候補ごとの先読みを何通りの乱数で平均するか（1 は乱数を変えない）")
    ap.add_argument("--max-decisions", type=int, default=40)
    ap.add_argument("--max-floor", type=int, default=99)
    ap.add_argument("--out", type=Path, help="判断ごとの JSON Lines の出力先")
    ap.add_argument("--load-only", action="store_true", help="エンジンを使わず、照合と読み込みだけ確かめる")
    a = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")

    game = a.ad / "game-v0.114.0"
    sys.path[:0] = [str(game / "python"), str(game / "tools")]
    import torch
    from ability_test import load_net
    from sts2env import env as envmod
    from sts2env.protocol import DecisionKind, parse
    from sts2rl.actor import MODE_RUN
    from sts2rl.features import Ragged, collate_ragged
    from sts2rl.greedy import equivalence_classes

    digest = verify_sha256(a.ckpt, a.ad)
    net, blob = load_net(str(a.ckpt))
    fmt = int(blob["obs_format"])
    trained_on = WEIGHT_GAME.get(fmt, "?")
    print(f"{a.ckpt.name}: sha256 {digest[:16]} OK, version {blob.get('version')}, obs_format {fmt}, 学習時のゲーム {trained_on}"
          f"（エンジンは v0.114.0。{'ズレあり' if trained_on != 'v0.114.0' else ''}）", flush=True)
    if a.load_only:
        return

    torch.set_grad_enabled(False)
    attend = bool(net.cfg.macro_attend)
    kinds = {DecisionKind[k] for k in a.kinds.split(",")}

    def infer(o) -> tuple[np.ndarray, float]:
        b = collate_ragged(Ragged.from_obs([o], np.array([MODE_RUN])), attend=attend).to("cpu")
        logits, v = net(b)
        return torch.softmax(logits[0, : o.num_actions].float(), -1).numpy(), float(v[0])

    def greedy(o) -> int:
        p, _ = infer(o)
        cls = np.asarray(equivalence_classes(o))
        tot = np.zeros(o.num_actions)
        np.add.at(tot, cls, p)
        return int(np.argmax(tot))

    def to_next_offcombat(o, cap: int = 4000):
        for _ in range(cap):
            if o.done or not o.in_combat:
                return o
            o = env.step(greedy(o))
        raise RuntimeError("先読みが戦闘から抜けない")

    def leaf_value(o) -> float:
        if o.done:
            return 1.0 if o.victory else -1.0
        return infer(o)[1]

    root = dotnet_root()
    envmod.DOTNET = root / "dotnet"
    env = envmod.Sts2Env(labels=True)
    out = a.out.open("w", encoding="utf-8") if a.out else None
    try:
        env._proc.send({"op": "reset", "mode": "run", "character": a.character, "ascension": a.asc, "seed": a.seed,
                        "labels": True, "obs_format": fmt, "loop_cut": True, "stall_turns": 20})
        o = parse(env._proc.recv())
        seen = 0
        while not o.done and seen < a.max_decisions and o.floor <= a.max_floor:
            if o.in_combat or o.decision not in kinds or o.num_actions < 2:
                o = env.step(greedy(o))
                continue
            seen += 1
            p, v_here = infer(o)
            cls = np.asarray(equivalence_classes(o))
            reps = sorted(set(cls.tolist()))
            env.snapshot(0)
            rows = []
            for c in reps:
                vals = []
                for w in range(a.worlds):
                    o2 = env.restore(0, reseed=w + 1, first=c) if a.worlds > 1 else env.restore(0, first=c)
                    vals.append(leaf_value(to_next_offcombat(o2)))
                rows.append({"label": o.labels[c] if c < len(o.labels) else str(c), "p": float(p[cls == c].sum()),
                             "n": int((cls == c).sum()), "V": float(np.mean(vals))})
            pick = max(range(len(reps)), key=lambda i: rows[i]["p"])
            best_v = max(r["V"] for r in rows)
            print(f"\n[{o.decision.name}] act {o.act} floor {o.floor} hp {o.hp}/{o.max_hp} gold {o.gold}  V(s)={v_here:+.3f}")
            for i, r in sorted(enumerate(rows), key=lambda t: -t[1]["p"]):
                mark = "*" if i == pick else " "
                print(f" {mark} p={r['p']:.3f}  V={r['V']:+.3f}  ΔV={r['V'] - best_v:+.3f}  {r['label']}" + (f" ×{r['n']}" if r["n"] > 1 else ""))
            if out:
                out.write(json.dumps({"character": a.character, "seed": a.seed, "kind": o.decision.name, "act": o.act, "floor": o.floor,
                                      "hp": o.hp, "max_hp": o.max_hp, "gold": o.gold, "V": v_here, "candidates": rows},
                                     ensure_ascii=False) + "\n")
            o = env.restore(0, first=reps[pick])
            env.drop(0)
        print(f"\nend: done={o.done} victory={o.victory} act {o.act} floor {o.floor}")
    finally:
        env.close()
        if out:
            out.close()


if __name__ == "__main__":
    main()
