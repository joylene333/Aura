"""FlowDesk as an A2A (Agent2Agent) agent, so A2A clients such as Langflow's A2A Agent component can send tasks to a
FlowDesk computer. This is how agents (a Langflow playground's agent, for example) give FlowDesk work.

Routes (see server.py for the others):
- GET  /flowdesk/a2a/.well-known/agent-card.json  The agent card (also at .../agent.json)
- POST /flowdesk/a2a                               JSON-RPC: A2A 1.0 (SendMessage, SendStreamingMessage, GetTask,
                                                   CancelTask, SubscribeToTask) and 0.3 (message/send, message/stream,
                                                   tasks/get, tasks/cancel, tasks/resubscribe)

Each paired computer can have one A2A key (admin page, or `flowdesk-devices a2a-key`). A client sends it in the
`x-api-key` header or as a bearer token, and the key alone decides which computer runs the task: it reaches that
computer and no other. It is a different secret from the computer's own device token.

A task's life in A2A terms:
- The message's text is the instructions. A data part may add `data` (the values to enter), `application` and
  `maxSteps` (the most steps the task may take, 1 to 500; FLOWDESK_MAX_STEPS or FlowDesk's 60 otherwise).
- FlowDesk's steps are `working` status updates, with links to its screenshots.
- A question or an approval FlowDesk asks for is `input-required`. Nothing is answered for the person: the client
  shows it to them and sends their answer as a new message on the task. For an approval, "yes" (or a data part
  `{"reply": "approved"}`) approves; anything else rejects it with that text as the note. "stop" ends the task.
- The end is `completed`, `failed`, `canceled` or `rejected`, with FlowDesk's summary as the `result` artifact.

Clients that send one message and wait for one answer (Langflow's A2A Agent component) never send a task id. As a key
belongs to one computer, and a computer runs one task at a time, the server can tell where their next message
belongs: while the computer's last A2A task waits for an answer, the next message is that answer; while it runs, the
next message checks on it (or stops it). A blocking SendMessage therefore returns the Task once it has completed, and a
Message from FlowDesk when it stops earlier: for a question, or after FLOWDESK_A2A_WAIT_SECONDS of work. A task that
ends any other way (stopped, failed, or turned away because the computer is offline or busy) is also answered with a
Message saying so, with the state in a data part: such clients take any other final task as their own error, and an
agent should read "FlowDesk stopped" rather than "the call failed". GetTask and streaming still give the task's state.

The task lives in the broker, so this works with Redis and several server processes. FlowDesk's model and key come
from the admin page or the environment; they never appear in A2A messages. A caller with a model gateway may instead
give a task a model token in the message's metadata (see gateway.py): it is taken out of the message at once, and only
the run it starts uses it.
"""

from __future__ import annotations

import asyncio
import json
import logging
import re
import time
import uuid
from collections.abc import AsyncGenerator

from starlette.requests import Request
from starlette.responses import JSONResponse, Response
from starlette.routing import Route

from a2a.helpers.proto_helpers import get_data_parts, get_text_parts, new_data_part, new_text_part
from a2a.server.context import ServerCallContext
from a2a.server.request_handlers.request_handler import RequestHandler
from a2a.server.request_handlers.response_helpers import agent_card_to_dict
from a2a.server.routes.common import ServerCallContextBuilder
from a2a.server.routes.jsonrpc_dispatcher import JsonRpcDispatcher
from a2a.extensions.common import HTTP_EXTENSION_HEADER, get_requested_extensions
from a2a.types import a2a_pb2 as pb
from a2a.utils.errors import (
    ExtendedAgentCardNotConfiguredError,
    InternalError,
    InvalidParamsError,
    PushNotificationNotSupportedError,
    TaskNotCancelableError,
    TaskNotFoundError,
    UnsupportedOperationError,
)

from . import protocol as p
from .broker import Broker, get_broker
from .config import env, get_config
from .gateway import DESKTOP_TASK, GatewayRefused, hide_tokens_in_logs, model_for
from .desktop_task import (
    VIA_A2A,
    app_names,
    follow,
    forward_reply,
    is_finished,
    make_room,
    reply_from_answer,
    start_task,
)
from .report import TaskReport, in_order, log_markdown, timeline
from .screenshots import screenshot_url, task_page_url
from .watchdog import dispatched_event

logger = logging.getLogger("flowdesk_server")

A2A_PATH = "/flowdesk/a2a"
CARD_PATHS = ("/.well-known/agent-card.json", "/.well-known/agent.json")

POLL_SECONDS = 2.0
"""How long a follower waits for news from FlowDesk before it checks that the computer is still on the task."""
LOST_TASK_GRACE_SECONDS = 20.0
OFFLINE_GRACE_SECONDS = 600.0
CANCEL_WAIT_SECONDS = 15.0

STOP_WORDS = {"stop", "cancel", "abort", "end", "quit", "dismiss", "ignore", "stop the task", "cancel the task",
              "end the task"}
REPLY_KINDS = {p.REPLY_APPROVED, p.REPLY_REJECTED, p.REPLY_ANSWERED, p.REPLY_DISMISSED}

NEW_TASK_PREFIX = re.compile(r"^\s*new task\s*[:\-\u2013\u2014]\s*", re.IGNORECASE)
"""A message that starts with "new task:" is a new task, never the answer to a question FlowDesk is waiting on."""
CONFIRM_WORDS = {"yes", "y", "ok", "okay", "go", "go ahead", "yes stop it", "yes, stop it", "stop it", "start it",
                 "start the new task", "yes start the new task"}
KEEP_WORDS = {"no", "n", "nope", "keep", "keep it", "no keep it", "no, keep it", "keep the earlier task", "continue",
              "keep going"}
PENDING_NEW_TASK_SECONDS = 600.0
"""How long a new task waits for the person to confirm that the earlier task may be stopped for it."""
_SECRET_HEADERS = {"authorization", "x-api-key", "cookie", "proxy-authorization"}


