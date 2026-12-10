"""MOD から観測フレームを受け取り、AlphaDefect の重みで候補ごとの p と状態の V を返す localhost サーバー。

    GET  /config    → {"obs_format": N}（MOD はこの形式でエンコードする）
    POST /evaluate  本文は観測フレーム（Observation.Serialize のバイト列）、X-Meta に base64 の JSON
                    → {"p": [...], "v": V(s)}。受け取ったフレームは --frames に .bin と .json で残す

    .venv\\Scripts\\python.exe -I probe/serve.py --ckpt <AD>\\weights\\files_v6\\ironclad_ema_v24782.pt
"""
from __future__ import annotations

import argparse
import base64
import json
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from offcombat import AD_DEFAULT, verify_sha256  # noqa: E402


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--ad", type=Path, default=AD_DEFAULT)
    ap.add_argument("--ckpt", type=Path, required=True)
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--frames", type=Path, default=Path("out/frames"))
    a = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")

    game = a.ad / "game-v0.114.0"
    sys.path[:0] = [str(game / "python"), str(game / "tools")]
    import torch
    from ability_test import load_net
    from sts2env.protocol import parse
    from sts2rl.actor import MODE_RUN
    from sts2rl.features import Ragged, collate_ragged

    verify_sha256(a.ckpt, a.ad)
    net, blob = load_net(str(a.ckpt))
    fmt = int(blob["obs_format"])
    attend = bool(net.cfg.macro_attend)
    a.frames.mkdir(parents=True, exist_ok=True)
    print(f"{a.ckpt.name}: obs_format {fmt}, http://127.0.0.1:{a.port}", flush=True)

    class Handler(BaseHTTPRequestHandler):
        def reply(self, body: dict) -> None:
            data = json.dumps(body).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self) -> None:
            if self.path != "/config":
                return self.send_error(404)
            self.reply({"obs_format": fmt})

        def do_POST(self) -> None:
            if self.path != "/evaluate":
                return self.send_error(404)
            frame = self.rfile.read(int(self.headers["Content-Length"]))
            meta = json.loads(base64.b64decode(self.headers.get("X-Meta", "e30=")))
            o = parse(frame)
            b = collate_ragged(Ragged.from_obs([o], np.array([MODE_RUN])), attend=attend).to("cpu")
            with torch.no_grad():
                logits, v = net(b)
            p = torch.softmax(logits[0, : o.num_actions].float(), -1).tolist()
            stem = a.frames / f"{time.strftime('%Y%m%d-%H%M%S')}-{o.decision.name}"
            stem.with_suffix(".bin").write_bytes(frame)
            stem.with_suffix(".json").write_text(json.dumps(dict(meta, p=p, v=float(v[0])), ensure_ascii=False), encoding="utf-8")
            print(f"[{o.decision.name}] act {o.act} floor {o.floor} V(s)={float(v[0]):+.3f}  "
                  + "  ".join(f"{q:.3f} {lb}" for q, lb in zip(p, o.labels)), flush=True)
            self.reply({"p": p, "v": float(v[0])})

        def log_message(self, *_: object) -> None:
            pass

    ThreadingHTTPServer(("127.0.0.1", a.port), Handler).serve_forever()


if __name__ == "__main__":
    main()
