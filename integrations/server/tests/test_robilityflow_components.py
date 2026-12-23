"""The FlowDesk components for Langflow and RobilityFlow (integrations/robilityflow/components/flowdesk), against this
server on a real port with simulated computers: each component's outputs, its steps in the logs, questions and answers,
Stop, time limits, tool mode, and the messages people see when something is set up wrongly. Runs where Langflow's lfx
package is installed (pip install lfx)."""

import asyncio
import importlib.util
import re
import socket
import sys
import threading
from pathlib import Path

import pytest

from flowdesk_server import protocol as p
from flowdesk_server.server import app

from fakes import FakeFlowDesk
from test_routines import RoutineFlowDesk
from test_search import SearchingFlowDesk

pytest.importorskip("lfx")
uvicorn = pytest.importorskip("uvicorn")
from lfx.custom.eval import eval_custom_component_code  # noqa: E402

FOLDER = Path(__file__).resolve().parents[2] / "robilityflow" / "components" / "flowdesk"
FILES = {"desktop": "flowdesk_desktop_task.py", "search": "flowdesk_web_search.py", "routine": "flowdesk_web_routine.py"}
SINGLE = "flowdesk.py"  # the one component for every agent: see test_flowdesk_component.py


def load(kind: str):
    """The component's module, as a Python module (so tests can shorten its minute)."""
    spec = importlib.util.spec_from_file_location(f"flowdesk_component_{kind}", FOLDER / FILES[kind])
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module  # Langflow reads a component's own source
    spec.loader.exec_module(module)
    return module


@pytest.fixture
async def server():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    running = uvicorn.Server(uvicorn.Config(app, host="127.0.0.1", port=port, log_level="warning"))
    thread = threading.Thread(target=running.run, daemon=True)
    thread.start()
    while not running.started:
        await asyncio.sleep(0.05)
    yield f"http://127.0.0.1:{port}"
    running.should_exit = True
    await asyncio.to_thread(thread.join, 5)


async def paired(store, broker, cls=FakeFlowDesk, connect=True, **kwargs):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = cls(broker, device, **kwargs)
    if connect:
        await flowdesk.connect()
    return key, flowdesk


class SlowFlowDesk(FakeFlowDesk):
    """Works on a task until it is stopped."""

    async def _work(self) -> None:
        self._step = 1
        await self._progress("action", "Opened the application")
        while not self.finished:
            await asyncio.sleep(0.05)


# ---- how they load ---------------------------------------------------------------------------


def test_each_file_stands_alone_with_the_same_a2a_client():
    def client(name: str) -> str:
        code = (FOLDER / name).read_text(encoding="utf-8")
        return code[code.index("# --- FlowDesk A2A client"):code.index("# --- end of the FlowDesk A2A client")]

    names = [*FILES.values(), SINGLE]
    assert sorted(names) == sorted(f.name for f in FOLDER.glob("*.py"))
    blocks = {client(name) for name in names}
    assert len(blocks) == 1, "Keep the FlowDesk A2A client the same in every component file"
    for name in names:
        code = (FOLDER / name).read_text(encoding="utf-8")
        assert not re.search(r"^\s*(from \.|(from|import) flowdesk)", code, re.M)  # Langflow keeps a component's code alone


@pytest.mark.parametrize("kind", FILES)
async def test_langflow_loads_each_component_and_offers_one_tool(kind):
    code = (FOLDER / FILES[kind]).read_text(encoding="utf-8")
    cls = eval_custom_component_code(code)  # how Langflow builds a component from the code kept in a flow
    tools = await cls(server_url="http://localhost:2033", a2a_key="k").to_toolkit()
    assert [t.name for t in tools] == [{"desktop": "flowdesk_desktop_task", "search": "flowdesk_web_search",
                                        "routine": "flowdesk_web_routine"}[kind]]
    assert "FlowDesk" in tools[0].description


def test_the_server_address_can_be_the_server_or_any_of_its_agent_addresses():
    address = load("desktop").flowdesk_address
    assert address("http://localhost:2033", "desktop") == "http://localhost:2033/flowdesk/a2a"
    assert address("http://localhost:2033/", "search") == "http://localhost:2033/flowdesk/a2a/search"
    assert address("https://host.example/tools/flowdesk/a2a/.well-known/agent-card.json", "routines") == \
        "https://host.example/tools/flowdesk/a2a/routines"
    assert address(" http://10.0.0.5:2033/flowdesk ", "desktop") == "http://10.0.0.5:2033/flowdesk/a2a"
    for bad, words in (("", "Set FlowDesk Server"), ("localhost:2033", "http://"), ("ftp://h/", "http://"),
                       ("http://user:pw@h/", "A2A Key box")):
        with pytest.raises(ValueError, match=words):
            address(bad, "desktop")


