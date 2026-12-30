"""The single FlowDesk component (integrations/robilityflow/components/flowdesk/flowdesk.py) against this server on a real
port with simulated computers: its list of agents and their settings, each agent as a step and as a tool, an agent added
later with no change to the component, and what it refuses."""

import asyncio
import copy
import json
import os
import socket
from types import SimpleNamespace

import pytest
from starlette.requests import Request
from starlette.responses import StreamingResponse
from starlette.routing import Route

from flowdesk_server import agents
from flowdesk_server import protocol as p
from flowdesk_server.server import app
from flowdesk_server.this_computer import ITSELF

pytest.importorskip("lfx")
pytest.importorskip("uvicorn")
from lfx.custom.eval import eval_custom_component_code  # noqa: E402
from lfx.events.event_manager import create_default_event_manager, create_stream_tokens_event_manager  # noqa: E402

import test_routines  # noqa: E402
from fakes import FakeFlowDesk  # noqa: E402
from test_robilityflow_components import FOLDER, SINGLE, SlowFlowDesk, paired, server  # noqa: E402, F401
from test_routines import RoutineFlowDesk  # noqa: E402
from test_search import SearchingFlowDesk  # noqa: E402

FLOW = "0f5b1c1e-0000-4000-8000-000000000001"
PUBLIC = "http://lg.test"  # the FlowDesk server's address for browsers: see conftest.py
CODE = (FOLDER / SINGLE).read_text(encoding="utf-8")


def component(**values):
    return eval_custom_component_code(CODE)(**values)


def module():
    import importlib.util
    import sys

    spec = importlib.util.spec_from_file_location("flowdesk_component_single", FOLDER / SINGLE)
    loaded = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = loaded
    spec.loader.exec_module(loaded)
    return loaded


def new_template() -> dict:
    """The fields of a component just dropped on the canvas."""
    return {i.name: i.to_dict() for i in eval_custom_component_code(CODE).inputs}


async def refresh(template: dict, server: str, key: str, field: str = "agent", value=None, tool_mode: bool = False) -> dict:
    """What Langflow does when a field changes: the fields' values go into the component, which updates the fields."""
    template = copy.deepcopy(template)
    template["a2a_key"]["value"], os.environ["FLOWDESK_SERVER_URL"] = key, server  # conftest.py puts the old value back
    if value is not None and field in template:
        template[field]["value"] = value
    c = component(**{k: v.get("value") for k, v in template.items() if k != "tools_metadata"})
    if tool_mode:
        c.tools_metadata = template.get("tools_metadata", {}).get("value") or []
    template = await c.update_build_config(template, value, field)
    if tool_mode:
        template["tools_metadata"] = (await c._build_tools_metadata_input()).to_dict()
    return template


async def pressed_update(template: dict, tool_mode: bool) -> dict:
    """What Langflow does when Update is pressed: a new component from the code, which gets no values, and then the fields'
    old values where the new one has the same field."""
    from lfx.custom.custom_component.component import Component
    from lfx.custom.utils import build_custom_component_template

    current = json.loads(json.dumps({"template": {**template, "code": {"value": CODE + "\n"}}, "display_name": "FlowDesk",
                                     "tool_mode": tool_mode}))
    node, c = build_custom_component_template(Component(_code=CODE))
    node = await c.update_frontend_node(node, current)
    assert node["tool_mode"] is tool_mode
    await c.run_and_validate_update_outputs(frontend_node=node, field_name="tool_mode", field_value=tool_mode)
    return {k: v for k, v in json.loads(json.dumps(node["template"], default=str)).items() if isinstance(v, dict)}


def of(template: dict, **extra):
    """The component as a run gets it: the values of its fields (hidden ones are left out, but the list is not)."""
    return component(**{**{k: v.get("value") for k, v in template.items()
                           if k != "tools_metadata" and (v.get("show") or v.get("override_skip"))}, **extra})


