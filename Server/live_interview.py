"""Gemini Live API を使った面接の音声経路（WebSocket /ws/interview/live）。

Unity（LiveInterviewClient.cs）との通信:
  Unity → サーバー
    {"type": "session_start", "session_id", "participant_id", "session_number", "condition_id", "question_set", "total_sec"}
    {"type": "begin_interview"}                      教示の後、面接官が話し始める
    {"type": "answer_start", "answer_id"}            A ボタンを押した
    （バイナリ）16kHz・16bit・mono の PCM           押している間の音声
    {"type": "answer_end", "answer_id"}              A ボタンを離した
    {"type": "playback_started", "utterance_id"}     面接官の音声が実際に鳴り始めた（ここで進行を確定）
    {"type": "playback_finished", "utterance_id"}
    {"type": "reaction", ...}                        頷き・表情の実行/抑制の記録
    {"type": "stop"}
  サーバー → Unity
    {"type": "ready", ...}                           Gemini に接続できた
    {"type": "utterance_start", "utterance_id", "kind", "question_id", "allow_smile", "allow_backchannel", "sample_rate"}
    （バイナリ）24kHz・16bit・mono の PCM           面接官の音声
    {"type": "utterance_end", "utterance_id", "text", "is_final"}
    {"type": "answer_ignored", "answer_id", "reason"}
    {"type": "warning" / "error", "message"}

進行の決め方（試作で確認済み・2026/10/25）:
  回答の音声は手動 VAD（activity_start / activity_end）で送る。activity_end の直前に、
  サーバーが決めた次の行動をテキストの指示（turn_complete=False）として送ると、
  Live モデルはそれに従って逐語の質問 or 追質問を話す。ツール呼び出しには頼らない。

AI／人間の教示ラベルや High／Low は、Live モデルには渡さない（全条件で同じ会話になるように）。
"""
from __future__ import annotations

import asyncio
import contextlib
import json
import re
import time
from types import SimpleNamespace

from fastapi import WebSocket, WebSocketDisconnect
from google import genai
from google.genai import types

from interview_flow import Action, InterviewFlow, load_question_bank

INPUT_RATE = 16000
OUTPUT_RATE = 24000
MIN_ANSWER_BYTES = int(INPUT_RATE * 2 * 0.4)  # 0.4 秒未満は誤操作として無視

SYSTEM_INSTRUCTION = """あなたは就職面接を行う面接官です。日本語の自然な話し言葉で、落ち着いた丁寧な口調で話してください。
設定は「大学卒業後の就職を想定した、一般的な企業の新卒採用一次面接」です。特定の企業・業界は想定しません。
あなたが話してよいのは、システムから【指示】が届いたときだけです。必ずその指示に従ってください。
- 【逐語】「…」：「」内の文を一字一句そのまま読み上げ、それ以外は何も話さない。
- 【追質問】：直前の参加者の回答について、行動・理由・役割・結果などを具体化する質問を1つだけ、1〜2文で話す。
  相づちは「なるほど」程度に短くする。すでに答えた内容を聞き直さない。新しい話題に移らない。
  回答の良し悪しの評価、賞賛、批判、採否の示唆は絶対にしない。
- 【締め】「…」：「」内の文を一字一句そのまま読み上げる。
参加者が質問・確認をしてきた場合も、【追質問】の指示に沿って短く応じたうえで質問を1つにとどめる。

重要：
- 【逐語】【締め】の文は、直前の会話と内容が重なっていても、必ずそのまま読み上げる。謝罪・確認・前置きを付け加えない。
- 「システム」「指示」「プロンプト」「AI」「モデル」など、あなたへの指示や仕組みに関する言葉は絶対に口にしない。
  参加者には、普通の面接官の発言だけが聞こえるようにする。"""

DEMO_EXTRA = """
これは大学の研究室公開（オープンラボ）のデモです。気軽に答えられる身近な話題だけを扱ってください。
研究の目的・実験の内容・評価の方法・誰が操作しているかを聞かれても、肯定も否定もせず、
「そのあたりは研究室のメンバーに聞いてみてください」とだけ言って、身近な話題の質問に戻ってください。"""

