"""実験イベントの時刻記録と Pupil Neon への送信（生理・視線データとの時刻合わせ用）。

共通の時計は「サーバー PC の時計（UTC）」とする。
  - Polar H10：Desktop/ECG/record_ecg.py が、同じ PC の UTC（host_received_utc）で受信時刻を残す。
  - サーバー：このモジュールが logs/sync_events_YYYYMMDD.jsonl に 1 行 1 イベントで記録する。
      pc_utc      … PC の UTC（ISO 8601・マイクロ秒。Polar の host_received_utc と同じ形式）
      pc_unix_ns  … 同じ時刻の UNIX 時刻（ナノ秒）
      mono_ns     … 単調時計（time.perf_counter_ns）。PC の時計が途中で補正されても順序と間隔を確かめられる
      neon_unix_ns… Neon の時計に換算した時刻（Neon 接続中のみ。下記）
  - Neon：NEON_ENABLED=1 のとき、同じイベントを Neon の録画にも「イベント」として書き込む。
      時刻は PC の時刻を Neon の時計に換算して指定する（Pupil Labs の Time Echo で測ったずれを使う）。
        neon_unix_ns = pc_unix_ns - offset_ns
      Neon のイベントは「録画中」にしか保存されない。録画していない間に送った分は Neon 側で捨てられる
      （JSONL には残るので、後から時刻で対応づけることはできる）。

Neon への送信は別タスクで行い、失敗しても面接の進行は止めない。
"""
from __future__ import annotations

import asyncio
import json
import os
import time
from collections import deque
from datetime import datetime, timezone
from pathlib import Path

# Neon の録画状態（Recording.action）のうち「録画していない」を表す値（公式ドキュメントに一覧がないため推定）
_NOT_RECORDING_ACTIONS = {"STOP", "STOPPED", "SAVE", "SAVED", "CANCEL", "CANCELED", "CANCELLED", "DISCARD", "ERROR"}

STATUS_POLL_SEC = 3.0         # Neon の状態（電池・録画）を確認する間隔
OFFSET_REFRESH_SEC = 300.0    # 時計のずれを測り直す間隔（ずれは時間とともに変わるため）
OFFSET_MEASUREMENTS = 50      # 1 回の測定で往復させる回数
RECONNECT_SEC = 5.0           # 接続に失敗したとき、次に試すまでの間隔
SEND_TIMEOUT_SEC = 3.0        # 1 イベントの送信を待つ上限
QUEUE_MAX = 2000              # 未送信イベントの上限（超えたら古いものから捨てる）


def _env_flag(name: str) -> bool:
    return os.getenv(name, "").strip().lower() in {"1", "true", "yes", "on"}


def _ascii_token(value) -> str:
    """Neon のイベント名に入れる値。空白や区切り文字を避ける。"""
    s = str(value)
    return "".join(c if (c.isascii() and (c.isalnum() or c in "-_.")) else "_" for c in s)