@pytest.fixture
def note_taker(monkeypatch):
    """An agent added to FlowDesk later, with a setting of every kind. The component's code knows nothing about it."""
    monkeypatch.setattr(agents, "_agents", dict(agents._agents))
    seen = []

    async def notes(request: Request):
        call = await request.json()
        seen.append(call["params"]["message"])

        def stream():
            task = {"kind": "task", "id": "n1", "status": {"state": "working"}}
            text = "Noted."
            result = {"kind": "artifact-update", "taskId": "n1", "artifact": {"parts": [
                {"kind": "text", "text": text},
                {"kind": "data", "data": {"agent": "note_taker", "status": "succeeded", "text": text, "steps": [],
                                          "files": [{"name": "note.txt", "status": "saved"}],
                                          "links": [{"title": "Lakeside", "url": "https://example.org/note"}]}}]}}
            for event in (task, result, {"kind": "status-update", "taskId": "n1", "status": {"state": "completed"}}):
                yield "data: " + json.dumps({"jsonrpc": "2.0", "id": call["id"], "result": event}) + "\n\n"

        return StreamingResponse(stream(), media_type="text/event-stream")

    route = Route("/flowdesk/a2a/notes", notes, methods=["POST"])
    app.router.routes.insert(0, route)

    def add():
        agents.register(agents.Agent(
            id="note_taker", name="Note Taker", card_name="FlowDesk notes", description="Keeps notes.",
            path="/flowdesk/a2a/notes", skill=agents.Skill("notes", "Notes", "Keeps notes.", (), ()),
            model_needed="never", model_images=False, time_limit_minutes=1, settings=(
                agents.Setting("style", "Style", "choice", options=("Short", "Long"), required=True),
                agents.Setting("body", "Body", "longText"), agents.Setting("copies", "Copies", "number", minimum=1, maximum=9),
                agents.Setting("urgent", "Urgent", "boolean"), agents.Setting("folder", "Folder"))))

    yield add, seen
    app.router.routes.remove(route)


# ---- the list and the settings ---------------------------------------------------------------


async def test_the_agents_and_the_chosen_ones_settings_come_from_the_server(store, broker, server):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key, "a2a_key", key)
    assert template["agent"]["options"] == ["Desktop Task", "Web Search", "Web Routine"]
    assert template["agent"]["value"] == "Desktop Task" and not template["agent"]["helper_text"]
    shown = [k for k, v in template.items() if "__" in k and v["show"]]
    assert shown == ["desktop_task__application", "desktop_task__maxSteps"]
    assert key not in template["agent_list"]["value"]

    template["desktop_task__application"]["value"] = "ERP"
    template = await refresh(template, server, key, "agent", "Web Routine")
    assert [k for k, v in template.items() if "__" in k and v["show"]] == ["web_routine__folder"]
    template = await refresh(template, server, key, "agent", "Desktop Task")
    assert template["desktop_task__application"]["value"] == "ERP"  # what was typed is still there


async def test_problems_are_said_on_the_component_and_the_last_list_stays(store, broker, server, monkeypatch):
    monkeypatch.delenv("FLOWDESK_SERVER_URL", raising=False)
    key, _ = await paired(store, broker)
    first = "Set Computer Key first"
    assert new_template()["agent"]["options"] == [first]  # never empty: Langflow would read it again without end
    empty = await refresh(new_template(), server, "", "agent", first)
    assert (empty["agent"]["placeholder"], empty["agent"]["options"], empty["agent"]["value"]) == (first, [first], "")
    tools = await refresh(empty, server, "", "tool_mode", True, tool_mode=True)
    assert tools["agent"]["options"] == [first] and not tools["agent"]["show"]
    assert (tools["tools_metadata"]["placeholder"], tools["tools_metadata"]["value"]) == (first, [])
    tools = await refresh(tools, server, key, "a2a_key", key, tool_mode=True)
    assert [t["status"] for t in tools["tools_metadata"]["value"]] == [True] * 3
    wrong = await refresh(new_template(), server, "flowdesk_a2a_wrong")
    assert "did not accept the A2A key" in wrong["agent"]["helper_text"]
    assert "Set FLOWDESK_SERVER_URL" in (await refresh(new_template(), "", key))["agent"]["helper_text"]

    template = await refresh(new_template(), server, key, "a2a_key", key)
    away = await refresh(template, f"http://{ITSELF}:9", key)
    assert "cannot be reached" in away["agent"]["helper_text"]
    assert away["agent"]["options"] == template["agent"]["options"] and away["agent_list"] == template["agent_list"]


