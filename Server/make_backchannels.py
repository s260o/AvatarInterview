"""High 条件で参加者の発話の間に鳴らす相槌の音声（「はい」「うん」など）を作るスクリプト。

面接と同じ Gemini Live のモデル・声で作るので、面接官の声と同じ声質になる。
音声は Unity の Assets/Resources/Backchannels/<声の名前>/ に WAV（24kHz mono 16bit）で保存され、
NonverbalReactionController が、その回の面接官の声と同じフォルダから読み込んで使う。
面接官の声は AI／人間と説明する回で変わる（.env の GEMINI_LIVE_VOICE_PAIR）ので、組の両方の声で作っておく。

使い方（Server フォルダで実行）:
    python make_backchannels.py                    # 既定の声（GEMINI_LIVE_VOICE）で全部作る（既にあるものは上書き）
    python make_backchannels.py --voice Fenrir     # 声を指定して全部作る
    python make_backchannels.py はい うん           # 指定したものだけ作る

できた音声は必ず耳で確認する（余計な言葉が入っていないか・長すぎないか）。
"""
import asyncio
import os
import sys
import wave
from pathlib import Path

from dotenv import load_dotenv
from google import genai
from google.genai import types

load_dotenv(Path(__file__).with_name(".env"), override=True)
MODEL = os.environ.get("GEMINI_LIVE_MODEL", "gemini-3.8-live")
VOICE = os.environ.get("GEMINI_LIVE_VOICE", os.environ.get("GEMINI_TTS_VOICE", "Charon"))
if "--voice" in sys.argv:
    i = sys.argv.index("--voice")
    VOICE = sys.argv[i + 1]
    del sys.argv[i:i + 2]
OUT_DIR = Path(__file__).resolve().parent.parent / "Assets" / "Resources" / "Backchannels" / VOICE
RATE = 24000

# ファイル名 → 言う言葉
PHRASES = {
    "hai": "はい",
    "hai_hai": "はい、はい",
    "un": "うん",
    "un_un": "うん、うん",
    "ee": "ええ",
    "naruhodo": "なるほど",
}

SYSTEM = """あなたは就職面接の面接官で、相手の話に相槌を打っています。
指示された相槌の言葉だけを、そのまま声に出してください。
落ち着いた、穏やかで小さめの声で、短く言います。
ほかの言葉・説明・返事は一切付け足さないでください。"""


async def make(live, name: str, text: str) -> None:
    await live.send_client_content(
        turns=types.Content(role="user", parts=[types.Part(text=f"相槌「{text}」だけを言ってください。")]),
        turn_complete=True)
    pcm = bytearray()
    said = []
    async for msg in live.receive():
        sc = msg.server_content
        if not sc:
            continue
        if sc.output_transcription and sc.output_transcription.text:
            said.append(sc.output_transcription.text)
        if sc.model_turn:
            for part in sc.model_turn.parts or []:
                if part.inline_data and part.inline_data.data:
                    pcm += part.inline_data.data
        if sc.turn_complete:
            break
    path = OUT_DIR / f"{name}.wav"
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(bytes(pcm))
    print(f"{name:10s} {len(pcm) / (RATE * 2):4.1f}s  指定「{text}」 → 発話「{''.join(said).strip()}」")


async def main() -> None:
    sys.stdout.reconfigure(encoding="utf-8")
    targets = {k: v for k, v in PHRASES.items() if len(sys.argv) == 1 or v in sys.argv[1:] or k in sys.argv[1:]}
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    cfg = types.LiveConnectConfig(
        response_modalities=["AUDIO"],
        system_instruction=SYSTEM,
        speech_config=types.SpeechConfig(voice_config=types.VoiceConfig(
            prebuilt_voice_config=types.PrebuiltVoiceConfig(voice_name=VOICE))),
        output_audio_transcription=types.AudioTranscriptionConfig(),
    )
    client = genai.Client(api_key=os.environ["GEMINI_API_KEY"])
    print(f"model={MODEL} voice={VOICE} → {OUT_DIR}")
    for name, text in targets.items():
        # 1つずつ新しい接続で作る（前の相槌の言い方に引きずられないように）
        async with client.aio.live.connect(model=MODEL, config=cfg) as live:
            await make(live, name, text)


if __name__ == "__main__":
    asyncio.run(main())