PROBE_INSTRUCTION = "【指示】【追質問】直前の回答を具体化する質問を1つだけ話してください。"


def probe_instruction(upcoming: list[str]) -> str:
    """追質問の指示。このあと聞く予定の主要質問と同じ内容を、追質問で先に聞かないよう添える。"""
    if not upcoming:
        return PROBE_INSTRUCTION
    listed = "／".join(f"「{q}」" for q in upcoming)
    return (PROBE_INSTRUCTION +
            f"ただし、このあと別に聞く予定の質問 {listed} と同じ内容・同じ観点の質問はしないでください。")


def _normalize(text: str) -> str:
    return re.sub(r"[\s、。，．,.！!？?「」『』…・ー]", "", text or "")


# 実験者用ページに出す状態（main.experiment_status から参照）
STATUS: dict = {"state": "idle"}

# デバッグ用の設定（実験者用ページから変える。サーバーを再起動すると既定に戻る）
#   max_probes: None なら interview_questions.json の値。数値なら1話題の追質問の上限をその値にする
#   drop_last_question: True なら最後の主要質問を聞かない（3問 → 2問）
DEBUG: dict = {"max_probes": None, "drop_last_question": False}
_SESSIONS: set = set()


def status() -> dict:
    return dict(STATUS)


def set_debug(**changes) -> None:
    """デバッグ設定を変える。実行中の面接にもすぐ反映する（次の回答の判定から）。"""
    DEBUG.update(changes)
    for s in list(_SESSIONS):
        s.apply_debug()


async def request_repeat() -> dict:
    """実験者の［聞き返しに応じる］。実行中の Live 面接に、直前の質問の読み直しを頼む。"""
    active = [s for s in list(_SESSIONS) if s.live is not None and s.flow is not None]
    if not active:
        return {"ok": False, "message": "Live の面接が始まっていません。"}
    return await active[-1].request_repeat()


def attach(app, ctx: SimpleNamespace) -> None:
    """main.py から呼ぶ。ctx には logger, log_conversation, redact, ws_authorized,
    api_key, model, voice, closing_text, demo_closing_text, open_lab, open_lab_sec, turn_timeout を入れる。"""

    bank = load_question_bank()

    @app.websocket("/ws/interview/live")
    async def interview_live(ws: WebSocket):
        if not await ctx.ws_authorized(ws):
            return
        await ws.accept()
        session = LiveInterviewSession(ws, ctx, bank)
        _SESSIONS.add(session)
        try:
            await session.run()
        finally:
            _SESSIONS.discard(session)
            await session.close()