def wait_seconds() -> float:
    """How long a blocking SendMessage waits for the task to end or ask something before it answers that FlowDesk is
    still working (FLOWDESK_A2A_WAIT_SECONDS, default 600). Keep it below the client's own timeout."""
    try:
        return max(1.0, float(env("A2A_WAIT_SECONDS") or 600))
    except ValueError:
        return 600.0


def stop_when_caller_leaves() -> bool:
    """Whether a task stops when the caller hangs up on a message it is waiting on (FLOWDESK_A2A_STOP_WHEN_CALLER_LEAVES,
    default on): a flow stopped in Langflow or Robility Flow closes its call, and nothing else reaches this server. Keep
    FLOWDESK_A2A_WAIT_SECONDS below the client's timeout, or a client that gives up first stops its tasks."""
    return (env("A2A_STOP_WHEN_CALLER_LEAVES") or "true").strip().lower() not in ("0", "false", "no", "off")


async def stop_abandoned(broker: Broker, device_id: str, task_id: str | None = None) -> None:
    """Stops the computer's task when the caller following it hung up, and counts its end as told: the person who
    stopped the flow knows, so their next message starts a new task."""
    task_id = task_id or await broker.get_value(_current_key(device_id))
    if not task_id:
        return
    view = TaskView(task_id, await broker.read_events(task_id, 0))
    if not view.events or view.finished:
        return
    logger.info("The caller following task %s hung up (its flow was stopped): stopping the task", task_id)
    await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": task_id})
    await broker.set_value(f"a2a-delivered:{task_id}", "1")


def require_approval() -> bool:
    """Whether FlowDesk asks before saving or submitting (FLOWDESK_A2A_REQUIRE_APPROVAL, default on)."""
    return (env("A2A_REQUIRE_APPROVAL") or "true").strip().lower() not in ("0", "false", "no", "off")


def _api_key(request: Request) -> str | None:
    key = request.headers.get("x-api-key", "").strip()
    if key:
        return key
    auth = request.headers.get("authorization", "")
    return auth[7:].strip() if auth.lower().startswith("bearer ") else None


def _state_name(state: int) -> str:
    return pb.TaskState.Name(state)


# ---- the agent card ------------------------------------------------------------------------


def agent_card(url: str):
    scheme = "flowdeskKey"
    return pb.AgentCard(
        name="FlowDesk",
        description=(
            "Runs a task on one paired Windows, Mac or Linux computer with FlowDesk, a desktop agent that sees the "
            "screen and uses the mouse and keyboard, in any application installed there (such as Excel or an ERP "
            "with no API). Send step-by-step instructions as text. FlowDesk asks before it saves or submits, and "
            "asks when a value is missing: show those questions to the person and send their answer back. For a "
            "spreadsheet, say which cell each value goes in (for example B3) and give calculated cells as formulas "
            "(=SUM(B2:B10)) rather than numbers you worked out. Each key belongs to one computer, which runs one task "
            "at a time."
        ),
        version="1.0.0",
        supported_interfaces=[
            pb.AgentInterface(url=url, protocol_binding="JSONRPC", protocol_version="1.0"),
            pb.AgentInterface(url=url, protocol_binding="JSONRPC", protocol_version="0.3"),
        ],
        capabilities=pb.AgentCapabilities(streaming=True, push_notifications=False),
        security_schemes={scheme: pb.SecurityScheme(api_key_security_scheme=pb.APIKeySecurityScheme(
            location="header", name="x-api-key",
            description="The computer's A2A key from the FlowDesk admin page (also accepted as a bearer token)."))},
        security_requirements=[pb.SecurityRequirement(schemes={scheme: pb.StringList()})],
        default_input_modes=["text/plain", "application/json"],
        default_output_modes=["text/plain", "application/json"],
        skills=[pb.AgentSkill(
            id="computer-use",
            name="Run a task on the desktop",
            description=("Operates the computer's applications like a person would: opens them, fills in forms and "
                       + "spreadsheets, saves. Returns FlowDesk's summary and the steps it took."),
            tags=["computer-use", "desktop", "automation", "rpa"],
            examples=["Open the ERP, go to Customers > New, enter Ada Lovelace (ada@example.com) and save.",
                      "In Excel, open Book1 and type the quarterly totals into B2:B5."],
        )],
    )


async def agent_card_route(request: Request) -> Response:
    url = env("A2A_URL").rstrip("/")
    if not url:
        path = request.url.path
        for suffix in CARD_PATHS:
            path = path.removesuffix(suffix)
        url = str(request.url.replace(path=path, query="")).rstrip("/")
    return JSONResponse(agent_card_to_dict(agent_card(url)), headers={"Cache-Control": "no-cache"})


# ---- tasks as A2A sees them ----------------------------------------------------------------


def _question_text(request: dict, computer: str, screenshot: str | None) -> str:
    prompt = (request.get("prompt") or "").strip()
    lines = [f"FlowDesk on {computer} asks for approval: {prompt}" if request.get("kind") == p.KIND_APPROVAL
             else f"FlowDesk on {computer} has a question: {prompt}"]
    if screenshot:
        lines.append(f"What FlowDesk sees: {screenshot}")
    lines.append("Ask the person and send their answer back; do not answer for them. "
                 + ("Reply yes to approve, or say what to do instead." if request.get("kind") == p.KIND_APPROVAL
                    else "Reply with the answer.")
                 + " Reply stop to end the task.")
    return "\n\n".join(lines)  # paragraphs, as Markdown chats (Langflow's) join single line breaks


