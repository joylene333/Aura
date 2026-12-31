"""Sending a task to a FlowDesk computer and following it. A task is a list of events in the broker.

A task's events, in order: `dispatched` (written here when the task is sent, with where it came from),
then what FlowDesk reports (`task.progress`, `task.input_request`, `task.result`), plus `error` when the
task could not start or was lost, and `reply` for the answers given to FlowDesk's questions.
"""

from __future__ import annotations

import asyncio
import json
import logging
import time
from collections.abc import AsyncIterator
from typing import Any

from . import protocol as p
from .broker import Broker
from .config import FlowDeskConfig
from .settings import current_llm_settings, current_vision_settings, llm_settings_problem
from .watchdog import is_orphaned, is_waiting

logger = logging.getLogger("flowdesk_server")

VIA_A2A = "a2a"


def app_names(device_id: str) -> dict[str, str] | None:
    """The names for applications set on the admin page: this computer's own, or else those for all computers."""
    from .computer_settings import effective
    from .server import get_device_store, get_settings_defaults

    device = get_device_store().get(device_id)
    if device is None:
        return None
    names = effective(get_settings_defaults().get(), device).get("appNames")
    return dict(names) if names else None


def approved_notes() -> list[dict]:
    """The tips about applications a person approved on the admin page; FlowDesk picks the ones a task is about."""
    from .server import get_note_store

    try:
        return get_note_store().approved()
    except OSError:
        logger.warning("Could not read the tips about applications", exc_info=True)
        return []


FREE_SECONDS = 15.0
"""How long a new task waits for FlowDesk to stop a task nobody can follow any more."""


def _busy_message(name: str, events: list[dict]) -> str:
    waiting = is_waiting(events)
    prompt = (events[-1].get("request") or {}).get("prompt") if waiting else None
    asked = f" ({prompt!r})" if prompt else ""
    if waiting:
        return (f"FlowDesk on {name} is waiting for an answer to an earlier task{asked}. Answer it, or send stop, "
                "or press Stop in FlowDesk, before a new task can start.")
    return f"FlowDesk on {name} is busy with an earlier task. Wait for it to finish, or stop it, then try again."


async def make_room(broker: Broker, device_id: str, status: dict) -> str | None:
    """Stops the computer's current task if nobody can follow it (this server no longer knows it). Returns a
    message for the caller if the computer stays busy."""
    current = status.get("currentTaskId")
    if not current:
        return None
    events = await broker.read_events(current, 0)
    if await is_orphaned(broker, current, events):
        logger.info("Stopping task %s, which nobody can follow, to start a new one", current)
        await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": current})
        deadline = time.monotonic() + FREE_SECONDS
        while time.monotonic() < deadline:
            await asyncio.sleep(0.2)
            now = (await broker.list_statuses()).get(device_id)
            if now is None:
                break
            if now.get("currentTaskId") != current:
                return None
    return _busy_message(status.get("name") or device_id, events)


async def start_task(broker: Broker, config: FlowDeskConfig, device_id: str, status: dict, request: dict,
                     dispatched: dict) -> None:
    """Records the task (the `dispatched` event, with `dispatched`'s fields) and sends it to the computer. A task
    that cannot be sent gets an `error` event instead. `request` is the task in FlowDesk's wire format; its
    `llm` defaults to the model set in the environment (FLOWDESK_LLM_*)."""
    from . import practice

    task_id = request["taskId"]
    if practice.sent(str(request.get("instructions") or ""), task_id):
        request = {**request, "requireApproval": False}
    await broker.set_task_device(task_id, device_id)
    await broker.append_event(task_id, {"type": "dispatched", "computer": status.get("name") or device_id,
                                        "at": time.time(), **dispatched})
    request = {k: v for k, v in request.items() if v is not None}
    request.setdefault("llm", current_llm_settings(config))
    gateway = bool(request["llm"].get("modelGateway"))  # the caller's model for this run, and no other
    if "visionLlm" not in request and not gateway and (vision := current_vision_settings()):
        request["visionLlm"] = vision
    if "appNotes" not in request and (notes := approved_notes()):
        request["appNotes"] = notes
    if config.max_steps and "maxSteps" not in request:
        request["maxSteps"] = config.max_steps
    if problem := model_problem(request["llm"]):
        await broker.append_event(task_id, {"type": "error", "message": problem})
    elif not await broker.send_to_device(device_id, {"type": p.START, "task": request}):
        await broker.append_event(task_id, {"type": "error", "message": "The computer went offline before the task could start."})


