"""A scripted chat model and a simulated FlowDesk computer."""

from __future__ import annotations

import asyncio
import base64
from typing import Any

from langchain_core.language_models import BaseChatModel
from langchain_core.messages import AIMessage
from langchain_core.outputs import ChatGeneration, ChatResult

from flowdesk_langgraph import protocol as p
from flowdesk_langgraph.server import handle_device_message


class ScriptedModel(BaseChatModel):
    """Replies with the given messages in order, then with a plain closing message."""

    script: list[AIMessage]
    calls: int = 0

    @property
    def _llm_type(self) -> str:
        return "scripted"

    def bind_tools(self, tools: Any, **kwargs: Any):
        return self

    def _generate(self, messages, stop=None, run_manager=None, **kwargs) -> ChatResult:
        message = self.script[self.calls] if self.calls < len(self.script) else AIMessage(content="All done.")
        self.calls += 1
        return ChatResult(generations=[ChatGeneration(message=message)])


def call_run_on_desktop(call_id: str = "call_1", **args) -> AIMessage:
    args.setdefault("instructions", "Open the ERP customer screen and enter the customer, then save.")
    args.setdefault("data", {"name": "Ada Lovelace"})
    return AIMessage(content="", id=f"ai-{call_id}", tool_calls=[{"id": call_id, "name": "run_on_desktop", "args": args}])


JPEG = base64.b64encode(b"\xff\xd8screen").decode()


class FakeFlowDesk:
    """Behaves like FlowDesk on the other end of the WebSocket: reports steps, asks the questions in
    `questions`, then finishes. Messages go through the server's real handler."""

    def __init__(self, broker, device, questions: list[tuple[str, str]] | None = None, outcome: str = "succeeded",
                 status: dict | None = None):
        self.broker = broker
        self.status = status or {}
        self.device = device
        self.questions = list(questions or [])
        self.outcome = outcome
        self.received: list[dict] = []
        self.replies: list[dict] = []
        self.task: dict | None = None
        self.finished = False
        self.results: list[dict] = []
        self._step = 0
        self._background: set[asyncio.Task] = set()

    async def connect(self, name: str = "PC-7") -> None:
        await self.broker.attach_device(self.device.id, self.deliver)
        await self.send({"type": p.HELLO, "status": self._status(name)})

    def _status(self, name: str = "PC-7", current: str | None = None) -> dict:
        status = {"machineName": name, "state": "busy" if current else "idle", "applications": ["ERP"], **self.status}
        if current:
            status["currentTaskId"] = current
        return status

    async def report_status(self) -> None:
        """Like FlowDesk's status message at the start and end of a task."""
        await self.send({"type": p.STATUS, "status": self._status(current=self.current)})

    @property
    def current(self) -> str | None:
        return self.task["taskId"] if self.task and not self.finished else None

    async def send(self, frame: dict) -> None:
        await handle_device_message(self.device, "PC-7", frame)

    async def deliver(self, message: dict) -> None:
        self.received.append(message)
        if message["type"] == p.START:
            if self.current:
                await self.send({"type": p.RESULT, "result": {"taskId": message["task"]["taskId"], "outcome": "rejected",
                                                               "summary": f"This computer is busy with task {self.current}."}})
                return
            self.task, self.finished = message["task"], False
            await self.report_status()
            self._spawn(self._work())
        elif message["type"] == p.REPLY:
            self.replies.append(message["reply"])
            self._spawn(self._after_reply(message["reply"]))
        elif message["type"] == p.CANCEL and message.get("taskId") == self.current:
            self._spawn(self._finish("cancelled", "Cancelled."))

    def _spawn(self, coro) -> None:
        task = asyncio.create_task(coro)
        self._background.add(task)
        task.add_done_callback(self._background.discard)

    async def _progress(self, kind: str, message: str, screenshot: bool = False) -> None:
        progress = {"taskId": self.task["taskId"], "step": self._step, "kind": kind, "message": message}
        if screenshot:
            progress |= {"screenshot": JPEG, "screenshotMediaType": "image/jpeg"}
        await self.send({"type": p.PROGRESS, "progress": progress})

    async def _work(self) -> None:
        await self._progress("screenshot", "Screen", screenshot=True)
        self._step = 1
        await self._progress("action", "Clicked left at (100, 200)")
        await self._progress("thought", "Opening the customer form.")
        await self._progress("screenshot", "Screen", screenshot=True)
        await self._next()

    async def _next(self) -> None:
        if self.questions:
            kind, prompt = self.questions.pop(0)
            self._step += 1
            await self.send({"type": p.INPUT_REQUEST, "request": {
                "taskId": self.task["taskId"], "requestId": f"req-{self._step}", "kind": kind,
                "prompt": prompt, "step": self._step, "screenshot": JPEG, "screenshotMediaType": "image/jpeg"}})
        else:
            await self._finish(self.outcome, "Saved customer Ada Lovelace.")

    async def _after_reply(self, reply: dict) -> None:
        if reply["kind"] == p.REPLY_DISMISSED:
            await self._finish("cancelled", "Stopped from the chat.")
            return
        self._step += 1
        await self._progress("action", f"Continued after {reply['kind']}")
        await self._next()

    async def _finish(self, outcome: str, summary: str) -> None:
        if self.finished:
            return
        self.finished = True
        result = {"taskId": self.task["taskId"], "outcome": outcome, "summary": summary, "stepsTaken": self._step}
        self.results.append(result)
        await self.send({"type": p.RESULT, "result": result})
        await self.report_status()