# ---- desktop tasks ---------------------------------------------------------------------------


async def test_a_desktop_task_gives_flowdesks_summary_and_its_steps(store, broker, server):
    key, flowdesk = await paired(store, broker)
    module = load("desktop")
    component = module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="Enter customer Ada Lovelace",
                                                    application="ERP", max_steps=20)
    result = await asyncio.wait_for(component.flowdesk_desktop_task(), 30)
    assert result.text.startswith("FlowDesk finished the task on Front desk.")
    assert "Saved customer Ada Lovelace." in result.text
    assert "Every step, live: http://lg.test/flowdesk/tasks/" in result.text
    assert component.status == "completed"
    assert flowdesk.task["instructions"] == "Enter customer Ada Lovelace"
    assert flowdesk.task["application"] == "ERP" and flowdesk.task["maxSteps"] == 20

    steps = (await component.task_steps()).to_dict("records")  # the same run: the task is not sent twice
    assert len([m for m in flowdesk.received if m["type"] == p.START]) == 1
    assert {"step": 1, "text": "Clicked left at (100, 200)", "link": ""} in steps
    assert any(s["text"] == "Screenshot" and s["link"].startswith("http://lg.test/flowdesk/screenshots/") for s in steps)
    assert [log.name for log in component._logs][:2] == ["Step 1", "Step 1"]


async def test_a_question_is_the_result_and_the_answer_carries_on_the_task(store, broker, server):
    key, flowdesk = await paired(store, broker, questions=[(p.KIND_APPROVAL, "Save customer Ada Lovelace?")])
    module = load("desktop")
    first = module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="Enter customer Ada Lovelace")
    question = await asyncio.wait_for(first.flowdesk_desktop_task(), 30)
    assert question.text.startswith("FlowDesk on Front desk asks for approval: Save customer Ada Lovelace?")
    assert first.status == "input-required"

    answer = module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="yes")
    done = await asyncio.wait_for(answer.flowdesk_desktop_task(), 30)
    assert done.text.startswith("FlowDesk finished the task on Front desk.")
    assert flowdesk.replies[0]["kind"] == p.REPLY_APPROVED


async def test_a_new_task_while_one_runs_is_answered_at_once_and_the_task_goes_on(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=SlowFlowDesk)
    module = load("desktop")
    first = module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="Open the ERP")
    running = asyncio.ensure_future(first.flowdesk_desktop_task())
    for _ in range(200):
        if first._logs:
            break
        await asyncio.sleep(0.05)
    second = module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="Open the spreadsheet")
    result = await asyncio.wait_for(second.flowdesk_desktop_task(), 30)
    assert result.text.startswith("FlowDesk is still working on the earlier task, so this message did not start a new one.")
    assert 'starting with "new task:"' in result.text
    assert second.status == "working"
    assert not running.done() and not flowdesk.finished
    running.cancel()
    with pytest.raises(asyncio.CancelledError):
        await running


async def test_a_task_sent_while_flowdesk_waits_is_its_answer_and_the_result_says_so(store, broker, server):
    key, flowdesk = await paired(store, broker, questions=[(p.KIND_QUESTION, "Which customer number?")])
    module = load("desktop")
    await asyncio.wait_for(module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key,
                                                               task="Enter a customer").flowdesk_desktop_task(), 30)
    answer = module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="Use number 42")
    result = await asyncio.wait_for(answer.flowdesk_desktop_task(), 30)
    assert result.text.startswith('Your message was taken as the answer to FlowDesk\'s question "Which customer number?"')
    assert "FlowDesk finished the task on Front desk." in result.text
    assert flowdesk.replies[0] | {} == {**flowdesk.replies[0], "kind": p.REPLY_ANSWERED, "text": "Use number 42"}


async def test_an_offline_computer_is_said_plainly(store, broker, server):
    key, _ = await paired(store, broker, connect=False)
    component = load("desktop").FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="Open the ERP")
    result = await asyncio.wait_for(component.flowdesk_desktop_task(), 30)
    assert "is not connected" in result.text
    assert component.status == "rejected"


async def test_stopping_the_flow_stops_the_task_on_the_computer(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=SlowFlowDesk)
    component = load("desktop").FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="Open the ERP")
    running = asyncio.ensure_future(component.flowdesk_desktop_task())
    for _ in range(200):
        if component._logs:
            break
        await asyncio.sleep(0.05)
    running.cancel()  # what Langflow does to a component when the flow is stopped
    with pytest.raises(asyncio.CancelledError):
        await running
    for _ in range(100):
        if any(m["type"] == p.CANCEL for m in flowdesk.received):
            break
        await asyncio.sleep(0.05)
    assert any(m["type"] == p.CANCEL and m["taskId"] == flowdesk.task["taskId"] for m in flowdesk.received)


