import asyncio

import pytest
from langchain.agents import create_agent
from langchain_core.messages import ToolMessage
from langgraph.checkpoint.memory import InMemorySaver
from langgraph.types import Command

from flowdesk_langgraph import FlowDeskMiddleware, COMPONENT_NAME, reply_from_resume
from flowdesk_langgraph import protocol as p

from fakes import FakeFlowDesk, ScriptedModel, call_run_on_desktop


def make_agent(*script, **middleware_args):
    model = ScriptedModel(script=list(script))
    return create_agent(model=model, tools=[], middleware=[FlowDeskMiddleware(**middleware_args)],
                        checkpointer=InMemorySaver())


async def run(agent, payload, config):
    """Runs until the graph finishes or pauses; returns (custom events, interrupts)."""
    custom, interrupts = [], []
    async for mode, chunk in agent.astream(payload, config, stream_mode=["custom", "updates"]):
        if mode == "custom":
            custom.append(chunk)
        elif "__interrupt__" in chunk:
            interrupts.extend(chunk["__interrupt__"])
    return custom, interrupts


def tool_message(state) -> ToolMessage:
    return next(m for m in state.values["messages"] if isinstance(m, ToolMessage))


async def test_streams_the_card_pauses_for_approval_and_relays_the_answer(store, broker):
    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device, questions=[(p.KIND_APPROVAL, "Save customer Ada Lovelace?")])
    await flowdesk.connect()
    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "thread-1"}}

    custom, interrupts = await asyncio.wait_for(run(agent, {"messages": [("user", "Enter Ada in the ERP")]}, config), 10)

    # The task went to the computer with the LLM settings, and with approvals switched on.
    start = flowdesk.received[0]
    assert start["type"] == p.START
    assert start["task"]["llm"]["apiKey"] == "sk-test"
    assert start["task"]["requireApproval"] is True
    assert start["task"]["data"] == {"name": "Ada Lovelace"}

    # The live card was streamed, attached to the AI message that called the tool.
    cards = [c for c in custom if c.get("type") == "ui" and c["name"] == COMPONENT_NAME]
    assert cards and cards[-1]["metadata"]["message_id"] == "ai-call_1"
    props = cards[-1]["props"]
    assert props["status"] == "waiting"
    assert props["question"]["prompt"] == "Save customer Ada Lovelace?"
    assert props["latestScreenshot"].startswith("http://lg.test/flowdesk/screenshots/")
    assert props["steps"][1]["thoughts"] == ["Opening the customer form."]
    assert props["steps"][1]["actions"] == ["Clicked left at (100, 200)"]

    # The pause is an Agent Inbox interrupt, which Agent Chat UI renders with buttons.
    request = interrupts[0].value[0]
    assert request["config"] == {"allow_accept": True, "allow_respond": True, "allow_edit": False, "allow_ignore": True}
    assert "Save customer Ada Lovelace?" in request["description"]
    assert "![What FlowDesk sees](http://lg.test/flowdesk/screenshots/" in request["description"]
    # The API key never reaches graph state or the interrupt.
    state = await agent.aget_state(config)
    assert "sk-test" not in repr(state.values) and "sk-test" not in repr(interrupts)

    custom, interrupts = await asyncio.wait_for(run(agent, Command(resume=[{"type": "accept", "args": None}]), config), 10)

    assert interrupts == []
    assert flowdesk.replies == [{"taskId": start["task"]["taskId"], "requestId": "req-2", "kind": "approved"}]
    assert len([m for m in flowdesk.received if m["type"] == p.START]) == 1, "the task must start only once"

    state = await agent.aget_state(config)
    assert "FlowDesk finished the task on Front desk." in tool_message(state).content
    assert "Saved customer Ada Lovelace." in tool_message(state).content
    card = next(u for u in state.values["ui"] if u["name"] == COMPONENT_NAME)
    assert card["props"]["status"] == "succeeded"
    assert card["props"]["answers"][0]["kind"] == "approved"
    assert card["metadata"]["message_id"] == "ai-call_1"


async def test_answers_several_questions_in_order(store, broker):
    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device, questions=[(p.KIND_QUESTION, "Which branch code?"), (p.KIND_APPROVAL, "Save?")])
    await flowdesk.connect()
    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "thread-2"}}

    _, interrupts = await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    assert interrupts[0].value[0]["config"]["allow_accept"] is False

    _, interrupts = await asyncio.wait_for(run(agent, Command(resume=[{"type": "response", "args": "BR-07"}]), config), 10)
    assert "Save?" in interrupts[0].value[0]["description"]

    _, interrupts = await asyncio.wait_for(run(agent, Command(resume=[{"type": "response", "args": "No, wrong address"}]), config), 10)
    assert interrupts == []
    assert [(r["kind"], r.get("text")) for r in flowdesk.replies] == [("answered", "BR-07"), ("rejected", "No, wrong address")]
    state = await agent.aget_state(config)
    assert "'Which branch code?' -> answered: BR-07" in tool_message(state).content


