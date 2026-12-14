"""Sending a task to a FlowDesk computer and following it, shared by the chat's `run_on_desktop` tool and
the A2A endpoint. Nothing here depends on LangGraph: a task is a list of events in the broker, which
both front doors read.

A task's events, in order: `dispatched` (written here when the task is sent, with where it came from),
then what FlowDesk reports (`task.progress`, `task.input_request`, `task.result`), plus `error` when the
task could not start or was lost, and `reply` for answers given over A2A (the chat keeps its answers in
the graph instead).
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
from .settings import current_llm_settings, llm_settings_problem
from .watchdog import GONE, check_task, dispatched_event, is_waiting

logger = logging.getLogger("flowdesk_langgraph")

VIA_CHAT = "chat"
VIA_A2A = "a2a"


class DesktopUnavailable(Exception):
    pass


def app_names(device_id: str) -> dict[str, str] | None:
    """The names mapped on the admin page for this computer (names only, never paths)."""
    from .server import get_device_store

    device = get_device_store().get(device_id)
    return dict(device.app_names) if device and device.app_names else None


async def pick_device(broker: Broker, computer: str | None, user: str | None) -> tuple[str, dict]:
    statuses = await broker.list_statuses()
    mine = {k: s for k, s in statuses.items() if not user or not s.get("owner") or s.get("owner") == user}
    if not mine:
        raise DesktopUnavailable(
            "No FlowDesk computer is online for this user. Ask the user to start FlowDesk on their computer "
            "(it runs in the system tray) and make sure it is paired with this server."
        )
    if computer:
        wanted = computer.strip().lower()
        matches = {k: s for k, s in mine.items()
                   if wanted in ((s.get("name") or "").lower(), (s.get("machineName") or "").lower(), k)}
        if not matches:
            names = ", ".join(sorted(s.get("name") or k for k, s in mine.items()))
            raise DesktopUnavailable(f"No online computer is called {computer!r}. Online: {names}.")
        mine = matches
    if len(mine) > 1:
        idle = {k: s for k, s in mine.items() if s.get("state", "idle").lower() == "idle"}
        if len(idle) == 1:
            mine = idle
        else:
            names = ", ".join(sorted(s.get("name") or k for k, s in mine.items()))
            raise DesktopUnavailable(f"Several computers are online ({names}). Call again with `computer` set to one of them.")
    device_id, status = next(iter(mine.items()))
    return device_id, status


FREE_SECONDS = 15.0
"""How long a new task waits for FlowDesk to stop a task nobody is waiting for any more."""


def _busy_message(name: str, events: list[dict], asker: str) -> str:
    via = dispatched_event(events).get("via") or VIA_CHAT
    waiting = is_waiting(events)
    prompt = (events[-1].get("request") or {}).get("prompt") if waiting else None
    asked = f" ({prompt!r})" if prompt else ""
    if via == VIA_A2A:
        if waiting:
            return (f"FlowDesk on {name} is waiting for an answer to a task sent over A2A{asked}. It has to be answered "
                    "there, or stopped in FlowDesk, before a new task can start.")
        return f"FlowDesk on {name} is busy with a task sent over A2A. Wait for it to finish, or stop it in FlowDesk, then try again."
    if asker == VIA_A2A:
        if waiting:
            return (f"FlowDesk on {name} is waiting for an answer in a chat{asked}. Answer it there (or choose Ignore), or "
                    "press Stop in FlowDesk, then try again.")
        return f"FlowDesk on {name} is busy with a task from a chat. Wait for it to finish, or stop it there or in FlowDesk, then try again."
    if waiting:
        return (f"FlowDesk on {name} is waiting for an answer in another chat{asked}. Tell the user to answer it there "
                "(or choose Ignore), or to press Stop in FlowDesk, then try again.")
    return (f"FlowDesk on {name} is busy with a task from another chat. Tell the user to wait for it to finish, or to "
            "stop it in that chat or in FlowDesk, then try again.")


async def make_room(broker: Broker, device_id: str, status: dict, *, thread_id: str = "no-thread", tool_call_id: str = "",
                    siblings: set[str] | None = None, asker: str = VIA_CHAT) -> str | None:
    """Stops the computer's current task if nobody is waiting for it: an earlier request from this same chat
    (the chat moved on without answering it), or one whose chat run has ended. Returns a message for the
    caller if the computer stays busy."""
    current = status.get("currentTaskId")
    if not current:
        return None
    events = await broker.read_events(current, 0)
    sent = dispatched_event(events)
    superseded = (thread_id != "no-thread" and sent.get("threadId") == thread_id
                  and sent.get("toolCallId") not in (siblings or set()) | {tool_call_id})
    if superseded or await check_task(broker, current, events) == GONE:
        logger.info("Stopping task %s, which nobody is waiting for, to start a new one", current)
        await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": current})
        deadline = time.monotonic() + FREE_SECONDS
        while time.monotonic() < deadline:
            await asyncio.sleep(0.2)
            now = (await broker.list_statuses()).get(device_id)
            if now is None:
                break
            if now.get("currentTaskId") != current:
                return None
    return _busy_message(status.get("name") or device_id, events, asker)


async def start_task(broker: Broker, config: FlowDeskConfig, device_id: str, status: dict, request: dict,
                     dispatched: dict) -> None:
    """Records the task (the `dispatched` event, with `dispatched`'s fields) and sends it to the computer. A task
    that cannot be sent gets an `error` event instead. `request` is the task in FlowDesk's wire format; its
    `llm` defaults to the model set on the admin page or in the environment."""
    task_id = request["taskId"]
    await broker.set_task_device(task_id, device_id)
    await broker.append_event(task_id, {"type": "dispatched", "computer": status.get("name") or device_id,
                                        "at": time.time(), **dispatched})
    request = {k: v for k, v in request.items() if v is not None}
    request.setdefault("llm", current_llm_settings(config))
    llm_settings = request["llm"]
    key_optional = llm_settings.get("provider") == "openai-compatible" and llm_settings.get("endpoint")
    if problem := llm_settings_problem(llm_settings):
        await broker.append_event(task_id, {"type": "error", "message": problem})
    elif not llm_settings.get("apiKey") and not key_optional:
        await broker.append_event(task_id, {"type": "error", "message":
            "No model is set up for FlowDesk. Enter one on this server's admin page (/flowdesk/), or set FLOWDESK_LLM_API_KEY."})
    elif not await broker.send_to_device(device_id, {"type": p.START, "task": request}):
        await broker.append_event(task_id, {"type": "error", "message": "The computer went offline before the task could start."})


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


def reply_from_resume(resume: Any, request: dict) -> dict:
    """Maps what the chat sent back (Agent Inbox responses, or a plain value) to FlowDesk's reply."""
    approval = request.get("kind") == p.KIND_APPROVAL
    if isinstance(resume, list):
        resume = resume[0] if resume else None

    kind, text = None, None
    if isinstance(resume, dict) and "type" in resume:
        rtype, args = resume.get("type"), resume.get("args")
        if rtype == "accept":
            kind = p.REPLY_APPROVED if approval else p.REPLY_ANSWERED
            text = None if approval else _text(args)
        elif rtype == "response":
            kind, text = (p.REPLY_REJECTED if approval else p.REPLY_ANSWERED), _text(args)
        elif rtype == "edit":
            kind, text = p.REPLY_ANSWERED, _text(args)
        else:
            kind = p.REPLY_DISMISSED
    elif isinstance(resume, bool):
        kind = p.REPLY_APPROVED if (resume and approval) else (p.REPLY_ANSWERED if resume else p.REPLY_REJECTED)
        text = None if approval else str(resume).lower()
    elif resume is None:
        kind = p.REPLY_DISMISSED
    else:
        text = _text(resume)
        if approval:
            kind = p.REPLY_APPROVED if text.strip().lower().rstrip(".!") in _YES else p.REPLY_REJECTED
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
    if isinstance(value, dict) and isinstance(value.get("args"), dict):
        value = value["args"]
    return json.dumps(value, ensure_ascii=False)
