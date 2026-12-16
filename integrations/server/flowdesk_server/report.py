"""What a task has done so far, built from its events: the steps, the latest screenshot, the question waiting
for an answer, the answers given and the outcome."""

from __future__ import annotations

from dataclasses import dataclass, field

from . import protocol as p
from .config import FlowDeskConfig
from .screenshots import screenshot_url


@dataclass
class TaskReport:
    task_id: str
    computer: str
    instructions: str
    config: FlowDeskConfig
    status: str = "starting"  # starting | running | waiting | succeeded | failed | cancelled
    steps: dict[int, dict] = field(default_factory=dict)
    notes: list[str] = field(default_factory=list)
    latest_screenshot: str | None = None
    question: dict | None = None
    summary: str | None = None
    outcome: str | None = None
    steps_taken: int | None = None
    timing: dict | None = None  # where the task's time went, as FlowDesk reported it
    answers: list[dict] = field(default_factory=list)

    def _step(self, number: int) -> dict:
        return self.steps.setdefault(number, {"step": number, "thoughts": [], "actions": [], "screenshot": None})

    def apply(self, event: dict) -> None:
        kind = event.get("type")
        if kind == p.PROGRESS:
            progress = event.get("progress") or {}
            step, message, pkind = int(progress.get("step") or 0), progress.get("message") or "", progress.get("kind")
            if self.status == "starting":
                self.status = "running"
            if pkind == "screenshot" and progress.get("screenshotId"):
                url = screenshot_url(self.config, progress["screenshotId"])
                self._step(step)["screenshot"] = url
                self.latest_screenshot = url
            elif pkind == "thought":
                self._step(step)["thoughts"].append(message)
            elif pkind == "action":
                self._step(step)["actions"].append(message)
            elif pkind == "warning":
                self._step(step)["actions"].append("⚠ " + message)
            elif message:
                self.notes.append(message)
        elif kind == p.INPUT_REQUEST:
            request = event.get("request") or {}
            self.status = "waiting"
            self.question = {
                "kind": request.get("kind"),
                "prompt": request.get("prompt"),
                "screenshot": screenshot_url(self.config, request["screenshotId"]) if request.get("screenshotId") else None,
            }
            if self.question["screenshot"]:
                self.latest_screenshot = self.question["screenshot"]
        elif kind == "reply":
            # An answer the person gave to FlowDesk's question.
            reply = event.get("reply", {})
            answer = {"prompt": (self.question or {}).get("prompt"), "kind": reply.get("kind")}
            if reply.get("text"):
                answer["text"] = reply["text"]
            self.answers.append(answer)
            self.question = None
            self.status = "running"
        elif kind == p.RESULT:
            result = event.get("result") or {}
            self.outcome = result.get("outcome")
            self.summary = result.get("summary")
            self.steps_taken = result.get("stepsTaken")
            self.timing = result.get("timing")
            self.question = None
            self.status = {
                p.OUTCOME_SUCCEEDED: "succeeded",
                p.OUTCOME_CANCELLED: "cancelled",
                p.OUTCOME_INTERRUPTED: "cancelled",
            }.get(self.outcome, "failed")
        elif kind == "error":
            self.status = "failed"
            self.summary = event.get("message")


# ---- the whole conversation, in order ---------------------------------------------------------


def in_order(events: list[dict]) -> list[tuple[int, dict]]:
    """The events with their positions, each answer moved to right after its question. The answer is recorded once
    FlowDesk has it, so FlowDesk's next events (even its result) can be stored before it."""
    replies = {}
    for index, event in enumerate(events):
        if event.get("type") == "reply":
            replies.setdefault((event.get("reply") or {}).get("requestId"), (index, event))
    ordered = []
    for index, event in enumerate(events):
        if event.get("type") == "reply":
            continue
        ordered.append((index, event))
        if event.get("type") == p.INPUT_REQUEST:
            answer = replies.pop((event.get("request") or {}).get("requestId"), None)
            if answer:
                ordered.append(answer)
    return ordered + sorted(replies.values(), key=lambda item: item[0])