def _result_text(card: TaskReport) -> str:
    outcome = {"succeeded": "finished the task", "cancelled": "stopped before finishing"}.get(card.status, "could not finish the task")
    if card.outcome == p.OUTCOME_REJECTED:
        outcome = "did not start the task"
    parts = [f"FlowDesk {outcome} on {card.computer}."]
    if card.summary:
        parts.append(f"FlowDesk's summary: {card.summary}")
    if card.answers:
        answered = "; ".join(f"{a.get('prompt')!r} -> {a.get('kind')}{(': ' + a['text']) if a.get('text') else ''}" for a in card.answers)
        parts.append(f"Answers given: {answered}")
    steps = card.steps_taken if card.steps_taken is not None else (max(card.steps) if card.steps else 0)
    parts.append(f"Steps taken: {steps}.")
    if card.latest_screenshot:
        parts.append(f"Last screenshot: {card.latest_screenshot}")
    return "\n\n".join(parts)


def _terminal_state(event: dict) -> int:
    if event.get("type") == "error":
        return pb.TaskState.TASK_STATE_FAILED
    outcome = (event.get("result") or {}).get("outcome")
    return {
        p.OUTCOME_SUCCEEDED: pb.TaskState.TASK_STATE_COMPLETED,
        p.OUTCOME_CANCELLED: pb.TaskState.TASK_STATE_CANCELED,
        p.OUTCOME_INTERRUPTED: pb.TaskState.TASK_STATE_CANCELED,
        p.OUTCOME_REJECTED: pb.TaskState.TASK_STATE_REJECTED,
    }.get(outcome, pb.TaskState.TASK_STATE_FAILED)


class TaskView:
    """A task's broker events, read the A2A way."""

    def __init__(self, task_id: str, events: list[dict]):
        self.task_id = task_id
        self.events = events
        self.ordered = in_order(events)
        sent = dispatched_event(events)
        self.context_id = sent.get("contextId") or task_id
        self.computer = sent.get("computer") or "the computer"
        self.instructions = sent.get("message") or ""
        self.card = TaskReport(task_id=task_id, computer=self.computer, instructions=self.instructions, config=get_config())
        for _, event in self.ordered:
            self.card.apply(event)

    def _message(self, index: int, role: int, parts: list) -> "pb.Message":
        return pb.Message(message_id=f"{self.task_id}-{index}", role=role, task_id=self.task_id,
                          context_id=self.context_id, parts=parts)

    def question_message(self, index: int, event: dict) -> "pb.Message":
        request = event.get("request") or {}
        shot = screenshot_url(get_config(), request["screenshotId"]) if request.get("screenshotId") else None
        parts = [new_text_part(_question_text(request, self.computer, shot))]
        if shot:
            parts.append(pb.Part(url=shot, media_type="image/jpeg", filename="screenshot.jpg"))
        parts.append(new_data_part({"taskId": self.task_id, "state": "input-required", "kind": request.get("kind"),
                                    "prompt": request.get("prompt"), "requestId": request.get("requestId"),
                                    "taskPage": task_page_url(get_config(), self.task_id)}))
        return self._message(index, pb.Role.ROLE_AGENT, parts)

    def result_artifact(self) -> "pb.Artifact":
        data = {"outcome": self.card.outcome, "summary": self.card.summary, "stepsTaken": self.card.steps_taken,
                "screenshot": self.card.latest_screenshot, "taskPage": task_page_url(get_config(), self.task_id)}
        if self.card.timing:
            data["timing"] = self.card.timing
        return pb.Artifact(artifact_id=f"{self.task_id}-result", name="result",
                           parts=[new_text_part(_result_text(self.card)), new_data_part(data)])

    def progress_message(self, index: int, event: dict) -> "pb.Message | None":
        progress = event.get("progress") or {}
        if progress.get("kind") == "screenshot":
            if not progress.get("screenshotId"):
                return None
            url = screenshot_url(get_config(), progress["screenshotId"])
            return self._message(index, pb.Role.ROLE_AGENT, [new_text_part(f"Screenshot: {url}"),
                                                             pb.Part(url=url, media_type="image/jpeg", filename="screenshot.jpg")])
        text = (progress.get("message") or "").strip()
        if not text:
            return None
        step = progress.get("step")
        prefix = {"thought": "", "warning": "Warning: "}.get(progress.get("kind"), "")
        return self._message(index, pb.Role.ROLE_AGENT, [new_text_part(f"Step {step}: {prefix}{text}" if step else prefix + text)])

    def status(self) -> "pb.TaskStatus":
        state, message = pb.TaskState.TASK_STATE_SUBMITTED, None
        for index, event in self.ordered:
            kind = event.get("type")
            if kind == p.PROGRESS:
                state = pb.TaskState.TASK_STATE_WORKING
                message = self.progress_message(index, event) or message
            elif kind == p.INPUT_REQUEST:
                state, message = pb.TaskState.TASK_STATE_INPUT_REQUIRED, self.question_message(index, event)
            elif kind == "reply":
                state, message = pb.TaskState.TASK_STATE_WORKING, None
            elif kind in (p.RESULT, "error"):
                state = _terminal_state(event)
                message = self._message(index, pb.Role.ROLE_AGENT, [new_text_part(_result_text(self.card))])
        status = pb.TaskStatus(state=state)
        if message is not None:
            status.message.CopyFrom(message)
        return status

    def history(self) -> list:
        messages = [self._message(0, pb.Role.ROLE_USER, [new_text_part(self.instructions)])] if self.instructions else []
        for index, event in self.ordered:
            if event.get("type") == p.INPUT_REQUEST:
                messages.append(self.question_message(index, event))
            elif event.get("type") == "reply":
                reply = event.get("reply") or {}
                messages.append(self._message(index, pb.Role.ROLE_USER, [new_text_part(reply.get("text") or reply.get("kind") or "")]))
        return messages

    def task(self, history_length: int | None = None) -> "pb.Task":
        task = pb.Task(id=self.task_id, context_id=self.context_id, status=self.status())
        if self.finished:
            task.artifacts.append(self.result_artifact())
        history = self.history()
        if history_length is not None:
            history = history[-history_length:] if history_length > 0 else []
        task.history.extend(history)
        return task

    @property
    def finished(self) -> bool:
        return is_finished(self.events)

    @property
    def waiting(self) -> bool:
        return not self.finished and bool(self.ordered) and self.ordered[-1][1].get("type") == p.INPUT_REQUEST

    def updates(self, index: int, event: dict) -> list:
        """What a stream sends for one event."""
        kind = event.get("type")

        def status(state: int, message=None):
            update = pb.TaskStatusUpdateEvent(task_id=self.task_id, context_id=self.context_id, status=pb.TaskStatus(state=state))
            if message is not None:
                update.status.message.CopyFrom(message)
            return update

        if kind == p.PROGRESS:
            message = self.progress_message(index, event)
            return [status(pb.TaskState.TASK_STATE_WORKING, message)] if message else []
        if kind == p.INPUT_REQUEST:
            return [status(pb.TaskState.TASK_STATE_INPUT_REQUIRED, self.question_message(index, event))]
        if kind == "reply":
            reply = event.get("reply") or {}
            note = {p.REPLY_APPROVED: "Approved", p.REPLY_REJECTED: "Not approved", p.REPLY_DISMISSED: "Stopped"}.get(reply.get("kind"), "Answered")
            text = note + (f": {reply['text']}" if reply.get("text") else ".")
            return [status(pb.TaskState.TASK_STATE_WORKING, self._message(index, pb.Role.ROLE_AGENT, [new_text_part(f"Sent to FlowDesk: {text}")]))]
        if kind in (p.RESULT, "error"):
            return [
                pb.TaskArtifactUpdateEvent(task_id=self.task_id, context_id=self.context_id, artifact=self.result_artifact(), last_chunk=True),
                status(_terminal_state(event), self._message(index, pb.Role.ROLE_AGENT, [new_text_part(_result_text(self.card))])),
            ]
        return []