async def test_the_servers_address_is_a_global_variable_when_the_environment_has_none(store, broker, server, monkeypatch):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key)
    monkeypatch.setenv("FLOWDESK_SERVER_URL", "")
    with pytest.raises(ValueError, match="Set FLOWDESK_SERVER_URL to"):
        await of(template, request="Enter a customer").flowdesk_result()
    asked = []

    async def variable(name, field):
        asked.append(name)
        return f" {server} "

    c = of(template, request="Enter a customer")
    c.get_variables = variable
    assert (await asyncio.wait_for(c.flowdesk_result(), 30)).text.startswith("FlowDesk finished the task")
    assert asked == ["FLOWDESK_SERVER_URL"]


async def test_a_flow_made_before_the_settings_were_fewer_still_runs(store, broker, server):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key)
    old = {**template, "server_url": {"type": "str", "value": "http://old.example.org", "show": True},
           "keep_progress": {"type": "bool", "value": False, "show": True}, "show_screens": {"type": "bool", "value": False, "show": True}}
    old["show_progress"]["value"] = False
    after = await pressed_update(old, tool_mode=False)
    assert not {"server_url", "keep_progress", "show_screens"} & after.keys() and after["show_progress"]["value"] is False
    assert (await asyncio.wait_for(of(after, request="Enter a customer").flowdesk_result(), 30)).text.startswith("FlowDesk finished")


async def test_the_actions_and_what_was_chosen_for_them_stay_when_the_component_is_updated(store, broker, server):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, "FLOWDESK_A2A_KEY", "a2a_key", tool_mode=True)
    assert template["tools_metadata"]["value"] == []  # not a key: there is no list yet, and an update does not make one up
    assert (await pressed_update(template, tool_mode=True))["tools_metadata"]["value"] == []

    template = await refresh(new_template(), server, key, "a2a_key", tool_mode=True)
    tools = template["tools_metadata"]["value"]
    tools[1]["status"], tools[2]["name"], tools[2]["description"] = False, "monthly_files", "Only for the monthly files."
    after = await pressed_update(template, tool_mode=True)
    assert [(x["name"], x["status"]) for x in after["tools_metadata"]["value"]] == [
        ("flowdesk_desktop_task", True), ("flowdesk_web_search", False), ("monthly_files", True)]
    assert after["tools_metadata"]["value"][2]["description"] == "Only for the monthly files."
    assert after["agent"]["show"] is False and after["a2a_key"]["value"] == key

    # A flow whose actions an earlier update had emptied gets them back with the next one.
    template["tools_metadata"]["value"] = []
    after = await pressed_update(template, tool_mode=True)
    assert [x["status"] for x in after["tools_metadata"]["value"]] == [True] * 3


async def test_the_agents_settings_and_the_picked_model_stay_when_the_component_is_updated(store, broker, server):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key, "a2a_key", key)
    template = await refresh(template, server, key, "agent", "Web Routine")
    template["web_routine__folder"]["value"] = "Reports"
    picked = [{"name": "test-model", "provider": "Test Provider"}]
    template["model_source"]["value"] = module().PICK_MODEL
    template["model"].update(show=True, required=True, value=picked, options=picked)
    after = await pressed_update(template, tool_mode=False)
    assert after["agent"]["value"] == "Web Routine" and after["agent"]["show"]
    assert after["agent"]["options"] == ["Desktop Task", "Web Search", "Web Routine"]
    assert [k for k, v in after.items() if "__" in k and v["show"]] == ["web_routine__folder"]
    assert after["web_routine__folder"]["value"] == "Reports" and "tools_metadata" not in after
    assert (after["model"]["show"], after["model"]["value"], after["model"]["options"]) == (True, picked, picked)