class LiveInterviewSession:
    def __init__(self, ws: WebSocket, ctx: SimpleNamespace, bank: dict):
        self.ws = ws
        self.ctx = ctx
        self.bank = bank
        self.meta: dict = {}
        self.flow: InterviewFlow | None = None
        self.live = None                     # Gemini Live のセッション
        self._stack = contextlib.AsyncExitStack()
        self._turn_task: asyncio.Task | None = None
        self._utterance_id = 0
        self._utterance_action: dict[int, Action] = {}
        self._answer_id: str | None = None
        self._answer_bytes = 0
        self._activity_started = False
        self._pending = bytearray()          # 区切りを始める前の音声（短すぎる回答を Live に送らないため）
        self._answer_end_at: float | None = None
        self._send_lock = asyncio.Lock()
        self._last_question = ""             # 直前に参加者へ提示した面接官の発話（総評用の記録）
        self._all_questions: list[dict] = []  # この面接の主要質問（デバッグで減らす前）
        self.practice = False                 # 本番前の練習面接（question_set=0）。総評に含めない
        self.voice = ctx.voice                # この回の面接官の声（start で決める）
        # 聞き返し（実験者の［聞き返しに応じる］）用
        self._spoken: tuple[str, Action | None] = ("", None)   # 直前に参加者へ提示した発話とその行動
        self._question_before: dict[str, tuple[str, Action | None]] = {}  # answer_id -> その回答の直前の発話
        self._qa_entry: dict[str, dict] = {}  # answer_id -> 総評用に記録した質問と回答（取り消し用）
        self._latest_uid = 0                  # 最後に始めた面接官の発話
        self._latest_playing = False          # その発話が Quest でまだ鳴っている（再生終了の報告前）
        self._aborted: set[int] = set()       # 聞き返しで止めた発話
        self._repeat_after: dict[int, tuple] = {}  # 止めた発話の受信が終わったら始める読み直し
        self._repeat_on_answer_end = False    # 参加者の録音中に押された：ボタンを離したら読み直す

    def max_probes_setting(self) -> int:
        if self.practice:
            return self.bank["practice_settings"]["max_probes"]
        n = DEBUG["max_probes"]
        return self.bank["settings"]["max_probes"] if n is None else n

    def questions_setting(self) -> list[dict]:
        qs = self._all_questions
        if self.practice:
            return qs   # 練習はデバッグ設定の影響を受けない
        return qs[:-1] if DEBUG["drop_last_question"] and len(qs) > 1 else qs

    def apply_debug(self) -> None:
        """実行中の面接にデバッグ設定を反映する。すでに最後の質問に進んでいれば、質問の数は変えない。"""
        if self.flow is None:
            return
        self.flow.max_probes = self.max_probes_setting()
        qs = self.questions_setting()
        if self.flow.topic_index < len(qs):
            self.flow.questions = qs

    # ── 送信 ──
    async def send_json(self, obj: dict) -> None:
        async with self._send_lock:
            await self.ws.send_text(json.dumps(obj, ensure_ascii=False))

    async def send_bytes(self, data: bytes) -> None:
        async with self._send_lock:
            await self.ws.send_bytes(data)

    def log(self, record: dict) -> None:
        self.ctx.log_conversation({"endpoint": "live", **{k: self.meta.get(k) for k in
                                   ("session_id", "participant_id", "session_number", "condition_id", "question_set")}, **record})

    def sync(self, event: str, **fields) -> None:
        """時刻合わせ用の印（PC の UTC で記録し、Neon にも送る。sync_events.py）。進行は止めない。"""
        emit = getattr(self.ctx, "sync", None)
        if emit is None:
            return
        try:
            emit(event, **{k: self.meta.get(k) for k in
                           ("session_id", "participant_id", "session_number", "condition_id", "question_set")}, **fields)
        except Exception as e:
            self.ctx.logger.warning("SYNC emit failed (%s): %s", event, e)

    # ── メインループ ──
    async def run(self) -> None:
        try:
            while True:
                msg = await self.ws.receive()
                if msg["type"] == "websocket.disconnect":
                    break
                if msg.get("bytes") is not None:
                    await self.on_audio(msg["bytes"])
                elif msg.get("text") is not None:
                    await self.on_control(json.loads(msg["text"]))
        except (WebSocketDisconnect, RuntimeError):
            pass
        except Exception as e:  # 想定外の失敗は実験者が気づけるように残す
            self.ctx.logger.exception("LIVE session error: %s", e)
            with contextlib.suppress(Exception):
                await self.send_json({"type": "error", "message": f"{type(e).__name__}: {e}"})

    async def on_control(self, m: dict) -> None:
        t = m.get("type")
        if t == "session_start":
            await self.start(m)
        elif t == "begin_interview":
            await self.begin()
        elif t == "answer_start":
            await self.answer_start(m.get("answer_id"))
        elif t == "answer_end":
            await self.answer_end(m.get("answer_id"))
        elif t == "playback_started":
            self.on_playback_started(m.get("utterance_id"), m)
        elif t == "playback_finished":
            uid = m.get("utterance_id")
            action = self._utterance_action.get(uid)
            self.sync("playback_end", utterance_id=uid, phase=action.kind if action else None,
                      question_id=action.question_id if action else None)
            if uid == self._latest_uid:
                self._latest_playing = False
            STATUS.update(state="listening")
        elif t == "reaction":
            self.log({"type": "reaction", **{k: v for k, v in m.items() if k != "type"}})
        elif t == "stop":
            await self.close()

    # ── 接続と開始 ──
    async def start(self, m: dict) -> None:
        await self.close_live()
        self.meta = {k: m.get(k) for k in ("session_id", "participant_id", "session_number", "condition_id", "question_set")}
        # question_set=0 は本番前の練習面接（Unity の ExperimentConditionManager.StartPractice）
        self.practice = not self.ctx.open_lab and str(m.get("question_set")) == "0"
        self.sync("session_start", practice=self.practice or None)
        st = self.bank["settings"]
        intro = ""
        if self.ctx.open_lab:
            questions, closing, total = self.bank["demo"], self.ctx.demo_closing_text, self.ctx.open_lab_sec
        elif self.practice:
            st = self.bank["practice_settings"]
            questions, closing = self.bank["practice"], self.bank["practice_closing"]
            intro = self.bank.get("practice_intro", "")   # 面接官が操作を説明してから質問する
            total = float(m.get("total_sec") or st["total_sec"])
        else:
            qs = str(m.get("question_set") or 1)
            questions = self.bank["sets"].get(qs, self.bank["sets"]["1"])
            closing, total = self.ctx.closing_text, float(m.get("total_sec") or self.bank["settings"]["total_sec"])
        self._all_questions = questions
        self.flow = InterviewFlow(self.questions_setting(), closing, total_sec=total, topic_sec=st["topic_sec"],
                                  max_probes=self.max_probes_setting(), closing_margin_sec=st["closing_margin_sec"],
                                  intro_text=intro)
        # 面接官の声：本番は群と条件（AI／人間と説明）で決まる。練習・オープンラボは既定の声（main.live_voice_for）
        voice_for = getattr(self.ctx, "voice_for", None)
        self.voice, voice_info = voice_for(self.meta, self.practice) if voice_for else (self.ctx.voice, {})
        STATUS.clear()
        STATUS.update(state="connecting", **self.meta, model=self.ctx.model, voice=self.voice,
                      voice_warning=voice_info.get("warning"))
        if DEBUG["max_probes"] is not None or DEBUG["drop_last_question"]:
            self.ctx.logger.warning("LIVE debug: %s (normal max_probes=%s, %d questions)",
                                    DEBUG, st["max_probes"], len(questions))

        cfg = types.LiveConnectConfig(
            response_modalities=["AUDIO"],
            system_instruction=SYSTEM_INSTRUCTION + (DEMO_EXTRA if self.ctx.open_lab else ""),
            speech_config=types.SpeechConfig(voice_config=types.VoiceConfig(
                prebuilt_voice_config=types.PrebuiltVoiceConfig(voice_name=self.voice))),
            realtime_input_config=types.RealtimeInputConfig(
                automatic_activity_detection=types.AutomaticActivityDetection(disabled=True)),
            input_audio_transcription=types.AudioTranscriptionConfig(),
            output_audio_transcription=types.AudioTranscriptionConfig(),
        )
        t0 = time.perf_counter()
        client = genai.Client(api_key=self.ctx.api_key)
        self.live = await self._stack.enter_async_context(client.aio.live.connect(model=self.ctx.model, config=cfg))
        dt = time.perf_counter() - t0
        STATUS.update(state="ready", connect_sec=round(dt, 2))
        self.ctx.logger.info("LIVE connected model=%s voice=%s %.2fs session=%s", self.ctx.model, self.voice, dt, self.meta)
        self.sync("live_ready", connect_sec=round(dt, 2), voice=self.voice)
        self.log({"type": "session_start", "practice": self.practice, "model": self.ctx.model, "voice": self.voice,
                  "voice_rule": voice_info, "questions_version": self.bank.get("version"), "total_sec": total, "connect_sec": round(dt, 2),
                  "max_probes": self.flow.max_probes, "main_questions": len(self.flow.questions),
                  "debug": dict(DEBUG)})
        await self.send_json({"type": "ready", "model": self.ctx.model, "voice": self.voice,
                              "input_rate": INPUT_RATE, "output_rate": OUTPUT_RATE})

    async def begin(self) -> None:
        if not self.live or not self.flow:
            await self.send_json({"type": "error", "message": "session_start が先に必要です"})
            return
        self.sync("interview_begin")
        action = self.flow.opening()
        await self.live.send_client_content(
            turns=types.Content(role="user", parts=[types.Part(text=f"【指示】【逐語】「{action.text}」")]),
            turn_complete=True)
        self._start_turn(action, t_ref=time.perf_counter())

    # ── 回答 ──
    async def answer_start(self, answer_id: str | None) -> None:
        if self._turn_task and not self._turn_task.done():
            self.sync("answer_start_ignored", answer_id=answer_id, reason="interviewer_speaking")
            await self.send_json({"type": "answer_ignored", "answer_id": answer_id, "reason": "面接官の発話中"})
            return
        self.sync("answer_start", answer_id=answer_id)
        self._question_before[answer_id] = self._spoken
        self._latest_playing = False
        self._answer_id = answer_id
        self._answer_bytes = 0
        self._activity_started = False
        self._pending = bytearray()
        STATUS.update(state="recording")

    async def on_audio(self, data: bytes) -> None:
        if not self.live or self._answer_id is None:
            return
        self._answer_bytes += len(data)
        if not self._activity_started:
            # 一定量の音声が溜まってから区切りを開始する。短すぎる回答は Live に何も送らない
            self._pending += data
            if len(self._pending) < MIN_ANSWER_BYTES:
                return
            await self.live.send_realtime_input(activity_start=types.ActivityStart())
            self._activity_started = True
            data, self._pending = bytes(self._pending), bytearray()
        await self.live.send_realtime_input(audio=types.Blob(data=data, mime_type=f"audio/pcm;rate={INPUT_RATE}"))

    async def answer_end(self, answer_id: str | None) -> None:
        if self._answer_id is None or answer_id != self._answer_id:
            return  # 二重通知・終了済みの回答
        aid, nbytes = self._answer_id, self._answer_bytes
        self._answer_id = None
        self.sync("answer_end", answer_id=aid, answer_audio_sec=round(nbytes / (INPUT_RATE * 2), 2),
                  ignored=not self._activity_started)
        if self._repeat_on_answer_end:
            # 録音中に［聞き返しに応じる］が押された：この発言は聞き返しとして扱い、判定（追質問など）をしない
            self._repeat_on_answer_end = False
            text, src = self._question_before.get(aid) or self._spoken
            if text:
                self._pending = bytearray()
                await self._start_repeat(text, src, aid, close_activity=self._activity_started)
                return
        if not self._activity_started:
            # 0.4 秒未満：Live には何も送っていないので、そのまま捨てる
            self._pending = bytearray()
            await self.send_json({"type": "answer_ignored", "answer_id": aid,
                                  "reason": "音声なし" if nbytes == 0 else "短すぎる回答"})
            STATUS.update(state="listening")
            return

        action = self.flow.decide(aid)
        if action.kind == "probe":
            upcoming = [q["text"] for q in self.flow.questions[action.topic_index + 1:]]
            instr = probe_instruction(upcoming)
        elif action.kind == "seed":
            instr = f"【指示】【逐語】「{action.text}」"
        else:
            instr = f"【指示】【締め】「{action.text}」"
        await self.live.send_client_content(
            turns=types.Content(role="user", parts=[types.Part(text=instr)]), turn_complete=False)
        self._answer_end_at = time.perf_counter()
        await self.live.send_realtime_input(activity_end=types.ActivityEnd())
        self._activity_started = False
        STATUS.update(state="waiting_response", last_answer_sec=round(nbytes / (INPUT_RATE * 2), 1))
        self._start_turn(action, t_ref=self._answer_end_at, answer_id=aid)

    # ── 面接官の発話 ──
    def _start_turn(self, action: Action, t_ref: float, answer_id: str | None = None) -> None:
        self._utterance_id += 1
        uid = self._utterance_id
        self._utterance_action[uid] = action
        self._turn_task = asyncio.create_task(self._stream_turn(uid, action, t_ref, answer_id))

    async def _stream_turn(self, uid: int, action: Action, t_ref: float, answer_id: str | None,
                           retry: bool = False) -> None:
        is_final = action.kind == "closing"
        self._latest_uid, self._latest_playing = uid, True
        # 逐語で話すべき発話（主要質問・締め）は、出だしが指定の文と違ったら参加者に流さない
        expected_norm = _normalize(action.text) if action.text else ""
        diverged = False
        await self.send_json({"type": "utterance_start", "utterance_id": uid, "kind": action.kind,
                              "question_id": action.question_id, "allow_smile": action.allow_smile,
                              "allow_backchannel": action.allow_backchannel,
                              "sample_rate": OUTPUT_RATE, "is_final": is_final})
        first_audio = None
        audio_bytes = 0
        out_text: list[str] = []
        in_text: list[str] = []

        async def consume():
            nonlocal first_audio, audio_bytes, diverged
            async for msg in self.live.receive():
                sc = msg.server_content
                if msg.go_away:
                    self.ctx.logger.warning("LIVE go_away: %s", msg.go_away)
                if not sc:
                    continue
                if sc.output_transcription and sc.output_transcription.text:
                    out_text.append(sc.output_transcription.text)
                    if expected_norm and not diverged and not retry and uid not in self._aborted:
                        so_far = _normalize("".join(out_text))
                        # 出だし2文字が指定の文と違えば、別のことを話し始めたとみなす（「申し訳…」など）
                        if len(so_far) >= 2 and not expected_norm.startswith(so_far[:2]):
                            diverged = True
                            self.ctx.logger.warning("LIVE verbatim diverged at start: %r (expected %r)",
                                                    "".join(out_text), action.text)
                if sc.model_turn:
                    for part in sc.model_turn.parts or []:
                        if part.inline_data and part.inline_data.data:
                            if diverged or uid in self._aborted:
                                continue  # 参加者には流さない（聞き返しで止めた発話も）
                            if first_audio is None:
                                first_audio = time.perf_counter() - t_ref
                            audio_bytes += len(part.inline_data.data)
                            await self.send_bytes(part.inline_data.data)
                if sc.input_transcription and sc.input_transcription.text:
                    in_text.append(sc.input_transcription.text)
                if sc.turn_complete:
                    break

        STATUS.update(state="speaking", utterance_id=uid, action=action.kind, question_id=action.question_id,
                      topic_index=action.topic_index)
        try:
            await asyncio.wait_for(consume(), timeout=self.ctx.turn_timeout)
        except asyncio.TimeoutError:
            self.ctx.logger.error("LIVE turn timeout (%ss) utterance=%s", self.ctx.turn_timeout, uid)
            await self.send_json({"type": "error", "message": f"面接官の応答が {self.ctx.turn_timeout:.0f} 秒以内に終わりませんでした"})
        except asyncio.CancelledError:
            raise

        text = "".join(out_text).strip()
        user_text = "".join(in_text).strip()
        aborted = uid in self._aborted
        # 総評用に、直前の質問とそれへの回答を記録する（読み直しの発話では回答を二重に数えない）
        # 聞き返し（"repeat"・聞き返しで止めた発話）のときの参加者の発言は、回答ではないので記録しない
        if (user_text and not retry and not self.practice   # 練習の回答は総評に含めない
                and not aborted and action.kind != "repeat"):
            entry = self.ctx.record_qa(self.meta.get("participant_id"), self.meta.get("session_number"),
                                       self._last_question, user_text)
            if entry is not None and answer_id:
                self._qa_entry[answer_id] = entry
        if text and not diverged and not aborted:
            self._last_question = text
            self._spoken = (text, action)
        # 逐語で話すべき文と、実際に話した文を照合する（指示違反は実験者が確認できるように）
        verbatim_ok = None
        if action.text and not aborted:
            verbatim_ok = _normalize(action.text) == _normalize(text) if text else None
            if verbatim_ok is False:
                await self.send_json({"type": "warning", "message":
                                      f"逐語の質問と異なる発話{'（読み直し後）' if retry else '（流すのを止め、読み直します）' if diverged else ''}: {text}"})
        # 打ち切った発話は、Unity 側で残りの音を捨てさせる（聞き返しで止めた発話は、止めた時点で送り済み）
        if not aborted:
            await self.send_json({"type": "utterance_end", "utterance_id": uid, "text": "" if diverged else text,
                                  "is_final": is_final and not diverged, "cancelled": diverged})

        latency = None if first_audio is None else round(first_audio, 2)
        STATUS.update(last_server_latency_sec=latency)
        self.ctx.logger.info("LIVE %-7s q=%s first_audio=%.2fs audio=%.1fs user=%r -> %r%s",
                             action.kind, action.question_id, first_audio or -1, audio_bytes / (OUTPUT_RATE * 2),
                             self.ctx.redact(user_text), self.ctx.redact(text),
                             "" if verbatim_ok is not False else "  [逐語と不一致]")
        self.log({"type": "utterance", "utterance_id": uid, "answer_id": answer_id, "phase": action.kind,
                  "question_id": action.question_id, "reason": action.reason,
                  "server_first_audio_sec": latency, "audio_sec": round(audio_bytes / (OUTPUT_RATE * 2), 1),
                  "user_text": user_text, "assistant_text": text, "expected_text": action.text,
                  "verbatim_ok": verbatim_ok, "cancelled": diverged, "retry": retry,
                  "aborted_for_repeat": aborted})

        if aborted:
            # 聞き返しで止めた発話の受信が終わった：直前の質問の読み直しを始める
            pending = self._repeat_after.pop(uid, None)
            if pending:
                await self._start_repeat(*pending, close_activity=False)
            return
        if diverged:
            # 同じ主要質問（同じ行動）をもう一度だけ逐語で読ませる。進行は二重に進まない（同じ action_id）
            await self.live.send_client_content(
                turns=types.Content(role="user", parts=[types.Part(
                    text=f"【指示】【逐語】「{action.text}」謝罪や前置きは付けず、この文だけをそのまま読み上げてください。")]),
                turn_complete=True)
            self._utterance_id += 1
            new_uid = self._utterance_id
            self._utterance_action[new_uid] = action
            await self._stream_turn(new_uid, action, time.perf_counter(), answer_id, retry=True)

    # ── 聞き返し（実験者の［聞き返しに応じる］） ──
    async def request_repeat(self) -> dict:
        """参加者が「もう一度お願いします」などと聞き返したときに実験者が押す。
        直前の質問をそのまま読み直し、追質問や話題の進行には数えない。押した時点の状態で動きが変わる：
          - 参加者の録音中：ボタンを離したら、その発言を判定せずに直前の質問を読み直す
          - 聞き返しへの応答を面接官が生成中・再生中：それを止めて取り消し（数えない）、その前の質問を読み直す
          - 待機中（参加者が A ボタンを押さずに聞き返した など）：直前の発話を読み直す"""
        if not self.live or not self.flow:
            return {"ok": False, "message": "面接が始まっていません。"}
        if self.flow.finished:
            return {"ok": False, "message": "締めの言葉の後なので、読み直しません。"}
        if self._answer_id is not None:
            self._repeat_on_answer_end = True
            self._note_repeat("after_answer", answer_id=self._answer_id)
            return {"ok": True, "mode": "after_answer",
                    "message": "参加者がボタンを離したら、直前の質問を読み直します（この発言は追質問に数えません）。"}

        uid = self._latest_uid
        action = self._utterance_action.get(uid)
        running = self._turn_task is not None and not self._turn_task.done()
        if action is not None and (running or self._latest_playing):
            if action.kind == "repeat":
                return {"ok": False, "message": "読み直しの最中です。"}
            if action.answer_id is None or action.answer_id not in self._question_before:
                return {"ok": False, "message": "面接官が最初の質問を読み上げている途中です。読み終わってから押してください。"}
            text, src = self._question_before[action.answer_id]
            if not text:
                return {"ok": False, "message": "読み直す質問が見つかりません。"}
            # 聞き返しへの応答として出しかけた発話を止めて取り消す（追質問・話題の進行に数えない）
            self._aborted.add(uid)
            self.flow.void(action.action_id)
            entry = self._qa_entry.pop(action.answer_id, None)
            if entry is not None:
                self.ctx.discard_qa(self.meta.get("participant_id"), self.meta.get("session_number"), entry)
            self._last_question = text
            self._spoken = (text, src)
            self._latest_playing = False
            await self.send_json({"type": "utterance_end", "utterance_id": uid, "text": "",
                                  "is_final": False, "cancelled": True})
            STATUS.update(topic_index=self.flow.topic_index, probes=self.flow.probes)
            self._note_repeat("cancel_response", utterance_id=uid, answer_id=action.answer_id,
                              voided_phase=action.kind, voided_question_id=action.question_id)
            if running:
                self._repeat_after[uid] = (text, src, action.answer_id)   # 受信が終わってから読み直す
            else:
                await self._start_repeat(text, src, action.answer_id, close_activity=False)
            return {"ok": True, "mode": "cancel_response",
                    "message": "面接官の応答を止めて、直前の質問を読み直します（その応答は数えません）。"}

        text, src = self._spoken
        if not text:
            return {"ok": False, "message": "読み直す質問がまだありません。"}
        self._note_repeat("reread_last")
        await self._start_repeat(text, src, None, close_activity=False)
        return {"ok": True, "mode": "reread_last", "message": "直前の質問を読み直します。"}

    def _note_repeat(self, mode: str, **fields) -> None:
        self.sync("repeat_requested", mode=mode, **fields)
        self.log({"type": "repeat_requested", "mode": mode, **fields})

    async def _start_repeat(self, text: str, src: Action | None, answer_id: str | None,
                            close_activity: bool) -> None:
        action = self.flow.make_repeat(src, text, answer_id)
        instr = f"【指示】【逐語】「{text}」謝罪や前置きは付けず、この文だけをそのまま読み上げてください。"
        await self.live.send_client_content(
            turns=types.Content(role="user", parts=[types.Part(text=instr)]), turn_complete=not close_activity)
        if close_activity:
            await self.live.send_realtime_input(activity_end=types.ActivityEnd())
            self._activity_started = False
        STATUS.update(state="waiting_response")
        self._start_turn(action, t_ref=time.perf_counter(), answer_id=answer_id)

    def on_playback_started(self, uid, m: dict) -> None:
        action = self._utterance_action.get(uid)
        if not action or not self.flow:
            return
        # 面接官の声が Quest で鳴り始めた（質問の提示時刻。読み直しの発話も含めて毎回記録する）
        self.sync("playback_start", utterance_id=uid, phase=action.kind, question_id=action.question_id,
                  client_latency_sec=m.get("latency_sec"))
        if self.flow.mark_presented(action.action_id):
            STATUS.update(topic_index=self.flow.topic_index, probes=self.flow.probes,
                          remaining_sec=round(self.flow.remaining_sec(), 1),
                          last_client_latency_sec=m.get("latency_sec"))
            self.log({"type": "presented", "utterance_id": uid, "phase": action.kind,
                      "question_id": action.question_id, "client_latency_sec": m.get("latency_sec")})

    # ── 後始末 ──
    async def close_live(self) -> None:
        if self._turn_task and not self._turn_task.done():
            self._turn_task.cancel()
            with contextlib.suppress(asyncio.CancelledError, Exception):
                await self._turn_task
        self._turn_task = None
        if self.live is not None and self.flow is not None:
            self.sync("session_end")
            self.log({"type": "session_end", **self.flow.summary()})
        await self._stack.aclose()
        self._stack = contextlib.AsyncExitStack()
        self.live = None

    async def close(self) -> None:
        await self.close_live()
        STATUS.update(state="idle")