def _rejected(text: str, context_id: str | None = None) -> "pb.Task":
    """A task that never started (the computer is offline or busy). Not stored."""
    task_id = uuid.uuid4().hex
    message = pb.Message(message_id=f"{task_id}-0", role=pb.Role.ROLE_AGENT, task_id=task_id,
                         context_id=context_id or task_id, parts=[new_text_part(text)])
    return pb.Task(id=task_id, context_id=context_id or task_id,
                   status=pb.TaskStatus(state=pb.TaskState.TASK_STATE_REJECTED, message=message))


_STATE_NAMES = {
    pb.TaskState.TASK_STATE_CANCELED: "canceled",
    pb.TaskState.TASK_STATE_FAILED: "failed",
    pb.TaskState.TASK_STATE_REJECTED: "rejected",
}


def _as_message(task: "pb.Task") -> "pb.Message":
    """A task that ended other than completed, as a Message from FlowDesk with its outcome and state."""
    text = "\n".join(part.text for part in task.status.message.parts if part.text) or "FlowDesk stopped."
    return pb.Message(message_id=uuid.uuid4().hex, role=pb.Role.ROLE_AGENT, task_id=task.id, context_id=task.context_id,
                      parts=[new_text_part(text), new_data_part({"taskId": task.id, "state": _STATE_NAMES.get(task.status.state, "failed")})])


def _ended(task: "pb.Task"):
    """What a blocking SendMessage returns for a task that has ended: the Task if it completed, else a Message."""
    return task if task.status.state == pb.TaskState.TASK_STATE_COMPLETED else _as_message(task)


# ---- the request handler -------------------------------------------------------------------


class _Sent:
    """What a message did: started a task, answered it, checked on it, stopped it, or was turned away."""

    def __init__(self, kind: str, task_id: str | None = None, cursor: int = 0, rejected=None, note: str = "",
                 reply=None):
        self.kind, self.task_id, self.cursor, self.rejected, self.note = kind, task_id, cursor, rejected, note
        self.reply = reply  # a message that is the whole reply (a question to the person about the earlier task)


def _words(text: str) -> str:
    return " ".join(text.strip().lower().rstrip(".!").split())


def _abbreviate(text: str, limit: int = 120) -> str:
    text = " ".join((text or "").split())
    return text if len(text) <= limit else text[: limit - 1].rstrip() + "\u2026"


def _noted(reply, note: str):
    """The reply with `note` put before its text: a message's first text part, or a finished task's result."""
    if not note:
        return reply
    parts = reply.artifacts[0].parts if isinstance(reply, pb.Task) and reply.artifacts else reply.parts
    for part in parts:
        if part.HasField("text"):
            part.text = note + part.text
            return reply
    parts.insert(0, new_text_part(note.strip()))
    return reply


def _current_key(device_id: str) -> str:
    return f"a2a-current:{device_id}"


def _pending_key(device_id: str) -> str:
    return f"a2a-pending-new-task:{device_id}"


def _keeps_conversation_key(device_id: str) -> str:
    return f"a2a-keeps-conversation:{device_id}"