async def test_an_agent_that_was_reworded_is_still_the_chosen_one(store, broker, server, monkeypatch):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key, "agent", "Web Routine")
    template = await refresh(template, server, key, "agent", "Web Routine")
    monkeypatch.setattr(agents, "_agents", dict(agents._agents))
    import dataclasses

    agents._agents["web_routine"] = dataclasses.replace(agents.WEB_ROUTINE, name="Website Work")
    template = await refresh(template, server, key)
    assert template["agent"]["value"] == "Website Work" and template["web_routine__folder"]["show"]


def test_only_agents_on_the_same_server_are_taken_from_a_list():
    m = module()
    good = {"id": "a", "name": "A", "path": "/flowdesk/a2a/a"}
    bad_paths = ["https://elsewhere.example/flowdesk/a2a", "//elsewhere.example/flowdesk/a2a", "/flowdesk/a2a/../devices",
                 "/flowdesk/a2a@elsewhere.example", "/flowdesk/a2a/a?x=1", "/flowdesk/devices", "", None]
    listed = {"version": 1, "agents": [good, *({"id": f"b{i}", "name": f"B{i}", "path": x} for i, x in enumerate(bad_paths)),
                                       {**good, "name": "Same id"}, {"id": "C!", "name": "C", "path": good["path"]}, "x"]}
    assert [a["id"] for a in m.read_agents(listed)] == ["a"]
    assert m.saved_agents(json.dumps([{**good, "path": bad_paths[0]}])) == []  # a flow can come from anywhere
    assert m.saved_agents("not json") == m.saved_agents('{"a": 1}') == m.saved_agents("[1]") == []
    with pytest.raises(ValueError, match="newer than this component"):
        m.read_agents({"version": 2, "agents": [good]})
    with pytest.raises(ValueError, match="not a FlowDesk server's list"):
        m.read_agents([])
    settings = m.read_settings([{"name": "file", "type": "upload"}, {"name": "x y", "type": "text"}, {"name": "ok", "type": "text"},
                                {"name": "request", "type": "text"}, {"name": "pick", "type": "choice"}])
    assert [s["name"] for s in settings] == ["ok"]  # kinds it cannot show, and names it cannot use, are left out


# ---- each agent as a step in a flow ------------------------------------------------------------


async def test_a_desktop_task_with_its_settings(store, broker, server):
    key, flowdesk = await paired(store, broker)
    template = await refresh(new_template(), server, key)
    template["desktop_task__application"]["value"], template["desktop_task__maxSteps"]["value"] = "ERP", 20
    c = of(template, request="Enter customer Ada Lovelace")
    result = await asyncio.wait_for(c.flowdesk_result(), 30)
    assert "Saved customer Ada Lovelace." in result.text and "Every step, live: http://lg.test/flowdesk/tasks/" in result.text
    assert flowdesk.task["application"] == "ERP" and flowdesk.task["maxSteps"] == 20
    assert (await c.flowdesk_status()).text == c.status == "succeeded"
    assert (await c.flowdesk_steps()).to_dict("records")[-1] == {"step": 1, "text": "Clicked left at (100, 200)"}
    assert len([m for m in flowdesk.received if m["type"] == p.START]) == 1  # one run for every output
    assert not any("Screenshot" in str(log.message) for log in c._logs) and c._logs


async def test_a_question_and_its_answer(store, broker, server):
    key, flowdesk = await paired(store, broker, questions=[(p.KIND_QUESTION, "Which customer number?")])
    template = await refresh(new_template(), server, key)
    asked = of(template, request="Enter a customer")
    assert "Which customer number?" in (await asyncio.wait_for(asked.flowdesk_result(), 30)).text
    assert asked.status == "needs-input"
    answer = of(template, request="Use number 42")
    text = (await asyncio.wait_for(answer.flowdesk_result(), 30)).text
    assert text.startswith("Your message was taken as the answer") and answer.status == "succeeded"
    assert flowdesk.replies[0]["text"] == "Use number 42"


