"""Polar H10（心電）の記録を実験者パネルから開始・停止する。

記録そのものは polar/record_ecg.py（Desktop/ECG から移したもの）を別プロセスで動かす。
Bluetooth の不具合がサーバー（面接の進行）を巻き込まないようにするため。

  - 保存先：logs/polar/ecg_<参加者ID>_<日時>.csv（1 参加者 1 ファイル）
  - 時刻：CSV の host_received_utc は、このサーバー PC の UTC（sync_events の pc_utc と同じ時計）
  - 停止：停止ファイル（.stop）を置くと、スクリプトが Polar のストリームを止め、接続を切ってから終わる
  - 開始・受信開始・停止・終了の時刻は sync_events に記録する（Neon 録画中なら Neon にも印が入る）

.env:
  POLAR_ENABLED=1
  POLAR_NAME=Polar H10 XXXXXXXX     （センサーの名前。空なら近くの Polar を 1 台だけ自動で選ぶ）
  POLAR_ADDRESS=                     （名前の代わりに Bluetooth アドレスで指定する場合）
  POLAR_PYTHON=                      （polar-python を入れた Python。空ならサーバーと同じ Python）
"""
from __future__ import annotations

import asyncio
import os
import re
import subprocess
import sys
import threading
import time
from collections import deque
from datetime import datetime
from pathlib import Path

SCRIPT = Path(__file__).parent / "polar" / "record_ecg.py"
STOP_WAIT_SEC = 15.0          # 停止ファイルを置いてから、終わるのを待つ上限
NO_DATA_WARN_SEC = 3.0        # これ以上 CSV が増えなければ「受信が止まっている」とみなす
MONITOR_SEC = 0.5


def _env_flag(name: str) -> bool:
    return os.getenv(name, "").strip().lower() in {"1", "true", "yes", "on"}


def _safe_id(value: str) -> str:
    return re.sub(r"[^A-Za-z0-9_-]", "_", value or "unknown")[:40]


