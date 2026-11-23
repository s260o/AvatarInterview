"""Quest からの「サーバーはどこ？」に UDP で答える（PC の IP が変わっても Quest の再ビルドを不要にする）。

仕組み
  1. Quest（Assets/Scripts/ServerDiscovery.cs）が起動時に、同じ LAN 全体へ UDP ブロードキャストで
     問い合わせを送る（宛先ポート DISCOVERY_PORT、既定 47801）。
  2. このサーバーが「ここにいる。HTTP はポート 8001」と、問い合わせ元に直接（ユニキャストで）返す。
  3. Quest は返事が来た相手の IP を接続先にして、以後は今までどおり HTTP / WebSocket で直接通信する。
     見つけるときに一度やり取りするだけなので、通信の遅延は今までと変わらない。

なりすまし対策
  - 返事には「問い合わせに入っていた乱数（nonce）」を API_TOKEN で HMAC した値（proof）を付ける。
    Quest は自分の apiKey で同じ計算をして一致したときだけ採用する（同じ LAN に別のサーバーがいても混ざらない）。
  - API_TOKEN そのものは送らない。IP やホスト名など、問い合わせへの答えに不要な情報も送らない。

環境変数
  DISCOVERY_ENABLED=0 … 無効にする（既定は有効）
  DISCOVERY_PORT       … 待ち受ける UDP ポート（既定 47801。Unity 側の ServerSettings.json の discoveryPort と揃える）
  SERVER_PORT          … 返事で知らせる HTTP のポート（未指定なら起動コマンドの --port、それも無ければ 8001）
"""
from __future__ import annotations

import hashlib
import hmac
import json
import os
import socket
import sys
import threading

MAGIC = "AVATAR_INTERVIEW_DISCOVER"
SERVICE = "avatar-interview"
PROTOCOL_VERSION = 1
DEFAULT_PORT = 47801


def _http_port_from_argv() -> int | None:
    """uvicorn の起動コマンド（python -m uvicorn main:app --port 8001）からポートを読む。"""
    argv = sys.argv
    for i, a in enumerate(argv):
        if a == "--port" and i + 1 < len(argv):
            try:
                return int(argv[i + 1])
            except ValueError:
                return None
        if a.startswith("--port="):
            try:
                return int(a.split("=", 1)[1])
            except ValueError:
                return None
    return None


def make_proof(token: str, nonce: str) -> str:
    return hmac.new(token.encode(), f"{SERVICE}:{nonce}".encode(), hashlib.sha256).hexdigest()


class DiscoveryResponder:
    def __init__(self, api_token: str, logger, enabled: bool | None = None):
        self.api_token = api_token or ""
        self.logger = logger
        if enabled is None:
            enabled = os.environ.get("DISCOVERY_ENABLED", "1").strip().lower() not in ("0", "false", "no", "off")
        self.enabled = enabled
        self.port = int(os.environ.get("DISCOVERY_PORT", DEFAULT_PORT))
        self.http_port = int(os.environ.get("SERVER_PORT") or _http_port_from_argv() or 8001)
        self._sock: socket.socket | None = None
        self._thread: threading.Thread | None = None
        self._stop = threading.Event()
        self.requests = 0
        self.last_client: str | None = None

    def start(self) -> None:
        if not self.enabled or self._thread is not None:
            return
        try:
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            s.bind(("0.0.0.0", self.port))
            s.settimeout(1.0)
        except OSError as e:
            self.logger.warning("DISCOVERY: UDP %d で待ち受けできません（%s）。Quest の自動検出は使えません。", self.port, e)
            return
        self._sock = s
        self._stop.clear()
        self._thread = threading.Thread(target=self._loop, name="server-discovery", daemon=True)
        self._thread.start()
        self.logger.info("DISCOVERY: UDP %d で Quest からの問い合わせを待ちます（HTTP ポート %d を案内）",
                         self.port, self.http_port)

    def stop(self) -> None:
        self._stop.set()
        if self._sock is not None:
            try:
                self._sock.close()
            except OSError:
                pass
        if self._thread is not None:
            self._thread.join(timeout=2.0)
        self._sock = None
        self._thread = None

    def _loop(self) -> None:
        while not self._stop.is_set():
            try:
                data, addr = self._sock.recvfrom(2048)
            except socket.timeout:
                continue
            except OSError:
                break
            reply = self._handle(data)
            if reply is None:
                continue
            try:
                self._sock.sendto(reply, addr)
            except OSError as e:
                self.logger.warning("DISCOVERY: %s への返事に失敗: %s", addr[0], e)
                continue
            self.requests += 1
            if addr[0] != self.last_client:
                self.logger.info("DISCOVERY: %s から問い合わせ → HTTP ポート %d を案内しました", addr[0], self.http_port)
            self.last_client = addr[0]

    def _handle(self, data: bytes) -> bytes | None:
        # 問い合わせの形: "AVATAR_INTERVIEW_DISCOVER <nonce>"（それ以外は無視して返事をしない）
        try:
            text = data.decode("ascii").strip()
        except UnicodeDecodeError:
            return None
        parts = text.split(" ")
        if len(parts) != 2 or parts[0] != MAGIC:
            return None
        nonce = parts[1]
        if not (8 <= len(nonce) <= 64) or not nonce.isalnum():
            return None
        body = {
            "service": SERVICE,
            "v": PROTOCOL_VERSION,
            "scheme": "http",
            "port": self.http_port,
            "nonce": nonce,
            "proof": make_proof(self.api_token, nonce) if self.api_token else "",
        }
        return json.dumps(body, separators=(",", ":")).encode("ascii")

    def status(self) -> dict:
        return {
            "enabled": self.enabled,
            "listening": self._thread is not None,
            "udp_port": self.port,
            "http_port": self.http_port,
            "requests": self.requests,
            "last_client": self.last_client,
        }