class FlowDeskRequestHandler(RequestHandler):
    """Answers A2A requests for the computer whose key the request carries (put in the call context by the route)."""

    def _device(self, context) -> str:
        return context.state["flowdesk_device_id"]

    async def _view(self, broker: Broker, task_id: str, device_id: str) -> TaskView:
        """The task, if it is an A2A task of this computer; otherwise it does not exist for this caller."""
        if not task_id or await broker.get_task_device(task_id) != device_id:
            raise TaskNotFoundError()
        events = await broker.read_events(task_id, 0)
        if dispatched_event(events).get("via") != VIA_A2A:
            raise TaskNotFoundError()
        return TaskView(task_id, events)

    async def _record_lost(self, broker: Broker, task_id: str, event: dict) -> None:
        """Records an `error` that `follow` worked out (the computer went away), once."""
        if await broker.mark_once(f"a2a-lost:{task_id}"):
            await broker.append_event(task_id, event)

    # -- sending -------------------------------------------------------------------------

    async def _send(self, params, context) -> _Sent:
        broker = get_broker()
        device_id = self._device(context)
        message = params.message
        try:  # first, so that nothing below sees the token
            llm: dict | GatewayRefused | None = model_for(message, DESKTOP_TASK, get_config())
        except GatewayRefused as refused:  # turned away if the message would start a task; an answer or stop still goes
            llm = refused
        text = "\n".join(t for t in get_text_parts(message.parts) if t).strip()
        data: dict = {}
        for part in get_data_parts(message.parts):
            if isinstance(part, dict):
                data.update(part)

        new_task = NEW_TASK_PREFIX.match(text) if text else None
        if new_task:
            text = text[new_task.end():].strip()
            if not text and not data:
                raise InvalidParamsError(message='Send the new task\'s instructions after "new task:".')

        view: TaskView | None = None
        other_conversation = False
        if message.task_id:
            view = await self._view(broker, message.task_id, device_id)
            if view.finished:
                raise InvalidParamsError(message=f"Task {view.task_id} has ended. Send a new message without its task id "
                                                 "to start a new task.")
        else:
            current = await broker.get_value(_current_key(device_id))
            if current:
                candidate = await self._view(broker, current, device_id)
                if not candidate.finished:
                    view = candidate
                    other_conversation = await self._other_conversation(broker, device_id, view, message.context_id)
                elif not await self._was_delivered(broker, current):
                    # Its end never reached the client (it timed out waiting): give it that first.
                    return _Sent("ended", current, len(candidate.events))

        if view is not None:
            pending = await self._pending(broker, device_id, view.task_id)
            if pending is not None and not new_task:
                words = _words(text)
                if words in CONFIRM_WORDS:
                    return await self._replace(broker, device_id, view, pending, llm)
                await broker.set_value(_pending_key(device_id), "")
                if words in KEEP_WORDS:
                    return self._kept(view)
                # Anything else: the new task is dropped and the message goes to the earlier task as usual.
            if new_task or other_conversation:
                return await self._ask_to_replace(broker, device_id, view, message, text, data, other_conversation)
            return await self._continue(broker, device_id, view, text, data, routed=not message.task_id)
        return await self._start(broker, device_id, message, text, data, llm)

    async def _other_conversation(self, broker: Broker, device_id: str, view: TaskView, context_id: str) -> bool:
        """Whether a message comes from another conversation than the task's. Only once this computer's caller has been
        seen to keep its conversation's id from one message to the next: many callers send none, or a new one with each
        message, and then every message stays in the one conversation."""
        if not context_id:
            return False
        if context_id == view.context_id:
            await broker.set_value(_keeps_conversation_key(device_id), "1")
            return False
        return bool(await broker.get_value(_keeps_conversation_key(device_id)))

    async def _pending(self, broker: Broker, device_id: str, task_id: str) -> dict | None:
        """The new task waiting for the person to confirm that `task_id` may be stopped for it, if any."""
        raw = await broker.get_value(_pending_key(device_id))
        if not raw:
            return None
        try:
            pending = json.loads(raw)
        except ValueError:
            return None
        if pending.get("earlierTask") != task_id or time.time() - float(pending.get("at") or 0) > PENDING_NEW_TASK_SECONDS:
            return None
        return pending

    async def _ask_to_replace(self, broker: Broker, device_id: str, view: TaskView, message, text: str, data: dict,
                              other_conversation: bool) -> _Sent:
        """Asks the person before the earlier task is stopped for a new one, and keeps the new one until they answer."""
        await broker.set_value(_pending_key(device_id), json.dumps({
            "earlierTask": view.task_id, "at": time.time(), "text": text, "data": data,
            "contextId": message.context_id or "", "messageId": message.message_id or uuid.uuid4().hex}))
        where = " from another conversation" if other_conversation else ""
        doing = f'"{_abbreviate(view.instructions)}"' if view.instructions else "an earlier task"
        if view.waiting:
            prompt = (view.events[-1].get("request") or {}).get("prompt") or ""
            state = f', and is waiting for an answer to: "{_abbreviate(prompt)}"' if prompt else ", and is waiting for an answer"
        else:
            state = ", and is still working on it"
        new = f' ("{_abbreviate(text)}")' if text else ""
        reply = (f"FlowDesk on {view.computer} is busy with a task{where}: {doing}{state}. It only does one task at a "
                 f"time.\n\nStop that task and start your new one{new}? Reply yes to stop it and start the new task, or "
                 "no to keep the earlier task.")
        logger.info("A new task for %s waits for the person to confirm stopping task %s", view.computer, view.task_id)
        return _Sent("asked", view.task_id, reply=pb.Message(
            message_id=uuid.uuid4().hex, role=pb.Role.ROLE_AGENT, task_id=view.task_id, context_id=view.context_id,
            parts=[new_text_part(reply), new_data_part({"taskId": view.task_id, "state": "input-required",
                                                        "kind": "confirm-new-task",
                                                        "taskPage": task_page_url(get_config(), view.task_id)})]))

    def _kept(self, view: TaskView) -> _Sent:
        """The person kept the earlier task: the reply shows where it is (its question again, if it waits for one)."""
        note = "The earlier task goes on; the new task was not started. "
        if view.waiting:
            return _Sent("checked", view.task_id, len(view.events) - 1, note=note)
        return _Sent("checked", view.task_id, len(view.events), note=note)

    async def _replace(self, broker: Broker, device_id: str, view: TaskView, pending: dict,
                       llm: "dict | GatewayRefused | None") -> _Sent:
        """Stops the earlier task, as the person confirmed, and starts the new task they sent. The kept new task holds no
        model token: the confirming message's own token (`llm`), if any, is the new task's."""
        if isinstance(llm, GatewayRefused):
            return _Sent("rejected", rejected=_rejected(str(llm), view.context_id or None))
        await broker.set_value(_pending_key(device_id), "")
        logger.info("Stopping task %s for a new task, as the person confirmed", view.task_id)
        await self._continue(broker, device_id, view, "stop", {})
        deadline = time.monotonic() + CANCEL_WAIT_SECONDS
        while time.monotonic() < deadline:
            status = (await broker.list_statuses()).get(device_id)
            if status is None or status.get("currentTaskId") != view.task_id:
                break
            await asyncio.sleep(0.2)
        message = pb.Message(message_id=pending.get("messageId") or uuid.uuid4().hex, role=pb.Role.ROLE_USER,
                             context_id=pending.get("contextId") or "")
        return await self._start(broker, device_id, message, pending.get("text") or "", pending.get("data") or {}, llm)

    async def _continue(self, broker: Broker, device_id: str, view: TaskView, text: str, data: dict,
                        routed: bool = False) -> _Sent:
        stop = text.strip().lower().rstrip(".!") in STOP_WORDS or data.get("reply") == p.REPLY_DISMISSED or data.get("stop") is True
        if view.waiting:
            request = view.events[-1].get("request") or {}
            if stop:
                reply = {"taskId": view.task_id, "requestId": request.get("requestId"), "kind": p.REPLY_DISMISSED}
            elif data.get("reply") in REPLY_KINDS:
                reply = {"taskId": view.task_id, "requestId": request.get("requestId"), "kind": data["reply"]}
                answer = data.get("text") or text
                if answer:
                    reply["text"] = str(answer)
            else:
                if not text and "answer" not in data:
                    raise InvalidParamsError(message="FlowDesk is waiting for an answer: send it as text.")
                reply = reply_from_answer(text or data.get("answer"), request)
            if not await forward_reply(broker, view.task_id, device_id, len(view.events) - 1, reply, wait=10.0):
                if not (await broker.read_events(view.task_id, len(view.events))):
                    raise InternalError(message=f"FlowDesk on {view.computer} is not connected right now, so the answer "
                                                "could not be given. Send it again once FlowDesk is back.")
            elif await broker.mark_once(f"a2a-answer:{view.task_id}:{request.get('requestId')}"):
                await broker.append_event(view.task_id, {"type": "reply", "reply": reply, "via": VIA_A2A, "at": time.time()})
            # A message without a task id goes to the waiting task: say so, in case it was meant as a new task. A bare
            # yes or no to an approval is plainly its answer.
            note = ""
            if routed and not stop and _words(text) not in CONFIRM_WORDS | KEEP_WORDS:
                prompt = request.get("prompt") or ""
                note = ("Your message was taken as the answer to FlowDesk's question"
                        + (f' "{_abbreviate(prompt)}"' if prompt else "")
                        + '. If you meant it as a new task, send it again starting with "new task:" (FlowDesk asks '
                          "before it stops the task it is on).\n\n")
            return _Sent("answered", view.task_id, len(view.events), note=note)
        if stop:
            await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": view.task_id})
            return _Sent("stopped", view.task_id, len(view.events))
        note = ("" if not text else
                "FlowDesk is still working on the earlier task, so this message did not start a new one. To start it "
                'as a new task, send it again starting with "new task:" (FlowDesk asks before it stops the task it is on). ')
        return _Sent("checked", view.task_id, len(view.events), note=note)

    async def _start(self, broker: Broker, device_id: str, message, text: str, data: dict,
                     llm: "dict | GatewayRefused | None" = None) -> _Sent:
        if isinstance(llm, GatewayRefused):
            return _Sent("rejected", rejected=_rejected(str(llm), message.context_id or None))
        if not text and not data:
            raise InvalidParamsError(message="Send the task's instructions as text.")
        status = (await broker.list_statuses()).get(device_id)
        from .server import get_device_store

        device = get_device_store().get(device_id)
        name = (status or {}).get("name") or (device.name if device else device_id)
        if status is None:
            return _Sent("rejected", rejected=_rejected(
                f"FlowDesk on {name} is not connected. Start FlowDesk on that computer (it runs in the system tray) "
                "and check it is paired with this server, then try again.", message.context_id or None))
        if (busy := await make_room(broker, device_id, status)) is not None:
            return _Sent("rejected", rejected=_rejected(busy, message.context_id or None))

        task_id = uuid.uuid4().hex
        context_id = message.context_id or task_id
        max_steps = data.get("maxSteps")
        if max_steps is not None and (isinstance(max_steps, bool) or not isinstance(max_steps, (int, float))
                                      or max_steps != int(max_steps) or not 1 <= max_steps <= 500):
            raise InvalidParamsError(message="maxSteps must be a whole number from 1 to 500.")
        values = data.get("data") if "data" in data else (
            {k: v for k, v in data.items() if k not in ("application", "maxSteps")} or None)
        request = {
            "taskId": task_id,
            "instructions": text or "Enter the data given.",
            "data": values,
            "application": data.get("application") if isinstance(data.get("application"), str) else None,
            "applicationNames": app_names(device_id),
            "allowUserInput": True,
            "requireApproval": require_approval(),
            "maxSteps": int(max_steps) if max_steps is not None else None,
            "metadata": {"via": VIA_A2A, "contextId": context_id},
            "llm": llm,  # the caller's gateway for this run; None: FlowDesk's own model
        }
        await start_task(broker, get_config(), device_id, status, request,
                         {"via": VIA_A2A, "contextId": context_id, "message": text, "messageId": message.message_id,
                          "data": request["data"], "application": request["application"]})
        await broker.set_value(_current_key(device_id), task_id)
        logger.info("A2A task %s sent to %s", task_id, name)
        return _Sent("started", task_id, 0)

    async def _was_delivered(self, broker: Broker, task_id: str) -> bool:
        """Whether a client has been given the task's end (a blocking send can time out on the client's side first)."""
        return (await broker.get_value(f"a2a-delivered:{task_id}")) is not None

    async def _mark_delivered(self, broker: Broker, task_id: str) -> None:
        await broker.set_value(f"a2a-delivered:{task_id}", "1")

    def _follow(self, broker: Broker, view: TaskView, device_id: str, cursor: int):
        return follow(broker, view.task_id, device_id, start=cursor, dispatched_at=dispatched_event(view.events).get("at"),
                      computer=view.computer, poll=POLL_SECONDS, lost_grace=LOST_TASK_GRACE_SECONDS,
                      offline_grace=OFFLINE_GRACE_SECONDS)

    # -- A2A methods -----------------------------------------------------------------------

    async def _with_log(self, broker: Broker, view: TaskView, reply, asking: int | None = None):
        """A blocking reply with what FlowDesk did since the caller's previous reply added: each step with its
        screenshot, and the answers given, then the link to the task's live page. Such callers (Langflow) see
        nothing of the task between replies. `asking` is the position of the question the reply itself asks."""
        key = f"a2a-logged:{view.task_id}"
        start = int(await broker.get_value(key) or 0)
        items = [item for item in timeline(view.events)
                 if item.get("last", item["index"]) >= start and item["index"] != asking
                 and item["kind"] in ("step", "note", "question", "answer")]
        await broker.set_value(key, str(len(view.events)))
        log = log_markdown(items, get_config())
        # A paragraph of its own after the reply's text, which clients join to this part with one line break.
        text = (f"\nWhat FlowDesk did{' since the last update' if start else ''}:\n\n{log}\n\n" if log else "\n")
        text += f"Every step, live: {task_page_url(get_config(), view.task_id)}"
        parts = reply.artifacts[0].parts if isinstance(reply, pb.Task) and reply.artifacts else reply.parts
        parts.append(new_text_part(text))
        return reply

    async def on_message_send(self, params, context):
        reply = await self._blocking_reply(params, context)
        if params.configuration.return_immediately or not isinstance(reply, tuple):
            return reply[0] if isinstance(reply, tuple) else reply
        reply, view, asking = reply
        return await self._with_log(get_broker(), view, reply, asking)

    async def _blocking_reply(self, params, context):
        """The reply to SendMessage, with the task's view (and the question's position) for the step log."""
        broker = get_broker()
        device_id = self._device(context)
        sent = await self._send(params, context)
        if sent.reply is not None:
            return sent.reply
        if sent.rejected is not None:
            return sent.rejected if params.configuration.return_immediately else _as_message(sent.rejected)
        view = await self._view(broker, sent.task_id, device_id)
        if params.configuration.return_immediately or view.finished:
            if view.finished:
                await self._mark_delivered(broker, view.task_id)
                if not params.configuration.return_immediately:
                    return _noted(_ended(view.task(self._history_length(params))), sent.note), view, None
            return view.task(self._history_length(params))

        deadline = time.monotonic() + (CANCEL_WAIT_SECONDS if sent.kind == "stopped" else wait_seconds())
        async for index, event in self._follow(broker, view, device_id, sent.cursor):
            if event is not None and event.get("type") == "error" and index >= len(await broker.read_events(view.task_id, 0)):
                await self._record_lost(broker, view.task_id, event)
            if event is not None and event.get("type") in (p.INPUT_REQUEST, p.RESULT, "error"):
                view = await self._view(broker, view.task_id, device_id)
                if event.get("type") == p.INPUT_REQUEST:
                    return _noted(view.question_message(index, event), sent.note), view, index
                await self._mark_delivered(broker, view.task_id)
                return _noted(_ended(view.task(self._history_length(params))), sent.note), view, None
            if time.monotonic() > deadline:
                break
        view = await self._view(broker, view.task_id, device_id)
        if view.finished:
            await self._mark_delivered(broker, view.task_id)
            return _noted(_ended(view.task(self._history_length(params))), sent.note), view, None
        return self._still_working(view, sent.note), view, None

    def _still_working(self, view: TaskView, note: str = ""):
        steps = view.card.steps
        last = steps[max(steps)] if steps else None
        doing = ""
        if last and (last["actions"] or last["thoughts"]):
            doing = f" Last step ({last['step']}): {(last['actions'] or last['thoughts'])[-1]}"
        text = (f"{note}FlowDesk is still working on {view.computer}.{doing}\n\n"
                "Send another message to check on it again, or stop to end it.")
        if view.card.latest_screenshot:
            text += f"\n\nLatest screenshot: {view.card.latest_screenshot}"
        return pb.Message(message_id=uuid.uuid4().hex, role=pb.Role.ROLE_AGENT, task_id=view.task_id,
                          context_id=view.context_id,
                          parts=[new_text_part(text), new_data_part({"taskId": view.task_id, "state": "working",
                                                                     "taskPage": task_page_url(get_config(), view.task_id)})])

    @staticmethod
    def _history_length(params) -> int | None:
        config = params.configuration
        return config.history_length if config.HasField("history_length") else None

    async def on_message_send_stream(self, params, context) -> AsyncGenerator:
        broker = get_broker()
        device_id = self._device(context)
        sent = await self._send(params, context)
        if sent.reply is not None:
            yield sent.reply
            return
        if sent.rejected is not None:
            yield sent.rejected
            return
        if sent.kind == "checked" and sent.note:
            # The message did not start or answer anything (the computer is on another task): say so at once, rather
            # than follow a task the caller did not ask about.
            view = await self._view(broker, sent.task_id, device_id)
            if view.waiting:
                index = len(view.events) - 1
                yield _noted(view.question_message(index, view.events[index]), sent.note)
            else:
                yield self._still_working(view, sent.note)
            return
        done = False
        try:
            async for item in self._stream(broker, device_id, sent.task_id, sent.cursor, note=sent.note):
                yield item
            done = True
        finally:
            if not done and stop_when_caller_leaves():
                # The caller closed the stream before the task ended or asked: its flow was stopped.
                asyncio.ensure_future(stop_abandoned(broker, device_id, sent.task_id))

    async def _stream(self, broker: Broker, device_id: str, task_id: str, cursor: int, note: str = "") -> AsyncGenerator:
        view = await self._view(broker, task_id, device_id)
        # The task as it is now (without what follows `cursor`, which the updates below carry).
        yield TaskView(task_id, view.events[:cursor] if cursor else view.events[:1]).task()
        if note:  # how the message was taken (as the answer to FlowDesk's question), as a blocking reply says it
            yield pb.TaskStatusUpdateEvent(task_id=task_id, context_id=view.context_id, status=pb.TaskStatus(
                state=pb.TaskState.TASK_STATE_WORKING, message=view._message(
                    "note", pb.Role.ROLE_AGENT, [new_text_part(note.strip()), new_data_part({"note": True})])))
        if view.finished and cursor >= len(view.events):
            await self._mark_delivered(broker, task_id)
            return
        async for index, event in self._follow(broker, view, device_id, cursor):
            if event is None:
                continue
            if event.get("type") == "error" and index >= len(await broker.read_events(task_id, 0)):
                await self._record_lost(broker, task_id, event)
            view = TaskView(task_id, await broker.read_events(task_id, 0))
            for update in view.updates(index, event):
                yield update
            if event.get("type") in (p.RESULT, "error"):
                await self._mark_delivered(broker, task_id)
                return
            if event.get("type") == p.INPUT_REQUEST:
                return  # the stream ends while the task waits for an answer, as A2A has it

    async def on_subscribe_to_task(self, params, context) -> AsyncGenerator:
        broker = get_broker()
        device_id = self._device(context)
        view = await self._view(broker, params.id, device_id)
        if view.finished:
            raise UnsupportedOperationError(message=f"Task {view.task_id} has ended; read it with GetTask.")
        yield view.task()
        if view.waiting:
            return
        async for item in self._stream(broker, device_id, view.task_id, len(view.events)):
            if isinstance(item, pb.Task):
                continue  # already sent
            yield item

    async def on_get_task(self, params, context):
        view = await self._view(get_broker(), params.id, self._device(context))
        return view.task(params.history_length if params.HasField("history_length") else None)

    async def on_cancel_task(self, params, context):
        broker = get_broker()
        device_id = self._device(context)
        view = await self._view(broker, params.id, device_id)
        if view.finished:
            raise TaskNotCancelableError(message=f"Task {view.task_id} has already ended.")
        await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": view.task_id})
        deadline = time.monotonic() + CANCEL_WAIT_SECONDS
        async for _, event in self._follow(broker, view, device_id, len(view.events)):
            if (event is not None and event.get("type") in (p.RESULT, "error")) or time.monotonic() > deadline:
                break
        return (await self._view(broker, view.task_id, device_id)).task()

    async def on_list_tasks(self, params, context):
        raise UnsupportedOperationError(message="Listing tasks is not supported; read a task with GetTask.")

    async def on_create_task_push_notification_config(self, params, context):
        raise PushNotificationNotSupportedError()

    async def on_get_task_push_notification_config(self, params, context):
        raise PushNotificationNotSupportedError()

    async def on_list_task_push_notification_configs(self, params, context):
        raise PushNotificationNotSupportedError()

    async def on_delete_task_push_notification_config(self, params, context):
        raise PushNotificationNotSupportedError()

    async def on_get_extended_agent_card(self, params, context):
        raise ExtendedAgentCardNotConfiguredError()