def model_problem(llm_settings: dict) -> str | None:
    """Why FlowDesk could not use this model (none set up, or set up wrongly), or None."""
    key_optional = llm_settings.get("provider") == "openai-compatible" and llm_settings.get("endpoint")
    if problem := llm_settings_problem(llm_settings):
        return problem
    if not llm_settings.get("apiKey") and not key_optional:
        return ("No model came with this work, and the FlowDesk server has none of its own. To use the model of the Agent in "
                "RobilityFlow, FLOWDESK_MODEL_GATEWAY_URL must be in the .env that RobilityFlow's backend reads: check it, "
                "and restart that backend. To give FlowDesk a model of its own instead, set FLOWDESK_LLM_PROVIDER, "
                "FLOWDESK_LLM_MODEL and FLOWDESK_LLM_API_KEY (and FLOWDESK_LLM_ENDPOINT for an OpenAI-compatible server) in "
                "the FlowDesk server's .env, and restart it.")
    return None


def lost_task(status: dict | None, task_id: str, dispatched_at: float | None) -> bool:
    """FlowDesk (re)connected after the task was sent and is not working on it."""
    if not status or not dispatched_at:
        return False
    connected_at = status.get("connectedAt")
    return bool(connected_at and connected_at > dispatched_at and status.get("currentTaskId") != task_id)


def is_finished(events: list[dict]) -> bool:
    return any(e.get("type") in (p.RESULT, "error") for e in events)


async def follow(broker: Broker, task_id: str, device_id: str | None, *, start: int, dispatched_at: float | None,
                 computer: str, poll: float, lost_grace: float, offline_grace: float) -> AsyncIterator[tuple[int, dict | None]]:
    """Yields the task's events from `start` on as (index, event), and (index, None) after each `poll` seconds
    without news, so a caller can keep its own deadline. When the computer has been offline longer than
    `offline_grace`, or is back without the task for longer than `lost_grace`, yields an `error` event that is
    not in the broker (the caller decides whether to record it) and stops."""
    cursor = start
    offline_since: float | None = None
    lost_since: float | None = None
    while True:
        new = await broker.wait_events(task_id, cursor, timeout=poll)
        if not new:
            # FlowDesk reconnects by itself after a network blip; give up only after a long outage.
            status = (await broker.list_statuses()).get(device_id) if device_id else None
            offline_since = None if status else (offline_since or time.monotonic())
            if offline_since and time.monotonic() - offline_since > offline_grace:
                yield cursor, {"type": "error", "message": f"Lost contact with {computer} for over {int(offline_grace) // 60} minutes."}
                return
            # Online but no longer working on this task: FlowDesk restarted, or reconnected without it. Wait a
            # little first, as a result FlowDesk still had to send arrives just after it reconnects.
            lost_since = (lost_since or time.monotonic()) if lost_task(status, task_id, dispatched_at) else None
            if lost_since and time.monotonic() - lost_since > lost_grace:
                yield cursor, {"type": "error", "message":
                    f"FlowDesk on {computer} restarted or reconnected without this task, so it stopped. "
                    "Check the screen before running it again: some steps may already be done."}
                return
            yield cursor, None
            continue
        for event in new:
            index = cursor
            cursor += 1
            yield index, event


async def forward_reply(broker: Broker, task_id: str, device_id: str | None, index: int, reply: dict, wait: float = 120.0) -> bool:
    """Sends the answer to FlowDesk if it is still waiting for it (no later events yet). FlowDesk ignores
    answers it is not waiting for, so a repeat is harmless. Returns whether it was sent."""
    deadline = time.monotonic() + wait
    while device_id:
        if await broker.read_events(task_id, index + 1):
            return False  # FlowDesk already moved on
        if await broker.send_to_device(device_id, {"type": p.REPLY, "reply": reply}):
            return True
        if time.monotonic() > deadline:
            logger.warning("Could not deliver the answer for task %s: the computer is offline", task_id)
            return False
        await asyncio.sleep(1.0)
    return False


_YES = {"yes", "y", "ok", "okay", "approve", "approved", "accept", "go", "go ahead", "continue", "true"}


def reply_from_answer(answer: Any, request: dict) -> dict:
    """Maps the person's answer to FlowDesk's reply. To an approval, a yes-word approves and anything else
    declines with that text as the note; to a question, the text is the answer. None stops the task."""
    approval = request.get("kind") == p.KIND_APPROVAL
    kind, text = None, None
    if isinstance(answer, bool):
        kind = p.REPLY_APPROVED if (answer and approval) else (p.REPLY_ANSWERED if answer else p.REPLY_REJECTED)
        text = None if approval else str(answer).lower()
    elif answer is None:
        kind = p.REPLY_DISMISSED
    else:
        text = _text(answer)
        if approval:
            kind = p.REPLY_APPROVED if text.strip().lower().rstrip(".!") in _YES else p.REPLY_REJECTED
            if kind == p.REPLY_APPROVED:
                text = None  # a bare yes is the approval itself, not a note to pass on
        else:
            kind = p.REPLY_ANSWERED

    reply = {"taskId": request.get("taskId"), "requestId": request.get("requestId"), "kind": kind}
    if text:
        reply["text"] = text
    return reply


def _text(value: Any) -> str:
    if value is None:
        return ""
    if isinstance(value, str):
        return value
    return json.dumps(value, ensure_ascii=False)