class EventSync:
    """イベントを JSONL に記録し、Neon が有効なら Neon にも送る。"""

    def __init__(self, log_dir: Path, logger, enabled: bool = True):
        self.log_dir = log_dir
        self.logger = logger
        self.enabled = enabled
        self.neon_enabled = enabled and _env_flag("NEON_ENABLED")
        self.neon_ip = os.getenv("NEON_IP", "").strip() or None
        self.neon_port = int(os.getenv("NEON_PORT", "8080") or 8080)

        self._queue: deque = deque(maxlen=QUEUE_MAX)
        self._wake = asyncio.Event()
        self._task: asyncio.Task | None = None
        self._device = None
        self._lock = asyncio.Lock()   # Neon への操作を 1 本にまとめる
        self._flush_lock = asyncio.Lock()  # キューの送信を 1 本にまとめる（二重送信・取りこぼし防止）
        self._offset_ns: int | None = None
        self._last_rec_duration: int | None = None
        self._reconnect_now = False
        self._estimate_now = False

        self.neon = {
            "enabled": self.neon_enabled,
            "connected": False,
            "ip": self.neon_ip,
            "device_name": None,
            "battery": None,
            "module_serial": None,
            "recording": False,          # 推定（録画時間が増えているか／action）
            "recording_action": None,    # Neon が返した生の値
            "recording_id": None,
            "recording_sec": None,
            "offset_ms": None,
            "roundtrip_ms": None,
            "offset_measured_utc": None,
            "sent": 0,
            "sent_while_not_recording": 0,
            "failed": 0,
            "queued": 0,
            "last_event": None,
            "last_error": None,
        }

    # ── 起動・停止（main.py の startup / shutdown から呼ぶ）──
    async def start(self) -> None:
        if not self.neon_enabled or self._task:
            return
        try:
            import pupil_labs.realtime_api  # noqa: F401
        except ImportError:
            self.neon_enabled = False
            self.neon.update(enabled=False, last_error="pupil-labs-realtime-api が入っていません（pip install -r requirements.txt）")
            self.logger.error("NEON disabled: %s", self.neon["last_error"])
            return
        self._task = asyncio.create_task(self._worker())
        self.logger.info("NEON sync enabled (ip=%s port=%s)", self.neon_ip or "自動検出", self.neon_port)

    async def stop(self) -> None:
        if self._task:
            self._task.cancel()
            try:
                await self._task
            except (asyncio.CancelledError, Exception):
                pass
            self._task = None
        await self._disconnect()

    # ── イベントの記録 ──
    def emit(self, event: str, *, to_neon: bool = True, **fields) -> dict | None:
        """イベントの時刻を取り、JSONL に書き、Neon に送る（送信は非同期）。呼び出し元は待たない。
        to_neon=False なら JSONL だけに書く。"""
        if not self.enabled:
            return None
        pc_ns = time.time_ns()
        mono_ns = time.perf_counter_ns()
        record = {
            "pc_utc": datetime.fromtimestamp(pc_ns / 1e9, tz=timezone.utc).isoformat(timespec="microseconds"),
            "pc_unix_ns": pc_ns,
            "mono_ns": mono_ns,
            "event": event,
            **{k: v for k, v in fields.items() if v is not None},
        }
        if self._offset_ns is not None:
            record["neon_unix_ns"] = pc_ns - self._offset_ns
            record["neon_offset_ms"] = self.neon["offset_ms"]
        neon_name = None
        if self.neon_enabled and to_neon:
            neon_name = self._neon_event_name(event, fields)
            record["neon_event"] = neon_name
            record["neon_recording"] = self.neon["recording"]
        self._write(record)
        if neon_name:
            self._queue.append((neon_name, pc_ns))
            self.neon["queued"] = len(self._queue)
            self._wake.set()
        return record

    @staticmethod
    def _neon_event_name(event: str, f: dict) -> str:
        """Neon 側で読んでわかる短い名前（例: presented_P01_s2_C_s2q1_u5）。"""
        parts = [event]
        for key, prefix in (("participant_id", ""), ("session_number", "s"), ("condition_id", ""),
                            ("question_id", ""), ("utterance_id", "u"), ("answer_id", "a"), ("command", "")):
            v = f.get(key)
            if v not in (None, "", 0) or (key == "session_number" and v == 0):
                parts.append(prefix + _ascii_token(v))
        return "_".join(parts)[:120]

    def _write(self, record: dict) -> None:
        path = self.log_dir / f"sync_events_{datetime.now():%Y%m%d}.jsonl"
        try:
            with open(path, "a", encoding="utf-8") as fp:
                fp.write(json.dumps(record, ensure_ascii=False) + "\n")
        except OSError as e:
            self.logger.error("SYNC log write failed: %s", e)

    # ── 実験者ページからの操作 ──
    def status(self) -> dict:
        return {**self.neon, "queued": len(self._queue)}

    def request_reconnect(self) -> None:
        self._reconnect_now = True
        self._wake.set()

    def request_offset(self) -> None:
        self._estimate_now = True
        self._wake.set()

    async def recording_start(self) -> str:
        device = await self._require_device()
        async with self._lock:
            rec_id = await device.recording_start()
        self.neon.update(recording=True, recording_id=rec_id)
        # 開始直後の印は Neon が録画の準備中で捨てることがある（実機で確認 2026/11/19）。
        # Neon には自前の recording.begin が残るので、ここでは JSONL にだけ書く
        self.emit("neon_recording_start", to_neon=False, recording_id=rec_id)
        self.logger.info("NEON recording started id=%s", rec_id)
        return rec_id

    async def recording_stop(self) -> None:
        device = await self._require_device()
        # 停止の直前の印を確実に入れてから止める
        self.emit("neon_recording_stop", recording_id=self.neon["recording_id"])
        await self._flush(timeout=SEND_TIMEOUT_SEC)
        async with self._lock:
            await device.recording_stop_and_save()
        self.neon.update(recording=False)
        self._last_rec_duration = None
        self.logger.info("NEON recording stopped and saved id=%s", self.neon["recording_id"])

    async def _require_device(self):
        if not self.neon_enabled:
            raise RuntimeError("Neon が無効です（.env の NEON_ENABLED=1 を設定してサーバーを再起動）")
        if self._device is None:
            raise RuntimeError("Neon に接続していません")
        return self._device

    # ── Neon との通信（バックグラウンド）──
    async def _worker(self) -> None:
        last_status = 0.0
        last_offset = 0.0
        while True:
            try:
                if self._reconnect_now:
                    self._reconnect_now = False
                    await self._disconnect()
                if self._device is None:
                    if not await self._connect():
                        await self._sleep(RECONNECT_SEC)
                        continue
                    last_status = last_offset = 0.0
                now = time.monotonic()
                if self._estimate_now or now - last_offset >= OFFSET_REFRESH_SEC:
                    self._estimate_now = False
                    await self._estimate_offset()
                    last_offset = time.monotonic()
                if now - last_status >= STATUS_POLL_SEC:
                    await self._poll_status()
                    last_status = time.monotonic()
                await self._flush(timeout=SEND_TIMEOUT_SEC)
                await self._sleep(1.0)
            except asyncio.CancelledError:
                raise
            except Exception as e:  # 接続切れなど。接続をやり直す
                self.neon.update(connected=False, last_error=f"{type(e).__name__}: {e}")
                self.logger.warning("NEON error: %s", self.neon["last_error"])
                await self._disconnect()
                await self._sleep(RECONNECT_SEC)

    async def _sleep(self, sec: float) -> None:
        self._wake.clear()
        try:
            await asyncio.wait_for(self._wake.wait(), timeout=sec)
        except asyncio.TimeoutError:
            pass

    async def _connect(self) -> bool:
        from pupil_labs.realtime_api import Device, Network
        device = None
        try:
            if self.neon_ip:
                device = Device(address=self.neon_ip, port=self.neon_port)
            else:
                async with Network() as network:
                    info = await network.wait_for_new_device(timeout_seconds=5)
                if info is None:
                    self.neon.update(connected=False, last_error="同じネットワーク上に Neon が見つかりません（NEON_IP の指定も可）")
                    return False
                device = Device.from_discovered_device(info)
            status = await asyncio.wait_for(device.get_status(), timeout=5)
        except Exception as e:
            self.neon.update(connected=False, last_error=f"接続できません: {type(e).__name__}: {e}")
            if device is not None:
                try:
                    await device.close()
                except Exception:
                    pass
            return False
        self._device = device
        self.neon.update(connected=True, ip=status.phone.ip, last_error=None)
        self._apply_status(status)
        self.logger.info("NEON connected %s (%s)", status.phone.device_name, status.phone.ip)
        self.emit("neon_connected", device_name=status.phone.device_name)
        return True

    async def _disconnect(self) -> None:
        device, self._device = self._device, None
        self._offset_ns = None
        self.neon.update(connected=False, offset_ms=None, roundtrip_ms=None)
        if device is not None:
            try:
                await device.close()
            except Exception:
                pass

    async def _poll_status(self) -> None:
        async with self._lock:
            status = await asyncio.wait_for(self._device.get_status(), timeout=5)
        self._apply_status(status)

    def _apply_status(self, status) -> None:
        phone, rec = status.phone, status.recording
        self.neon.update(device_name=phone.device_name, battery=phone.battery_level,
                         module_serial=getattr(status.hardware, "module_serial", None))
        if rec is None:
            self.neon.update(recording=False, recording_action=None, recording_sec=None)
            self._last_rec_duration = None
            return
        growing = self._last_rec_duration is not None and rec.rec_duration_ns > self._last_rec_duration
        self._last_rec_duration = rec.rec_duration_ns
        action = (rec.action or "").upper()
        self.neon.update(recording=growing or (action not in _NOT_RECORDING_ACTIONS and action != ""),
                         recording_action=rec.action, recording_id=rec.id,
                         recording_sec=round(rec.rec_duration_ns / 1e9, 1))

    async def _estimate_offset(self) -> None:
        from pupil_labs.realtime_api.time_echo import TimeOffsetEstimator
        async with self._lock:
            status = await asyncio.wait_for(self._device.get_status(), timeout=5)
        port = status.phone.time_echo_port
        if port is None:
            self.neon["last_error"] = "Companion アプリが古く、時計のずれを測れません（アプリを更新してください）"
            return
        est = await TimeOffsetEstimator(status.phone.ip, port).estimate(number_of_measurements=OFFSET_MEASUREMENTS)
        if est is None:
            self.neon["last_error"] = "時計のずれの測定に失敗しました"
            return
        offset_ms = est.time_offset_ms.mean
        self._offset_ns = int(round(offset_ms * 1e6))
        measured = datetime.now(timezone.utc).isoformat(timespec="milliseconds")
        self.neon.update(offset_ms=round(offset_ms, 2), roundtrip_ms=round(est.roundtrip_duration_ms.mean, 2),
                         offset_measured_utc=measured)
        # 後から補正し直せるよう、測定結果も JSONL に残す（Neon には送らない）
        self._write({"pc_utc": measured, "pc_unix_ns": time.time_ns(), "mono_ns": time.perf_counter_ns(),
                     "event": "neon_time_offset", "offset_ms_mean": offset_ms,
                     "offset_ms_std": est.time_offset_ms.std, "offset_ms_median": est.time_offset_ms.median,
                     "roundtrip_ms_mean": est.roundtrip_duration_ms.mean, "measurements": OFFSET_MEASUREMENTS})
        self.logger.info("NEON time offset %.2f ms (roundtrip %.2f ms)", offset_ms, est.roundtrip_duration_ms.mean)

    async def _flush(self, timeout: float) -> None:
        """溜まっているイベントを送る。時刻は PC で記録した瞬間のものを Neon の時計に換算して指定する。"""
        async with self._flush_lock:
            await self._flush_locked(timeout)

    async def _flush_locked(self, timeout: float) -> None:
        if self._device is None:
            return
        while self._queue:
            name, pc_ns = self._queue[0]
            # ずれが未測定なら、Neon の到着時刻で記録させる（JSONL 側には PC の時刻が残っている）
            ts = None if self._offset_ns is None else pc_ns - self._offset_ns
            try:
                async with self._lock:
                    await asyncio.wait_for(self._device.send_event(name, event_timestamp_unix_ns=ts), timeout=timeout)
            except asyncio.CancelledError:
                raise
            except Exception as e:
                self.neon["failed"] += 1
                raise RuntimeError(f"イベント送信に失敗: {name}: {type(e).__name__}: {e}") from e
            self._queue.popleft()
            self.neon["sent"] += 1
            if not self.neon["recording"]:
                self.neon["sent_while_not_recording"] += 1
            self.neon["last_event"] = name
        self.neon["queued"] = 0