async def test_ignore_stops_the_task(store, broker):
    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device, questions=[(p.KIND_APPROVAL, "Delete the old record?")])
    await flowdesk.connect()
    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "thread-3"}}

    await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    await asyncio.wait_for(run(agent, Command(resume=[{"type": "ignore", "args": None}]), config), 10)

    assert flowdesk.replies[0]["kind"] == "dismissed"
    state = await agent.aget_state(config)
    assert "FlowDesk stopped before finishing" in tool_message(state).content


async def test_uses_the_model_entered_on_the_admin_page_even_without_a_key(store, broker):
    from flowdesk_langgraph import settings

    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device)
    await flowdesk.connect()
    settings.set_llm_settings(settings.LlmSettings(provider="openai-compatible", endpoint="http://localhost:11434/v1", model="qwen2.5-vl"))
    try:
        agent = make_agent(call_run_on_desktop())
        await asyncio.wait_for(run(agent, {"messages": [("user", "Enter Ada")]}, {"configurable": {"thread_id": "t-llm"}}), 10)
    finally:
        settings.set_llm_settings(None)

    llm = flowdesk.received[0]["task"]["llm"]
    assert llm == {"provider": "openai-compatible", "model": "qwen2.5-vl", "apiKey": "", "endpoint": "http://localhost:11434/v1"}


async def test_reports_when_no_computer_is_online(store, broker):
    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "thread-4"}}
    await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    state = await agent.aget_state(config)
    assert "No FlowDesk computer is online" in tool_message(state).content


async def test_only_the_owners_computers_are_used(store, broker):
    device, _ = store.pair("Alice PC", owner="alice")
    await FakeFlowDesk(broker, device).connect()
    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "thread-5", "langgraph_auth_user_id": "bob"}}
    await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    state = await agent.aget_state(config)
    assert "No FlowDesk computer is online" in tool_message(state).content


async def test_chooses_a_computer_by_name_when_several_are_online(store, broker):
    a, _ = store.pair("Front desk")
    b, _ = store.pair("Back office")
    flowdesk_a, flowdesk_b = FakeFlowDesk(broker, a), FakeFlowDesk(broker, b)
    await flowdesk_a.connect("PC-A")
    await flowdesk_b.connect("PC-B")

    agent = make_agent(call_run_on_desktop())
    config = {"configurable": {"thread_id": "thread-6"}}
    await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    assert "Several computers are online" in tool_message(await agent.aget_state(config)).content

    agent = make_agent(call_run_on_desktop(computer="back office"))
    config = {"configurable": {"thread_id": "thread-7"}}
    await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 10)
    assert flowdesk_b.task is not None and flowdesk_a.task is None


@pytest.mark.parametrize("resume,kind,expected", [
    ([{"type": "accept", "args": None}], p.KIND_APPROVAL, ("approved", None)),
    ({"type": "response", "args": "use BR-2"}, p.KIND_APPROVAL, ("rejected", "use BR-2")),
    ("yes", p.KIND_APPROVAL, ("approved", "yes")),
    ("no thanks", p.KIND_APPROVAL, ("rejected", "no thanks")),
    ("BR-07", p.KIND_QUESTION, ("answered", "BR-07")),
    ([{"type": "ignore", "args": None}], p.KIND_QUESTION, ("dismissed", None)),
    (None, p.KIND_QUESTION, ("dismissed", None)),
])
def test_reply_mapping(resume, kind, expected):
    reply = reply_from_resume(resume, {"taskId": "t", "requestId": "r", "kind": kind})
    assert (reply["kind"], reply.get("text")) == expected


async def test_works_inside_a_deep_agent(store, broker):
    from deepagents import create_deep_agent

    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device, questions=[(p.KIND_APPROVAL, "Save?")])
    await flowdesk.connect()
    agent = create_deep_agent(model=ScriptedModel(script=[call_run_on_desktop()]), tools=[],
                              middleware=[FlowDeskMiddleware()], checkpointer=InMemorySaver())
    config = {"configurable": {"thread_id": "thread-deep"}}

    _, interrupts = await asyncio.wait_for(run(agent, {"messages": [("user", "go")]}, config), 20)
    assert interrupts and interrupts[0].value[0]["action_request"]["action"] == "Approve desktop step"

    await asyncio.wait_for(run(agent, Command(resume=[{"type": "accept", "args": None}]), config), 20)
    state = await agent.aget_state(config)
    assert any(u["name"] == COMPONENT_NAME and u["props"]["status"] == "succeeded" for u in state.values["ui"])