async def test_a_task_past_its_time_limit_is_stopped(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=SlowFlowDesk)
    module = load("desktop")
    module.MINUTE = 1.0  # a minute of Time Limit lasts a second here
    component = module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task="Open the ERP", time_limit=1)
    result = await asyncio.wait_for(component.flowdesk_desktop_task(), 30)
    assert result.text == "FlowDesk did not finish within 1 minutes, so the task was stopped."
    for _ in range(100):
        if flowdesk.finished:
            break
        await asyncio.sleep(0.05)
    assert any(m["type"] == p.CANCEL for m in flowdesk.received)


async def test_set_up_mistakes_are_explained(store, broker, server):
    key, _ = await paired(store, broker)
    module = load("desktop")
    with pytest.raises(ValueError, match="did not accept the A2A key"):
        await module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key="wrong", task="x").flowdesk_desktop_task()
    with pytest.raises(ValueError, match="Set A2A Key"):
        await module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=" ", task="x").flowdesk_desktop_task()
    with pytest.raises(ValueError, match="Say what FlowDesk should do"):
        await module.FlowDeskDesktopTaskComponent(server_url=server, a2a_key=key, task=" ").flowdesk_desktop_task()
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        closed = f"http://127.0.0.1:{s.getsockname()[1]}"
    with pytest.raises(ValueError, match="cannot be reached"):
        await module.FlowDeskDesktopTaskComponent(server_url=closed, a2a_key=key, task="x").flowdesk_desktop_task()
    with pytest.raises(ValueError, match="no FlowDesk agent"):
        await module.FlowDeskDesktopTaskComponent(server_url=server + "/elsewhere/flowdesk/", a2a_key=key,
                                                  task="x").flowdesk_desktop_task()


# ---- web search ------------------------------------------------------------------------------


async def test_a_web_search_gives_the_answer_and_its_sources(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=SearchingFlowDesk)
    component = load("search").FlowDeskWebSearchComponent(server_url=server, a2a_key=key,
                                                         question="Who designed the tower?", max_pages=3)
    answer = await asyncio.wait_for(component.flowdesk_web_search(), 30)
    assert answer.text.startswith("Gustave Eiffel's company designed it [1].")
    sources = (await component.search_sources()).to_dict("records")
    assert sources == [{"number": 1, "title": "Eiffel Tower", "url": "https://example.org/tower",
                        "snippet": "Built 1887-1889.", "read": True}]
    assert len(flowdesk.searches) == 1 and flowdesk.searches[0]["maxPages"] == 3
    assert component.status == "succeeded"


async def test_a_search_on_an_offline_computer_or_too_slow_is_said_plainly(store, broker, server):
    key, _ = await paired(store, broker, cls=SearchingFlowDesk, connect=False)
    component = load("search").FlowDeskWebSearchComponent(server_url=server, a2a_key=key, question="Latest version?")
    answer = await asyncio.wait_for(component.flowdesk_web_search(), 30)
    assert "is not connected" in answer.text
    assert (await component.search_sources()).to_dict("records") == [dict.fromkeys(("number", "title", "url",
                                                                                     "snippet", "read"))]


# ---- web routines ----------------------------------------------------------------------------


async def test_a_web_routine_gives_its_files_links_and_steps(store, broker, server):
    from test_routines import FIRST, saved

    saved()
    key, flowdesk = await paired(store, broker, cls=RoutineFlowDesk, progress=["Opened the page", "Chose Manuals"])
    component = load("routine").FlowDeskWebRoutineComponent(server_url=server, a2a_key=key, request=FIRST,
                                                           folder="Manuals")
    result = await asyncio.wait_for(component.flowdesk_web_routine(), 30)
    assert "Saved 2 files" in result.text
    assert flowdesk.runs[0]["folder"] == "Manuals"
    files = (await component.routine_files()).to_dict("records")
    assert [f["name"] for f in files] == ["Report-1.pdf", "Report-2.pdf", "Report-3.pdf"]
    assert files[2]["status"] == "alreadyThere"
    assert (await component.routine_links()).to_dict("records") == [
        {"title": "Report 1", "url": "https://example.org/files/Report-1.pdf"}]
    assert [s["text"] for s in (await component.routine_steps()).to_dict("records")][0] == "1. open"
    assert [log.message for log in component._logs] == ["Opened the page", "Chose Manuals"]
    assert component.status == "succeeded"
    assert len(flowdesk.runs) == 1