class _ContextBuilder(ServerCallContextBuilder):
    """Carries the computer the key belongs to, and the request's headers without its secrets."""

    def build(self, request: Request):
        headers = {k: v for k, v in request.headers.items() if k.lower() not in _SECRET_HEADERS}
        return ServerCallContext(
            state={"headers": headers, "flowdesk_device_id": request.scope["flowdesk.device_id"]},
            requested_extensions=get_requested_extensions(request.headers.getlist(HTTP_EXTENSION_HEADER)),
        )


_dispatcher = None


def _get_dispatcher():
    global _dispatcher
    if _dispatcher is None:
        hide_tokens_in_logs()
        _dispatcher = JsonRpcDispatcher(request_handler=FlowDeskRequestHandler(), context_builder=_ContextBuilder(),
                                        enable_v0_3_compat=True)
    return _dispatcher


async def rpc_route(request: Request) -> Response:
    from .server import get_device_store

    device = get_device_store().find_by_a2a_key(_api_key(request))
    if device is None:
        return JSONResponse({"jsonrpc": "2.0", "id": None, "error": {
            "code": -32600, "message": "Send this computer's A2A key from the FlowDesk admin page in the x-api-key header "
                                       "(or as a bearer token)."}}, status_code=401, headers={"WWW-Authenticate": "Bearer"})
    request.scope["flowdesk.device_id"] = device.id
    # Read first: watching for the caller hanging up reads the same stream, and the dispatcher reuses the body.
    body = await request.body()
    if not stop_when_caller_leaves() or not _is_blocking_send(body):
        return await _get_dispatcher().handle_requests(request)
    handling = asyncio.ensure_future(_get_dispatcher().handle_requests(request))
    leaving = asyncio.ensure_future(_caller_left(request))
    await asyncio.wait({handling, leaving}, return_when=asyncio.FIRST_COMPLETED)
    if handling.done():
        leaving.cancel()
        return handling.result()
    handling.cancel()
    await stop_abandoned(get_broker(), device.id)
    return Response(status_code=499)  # nobody reads it: the caller has gone


_SEND_METHODS = {"message/send", "SendMessage"}


def _is_blocking_send(body: bytes) -> bool:
    """A JSON-RPC message/send (not a stream, a read or a cancel): the call that follows the task until it ends or asks."""
    try:
        call = json.loads(body)
    except ValueError:
        return False
    return isinstance(call, dict) and call.get("method") in _SEND_METHODS


async def _caller_left(request: Request) -> None:
    while not await request.is_disconnected():
        await asyncio.sleep(0.5)


routes = [
    Route(A2A_PATH, rpc_route, methods=["POST"]),
    *[Route(A2A_PATH + path, agent_card_route, methods=["GET"]) for path in CARD_PATHS],
]
