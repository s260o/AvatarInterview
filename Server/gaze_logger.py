"""Quest（Unity）から届く「視線がどこに当たっていたか」の記録を CSV に保存する。

Unity 側（Assets/Scripts/GazeTargetLogger.cs）が Pupil Neon の視線を受け取り、
毎フレーム「アバターの目・顔・体・それ以外のどれを見ていたか」を判定して、約1秒ごとにまとめて送ってくる。

  - 保存先：logs/gaze/gaze_<参加者ID>_<日時>.csv（参加者IDが変わったら新しいファイル）
  - 時刻：server_utc_ms_est … Quest の時計をこの PC の時計に換算した UTC（ミリ秒）。
          sync_events（pc_utc）・Polar H10（host_received_utc）と同じ PC の時計に揃えてある。
          換算に使ったずれ（clock_offset_ms）と往復時間（clock_rtt_ms）も行ごとに残す。
  - 受け取った時刻：server_received_utc … バッチがサーバーに届いた時刻（換算の確認用）

注視時間の集計（回・質問・回答中かどうかごと）は、sync_events と時刻で合わせて後から行う（集計スクリプトは未作成）。
"""
from __future__ import annotations

import csv
import re
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

# Unity の GazeTargetLogger.Row と同じ順番・名前にする
ROW_FIELDS = [
    "server_utc_ms_est", "device_utc_ms", "unity_time", "frame",
    "participant_id", "session_number", "condition_id", "session_active", "practice_active",
    "gaze_valid", "gaze_new", "gaze_age_ms", "neon_ts_ms", "neon_rtcp_sync", "worn",
    "target", "hit_object", "hit_dist",
    "angle_eyes_deg", "angle_face_deg", "angle_body_deg",
    "origin_x", "origin_y", "origin_z", "dir_x", "dir_y", "dir_z",
    "cam_x", "cam_y", "cam_z", "cam_qx", "cam_qy", "cam_qz", "cam_qw",
    "head_x", "head_y", "head_z",
    "clock_offset_ms", "clock_rtt_ms",
]
CSV_FIELDS = ROW_FIELDS + ["server_received_utc"]

TARGETS = ("eyes", "face", "body", "other", "none", "invalid")


def _safe_id(value: str | None) -> str:
    s = re.sub(r"[^A-Za-z0-9_-]", "_", (value or "").strip())
    return s or "unknown"


class GazeLogger:
    def __init__(self, log_dir: Path, logger, emit=None, enabled: bool = True):
        self.enabled = enabled
        self.out_dir = Path(log_dir) / "gaze"
        self.logger = logger
        self.emit = emit                      # sync_events の emit（新しいファイルを開いた時刻を残す）
        self._lock = threading.Lock()
        self._file = None
        self._writer = None
        self._path: Path | None = None
        self._participant: str | None = None
        self.rows_total = 0
        self.batches = 0
        self.last_received = 0.0
        self.last_device = ""
        self.last_offset_ms = None
        self.last_rtt_ms = None
        self._recent: list[tuple[float, dict]] = []   # 直近の (受信時刻, ターゲット別の行数)

    # ── 書き込み ──
    def _open(self, participant_id: str) -> None:
        self._close()
        self.out_dir.mkdir(parents=True, exist_ok=True)
        pid = _safe_id(participant_id)
        path = self.out_dir / f"gaze_{pid}_{datetime.now():%Y%m%d_%H%M%S}.csv"
        new = not path.exists()
        self._file = open(path, "a", newline="", encoding="utf-8")
        self._writer = csv.DictWriter(self._file, fieldnames=CSV_FIELDS, extrasaction="ignore")
        if new:
            self._writer.writeheader()
        self._path = path
        self._participant = participant_id
        self.logger.info("GAZE logging to %s", path)
        if self.emit:
            self.emit("gaze_log_opened", to_neon=False, participant_id=participant_id, file=path.name)

    def _close(self) -> None:
        if self._file:
            try:
                self._file.close()
            except Exception:
                pass
        self._file = None
        self._writer = None

    def write_batch(self, participant_id: str | None, device: str, rows: list[dict],
                    clock_offset_ms: float | None = None, clock_rtt_ms: float | None = None) -> int:
        if not self.enabled or not rows:
            return 0
        pid = (participant_id or "").strip() or "unknown"
        received = datetime.now(timezone.utc).isoformat(timespec="milliseconds")
        counts: dict[str, int] = {}
        with self._lock:
            if self._writer is None or pid != self._participant:
                self._open(pid)
            for r in rows:
                r = dict(r)
                r["server_received_utc"] = received
                self._writer.writerow(r)
                t = r.get("target") or "none"
                counts[t] = counts.get(t, 0) + 1
            self._file.flush()
            self.rows_total += len(rows)
            self.batches += 1
            self.last_received = time.time()
            self.last_device = device or ""
            self.last_offset_ms = clock_offset_ms
            self.last_rtt_ms = clock_rtt_ms
            now = time.time()
            self._recent.append((now, counts))
            self._recent = [(t, c) for t, c in self._recent if now - t <= 10.0]
        return len(rows)

    def shutdown(self) -> None:
        with self._lock:
            self._close()

    # ── 実験者ページ用の状態 ──
    def status(self) -> dict:
        with self._lock:
            age = time.time() - self.last_received if self.last_received else None
            recent: dict[str, int] = {}
            for _, c in self._recent:
                for k, v in c.items():
                    recent[k] = recent.get(k, 0) + v
            total = sum(recent.values())
            return {
                "enabled": self.enabled,
                "receiving": age is not None and age < 3.0,
                "last_data_age_sec": None if age is None else round(age, 1),
                "file": self._path.name if self._path else None,
                "participant_id": self._participant,
                "rows_total": self.rows_total,
                "batches": self.batches,
                "device": self.last_device,
                "clock_offset_ms": self.last_offset_ms,
                "clock_rtt_ms": self.last_rtt_ms,
                # 直近10秒で、どこを見ていた行がどれだけあったか（割合）
                "recent_share": {k: round(v / total, 3) for k, v in recent.items()} if total else {},
                "recent_rows": total,
            }
