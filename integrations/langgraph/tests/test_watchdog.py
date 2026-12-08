"""FlowDesk stops when nobody is waiting for its task: the chat moved on, the run ended, or the server forgot it."""

import asyncio

import pytest

from flowdesk_langgraph import protocol as p
from flowdesk_langgraph import watchdog
from flowdesk_langgraph.watchdog import GONE, MOVED_ON, check_task, watch_device

from fakes import FakeFlowDesk, ScriptedModel, call_run_on_desktop
from test_tool_flow import make_agent, run, tool_message

APPROVAL = [(p.KIND_APPROVAL, "Save customer Ada Lovelace?")]


@pytest.fixture
def threads():
    """Thread statuses as the LangGraph server would report them."""
    statuses: dict[str, str] = {}

    async def read(thread_id):
        return statuses.get(thread_id)

    watchdog.set_thread_reader(read)
    yield statuses
    watchdog.set_thread_reader(None)


async def dispatched(broker, task_id, thread="t1", *later):
    await broker.set_task_device(task_id, "dev")
    await broker.append_event(task_id, {"type": "dispatched", "threadId": thread, "toolCallId": "call_1"})
    for event in later:
        await broker.append_event(task_id, event)


async def test_a_task_is_unwanted_when_its_chat_has_stopped_or_moved_on(broker, threads):
    working = {"type": p.PROGRESS, "progress": {"kind": "action"}}
    asking = {"type": p.INPUT_REQUEST, "request": {"prompt": "Save?"}}
    await dispatched(broker, "working", "t1", working)
    await dispatched(broker, "asking", "t2", working, asking)
    await dispatched(broker, "done", "t3", working, {"type": p.RESULT, "result": {}})

    threads.update({"t1": "busy", "t2": "interrupted", "t3": "idle"})
    assert await check_task(broker, "working") is None       # the run is watching it
    assert await check_task(broker, "asking") is None        # the chat shows the question
    assert await check_task(broker, "done") is None          # finished already

    threads.update({"t1": "idle", "t2": "busy"})
    assert await check_task(broker, "working") == GONE        # the run ended without stopping FlowDesk
    assert await check_task(broker, "asking") == MOVED_ON     # the chat went on without answering
    threads.update({"t1": "missing", "t2": "error"})
    assert await check_task(broker, "working") == GONE        # the chat was deleted
    assert await check_task(broker, "asking") == GONE

    assert await check_task(broker, "never-sent") == GONE     # unknown to this server (it restarted)
    threads.clear()
    assert await check_task(broker, "working") is None        # cannot tell: leave it alone


async def test_the_watchdog_stops_a_task_that_stays_unwanted(store, broker, threads, monkeypatch):
    monkeypatch.setattr(watchdog, "WATCH_SECONDS", 0.05)
    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device, questions=APPROVAL)
    await flowdesk.connect()
    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "thread-w"}}
    await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    assert flowdesk.current and not flowdesk.results          # waiting for the approval

    watcher = asyncio.create_task(watch_device(broker, device.id))
    try:
        threads["thread-w"] = "interrupted"
        await asyncio.sleep(0.3)
        assert not flowdesk.results                        # the question is still on screen in the chat

        threads["thread-w"] = "idle"                   # the chat moved on and finished something else
        for _ in range(100):
            if flowdesk.results:
                break
            await asyncio.sleep(0.02)
        assert flowdesk.results[-1]["outcome"] == "cancelled"
    finally:
        watcher.cancel()


async def test_a_new_request_in_the_same_chat_replaces_an_unanswered_one(store, broker, threads):
    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device, questions=APPROVAL * 2)
    await flowdesk.connect()
    agent = make_agent(call_run_on_desktop("call_1"), call_run_on_desktop("call_2"))
    config = {"configurable": {"thread_id": "thread-n"}}

    await asyncio.wait_for(run(agent, {"messages": [("user", "Enter Ada")]}, config), 10)
    first = flowdesk.task["taskId"]
    # Instead of answering, the user writes again; the model asks FlowDesk again.
    threads["thread-n"] = "busy"
    _, interrupts = await asyncio.wait_for(run(agent, {"messages": [("user", "Do it again")]}, config), 20)

    starts = [m["task"]["taskId"] for m in flowdesk.received if m["type"] == p.START]
    assert len(starts) == 2 and starts[0] == first
    assert (flowdesk.results[0]["taskId"], flowdesk.results[0]["outcome"]) == (first, "cancelled")
    assert flowdesk.current == starts[1] and interrupts    # the new request now waits for its own approval


async def test_another_chat_is_told_what_the_computer_is_waiting_for(store, broker, threads):
    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device, questions=APPROVAL)
    await flowdesk.connect()
    await asyncio.wait_for(run(make_agent(call_run_on_desktop()), {"messages": [("user", "go")]},
                               {"configurable": {"thread_id": "chat-a"}}), 10)
    threads["chat-a"] = "interrupted"

    other = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "chat-b"}}
    await asyncio.wait_for(run(other, {"messages": [("user", "go")]}, config), 10)

    content = tool_message(await other.aget_state(config)).content
    assert "waiting for an answer in another chat ('Save customer Ada Lovelace?')" in content
    assert len([m for m in flowdesk.received if m["type"] == p.START]) == 1   # nothing was sent to FlowDesk
    assert not flowdesk.results