async def test_a_refused_request_is_one_plain_answer(store, broker, server):
    from test_routines import FIRST

    key, _ = await paired(store, broker, cls=RoutineFlowDesk, connect=False)
    component = load("routine").FlowDeskWebRoutineComponent(server_url=server, a2a_key=key, request=FIRST)
    result = await asyncio.wait_for(component.flowdesk_web_routine(), 30)
    assert result.text.startswith("FlowDesk on Front desk is not connected, so it cannot do web work right now.")
    assert component.status == "failed"


async def test_stopping_the_flow_stops_the_web_routine(store, broker, server):
    from test_routines import FIRST

    key, flowdesk = await paired(store, broker, cls=RoutineFlowDesk, delay=30, progress=["Opened the page"])
    component = load("routine").FlowDeskWebRoutineComponent(server_url=server, a2a_key=key, request=FIRST)
    running = asyncio.ensure_future(component.flowdesk_web_routine())
    for _ in range(200):
        if component._logs:
            break
        await asyncio.sleep(0.05)
    running.cancel()
    with pytest.raises(asyncio.CancelledError):
        await running
    for _ in range(100):
        if flowdesk.cancelled:
            break
        await asyncio.sleep(0.05)
    assert flowdesk.cancelled == [flowdesk.runs[0]["runId"]]


# ---- the sample flows ------------------------------------------------------------------------

FLOWS = Path(__file__).resolve().parents[2] / "robilityflow" / "flows"
CODE = {"FlowDeskDesktopTask": "desktop", "FlowDeskWebSearch": "search", "FlowDeskWebRoutine": "routine"}


def flowdesk_nodes(flow: dict) -> list[dict]:
    return [n for n in flow["data"]["nodes"] if n["id"].split("-")[0] in CODE]


def wires(flow: dict) -> set:
    names = {n["id"]: n["id"].split("-")[0] for n in flow["data"]["nodes"]}
    return {(names[e["source"]], e["data"]["sourceHandle"]["name"], names[e["target"]], e["data"]["targetHandle"]["fieldName"])
            for e in flow["data"]["edges"]}


@pytest.mark.parametrize("name", ["flowdesk-web-routine.json", "flowdesk-agent.json", "flowdesk-search-then-type.json"])
def test_each_sample_flow_carries_the_components_as_they_are_with_the_keys_in_global_variables(name):
    import json

    flow = json.loads((FLOWS / name).read_text(encoding="utf-8"))
    assert flowdesk_nodes(flow)
    for node in flowdesk_nodes(flow):
        template = node["data"]["node"]["template"]
        kind = CODE[node["id"].split("-")[0]]
        assert template["code"]["value"] == (FOLDER / FILES[kind]).read_text(encoding="utf-8"), \
            f"{name}: regenerate the flow after changing {FILES[kind]}"
        assert (template["server_url"]["value"], template["server_url"]["load_from_db"]) == ("FLOWDESK_SERVER_URL", True)
        assert (template["a2a_key"]["value"], template["a2a_key"]["load_from_db"]) == ("FLOWDESK_A2A_KEY", True)
    for node in flow["data"]["nodes"]:  # no keys of any kind are shipped
        for field in node["data"]["node"].get("template", {}).values():
            if isinstance(field, dict) and field.get("password"):
                assert field.get("value") in ("", None, "FLOWDESK_A2A_KEY"), (name, node["id"])


def test_the_sample_flows_are_wired_as_their_notes_say():
    import json

    def load_flow(name):
        return json.loads((FLOWS / name).read_text(encoding="utf-8"))

    assert wires(load_flow("flowdesk-web-routine.json")) == {
        ("ChatInput", "message", "FlowDeskWebRoutine", "request"),
        ("FlowDeskWebRoutine", "result", "ChatOutput", "input_value")}
    assert wires(load_flow("flowdesk-search-then-type.json")) == {
        ("ChatInput", "message", "FlowDeskWebSearch", "question"), ("FlowDeskWebSearch", "answer", "Prompt", "answer"),
        ("Prompt", "prompt", "FlowDeskDesktopTask", "task"), ("FlowDeskDesktopTask", "result", "ChatOutput", "input_value")}
    agent_flow = load_flow("flowdesk-agent.json")
    assert wires(agent_flow) == {
        ("ChatInput", "message", "Agent", "input_value"), ("Agent", "response", "ChatOutput", "input_value"),
        *{(kind, "component_as_tool", "Agent", "tools") for kind in CODE}}
    agent = next(n for n in agent_flow["data"]["nodes"] if n["id"].startswith("Agent-"))["data"]["node"]["template"]
    assert not agent["model"]["value"] and not agent["api_key"]["value"]  # the person chooses the model and its key
    for kind in CODE:
        assert f"{'flowdesk_' + {'desktop': 'desktop_task', 'search': 'web_search', 'routine': 'web_routine'}[CODE[kind]]}" \
            in agent["system_prompt"]["value"]
