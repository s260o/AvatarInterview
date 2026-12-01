"""面接の進行（どの質問を、いつ、何回）をサーバー側で決める。Live 経路用。

方針（角薫研究所/資料/implementation_plan_gemini_live_nonverbal_2026_1025.md 7.3節）:
  - 次の行動は回答終了ごとに1回だけ決め、同じ answer_id には同じ結果を返す（二重通知で進まない）
  - 追質問の回数は「決めた数」ではなく、実際に再生が始まった時点で1回だけ確定する
  - 1話題は max_probes 回まで・約 topic_sec 秒。時間を埋めるための追加の追質問・予備質問は使わない
  - 全体の残り時間が closing_margin_sec を切ったら、新しい質問を出さずに締める（全体上限を優先）
  - 参加者の聞き返し（実験者の［聞き返しに応じる］）で読み直した発話は "repeat" とし、追質問にも
    話題の進行にも数えない。聞き返しへの応答として出しかけた行動は void() で取り消す（進行状態を元に戻す）
"""
from __future__ import annotations

import json
import time
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Callable

QUESTIONS_PATH = Path(__file__).with_name("interview_questions.json")


def load_question_bank(path: Path = QUESTIONS_PATH) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


@dataclass
class Action:
    action_id: int
    kind: str                    # "seed" / "probe" / "closing" / "repeat"（聞き返しによる読み直し。数えない）
    topic_index: int             # 対象の主要質問の番号（0始まり）
    question_id: str | None
    text: str | None             # seed / closing は逐語で話す文
    allow_smile: bool
    answer_id: str | None = None # どの回答の後の行動か（冒頭は None）
    reason: str = ""             # 決めた理由（ログ用）
    allow_backchannel: bool = True  # この質問の回答中に相槌の声を出してよいか（自己紹介の主要質問だけ出さない。追質問では出す）


