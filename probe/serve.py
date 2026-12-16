"""MOD から観測フレームを受け取り、AlphaDefect の重みで候補ごとの p と状態の V を返す localhost サーバー。

    GET  /config?character=DEFECT → {"obs_format": N}（MOD はそのキャラの重みの形式でエンコードする）
    POST /save      本文は実機が書いたランのセーブ（JSON）。ミラーをそこから読み込み直す
    POST /evaluate  本文は観測フレーム（Observation.Serialize のバイト列）、X-Meta に base64 の JSON
                    → {"p": [...], "v": V(s), "dv": [...] または null}。dv はミラーが追従できたときだけ（一歩先が戦闘の候補は null）。
                    MOD がフレームを作らない画面は、本文を JSON {"kind": "SHOP", "labels": [...], "player": スナップショット}（Content-Type: application/json）にする。
                    ミラーでその候補を持つ局面を探し、ミラーのフレームで評価して、labels の順に返す（見つからなければ p も null）
                    受け取ったフレームとセーブは --frames に、判断ごとの p・ΔV と実際の選択は --review に残す

    .venv\\Scripts\\python.exe -I probe/serve.py --ckpt <AD>\\weights\\files_v6\\ironclad_ema_v24782.pt --ckpt DEFECT=<AD>\\weights\\files\\student_e_v165018.pt
    重みはキャラごとに置き、セーブと評価のキャラで切り替える（キャラ名を持たない古い重みは DEFECT=パス のように書く）
"""
from __future__ import annotations