async def test_an_approval_is_given_with_yes(store, broker, server):
    key, flowdesk = await paired(store, broker, questions=[(p.KIND_APPROVAL, "Save customer Ada Lovelace?")])
    template = await refresh(new_template(), server, key)
    text = (await asyncio.wait_for(of(template, request="Enter customer Ada Lovelace").flowdesk_result(), 30)).text
    assert text.startswith("FlowDesk on Front desk asks for approval: Save customer Ada Lovelace?")
    done = (await asyncio.wait_for(of(template, request="yes").flowdesk_result(), 30)).text
    assert done.startswith("FlowDesk finished the task on Front desk.")
    assert flowdesk.replies[0]["kind"] == p.REPLY_APPROVED


async def test_a_new_task_while_one_runs_is_answered_at_once_and_the_task_goes_on(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=SlowFlowDesk)
    template = await refresh(new_template(), server, key)
    first = of(template, request="Open the ERP")
    running = asyncio.ensure_future(first.flowdesk_result())
    while not first._logs:
        await asyncio.sleep(0.05)
    second = of(template, request="Open the spreadsheet")
    text = (await asyncio.wait_for(second.flowdesk_result(), 30)).text
    assert text.startswith("FlowDesk is still working on the earlier task, so this message did not start a new one.")
    assert 'starting with "new task:"' in text and second.status == "working"
    assert not running.done() and not flowdesk.finished
    running.cancel()
    with pytest.raises(asyncio.CancelledError):
        await running


async def test_set_up_mistakes_are_explained(store, broker, server, monkeypatch):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key)
    with pytest.raises(ValueError, match="did not accept the A2A key"):
        await of(template, request="x", a2a_key="wrong").flowdesk_result()
    with socket.socket() as s:
        s.bind((ITSELF, 0))
        closed = f"http://{ITSELF}:{s.getsockname()[1]}"
    with pytest.raises(ValueError, match="cannot be reached"):
        monkeypatch.setenv("FLOWDESK_SERVER_URL", closed)
        await of(template, request="x").flowdesk_result()
    with pytest.raises(ValueError, match="no FlowDesk agent"):
        monkeypatch.setenv("FLOWDESK_SERVER_URL", server + "/elsewhere/flowdesk/")
        await of(template, request="x").flowdesk_result()


async def test_a_web_search_gives_its_sources_as_links(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=SearchingFlowDesk)
    template = await refresh(new_template(), server, key, "agent", "Web Search")
    template = await refresh(template, server, key, "agent", "Web Search")
    template["web_search__maxPages"]["value"] = 2
    c = of(template, request="Who designed the Eiffel Tower?")
    assert "[1]" in (await asyncio.wait_for(c.flowdesk_result(), 30)).text
    assert flowdesk.searches[0]["maxPages"] == 2
    assert (await c.flowdesk_links()).to_dict("records") == [{"title": "Eiffel Tower", "url": "https://example.org/tower"}]


async def test_a_web_routine_gives_files_links_and_steps(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=RoutineFlowDesk)
    test_routines.saved()
    template = await refresh(new_template(), server, key, "agent", "Web Routine")
    template = await refresh(template, server, key, "agent", "Web Routine")
    template["web_routine__folder"]["value"] = "March"
    c = of(template, request=test_routines.FIRST)
    await asyncio.wait_for(c.flowdesk_result(), 30)
    assert flowdesk.runs[0]["folder"] == "March"
    assert [f["name"] for f in (await c.flowdesk_files()).to_dict("records")] == ["Report-1.pdf", "Report-2.pdf", "Report-3.pdf"]
    assert len((await c.flowdesk_links()).to_dict("records")) == 1
    assert (await c.flowdesk_steps()).to_dict("records")[0] == {"step": 1, "text": "1. open"}


