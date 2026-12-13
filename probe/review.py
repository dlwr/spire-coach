"""振り返りのログ。評価した判断ごとに、候補の p・ΔV と、実際に選んだ候補を out/review.jsonl に 1 行ずつ書く。

実際の選択は記録せずに推し量る：地図以外は、次にミラーが一致した手順が判断のときの手順の先に伸びていれば、その次の一歩。
地図は、次のセーブ（部屋に入るとき）の最後に訪れた座標。どちらでも分からなければ chosen は null。
"""
from __future__ import annotations

import json
from pathlib import Path


class Review:
    def __init__(self, log: Path):
        self.log = log
        self.pending: tuple[dict, list[int]] | None = None

    def decided(self, record: dict, path: list[int]) -> None:
        if self.pending and self.pending[1] == path:
            self.pending = (record, path)
            return
        self._flush(None)
        self.pending = (record, list(path))

    def located(self, path: list[int]) -> None:
        if not self.pending:
            return
        record, at = self.pending
        if len(path) > len(at) and path[: len(at)] == at:
            self._flush(record["labels"][path[len(at)]])

    def saved(self, save: dict) -> None:
        if not self.pending:
            return
        record, _ = self.pending
        chosen = None
        if record["kind"] == "MAP" and save.get("visited_map_coords"):
            c = save["visited_map_coords"][-1]
            chosen = next((lb for lb in record["labels"] if lb.startswith(f"→ ({c['col']},{c['row']})")), None)
        self._flush(chosen)

    def _flush(self, chosen: str | None) -> None:
        if not self.pending:
            return
        record, _ = self.pending
        self.pending = None
        with self.log.open("a", encoding="utf-8") as f:
            f.write(json.dumps(dict(record, chosen=chosen), ensure_ascii=False) + "\n")