import argparse
import base64
import json
import sys
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from offcombat import AD_DEFAULT, verify_sha256  # noqa: E402


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--ad", type=Path, default=AD_DEFAULT)
    ap.add_argument("--ckpt", action="append", required=True)
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--engine", type=Path, help="ミラーに使う Sts2Headless.dll（実機と同じ版のゲームでビルドしたもの）。省略すると --ad の engine")
    ap.add_argument("--frames", type=Path, default=Path("out/frames"))
    ap.add_argument("--review", type=Path, default=Path("out/review.jsonl"))
    ap.add_argument("--salts", type=int, default=8, help="ΔV を平均する、見えない未来を入れ替えた世界の数")
    a = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")

    game = a.ad / "game-v0.115.0"
    sys.path[:0] = [str(game / "python"), str(game / "tools")]
    import torch
    from ability_test import load_net
    from sts2env.protocol import parse
    from sts2rl.actor import MODE_RUN
    from sts2rl.features import Ragged, collate_ragged

    from mirror import Mirror, match_optional, open_engine
    from review import Review

    nets: dict[str, tuple] = {}
    for spec in a.ckpt:
        char, _, path = spec.rpartition("=") if "=" in spec and spec.split("=", 1)[0].isupper() else ("", "", spec)
        ckpt = Path(path)
        verify_sha256(ckpt, a.ad)
        net, blob = load_net(str(ckpt))
        char = char or str(blob.get("character") or "")
        if not char:
            sys.exit(f"{ckpt.name} にキャラ名が無い。DEFECT={ckpt} のように書く")
        nets[char] = (net, int(blob["obs_format"]), bool(net.cfg.macro_attend), ckpt.name)
    current = [next(iter(nets))]

    def model():
        return nets[current[0]]

    def switch(char: str) -> None:
        char = char.removeprefix("CHARACTER.")
        if char in nets and char != current[0]:
            current[0] = char
            print(f"[{char}] 重みを {nets[char][3]} に切り替えた", flush=True)
        elif char not in nets:
            print(f"[{char}] このキャラの重みが無いので {current[0]} の重みで評価する", flush=True)
        mirror.base["obs_format"] = model()[1]

    a.frames.mkdir(parents=True, exist_ok=True)
    mirror = Mirror(open_engine(a.engine), {"mode": "run", "labels": True, "route_summary": True, "obs_format": model()[1],
                                    # 実機では金貨と遺物も自分で取るので、エンジンにも自動で取らせない（取らせると報酬画面とプレイヤーが実機と合わない）
                                    "auto_gold": False, "auto_relics": False})
    salts = list(range(1, a.salts + 1))
    review = Review(a.review)

    def values(frames: list[bytes]) -> list[float]:
        obs = [parse(f) for f in frames]
        net, _, attend, _ = model()
        b = collate_ragged(Ragged.from_obs(obs, np.full(len(obs), MODE_RUN)), attend=attend).to("cpu")
        with torch.no_grad():
            return net(b)[1].float().tolist()

    def guarded(f):
        try:
            return f()
        except Exception as ex:  # エンジンのエラーでも p は返す
            print(f"[MIRROR] {ex}", flush=True)
            return None

    # 一歩先が戦闘の候補（地図の移動など）は、戦闘の観測に地図が載らないので ΔV を出さない
    def delta_v() -> list[float | None]:
        base, children = mirror.branches(salts)
        v0 = np.mean(values(base))
        return [None if any(parse(f).decision.name == "COMBAT" for f in c) else float(np.mean(values(c)) - v0) for c in children]

    # p を先に返し、ΔV はあとの /deltav で計算する。その間にセーブや別の評価が来たら、ミラーが動くので ΔV は出さない
    pending: dict = {}

    def stem(kind: str) -> Path:
        return a.frames / f"{time.strftime('%Y%m%d-%H%M%S')}-{kind}"
    print(", ".join(f"{c} {n[3]} (obs_format {n[1]})" for c, n in nets.items()) + f", http://127.0.0.1:{a.port}", flush=True)

    class Handler(BaseHTTPRequestHandler):
        def reply(self, body: dict) -> None:
            data = json.dumps(body).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self) -> None:
            path, _, query = self.path.partition("?")
            if path != "/config":
                return self.send_error(404)
            char = dict(kv.partition("=")[::2] for kv in query.split("&") if kv).get("character", current[0])
            self.reply({"obs_format": nets.get(char, model())[1]})

        def do_POST(self) -> None:
            body = self.rfile.read(int(self.headers["Content-Length"]))
            if self.path == "/save":
                stem("SAVE").with_suffix(".json").write_bytes(body)
                save = json.loads(body)
                switch(save["players"][0]["character_id"])
                review.saved(save)
                mirror.load(save)
                pending.clear()
                print("[SAVE] ミラーを読み込み直した", flush=True)
                return self.reply({})
            if self.path == "/deltav":
                return self.reply({"dv": self.deltav(json.loads(body)["id"])})
            if self.path != "/evaluate":
                return self.send_error(404)
            meta = json.loads(base64.b64decode(self.headers.get("X-Meta", "e30=")))
            if "character" in meta:
                switch(meta["character"])
            if self.headers.get("Content-Type") == "application/json":
                want = json.loads(body)
                pick = guarded(lambda: mirror.locate_combat(want["labels"], want["state"]) if want["kind"] == "COMBAT"
                               else mirror.locate_labels(want["kind"], want["labels"], want.get("player"), want.get("combat", False), want.get("state"), want.get("picked", -1)))
                if pick is None:
                    print(f"[{want['kind']}] ミラー不一致  {' / '.join(want['labels'])}"
                          + (f"（文言は合うがプレイヤーの {', '.join(mirror.player_diff)} が違う）" if mirror.player_diff else ""), flush=True)
                    mirror.player_diff = []
                    if mirror.mismatch:
                        stem("MISMATCH").with_suffix(".json").write_text(json.dumps(mirror.mismatch, ensure_ascii=False), encoding="utf-8")
                        mirror.mismatch = None
                    return self.reply({"p": None, "v": None, "dv": None})
                frame = mirror.frame(mirror.path)
            else:
                frame, pick = body, None
            located = pick is not None or guarded(lambda: mirror.locate(frame)) is not None
            o = parse(frame)
            combat = o.decision.name == "COMBAT" or pick is not None and want.get("combat", False)
            if located and not combat:
                review.located(mirror.path)
            b = collate_ragged(Ragged.from_obs([o], np.array([MODE_RUN])), attend=model()[2]).to("cpu")
            with torch.no_grad():
                logits, v = model()[0](b)
            p = torch.softmax(logits[0, : o.num_actions].float(), -1).tolist()
            record = {"time": time.strftime("%Y-%m-%dT%H:%M:%S"), "kind": o.decision.name, "act": o.act, "floor": o.floor,
                      "v": float(v[0]), "labels": list(o.labels), "p": p, "dv": None}
            pending.clear()
            if located and not combat:
                review.decided(record, mirror.path)
            st = stem(o.decision.name)
            st.with_suffix(".bin").write_bytes(frame)
            st.with_suffix(".json").write_text(json.dumps(dict(meta, p=p, v=float(v[0]), path=mirror.path), ensure_ascii=False), encoding="utf-8")
            print(f"[{o.decision.name}] act {o.act} floor {o.floor} V(s)={float(v[0]):+.3f} {'ミラー一致' if located else 'ミラー不一致'}  "
                  + "  ".join(f"{q:.3f} {lb}" for q, lb in zip(p, o.labels)), flush=True)
            if pick is not None:
                pick = match_optional(pick, want.get("optional", []), list(o.labels))
            eid = None
            if located and not combat and o.decision.name != "MINIGAME":  # 戦闘は 1 手ごとに局面が変わるので、占いは候補が 200 近くあるので ΔV は出さない
                eid = st.name
                pending.update(id=eid, record=record, path=mirror.path, pick=pick)
            self.reply({"p": p if pick is None else [None if i is None else p[i] for i in pick], "v": float(v[0]), "dv": None, "id": eid})

        def deltav(self, eid: str) -> list[float | None] | None:
            if pending.get("id") != eid:
                return None
            record, pick = pending["record"], pending["pick"]
            dv = guarded(delta_v)
            pending.clear()
            if dv is None:
                return None
            review.decided(dict(record, dv=dv), mirror.path)
            print(f"[{record['kind']}] ΔV  " + "  ".join(f"{d:+.3f} {lb}" for d, lb in zip(dv, record["labels"]) if d is not None), flush=True)
            return dv if pick is None else [None if i is None else dv[i] for i in pick]

        def log_message(self, *_: object) -> None:
            pass

    # セーブと評価の順序がそのままミラーの状態になるので、1 本のスレッドで順に処理する
    HTTPServer(("127.0.0.1", a.port), Handler).serve_forever()


if __name__ == "__main__":
    main()