async def test_an_offline_computer_and_missing_choices_are_said_plainly(store, broker, server):
    key, _ = await paired(store, broker, connect=False)
    template = await refresh(new_template(), server, key)
    c = of(template, request="Open the ERP")
    assert "is not connected" in (await asyncio.wait_for(c.flowdesk_result(), 30)).text and c.status == "failed"
    with pytest.raises(ValueError, match="in Instructions"):
        await of(template, request=" ").flowdesk_result()
    template["agent"]["value"] = ""
    with pytest.raises(ValueError, match="Choose an Agent"):
        await of(template, request="x").flowdesk_result()
    template["agent"]["value"] = "Gone"
    with pytest.raises(ValueError, match="no longer lists Gone"):
        await of(template, request="x").flowdesk_result()


async def test_stopping_the_flow_and_running_out_of_time_stop_the_work(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=SlowFlowDesk)
    template = await refresh(new_template(), server, key)
    c = of(template, request="Open the ERP")
    running = asyncio.ensure_future(c.flowdesk_result())
    while not c._logs:
        await asyncio.sleep(0.05)
    running.cancel()
    with pytest.raises(asyncio.CancelledError):
        await running
    assert any(m["type"] == p.CANCEL for m in flowdesk.received)

    m = module()
    m.MINUTE = 1.0
    values = {k: v.get("value") for k, v in template.items() if v.get("show") or v.get("override_skip")}
    slow = m.FlowDeskComponent(**{**values, "request": "Open the ERP", "time_limit": 1})
    assert "did not finish within 1 minutes" in (await asyncio.wait_for(slow.flowdesk_result(), 30)).text
    assert slow.status == "failed" and len([x for x in flowdesk.received if x["type"] == p.CANCEL]) == 2


# ---- progress in the chat ----------------------------------------------------------------------


class WatchedFlowDesk(FakeFlowDesk):
    """Reports a step whose words come from a page, then ten more, then its screen, and works on until it is let go."""

    async def _work(self) -> None:
        self.go = asyncio.Event()
        for self._step in range(1, 12):
            await self._progress("action", f"Read row {self._step} ![x](http://example.org/x.png) <img src=x>\n# Title")
        await self._progress("screenshot", "Screen", screenshot=True)
        await self.go.wait()
        await self._finish("succeeded", "Read 11 rows.")


def in_chat(c, manager=create_default_event_manager):
    """The component in a flow someone runs in the Playground, and what the Playground is sent."""
    queue = asyncio.Queue()
    c._id = "FlowDesk-1"
    c._vertex = SimpleNamespace(id="FlowDesk-1", graph=SimpleNamespace(edges=[], flow_id=FLOW, session_id="chat 7"))
    c._event_manager = manager(queue)

    def sent() -> list[tuple[str, dict]]:
        events = [json.loads(queue.get_nowait()[1]) for _ in range(queue.qsize())]
        return [(e["event"], e["data"]) for e in events if e["event"] in ("add_message", "remove_message")]

    return sent


async def test_the_steps_and_the_screen_show_live_in_the_chat_and_stay(store, broker, server):
    key, flowdesk = await paired(store, broker, cls=WatchedFlowDesk)
    template = await refresh(new_template(), server, key)
    assert template["show_progress"]["value"] is True and template["show_progress"]["advanced"]
    c = of(template, request="Read the list")
    sent, seen = in_chat(c), []
    running = asyncio.ensure_future(c.flowdesk_result())
    async with asyncio.timeout(15):
        while not seen or "Step 11" not in seen[-1][1]["text"]:
            await asyncio.sleep(0.05)
            seen += sent()
    assert len(seen) <= 3  # eleven quick steps are not eleven updates
    async with asyncio.timeout(5):
        while "/screenshots/" not in seen[-1][1]["text"]:
            await asyncio.sleep(0.05)
            seen += sent()
    flowdesk.go.set()
    assert "Read 11 rows." in (await running).text
    seen += sent()
    assert {kind for kind, _ in seen} == {"add_message"}  # nothing is taken away
    # The Playground finds a message by these three.
    assert {(m["id"], m["flow_id"], m["session_id"]) for _, m in seen} == {(seen[0][1]["id"], FLOW, "chat 7")}
    first, text = seen[0][1], seen[-1][1]["text"]
    assert first["sender"] == "Machine" and first["sender_name"] == "FlowDesk" and first["properties"]["state"] == "complete"
    assert "**FlowDesk Desktop Task**, 11 steps:" in text and "*5 earlier*" in text and text.count("Read row") == 6
    # Words from a page stay words: no picture, link, HTML or heading.
    assert "![x](" not in text and "<img" not in text and "\n# " not in text and "http://example" not in text
    assert text.count("![") == 1 and f"]({PUBLIC}/flowdesk/screenshots/" in text


