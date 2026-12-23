"""The list of FlowDesk's agents (GET /flowdesk/agents) and the fields every agent's answers have in common."""

import pytest
from starlette.testclient import TestClient

from flowdesk_server import agents
from flowdesk_server import protocol as p
from flowdesk_server.server import app

import test_a2a
import test_routines
import test_search
from a2a.helpers.proto_helpers import get_data_parts, get_text_parts

COMMON = {"agent", "status", "text", "files", "links", "steps"}


def key_of(store) -> str:
    device, _ = store.pair("Front desk")
    return store.create_a2a_key(device.id)[1]


def test_only_a_computers_a2a_key_reads_the_list(store):
    client = TestClient(app)
    key = key_of(store)
    _, pairing = store.pair("Other")
    for headers in ({}, {"x-api-key": "flowdesk_a2a_wrong"}, {"x-api-key": pairing},
                    {"Authorization": "Bearer admin-secret"}):
        r = client.get("/flowdesk/agents", headers=headers)
        assert r.status_code == 401 and "A2A key" in r.json()["error"] and r.headers["Cache-Control"] == "no-store"
    for headers in ({"x-api-key": key}, {"Authorization": f"Bearer {key}"}):
        assert client.get("/flowdesk/agents", headers=headers).status_code == 200


def test_the_list_says_what_each_agent_is_where_it_is_and_what_it_takes(store):
    listed = TestClient(app).get("/flowdesk/agents", headers={"x-api-key": key_of(store)}).json()
    assert listed["version"] == 1
    # Flows keep these ids, addresses and setting names: they never change.
    assert [(a["id"], a["path"], [(s["name"], s["type"]) for s in a["settings"]]) for a in listed["agents"]] == [
        ("desktop_task", "/flowdesk/a2a", [("application", "text"), ("maxSteps", "number")]),
        ("web_search", "/flowdesk/a2a/search", [("maxPages", "number")]),
        ("web_routine", "/flowdesk/a2a/routines", [("folder", "text")])]
    routine = listed["agents"][2]
    assert routine["name"] == "Web Routine" and routine["timeLimitMinutes"] == 31
    assert routine["model"] == {"needed": "first run", "images": False}
    assert listed["agents"][0]["model"] == {"needed": "every run", "images": True}
    assert routine["settings"][0] == {"name": "folder", "label": "Folder", "type": "text", "required": False,
                                      "help": "A folder inside the computer's download folder for the files."}
    assert (listed["agents"][1]["settings"][0]["minimum"], listed["agents"][1]["settings"][0]["maximum"]) == (1, 5)


def test_an_agents_card_and_its_entry_come_from_one_description(store):
    client = TestClient(app)
    for agent in client.get("/flowdesk/agents", headers={"x-api-key": key_of(store)}).json()["agents"]:
        card = client.get(agent["path"] + "/.well-known/agent-card.json").json()
        assert card["description"] == agent["description"]
        assert card["supportedInterfaces"][0]["url"].endswith(agent["path"])


def test_an_agent_added_later_is_in_the_list(store, monkeypatch):
    monkeypatch.setattr(agents, "_agents", dict(agents._agents))
    agents.register(agents.Agent(
        id="note_taker", name="Note Taker", card_name="FlowDesk notes", description="Keeps notes.",
        path=agents.A2A_PATH + "/notes", skill=agents.Skill("notes", "Notes", "Keeps notes.", (), ()),
        model_needed="never", model_images=False, time_limit_minutes=1,
        settings=(agents.Setting("style", "Style", "choice", options=("Short", "Long"), required=True),)))
    listed = TestClient(app).get("/flowdesk/agents", headers={"x-api-key": key_of(store)}).json()["agents"]
    assert listed[-1]["id"] == "note_taker" and listed[-1]["settings"][0]["options"] == ["Short", "Long"]
    with pytest.raises(ValueError, match="already"):
        agents.register(agents.WEB_SEARCH)
    with pytest.raises(ValueError, match="starts with"):
        agents.Agent(**{**{f: getattr(agents.WEB_SEARCH, f) for f in agents.Agent.__dataclass_fields__},
                        "path": "/flowdesk/a2a-other"})
    with pytest.raises(ValueError, match="options"):
        agents.Setting("x", "X", "choice")


# ---- the common fields -----------------------------------------------------------------------