def timeline(events: list[dict]) -> list[dict]:
    """Everything that passed between the caller and FlowDesk, in order: what was sent, each step (what FlowDesk's
    model said, what it did, its screenshot), notes, questions, answers and the end. Each item keeps the position
    (`index`) of the event it starts at; screenshots are given by id (`screenshotId`)."""
    items: list[dict] = []
    step_item: dict | None = None
    for index, event in in_order(events):
        kind = event.get("type")
        at = event.get("at")
        if kind == "dispatched":
            items.append({"kind": "sent", "index": index, "at": at, "text": event.get("message") or "",
                          "data": event.get("data"), "application": event.get("application")})
            step_item = None
        elif kind == p.PROGRESS:
            progress = event.get("progress") or {}
            number, message, pkind = int(progress.get("step") or 0), (progress.get("message") or "").strip(), progress.get("kind")
            if pkind not in ("screenshot", "thought", "action", "warning"):
                if message:
                    items.append({"kind": "note", "index": index, "at": at, "text": message})
                continue
            if step_item is None or step_item["step"] != number:
                step_item = {"kind": "step", "index": index, "at": at, "step": number, "thoughts": [], "actions": [],
                             "screenshotId": None}
                items.append(step_item)
            step_item["last"] = index
            if pkind == "screenshot":
                step_item["screenshotId"] = progress.get("screenshotId") or step_item["screenshotId"]
            elif message and pkind == "thought":
                step_item["thoughts"].append(message)
            elif message:
                step_item["actions"].append(("⚠ " if pkind == "warning" else "") + message)
        elif kind == p.INPUT_REQUEST:
            request = event.get("request") or {}
            items.append({"kind": "question", "index": index, "at": at, "questionKind": request.get("kind"),
                          "prompt": request.get("prompt") or "", "screenshotId": request.get("screenshotId")})
            step_item = None
        elif kind == "reply":
            reply = event.get("reply") or {}
            items.append({"kind": "answer", "index": index, "at": at, "reply": reply.get("kind"), "text": reply.get("text")})
            step_item = None
        elif kind == p.RESULT:
            result = event.get("result") or {}
            items.append({"kind": "result", "index": index, "at": at, "outcome": result.get("outcome"),
                          "summary": result.get("summary"), "stepsTaken": result.get("stepsTaken")})
            step_item = None
        elif kind == "error":
            items.append({"kind": "error", "index": index, "at": at, "text": event.get("message") or ""})
            step_item = None
    return items


_ANSWER_WORDS = {p.REPLY_APPROVED: "Approved", p.REPLY_REJECTED: "Not approved", p.REPLY_ANSWERED: "Answered",
                 p.REPLY_DISMISSED: "Stopped the task"}


def step_title(step: int) -> str:
    return f"Step {step}" if step else "Before the first step"


def answer_text(item: dict) -> str:
    word = _ANSWER_WORDS.get(item.get("reply"), "Answered")
    return f"{word}: {item['text']}" if item.get("text") else word


def log_markdown(items: list[dict], config: FlowDeskConfig) -> str:
    """The steps and answers in `items` as Markdown, each screenshot as an image."""
    lines: list[str] = []
    for item in items:
        kind = item["kind"]
        if kind == "step":
            said = " ".join(item["thoughts"])
            lines.append(f"**{step_title(item['step'])}**" + (f" — {said}" if said else ""))
            lines.extend(f"- {action}" for action in item["actions"])
            if item.get("screenshotId"):
                lines.append(f"![{step_title(item['step'])}]({screenshot_url(config, item['screenshotId'])})")
        elif kind == "note":
            lines.append(f"*{item['text']}*")
        elif kind == "question":
            lines.append(f"**FlowDesk asked:** {item['prompt']}")
        elif kind == "answer":
            lines.append(f"**Answer sent to FlowDesk:** {answer_text(item)}")
        else:
            continue
        lines.append("")
    return "\n".join(lines).strip()
