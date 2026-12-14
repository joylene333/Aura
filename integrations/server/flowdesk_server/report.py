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
            self.question = None
            self.status = {
                p.OUTCOME_SUCCEEDED: "succeeded",
                p.OUTCOME_CANCELLED: "cancelled",
                p.OUTCOME_INTERRUPTED: "cancelled",
            }.get(self.outcome, "failed")
        elif kind == "error":
            self.status = "failed"
            self.summary = event.get("message")