class PolarRecorder:
    def __init__(self, log_dir: Path, logger, emit, enabled: bool = True):
        self.logger = logger
        self.emit = emit
        self.enabled = enabled and _env_flag("POLAR_ENABLED")
        self.name = os.getenv("POLAR_NAME", "").strip() or None
        self.address = os.getenv("POLAR_ADDRESS", "").strip() or None
        self.python = os.getenv("POLAR_PYTHON", "").strip() or sys.executable
        self.out_dir = log_dir / "polar"

        self._proc: subprocess.Popen | None = None
        self._output: deque[str] = deque(maxlen=30)   # スクリプトの出力（最後の数行をパネルに出す）
        self._streaming = False
        self._file: Path | None = None
        self._stop_file: Path | None = None
        self._participant: str | None = None
        self._started_at: float | None = None
        self._stopping = False
        self._bytes_read = 0
        self._samples = 0
        self._last_growth: float | None = None
        self._last_exit: dict | None = None
        self._monitor: asyncio.Task | None = None
        self._lock = asyncio.Lock()

    # ── 状態 ──
    def running(self) -> bool:
        return self._proc is not None and self._proc.poll() is None

    def status(self) -> dict:
        self._count_samples()
        age = None if self._last_growth is None else round(time.monotonic() - self._last_growth, 1)
        if not self.enabled:
            state = "disabled"
        elif self.running():
            state = "stopping" if self._stopping else ("recording" if self._streaming else "connecting")
        else:
            state = "error" if (self._last_exit and self._last_exit["returncode"] not in (0, None)) else "idle"
        return {
            "enabled": self.enabled,
            "state": state,
            "sensor": self.name or self.address or "自動選択",
            "participant_id": self._participant,
            "file": None if self._file is None else self._file.name,
            "samples": self._samples,
            "seconds": round(self._samples / 130, 1),
            "elapsed_sec": None if self._started_at is None or not self.running() else round(time.monotonic() - self._started_at, 1),
            "last_data_age_sec": age,
            "receiving": self.running() and self._streaming and age is not None and age < NO_DATA_WARN_SEC,
            "last_exit": self._last_exit,
            "output_tail": list(self._output)[-5:],
        }

    def _count_samples(self) -> None:
        """CSV の増えた分だけ読んで行数を数える（記録中のファイルは書き込みごとに flush される）。"""
        if self._file is None or not self._file.exists():
            return
        try:
            size = self._file.stat().st_size
            if size > self._bytes_read:
                with open(self._file, "rb") as f:
                    f.seek(self._bytes_read)
                    chunk = f.read(size - self._bytes_read)
                self._bytes_read += len(chunk)
                n = chunk.count(b"\n")
                if self._samples == 0 and n:
                    n -= 1  # 見出し行
                self._samples += max(n, 0)
                if self._samples > 0:
                    self._last_growth = time.monotonic()
        except OSError:
            pass

    # ── 開始・停止 ──
    async def start(self, participant_id: str | None) -> dict:
        if not self.enabled:
            raise RuntimeError("Polar が無効です（.env の POLAR_ENABLED=1 を設定してサーバーを再起動）")
        async with self._lock:
            if self.running():
                raise RuntimeError("すでに記録中です")
            pid = _safe_id(participant_id or "")
            self.out_dir.mkdir(parents=True, exist_ok=True)
            out = self.out_dir / f"ecg_{pid}_{datetime.now():%Y%m%d_%H%M%S}.csv"
            stop = out.with_suffix(".stop")
            stop.unlink(missing_ok=True)
            cmd = [self.python, "-u", str(SCRIPT), "--output", str(out), "--stop-file", str(stop)]
            if self.address:
                cmd += ["--address", self.address]
            elif self.name:
                cmd += ["--name", self.name]
            flags = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0
            env = {**os.environ, "PYTHONIOENCODING": "utf-8"}
            proc = subprocess.Popen(cmd, cwd=str(SCRIPT.parent), stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                    stdin=subprocess.DEVNULL, text=True, encoding="utf-8", errors="replace",
                                    creationflags=flags, env=env)
            self._proc, self._file, self._stop_file = proc, out, stop
            self._participant = participant_id
            self._streaming = self._stopping = False
            self._bytes_read = self._samples = 0
            self._last_growth = None
            self._last_exit = None
            self._output.clear()
            self._started_at = time.monotonic()
            threading.Thread(target=self._read_output, args=(proc,), daemon=True).start()
            self.emit("polar_recording_start", participant_id=participant_id, file=out.name)
            self.logger.info("POLAR recording started: %s (pid %s)", out, proc.pid)
            if self._monitor is None or self._monitor.done():
                self._monitor = asyncio.create_task(self._watch())
            return self.status()

    async def stop(self) -> dict:
        async with self._lock:
            if not self.running():
                raise RuntimeError("記録していません")
            self._stopping = True
            self.emit("polar_recording_stop", participant_id=self._participant, file=self._file.name,
                      samples=self._samples)
            self._stop_file.touch()
            deadline = time.monotonic() + STOP_WAIT_SEC
            while self.running() and time.monotonic() < deadline:
                await asyncio.sleep(0.2)
            if self.running():
                self.logger.warning("POLAR did not stop in %.0fs; terminating", STOP_WAIT_SEC)
                self._proc.terminate()
                await asyncio.sleep(1.0)
            await self._finish()
            return self.status()

    async def shutdown(self) -> None:
        if self.running():
            try:
                await self.stop()
            except Exception as e:
                self.logger.warning("POLAR stop on shutdown failed: %s", e)
        if self._monitor:
            self._monitor.cancel()

    # ── 監視 ──
    def _read_output(self, proc: subprocess.Popen) -> None:
        """別スレッド：スクリプトの出力を読む（受信開始の合図と、エラーの文言を拾う）。"""
        for line in proc.stdout:
            line = line.rstrip()
            if not line:
                continue
            self._output.append(line)
            if line.startswith("Recording 130 Hz"):
                self._streaming = True

    async def _watch(self) -> None:
        announced = False
        while True:
            await asyncio.sleep(MONITOR_SEC)
            if self._proc is None:
                continue
            if self._streaming and not announced:
                announced = True
                self.emit("polar_stream_started", participant_id=self._participant, file=self._file.name)
            if not self.running() and not self._stopping and self._last_exit is None:
                await self._finish()   # 自分で止まった（接続できない・受信が途絶えた など）
            if not self.running():
                announced = False

    async def _finish(self) -> None:
        if self._proc is None or self._last_exit is not None:
            return
        await asyncio.sleep(0.3)  # 出力の最後の行を読み切る
        self._count_samples()
        rc = self._proc.poll()
        tail = list(self._output)[-3:]
        self._last_exit = {"returncode": rc, "samples": self._samples, "file": self._file.name if self._file else None,
                           "message": tail[-1] if tail else ""}
        self.emit("polar_process_exit", participant_id=self._participant, returncode=rc, samples=self._samples,
                  file=self._last_exit["file"], message=self._last_exit["message"])
        if self._stop_file:
            self._stop_file.unlink(missing_ok=True)
        level = self.logger.info if rc == 0 else self.logger.error
        level("POLAR process exited rc=%s samples=%s: %s", rc, self._samples, " / ".join(tail))
        self._stopping = False
        self._streaming = False
