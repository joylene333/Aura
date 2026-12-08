"""Stops FlowDesk when nobody is waiting for its task any more.

A task belongs to a chat run: the `run_on_desktop` tool watches it while the run is going, and the run
pauses (an interrupt) while FlowDesk waits for an answer. When the user presses Stop, the tool sends FlowDesk a
cancel. This module catches the cases where that cannot happen: the run ended some other way (an error,
a server restart), or the chat moved on without answering FlowDesk's question (a new message instead of
Accept / Respond / Ignore). It reads the chat thread's status from the LangGraph server it runs in.
"""

from __future__ import annotations

import asyncio
import logging
from collections.abc import Awaitable, Callable

from . import protocol as p
from .broker import Broker

logger = logging.getLogger("flowdesk_langgraph")

ThreadReader = Callable[[str], Awaitable[str | None]]
"""Returns a thread's status (busy, interrupted, idle, error), "missing" for a deleted thread, or None if unknown."""

WATCH_SECONDS = 10.0
"""How often a connected computer's current task is checked."""

GONE = "gone"            # the run that asked for the task has ended
MOVED_ON = "moved on"    # FlowDesk waits for an answer, but the chat is busy with something else


async def _read_thread_status(thread_id: str) -> str | None:
    try:
        from langgraph_sdk import get_client  # the in-process client when running inside a LangGraph server
        thread = await get_client().threads.get(thread_id)
        return thread.get("status")
    except Exception as e:  # noqa: BLE001 - outside a LangGraph server, or the API is unavailable: unknown
        if getattr(getattr(e, "response", None), "status_code", None) == 404:
            return "missing"
        return None


_reader: ThreadReader = _read_thread_status


def set_thread_reader(reader: ThreadReader | None) -> None:
    """Replaces how thread statuses are read (tests); None restores the default."""
    global _reader
    _reader = reader or _read_thread_status


def dispatched_event(events: list[dict]) -> dict:
    return next((e for e in events if e.get("type") == "dispatched"), {})


def is_waiting(events: list[dict]) -> bool:
    """FlowDesk asked a question and has sent nothing since."""
    return bool(events) and events[-1].get("type") == p.INPUT_REQUEST


async def check_task(broker: Broker, task_id: str, events: list[dict] | None = None) -> str | None:
    """GONE, MOVED_ON, or None when the task is still wanted (or it cannot be told)."""
    events = await broker.read_events(task_id, 0) if events is None else events
    if not events:
        # A task this server never sent, or forgot when it restarted: nobody can answer or watch it.
        return GONE if await broker.get_task_device(task_id) is None else None
    if any(e.get("type") in (p.RESULT, "error") for e in events):
        return None
    thread_id = dispatched_event(events).get("threadId")
    if not thread_id or thread_id == "no-thread":
        return None
    status = await _reader(thread_id)
    if status in ("idle", "error", "missing"):
        return GONE
    if status == "busy" and is_waiting(events):
        # Also briefly true right after the user answers, until the answer reaches FlowDesk: the caller confirms it.
        return MOVED_ON
    return None


def reason_for(state: str) -> str:
    return ("the chat moved on without answering FlowDesk's question" if state == MOVED_ON
            else "the chat run that asked for it has stopped, or this server no longer knows the task")


async def watch_device(broker: Broker, device_id: str) -> None:
    """Runs while a computer is connected: cancels its task once it has been unwanted for two checks in a row."""
    strikes: dict[str, int] = {}
    while True:
        await asyncio.sleep(WATCH_SECONDS)
        try:
            status = (await broker.list_statuses()).get(device_id) or {}
            task_id = status.get("currentTaskId")
            state = await check_task(broker, task_id) if task_id else None
            if not task_id or state is None:
                strikes.clear()
                continue
            strikes = {task_id: strikes.get(task_id, 0) + 1}
            if strikes[task_id] >= 2:
                logger.info("Stopping task %s on %s: %s", task_id, status.get("name") or device_id, reason_for(state))
                await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": task_id})
        except asyncio.CancelledError:
            raise
        except Exception:  # noqa: BLE001 - keep watching
            logger.exception("Could not check the task of %s", device_id)
