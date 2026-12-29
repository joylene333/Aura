"""The FlowDesk component file for Langflow and RobilityFlow (integrations/robilityflow/components/flowdesk) and the sample
flows that carry it, with the server on a real port and the simulated computers that test_flowdesk_component.py and
test_robilityflow_gateway.py use too. Runs where Langflow's lfx package is installed (pip install lfx)."""

import asyncio
import json
import re
import socket
import threading
from pathlib import Path

import pytest

from flowdesk_server.server import app
from flowdesk_server.this_computer import ITSELF

from fakes import FakeFlowDesk

pytest.importorskip("lfx")
uvicorn = pytest.importorskip("uvicorn")

FOLDER = Path(__file__).resolve().parents[2] / "robilityflow" / "components" / "flowdesk"
SINGLE = "flowdesk.py"


@pytest.fixture
async def server():
    with socket.socket() as s:
        s.bind((ITSELF, 0))
        port = s.getsockname()[1]
    running = uvicorn.Server(uvicorn.Config(app, host=ITSELF, port=port, log_level="warning"))
    thread = threading.Thread(target=running.run, daemon=True)
    thread.start()
    while not running.started:
        await asyncio.sleep(0.05)
    yield f"http://{ITSELF}:{port}"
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


# ---- the component file ----------------------------------------------------------------------


def test_the_component_stands_alone_and_is_the_only_one():
    assert [f.name for f in FOLDER.glob("*.py")] == [SINGLE]
    code = (FOLDER / SINGLE).read_text(encoding="utf-8")
    assert not re.search(r"^\s*(from \.|(from|import) flowdesk)", code, re.M)  # Langflow keeps a component's code alone


# ---- the sample flows ------------------------------------------------------------------------

FLOWS = Path(__file__).resolve().parents[2] / "robilityflow" / "flows"
AGENTS = {"flowdesk-web-routine.json": ["Web Routine"], "flowdesk-agent.json": ["Desktop Task"],
          "flowdesk-search-then-type.json": ["Web Search", "Desktop Task"]}  # an Agent gets every agent as a tool


def load_flow(name: str) -> dict:
    return json.loads((FLOWS / name).read_text(encoding="utf-8"))


def wires(flow: dict) -> set:
    names = {}
    for n in flow["data"]["nodes"]:
        kind = n["id"].split("-")[0]
        names[n["id"]] = n["data"]["node"]["template"]["agent"]["value"] if kind == "FlowDesk" else kind
    return {(names[e["source"]], e["data"]["sourceHandle"]["name"], names[e["target"]], e["data"]["targetHandle"]["fieldName"])
            for e in flow["data"]["edges"]}


@pytest.mark.parametrize("name", AGENTS)
def test_each_sample_flow_carries_the_component_as_it_is_with_the_keys_in_global_variables(name):
    flow = load_flow(name)
    blocks = [n["data"]["node"]["template"] for n in flow["data"]["nodes"] if n["id"].startswith("FlowDesk")]
    assert [t["agent"]["value"] for t in blocks] == AGENTS[name]
    for template in blocks:
        assert template["code"]["value"] == (FOLDER / SINGLE).read_text(encoding="utf-8"), \
            f"{name}: put the changed {SINGLE} in the flow too"
        assert (template["server_url"]["value"], template["server_url"]["load_from_db"]) == ("FLOWDESK_SERVER_URL", True)
        assert (template["a2a_key"]["value"], template["a2a_key"]["load_from_db"]) == ("FLOWDESK_A2A_KEY", True)
    for node in flow["data"]["nodes"]:  # no keys of any kind are shipped
        for field in node["data"]["node"].get("template", {}).values():
            if isinstance(field, dict) and field.get("password"):
                assert field.get("value") in ("", None, "FLOWDESK_A2A_KEY"), (name, node["id"])


def test_the_sample_flows_are_wired_as_their_notes_say():
    assert wires(load_flow("flowdesk-web-routine.json")) == {
        ("ChatInput", "message", "Web Routine", "request"), ("Web Routine", "result", "ChatOutput", "input_value")}
    assert wires(load_flow("flowdesk-search-then-type.json")) == {
        ("ChatInput", "message", "Web Search", "request"), ("Web Search", "result", "Prompt", "answer"),
        ("Prompt", "prompt", "Desktop Task", "request"), ("Desktop Task", "result", "ChatOutput", "input_value")}
    agent_flow = load_flow("flowdesk-agent.json")
    assert wires(agent_flow) == {
        ("ChatInput", "message", "Agent", "input_value"), ("Agent", "response", "ChatOutput", "input_value"),
        ("Desktop Task", "component_as_tool", "Agent", "tools")}
    nodes = {n["id"].split("-")[0]: n["data"]["node"] for n in agent_flow["data"]["nodes"]}
    agent = nodes["Agent"]["template"]
    assert not agent["model"]["value"] and not agent["api_key"]["value"]  # the person chooses the model and its key
    tools = [t["name"] for t in nodes["FlowDesk"]["template"]["tools_metadata"]["value"] if t["status"]]
    assert tools == ["flowdesk_desktop_task", "flowdesk_web_search", "flowdesk_web_routine"]
    assert all(t in agent["system_prompt"]["value"] for t in tools)
