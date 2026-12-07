"""The chat run ends when Aura restarts or reconnects without the task, instead of waiting forever."""

import asyncio

from aura_langgraph import protocol as p
from aura_langgraph import tool as tool_module

from fakes import FakeAura, call_run_on_desktop
from test_tool_flow import make_agent, run, tool_message


class SilentAura(FakeAura):
    """Takes the task and then says nothing, like an Aura that stopped mid-task."""

    async def deliver(self, message: dict) -> None:
        self.received.append(message)
        if message["type"] == p.START:
            self.task = message["task"]


def fast(monkeypatch):
    monkeypatch.setattr(tool_module, "POLL_SECONDS", 0.05)
    monkeypatch.setattr(tool_module, "LOST_TASK_GRACE_SECONDS", 0.2)


async def wait_for_start(aura: FakeAura) -> None:
    while aura.task is None:
        await asyncio.sleep(0.01)


async def test_a_restarted_aura_ends_the_run(store, broker, monkeypatch):
    fast(monkeypatch)
    device, _ = store.pair("Front desk")
    aura = SilentAura(broker, device)
    await aura.connect()
    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "lost-1"}}

    async def restart():
        await wait_for_start(aura)
        await asyncio.sleep(0.05)
        await aura.connect()  # a new hello, with no current task

    restarter = asyncio.create_task(restart())
    await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    await restarter

    state = await agent.aget_state(config)
    assert "restarted or reconnected without this task" in tool_message(state).content


async def test_a_reconnect_during_the_task_keeps_waiting(store, broker, monkeypatch):
    fast(monkeypatch)
    device, _ = store.pair("Front desk")
    aura = SilentAura(broker, device)
    await aura.connect()
    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "lost-2"}}

    async def reconnect_then_finish():
        await wait_for_start(aura)
        # A network blip: Aura says hello again, still working on the task.
        aura.status = {"currentTaskId": aura.task["taskId"], "state": "busy"}
        await aura.connect()
        await asyncio.sleep(0.6)  # well past the grace period
        await aura._finish("succeeded", "Saved customer Ada Lovelace.")

    helper = asyncio.create_task(reconnect_then_finish())
    await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    await helper

    content = tool_message(await agent.aget_state(config)).content
    assert "Saved customer Ada Lovelace." in content
    assert "restarted" not in content


async def test_status_updates_keep_the_time_of_the_connection(store, broker):
    device, _ = store.pair("Front desk")
    aura = FakeAura(broker, device)
    await aura.connect()
    first = (await broker.list_statuses())[device.id]["connectedAt"]
    await asyncio.sleep(0.01)
    await aura.send({"type": p.STATUS, "status": {"state": "busy", "currentTaskId": "t1"}})
    status = (await broker.list_statuses())[device.id]
    assert status["connectedAt"] == first and status["currentTaskId"] == "t1"
    await asyncio.sleep(0.01)
    await aura.connect()
    assert (await broker.list_statuses())[device.id]["connectedAt"] > first
