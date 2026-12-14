"""FlowDesk stops a task this server no longer knows (after a restart, say), since nobody could follow or answer it."""

import asyncio

from flowdesk_server import protocol as p
from flowdesk_server import watchdog
from flowdesk_server.watchdog import is_orphaned, watch_device

from fakes import FakeFlowDesk
from test_a2a import send

APPROVAL = [(p.KIND_APPROVAL, "Save customer Ada Lovelace?")]


async def test_a_task_is_orphaned_only_when_the_server_does_not_know_it(broker):
    assert await is_orphaned(broker, "never-sent")
    await broker.set_task_device("sent", "dev")
    assert not await is_orphaned(broker, "sent")
    await broker.append_event("sent", {"type": "dispatched", "via": "a2a"})
    assert not await is_orphaned(broker, "sent")


async def test_the_watchdog_stops_an_orphaned_task_and_keeps_a_known_one(store, broker, monkeypatch):
    monkeypatch.setattr(watchdog, "WATCH_SECONDS", 0.05)
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = FakeFlowDesk(broker, device, questions=APPROVAL)
    await flowdesk.connect()
    await asyncio.wait_for(send(key, "Enter Ada"), 10)
    assert flowdesk.current and not flowdesk.results          # waiting for the approval

    watcher = asyncio.create_task(watch_device(broker, device.id))
    try:
        await asyncio.sleep(0.3)
        assert not flowdesk.results                         # someone can still answer it: kept

        # The server restarted with the in-memory broker and forgot the task.
        known = flowdesk.current
        for key_ in list(broker._events):
            broker._events.pop(key_, None)
        broker._task_devices.pop(known, None)
        for _ in range(100):
            if flowdesk.results:
                break
            await asyncio.sleep(0.02)
        assert [m["taskId"] for m in flowdesk.received if m["type"] == p.CANCEL] == [known]
    finally:
        watcher.cancel()