async def test_a_finished_desktop_task_has_the_common_fields_beside_its_own(store, broker):
    _, key, _ = await test_a2a.computer(store, broker)
    [reply] = await test_a2a.send(key, "Create a customer")
    artifact = reply.task.artifacts[0]
    [data] = get_data_parts(artifact.parts)
    assert COMMON <= set(data) and {"outcome", "summary", "stepsTaken", "taskPage"} <= set(data)
    assert (data["agent"], data["status"], data["files"], data["links"]) == ("desktop_task", "succeeded", [], [])
    assert data["text"] == get_text_parts(artifact.parts)[0]
    assert data["steps"] == [{"step": 1, "text": "Opening the customer form."},
                             {"step": 1, "text": "Clicked left at (100, 200)"}]


@pytest.mark.parametrize("streaming", [False, True])
async def test_a_question_needs_input_and_a_stop_is_cancelled(store, broker, streaming):
    _, key, _ = await test_a2a.computer(store, broker, questions=[test_a2a.APPROVAL])
    replies = await test_a2a.send(key, "Create a customer", streaming=streaming)
    message = replies[-1].status_update.status.message if streaming else replies[-1].message
    [asked] = get_data_parts(message.parts)
    assert asked["status"] == "needs-input" and asked["state"] == "input-required"
    assert asked["text"] == get_text_parts(message.parts)[0] and asked["steps"]

    replies = await test_a2a.send(key, "stop", streaming=streaming)
    parts = ([r.artifact_update.artifact for r in replies if r.HasField("artifact_update")][0] if streaming
             else replies[-1].message).parts
    stopped = get_data_parts(parts)[-1]
    assert COMMON <= set(stopped) and stopped["status"] == "cancelled" and stopped["steps"]


async def test_a_note_before_the_answer_is_in_the_common_text_too(store, broker):
    _, key, _ = await test_a2a.computer(store, broker, questions=[(p.KIND_QUESTION, "Which city?")])
    await test_a2a.send(key, "Create a customer")
    [reply] = await test_a2a.send(key, "Lakeside")
    [data] = get_data_parts(reply.task.artifacts[0].parts)
    assert data["text"].startswith("Your message was taken as the answer") and "Saved customer" in data["text"]


@pytest.mark.parametrize("streaming", [False, True])
async def test_a_task_turned_away_has_failed(store, broker, streaming):
    [reply] = await test_a2a.send(key_of(store), "Create a customer", streaming=streaming)
    [data] = get_data_parts((reply.task.status.message if streaming else reply.message).parts)
    assert data["status"] == "failed" and "not connected" in data["text"]


async def test_a_search_gives_its_sources_as_links(store, broker):
    _, key, _ = await test_search.computer(store, broker)
    text, data, _ = await test_search.search(key, "Eiffel Tower")
    assert COMMON <= set(data) and (data["agent"], data["status"], data["text"]) == ("web_search", "succeeded", text)
    assert data["links"] == [{"title": "Eiffel Tower", "url": "https://example.org/tower"}] and data["sources"]

    text, data, _ = await test_search.search(key_of(store), "Eiffel Tower")  # a computer that is not connected
    assert (data["status"], data["text"], data["links"]) == ("failed", text, [])


@pytest.mark.parametrize("streaming", [False, True])
async def test_a_web_routine_gives_its_files_links_and_steps(store, broker, streaming):
    _, key, _ = await test_routines.computer(store, broker)
    test_routines.saved()
    text, data = await test_routines.ask(key, test_routines.FIRST, streaming=streaming)
    assert COMMON <= set(data) and (data["agent"], data["status"], data["text"]) == ("web_routine", "succeeded", text)
    assert [f["name"] for f in data["files"]] == ["Report-1.pdf", "Report-2.pdf", "Report-3.pdf"]
    assert data["links"] == [{"url": "https://example.org/files/Report-1.pdf", "title": "Report 1"}]
    assert data["steps"][0] == {"step": 1, "text": "1. open"} and data["log"][0] == "1. open"


async def test_a_web_routine_still_going_is_working(store, broker, monkeypatch):
    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "1")
    _, key, _ = await test_routines.computer(store, broker, delay=60, progress=["Opened the page"])
    _, data = await test_routines.ask(key, test_routines.FIRST)
    assert data["status"] == "working" and data["steps"] == [{"step": 1, "text": "Opened the page"}]
    _, data = await test_routines.ask(key, "stop")
    assert data["status"] == "cancelled"


def test_steps_and_answers_keep_a_sensible_size():
    steps = agents.steps_of("x" * 5000 for _ in range(900))
    assert len(steps) == agents.MAX_STEPS_SENT and steps[-1]["step"] == 900 and len(steps[0]["text"]) == agents.MAX_STEP_TEXT
    # An agent's own fields keep their values.
    assert agents.common(agents.WEB_ROUTINE, "failed", "t", {"files": [1], "outcome": "x"})["files"] == [1]
