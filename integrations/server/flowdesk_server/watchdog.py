"""Stops FlowDesk when nobody can follow its task any more.

A computer keeps working on a task even if this server forgets it, for example after a restart with the
in-memory broker. Nobody could then see its progress or answer its questions, so while a computer is
connected, its current task is checked now and then and stopped if this server never sent it or no
longer knows it.
"""

from __future__ import annotations

import asyncio
import logging

from . import protocol as p
from .broker import Broker

logger = logging.getLogger("flowdesk_server")

WATCH_SECONDS = 10.0
"""How often a connected computer's current task is checked."""


def dispatched_event(events: list[dict]) -> dict:
    return next((e for e in events if e.get("type") == "dispatched"), {})


def is_waiting(events: list[dict]) -> bool:
    """FlowDesk asked a question and has sent nothing since."""
    return bool(events) and events[-1].get("type") == p.INPUT_REQUEST


async def is_orphaned(broker: Broker, task_id: str, events: list[dict] | None = None) -> bool:
    """This server never sent the task, or no longer knows it: nobody can answer or follow it."""
    events = await broker.read_events(task_id, 0) if events is None else events
    return not events and await broker.get_task_device(task_id) is None


async def watch_device(broker: Broker, device_id: str) -> None:
    """Runs while a computer is connected: stops its task once it has been orphaned for two checks in a row."""
    strikes: dict[str, int] = {}
    while True:
        await asyncio.sleep(WATCH_SECONDS)
        try:
            status = (await broker.list_statuses()).get(device_id) or {}
            task_id = status.get("currentTaskId")
            if not task_id or not await is_orphaned(broker, task_id):
                strikes.clear()
                continue
            strikes = {task_id: strikes.get(task_id, 0) + 1}
            if strikes[task_id] >= 2:
                logger.info("Stopping task %s on %s: this server no longer knows it", task_id, status.get("name") or device_id)
                await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": task_id})
        except asyncio.CancelledError:
            raise
        except Exception:  # noqa: BLE001 - keep watching
            logger.exception("Could not check the task of %s", device_id)