async def test_the_steps_stay_when_the_flow_is_stopped(store, broker, server):
    key, _ = await paired(store, broker, cls=SlowFlowDesk)
    c = of(await refresh(new_template(), server, key), request="Open the ERP")
    sent = in_chat(c)
    running = asyncio.ensure_future(c.flowdesk_result())
    while not c._logs:
        await asyncio.sleep(0.05)
    running.cancel()
    with pytest.raises(asyncio.CancelledError):
        await running
    assert {kind for kind, _ in sent()} == {"add_message"}


async def test_a_run_that_did_nothing_leaves_no_message():
    c = component()
    sent = in_chat(c)
    chat = module().ChatProgress(c, "FlowDesk Desktop Task")
    await asyncio.sleep(0.05)
    chat.close()
    assert [kind for kind, _ in sent()] == ["add_message", "remove_message"]


async def test_a_step_with_several_lines_counts_once():
    c = component()
    sent = in_chat(c)
    chat = module().ChatProgress(c, "FlowDesk Desktop Task")
    for words in ("Step 1: Opened the list", "Step 1: Waited 2s", "Step 2: Read it"):
        chat.step(words)
    chat.close()
    assert "**FlowDesk Desktop Task**, 2 steps:" in sent()[-1][1]["text"]


async def test_nobody_gets_the_steps_who_should_not(store, broker, server):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key)
    off = of(template, request="Enter a customer", show_progress=False)
    sent = in_chat(off)
    assert (await off.flowdesk_result()).text and sent() == []
    # A program that streams the flow's answer cannot take a message back, so the steps would end up in the answer.
    called = of(template, request="Enter a customer")
    sent = in_chat(called, create_stream_tokens_event_manager)
    assert (await called.flowdesk_result()).text and sent() == []


async def test_a_chat_that_fails_does_not_stop_the_work(store, broker, server):
    key, _ = await paired(store, broker)
    c = of(await refresh(new_template(), server, key), request="Enter a customer")
    in_chat(c)

    def broken(**_):
        raise RuntimeError("no chat")

    c._event_manager.events.update(on_message=broken, on_remove_message=broken)
    assert (await c.flowdesk_result()).text and c.status == "succeeded"


# ---- as an Agent's tools -----------------------------------------------------------------------


async def test_each_agent_is_a_tool_of_its_own(store, broker, server):
    key, flowdesk = await paired(store, broker)
    template = await refresh(new_template(), server, key, "tool_mode", True, tool_mode=True)
    assert not template["agent"]["show"] and not any(v["show"] for k, v in template.items() if "__" in k)
    assert [(t["name"], t["status"]) for t in template["tools_metadata"]["value"]] == [
        ("flowdesk_desktop_task", True), ("flowdesk_web_search", True), ("flowdesk_web_routine", True)]

    tools = {t.name: t for t in await of(template).to_toolkit()}
    assert set(tools["flowdesk_desktop_task"].args) == {"request", "application", "maxSteps"}
    schema = tools["flowdesk_desktop_task"].args_schema.model_json_schema()
    assert schema["required"] == ["request"] and "anyOf" not in json.dumps(schema)
    text = await tools["flowdesk_desktop_task"].ainvoke({"request": "Enter a customer", "application": "ERP"})
    assert "Saved customer" in text and flowdesk.task["application"] == "ERP" and flowdesk.task.get("maxSteps") is None