@dataclass
class InterviewFlow:
    questions: list[dict]
    closing_text: str
    total_sec: float = 420.0
    topic_sec: float = 120.0
    max_probes: int = 2
    closing_margin_sec: float = 25.0
    seed_prefix_first: str = "それでは、"
    seed_prefix: str = "では、"
    intro_text: str = ""         # 最初の質問の前に読む文（練習面接の操作説明。本番では空）
    clock: Callable[[], float] = time.monotonic

    # 進行状態
    topic_index: int = -1        # 提示済みの主要質問の番号
    probes: int = 0              # 現在の話題で提示済みの追質問の数
    interview_start: float | None = None
    topic_start: float | None = None
    finished: bool = False
    _next_id: int = 1
    _decided: dict = field(default_factory=dict)    # answer_id -> Action
    _actions: dict = field(default_factory=dict)    # action_id -> Action
    _presented: set = field(default_factory=set)    # 提示を確定した action_id
    _voided: set = field(default_factory=set)       # 取り消した action_id（聞き返しへの応答として出しかけたもの）
    _before: dict = field(default_factory=dict)     # action_id -> 提示前の進行状態（取り消し用）
    history: list = field(default_factory=list)     # 提示した行動の記録

    # ── 行動を作る ──
    def _new(self, kind, topic_index, answer_id=None, reason="") -> Action:
        q = self.questions[topic_index] if 0 <= topic_index < len(self.questions) else None
        if kind == "seed":
            prefix = self.seed_prefix_first if topic_index == 0 else self.seed_prefix
            text = prefix + q["text"]
            if topic_index == 0 and self.intro_text:
                text = self.intro_text + text
        elif kind == "closing":
            text = self.closing_text
        else:
            text = None
        a = Action(self._next_id, kind, topic_index, q["id"] if q else None, text,
                   bool(q.get("allow_smile", True)) if q else False, answer_id, reason,
                   # 相槌なしは主要質問への回答だけ。同じ話題の追質問への回答では相槌を出す
                   allow_backchannel=bool(q.get("allow_backchannel", True)) if q and kind == "seed" else True)
        self._next_id += 1
        self._actions[a.action_id] = a
        return a

    def make_repeat(self, source: Action | None, text: str, answer_id: str | None = None) -> Action:
        """直前に提示した発話 text を、聞き返しに応じてそのまま読み直す行動。進行には数えない。"""
        a = Action(self._next_id, "repeat", source.topic_index if source else self.topic_index,
                   source.question_id if source else None, text,
                   source.allow_smile if source else True, answer_id, "repeat request",
                   allow_backchannel=source.allow_backchannel if source else True)
        self._next_id += 1
        self._actions[a.action_id] = a
        return a

    def opening(self) -> Action:
        """冒頭（主要質問1）。"""
        return self._new("seed", 0, reason="opening")

    def remaining_sec(self) -> float:
        if self.interview_start is None:
            return self.total_sec
        return self.total_sec - (self.clock() - self.interview_start)

    def decide(self, answer_id: str) -> Action:
        """回答終了時の判定。同じ answer_id には同じ行動を返す。"""
        if answer_id in self._decided:
            return self._decided[answer_id]
        now = self.clock()
        topic_elapsed = now - self.topic_start if self.topic_start is not None else 0.0
        has_next = self.topic_index + 1 < len(self.questions)

        if self.finished:
            a = self._new("closing", self.topic_index, answer_id, "already finished")
        elif self.remaining_sec() <= self.closing_margin_sec:
            a = self._new("closing", self.topic_index, answer_id, "total time")
        elif self.probes >= self.max_probes:
            a = (self._new("seed", self.topic_index + 1, answer_id, "probe limit") if has_next
                 else self._new("closing", self.topic_index, answer_id, "probe limit, last topic"))
        elif topic_elapsed >= self.topic_sec:
            a = (self._new("seed", self.topic_index + 1, answer_id, "topic time") if has_next
                 else self._new("closing", self.topic_index, answer_id, "topic time, last topic"))
        else:
            a = self._new("probe", self.topic_index, answer_id, "continue topic")
        self._decided[answer_id] = a
        return a

    def mark_presented(self, action_id: int) -> bool:
        """行動の音声が実際に再生され始めたら呼ぶ。進行状態を1回だけ進める。"""
        if action_id in self._presented or action_id in self._voided or action_id not in self._actions:
            return False
        a = self._actions[action_id]
        self._presented.add(action_id)
        now = self.clock()
        if self.interview_start is None:
            self.interview_start = now
        self._before[action_id] = (self.topic_index, self.probes, self.topic_start, self.finished)
        if a.kind == "seed":
            self.topic_index = a.topic_index
            self.probes = 0
            self.topic_start = now
        elif a.kind == "probe":
            self.probes += 1
        elif a.kind == "closing":
            self.finished = True
        self.history.append({**asdict(a), "presented_at_sec": round(now - self.interview_start, 1)})
        return True

    def void(self, action_id: int) -> bool:
        """聞き返しへの応答として出しかけた行動を取り消す。提示済みなら進行状態を提示前に戻す。
        取り消せるのは直近に提示した行動だけ（それより前の行動はそのまま）。"""
        if action_id in self._voided or action_id not in self._actions:
            return False
        self._voided.add(action_id)
        if action_id in self._before:
            self.topic_index, self.probes, self.topic_start, self.finished = self._before.pop(action_id)
            for h in self.history:
                if h["action_id"] == action_id:
                    h["voided"] = True
        return True

    def summary(self) -> dict:
        counted = [h for h in self.history if not h.get("voided")]
        asked = sorted({h["question_id"] for h in counted if h["kind"] == "seed"})
        probes_per_topic: dict[str, int] = {}
        for h in counted:
            if h["kind"] == "probe" and h["question_id"]:
                probes_per_topic[h["question_id"]] = probes_per_topic.get(h["question_id"], 0) + 1
        return {
            "asked_main_questions": asked,
            "unasked_main_questions": [q["id"] for q in self.questions if q["id"] not in asked],
            "probes_per_topic": probes_per_topic,
            "repeats": sum(1 for h in self.history if h["kind"] == "repeat"),
            "voided": sum(1 for h in self.history if h.get("voided")),
            "finished": self.finished,
            "elapsed_sec": None if self.interview_start is None else round(self.clock() - self.interview_start, 1),
        }