async def test_a_failure_is_told_once_with_word_not_to_repeat_it(store, broker, server):
    key, _ = await paired(store, broker, connect=False)
    template = await refresh(new_template(), server, key, "tool_mode", True, tool_mode=True)
    tools = {t.name: t for t in await of(template).to_toolkit()}
    text = await tools["flowdesk_desktop_task"].ainvoke({"request": "Enter a customer"})
    assert "is not connected" in text and "Do not send the same request again" in text
    text = await tools["flowdesk_desktop_task"].ainvoke({"request": "Enter a customer", "maxSteps": 900})
    assert "Most Steps must be from 1 to 500." in text and "Do not send the same request again" in text


async def test_an_agent_added_later_works_and_its_tool_arrives_switched_off(store, broker, server, note_taker):
    add, seen = note_taker
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key, "tool_mode", True, tool_mode=True)
    template["tools_metadata"]["value"][1]["status"] = False  # the flow's owner turned web search off, and renamed one
    template["tools_metadata"]["value"][2] |= {"name": "website_work", "description": "Our own words."}
    add()
    template = await refresh(template, server, key, "a2a_key", key, tool_mode=True)
    assert [(t["name"], t["status"]) for t in template["tools_metadata"]["value"]] == [
        ("flowdesk_desktop_task", True), ("flowdesk_web_search", False), ("website_work", True), ("flowdesk_note_taker", False)]
    assert template["tools_metadata"]["value"][2]["description"] == "Our own words."

    import pandas as pd

    def as_run(t):  # how a run gets the tools' settings
        c = of(t)
        c.tools_metadata = pd.DataFrame(t["tools_metadata"]["value"])
        return c

    assert [t.name for t in await as_run(template).to_toolkit()] == ["flowdesk_desktop_task", "website_work"]
    template["tools_metadata"]["value"][3]["status"] = True
    tool = (await as_run(template).to_toolkit())[-1]
    assert tool.args_schema.model_json_schema()["required"] == ["request", "style"]
    assert await tool.ainvoke({"request": "Lakeside opens at 9", "style": "Short", "copies": 2, "urgent": True}) == "Noted."
    assert seen[0]["parts"][1]["data"] == {"style": "Short", "copies": 2, "urgent": True}
    assert "Style must be one of: Short, Long." in await tool.ainvoke({"request": "x", "style": "Loud"})

    # And as a step, with a field of the right kind for every setting.
    template = await refresh(new_template(), server, key, "agent", "Note Taker")
    template = await refresh(template, server, key, "agent", "Note Taker")
    kinds = {k.split("__")[1]: v["type"] for k, v in template.items() if v.get("show") and k.startswith("note_taker__")}
    assert kinds == {"style": "str", "body": "str", "copies": "int", "urgent": "bool", "folder": "str"}
    assert template["note_taker__style"]["options"] == ["Short", "Long"] and template["note_taker__body"]["multiline"]
    with pytest.raises(ValueError, match="Fill in Style"):
        await of(template, request="x").flowdesk_result()
    template["note_taker__style"]["value"] = "Long"
    c = of(template, request="x")
    assert (await asyncio.wait_for(c.flowdesk_result(), 30)).text == "Noted." and c.status == "succeeded"
    assert (await c.flowdesk_files()).to_dict("records")[0]["name"] == "note.txt"


async def test_a_flow_runs_with_its_kept_list_while_the_list_cannot_be_read(store, broker, server, monkeypatch):
    key, _ = await paired(store, broker)
    template = await refresh(new_template(), server, key, "tool_mode", True, tool_mode=True)
    monkeypatch.setattr(agents, "_agents", {})
    assert len(await of(template).to_toolkit()) == 3
    c = component(a2a_key=key, agent_list="")
    with pytest.raises(ValueError, match="listed no agents"):
        await c.to_toolkit()
