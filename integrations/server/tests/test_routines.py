"""Web routines: the store and its rules, the admin API (add, approve, try, learn), what FlowDesk sends back, and the A2A
agent at /flowdesk/a2a/routines, against a simulated FlowDesk that replays routines."""

import asyncio
import json

import httpx
import pytest
from starlette.testclient import TestClient

from flowdesk_server import protocol as p
from flowdesk_server import routines as routines_module
from flowdesk_server.routines import parse_inputs, parse_request, run_values, validate_routine
from flowdesk_server.server import app, get_device_store

from fakes import FakeFlowDesk

pytest.importorskip("a2a")
from a2a.client.client import ClientConfig  # noqa: E402
from a2a.client.client_factory import create_client  # noqa: E402
from a2a.helpers.proto_helpers import get_data_parts, get_text_parts, new_data_part, new_text_part  # noqa: E402
from a2a.types import a2a_pb2 as pb  # noqa: E402

BASE = "http://lg.test"
URL = BASE + "/flowdesk/a2a/routines"
ADMIN = {"Authorization": "Bearer admin-secret"}

ROUTINE = {
    "name": "Legislation PDFs",
    "description": "Downloads the PDFs of one category from the example legislation page.",
    "inputs": [{"name": "category", "default": "Corporate Tax", "label": "Category"}],
    "steps": [
        {"action": "open", "url": "https://example.org/legislation"},
        {"action": "choose", "target": "#category", "label": "Category", "value": "{category}"},
        {"action": "click", "target": "#search", "label": "Search"},
        {"action": "collect", "target": "div.results > div.row", "where": "{category}", "fileTypes": ["pdf"]},
        {"action": "download"},
    ],
}

LEARNED = {
    "name": "Excise list",
    "description": "Choose Excise Tax, search, download the PDFs.",
    "inputs": [{"name": "category", "default": "Excise Tax", "label": "Category"}],
    "steps": [
        {"action": "open", "url": "https://example.org/legislation"},
        {"action": "choose", "target": "#category", "value": "{category}"},
        {"action": "click", "label": "Search"},
        {"action": "collect", "target": "div.results > div.row", "fileTypes": ["pdf"]},
        {"action": "download"},
    ],
}


class RoutineFlowDesk(FakeFlowDesk):
    """A FlowDesk that runs web routines: answers routine.start with routine.result (after `delay` seconds)."""

    def __init__(self, *args, features=(p.FEATURE_WEB_SEARCH, p.FEATURE_WEB_ROUTINES), delay: float = 0.0,
                 answer: bool = True, learned: dict | None = None, progress=(), prompt_result=None,
                 answer_cancel: bool = True, **kwargs):
        super().__init__(*args, **kwargs)
        self.status = {"features": list(features), **self.status}
        self.delay, self.answer, self.learned = delay, answer, learned
        self.progress, self.answer_cancel = list(progress), answer_cancel
        self.prompt_result = prompt_result or (lambda run: {
            "outcome": "succeeded", "message": "Learned it.", "learned": LEARNED, "modelCalls": 6,
            "files": [{"name": "A.pdf", "url": "https://example.org/a.pdf", "status": "saved"}]})
        self.runs: list[dict] = []
        self.cancelled: list[str] = []

    async def deliver(self, message: dict) -> None:
        if message["type"] == p.ROUTINE_CANCEL:
            self.received.append(message)
            self.cancelled.append(message["runId"])
            if self.answer_cancel:
                await self.send({"type": p.ROUTINE_RESULT, "routineResult": {
                    "runId": message["runId"], "outcome": "cancelled", "message": "The routine was stopped."}})
            return
        if message["type"] != p.ROUTINE_START:
            await super().deliver(message)
            return
        self.received.append(message)
        self.runs.append(message["routine"])
        if self.answer:
            self._spawn(self._answer(message["routine"]))

    async def _answer(self, run: dict) -> None:
        for line in self.progress:
            await self.send({"type": p.ROUTINE_PROGRESS, "routineProgress": {"runId": run["runId"], "text": line}})
        await asyncio.sleep(self.delay)
        if run["runId"] in self.cancelled:
            return
        if run.get("prompt"):
            result = {"runId": run["runId"], **self.prompt_result(run)}
        elif run.get("learn"):
            result = {"runId": run["runId"], "outcome": "succeeded", "message": "Learned the routine.",
                      "learned": self.learned or LEARNED, "modelCalls": 7, "duration": "00:01:05.0000000",
                      "log": ["open https://example.org/legislation", "choose Category: Excise Tax"]}
        else:
            category = run["inputs"].get("category", "")
            result = {"runId": run["runId"], "outcome": "succeeded",
                      "message": f"Saved 2 files to C:\\Users\\me\\Downloads\\FlowDesk\\{category} (1 already there).",
                      "folder": f"C:\\Users\\me\\Downloads\\FlowDesk\\{category}", "modelCalls": 0,
                      "duration": "00:00:03.5000000", "log": ["1. open", "2. choose", "3. click", "4. collect: 3 links"],
                      "files": [{"name": "Law-1.pdf", "url": "https://example.org/files/Law-1.pdf", "status": "saved", "bytes": 1200},
                                {"name": "Law-2.pdf", "url": "https://example.org/files/Law-2.pdf", "status": "saved", "bytes": 900},
                                {"name": "Law-3.pdf", "url": "https://example.org/files/Law-3.pdf", "status": "alreadyThere", "bytes": 800}],
                      "links": [{"url": "https://example.org/files/Law-1.pdf", "title": "Law 1"}]}
        await self.send({"type": p.ROUTINE_RESULT, "routineResult": result})


async def computer(store, broker, cls=RoutineFlowDesk, **kwargs):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = cls(broker, device, **kwargs)
    await flowdesk.connect()
    return device, key, flowdesk


def http(key: str | None = None, **headers) -> httpx.AsyncClient:
    if key:
        headers["x-api-key"] = key
    return httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url=BASE, headers=headers)


def saved(routine=ROUTINE, approved=True, source="admin"):
    cleaned, error = validate_routine(routine)
    assert error is None
    item, error = routines_module.get_routine_store().add(cleaned, approved=approved, source=source)
    assert error is None
    return item


async def ask(key: str, text: str, streaming: bool = False, **data):
    client = await create_client(URL, client_config=ClientConfig(streaming=streaming, httpx_client=http(key)))
    message = pb.Message(message_id="m-1", role=pb.Role.ROLE_USER, context_id="ctx-1", parts=[new_text_part(text)])
    if data:
        message.parts.append(new_data_part(data))
    try:
        replies = [r async for r in client.send_message(pb.SendMessageRequest(message=message))]
    finally:
        await client.close()
    if len(replies) == 1 and replies[0].HasField("message"):
        reply = replies[0]
        return "\n".join(get_text_parts(reply.message.parts)), get_data_parts(reply.message.parts)[-1]
    # A stream: the task, its working updates, the result artifact and the end.
    assert replies[0].HasField("task"), replies[0]
    [artifact] = [r.artifact_update.artifact for r in replies if r.HasField("artifact_update")]
    assert replies[-1].HasField("status_update")
    return "\n".join(get_text_parts(artifact.parts)), get_data_parts(artifact.parts)[-1]


async def stream(key: str, text: str) -> list:
    """Every event of a streamed request."""
    client = await create_client(URL, client_config=ClientConfig(streaming=True, httpx_client=http(key)))
    message = pb.Message(message_id="m-1", role=pb.Role.ROLE_USER, context_id="ctx-1", parts=[new_text_part(text)])
    try:
        return [r async for r in client.send_message(pb.SendMessageRequest(message=message))]
    finally:
        await client.close()


# ---- rules ---------------------------------------------------------------------------------


def test_a_routine_is_data_from_a_fixed_set_of_steps():
    cleaned, error = validate_routine(ROUTINE)
    assert error is None and cleaned["steps"][3]["fileTypes"] == ["pdf"]
    # Unknown keys are dropped, so nothing else reaches FlowDesk.
    cleaned, _ = validate_routine({**ROUTINE, "script": "alert(1)", "steps": [{**ROUTINE["steps"][0], "run": "rm -rf /"}]})
    assert "script" not in cleaned and cleaned["steps"] == [{"action": "open", "url": "https://example.org/legislation"}]

    def problem(**changes):
        return validate_routine({**ROUTINE, **changes})[1]

    assert "action must be one of" in problem(steps=[{"action": "eval", "code": "x"}])
    assert "starts by opening" in problem(steps=ROUTINE["steps"][1:])
    assert "https://" in problem(steps=[{"action": "open", "url": "file:///etc/passwd"}])
    assert "https://" in problem(steps=[{"action": "open", "url": "javascript:alert(1)"}])
    assert "{month}" in problem(steps=[ROUTINE["steps"][0], {"action": "fill", "label": "Month", "value": "{month}"}])
    assert "selector or label" in problem(steps=[ROUTINE["steps"][0], {"action": "click"}])
    assert "rows" in problem(steps=[ROUTINE["steps"][0], {"action": "collect"}])
    assert "Input names" in problem(inputs=[{"name": "bad name"}])
    assert "named twice" in problem(inputs=[{"name": "a"}, {"name": "A"}])
    assert "name" in problem(name="")
    assert "at most 60" in problem(steps=[ROUTINE["steps"][0]] * 61)
    # An address may come from an input's default.
    assert validate_routine({**ROUTINE, "inputs": [{"name": "site", "default": "https://example.org"}],
                             "steps": [{"action": "open", "url": "{site}/list"}]})[1] is None


def test_run_values_use_the_defaults_and_refuse_unknown_inputs():
    routine = validate_routine(ROUTINE)[0]
    assert run_values(routine, None) == ({"category": "Corporate Tax"}, None)
    assert run_values(routine, {"CATEGORY": " Excise Tax "}) == ({"category": "Excise Tax"}, None)
    assert "no input named month" in run_values(routine, {"month": "May"})[1]
    assert "one line" in run_values(routine, {"category": "a\nb"})[1]
    assert "Give a value for category" in run_values(routine, {"category": " "})[1]


def test_messages_name_the_routine_and_its_inputs(store):
    item = saved()
    other = saved({**ROUTINE, "name": "Monthly report", "inputs": [{"name": "month"}, {"name": "year", "default": "2026"}],
                    "steps": [{"action": "open", "url": "https://example.org/reports"},
                              {"action": "choose", "label": "Month", "value": "{month}"},
                              {"action": "fill", "label": "Year", "value": "{year}"}]})
    routines = [item, other]

    asked = parse_request('Run "Legislation PDFs" with category = Excise Tax', {}, routines)
    assert asked["routine"] is item and asked["inputs"] == {"category": "Excise Tax"}
    asked = parse_request("run the routine legislation pdfs with category: \"Value Added Tax\", folder = vat/2026", {}, routines)
    assert asked["routine"] is item and asked["inputs"] == {"category": "Value Added Tax"} and asked["folder"] == "vat/2026"
    asked = parse_request("Run Monthly report with month = March and year = 2025.", {}, routines)
    assert asked["routine"] is other and asked["inputs"] == {"month": "March", "year": "2025"}
    asked = parse_request("Please download with the Monthly report routine, month=May", {}, routines)
    assert asked["routine"] is other and asked["inputs"] == {"month": "May"}
    asked = parse_request('Run "Nothing like it"', {}, routines)
    assert asked["routine"] is None and asked["asked"] == "Nothing like it"
    # Anything else is a request in plain words; a routine it names rides along for an older FlowDesk.
    assert parse_request("hello there", {}, routines)["prompt"] == "hello there"
    asked = parse_request("Open https://example.org/legislation and use Legislation PDFs for category = VAT", {}, routines)
    assert asked["prompt"].startswith("Open https://") and asked["routine"] is item and asked["inputs"] == {"category": "VAT"}
    assert parse_request("", {}, routines) == {}
    assert parse_request("", {"prompt": " Get the PDFs "}, routines) == {"prompt": "Get the PDFs", "folder": None, "name": None}
    asked = parse_request("", {"routine": "legislation pdfs", "inputs": {"category": "VAT"}, "folder": "x"}, routines)
    assert asked == {"routine": item, "asked": "legislation pdfs", "inputs": {"category": "VAT"}, "folder": "x"}
    assert parse_request("Learn: open https://example.org and download the PDFs", {}, routines) == {
        "learn": "open https://example.org and download the PDFs", "name": None}
    assert parse_request("x", {"learn": "do it", "name": "Mine"}, routines) == {"learn": "do it", "name": "Mine"}
    # Only the routine's own inputs are read; a URL's colon is not one.
    assert parse_inputs("open https://example.org; category = Excise", ["category"]) == {"category": "Excise"}


# ---- the admin API -------------------------------------------------------------------------


def test_routines_need_the_admin_token_and_are_added_edited_approved_and_deleted(tmp_path):
    client = TestClient(app)
    assert client.get("/flowdesk/routines").status_code == 401
    assert client.post("/flowdesk/routines", json=ROUTINE, headers={"Authorization": "Bearer wrong"}).status_code == 401

    created = client.post("/flowdesk/routines", json=ROUTINE, headers=ADMIN)
    assert created.status_code == 201, created.text
    item = created.json()
    assert item["approved"] is True and item["source"] == "admin"
    assert item["stepsInWords"][1] == 'Choose {category} in "Category"'
    assert client.post("/flowdesk/routines", json=ROUTINE, headers=ADMIN).status_code == 409  # same name
    assert "action" in client.post("/flowdesk/routines", json={**ROUTINE, "name": "x", "steps": [{"action": "eval"}]},
                                   headers=ADMIN).json()["error"]

    edited = client.put(f"/flowdesk/routines/{item['id']}", json={**ROUTINE, "description": "Changed", "approved": False},
                        headers=ADMIN).json()
    assert edited["description"] == "Changed" and edited["approved"] is False
    assert client.put(f"/flowdesk/routines/{item['id']}", json={"approved": True}, headers=ADMIN).json()["approved"] is True
    assert client.put("/flowdesk/routines/nope", json={"approved": True}, headers=ADMIN).status_code == 404

    # Kept in a file beside the paired computers.
    with open(tmp_path / "web-routines.json", encoding="utf-8") as f:
        assert json.load(f)[0]["name"] == "Legislation PDFs"
    assert client.delete(f"/flowdesk/routines/{item['id']}", headers=ADMIN).status_code == 204
    assert client.get("/flowdesk/routines", headers=ADMIN).json() == []


async def test_the_admin_page_tries_a_routine_on_a_computer_and_reads_how_it_went(store, broker):
    device, _, flowdesk = await computer(store, broker)
    item = saved()
    async with http(Authorization="Bearer admin-secret") as client:
        started = await client.post(f"/flowdesk/routines/{item.id}/run",
                                    json={"deviceId": device.id, "inputs": {"category": "Excise Tax"}, "folder": "excise"})
        assert started.status_code == 202, started.text
        run_id = started.json()["runId"]
        for _ in range(50):
            state = (await client.get(f"/flowdesk/routines/runs/{run_id}")).json()
            if state["state"] == "done":
                break
            await asyncio.sleep(0.02)
        assert state["state"] == "done"
        assert state["result"]["outcome"] == "succeeded" and len(state["result"]["files"]) == 3
        assert state["result"]["durationSeconds"] == 3.5 and state["result"]["modelCalls"] == 0
        assert (await client.get("/flowdesk/routines/runs/unknown")).status_code == 404
        assert (await client.post(f"/flowdesk/routines/{item.id}/run", json={"deviceId": "nope"})).status_code == 400

    [run] = flowdesk.runs
    assert run["routine"]["name"] == "Legislation PDFs" and run["inputs"] == {"category": "Excise Tax"}
    assert run["folder"] == "excise" and "llm" not in run  # a run needs no model
    last = routines_module.get_routine_store().get(item.id).last_run
    assert last["outcome"] == "succeeded" and last["files"] == 3 and last["computer"] == "Front desk"


async def test_a_learned_routine_waits_for_approval_when_auto_save_is_off(store, broker, monkeypatch):
    monkeypatch.setenv("FLOWDESK_ROUTINE_AUTO_SAVE", "false")
    device, key, flowdesk = await computer(store, broker)
    async with http(Authorization="Bearer admin-secret") as client:
        started = await client.post("/flowdesk/routines/learn", json={
            "deviceId": device.id, "name": "Excise list", "instructions": "Open https://example.org/legislation, choose Excise Tax, search and download the PDFs"})
        assert started.status_code == 202, started.text
        run_id = started.json()["runId"]
        for _ in range(50):
            state = (await client.get(f"/flowdesk/routines/runs/{run_id}")).json()
            if state["state"] == "done":
                break
            await asyncio.sleep(0.02)
    result = state["result"]
    assert result["outcome"] == "succeeded" and result["modelCalls"] == 7
    [run] = flowdesk.runs
    assert run["learn"].startswith("Open https://example.org") and run["name"] == "Excise list"
    assert run["llm"]["apiKey"] == "test-api-key"  # learning uses the model set on the server, on the computer

    learned = routines_module.get_routine_store().get(result["learnedRoutineId"])
    assert learned.approved is False and learned.source == "learned" and learned.computer == "Front desk"
    assert learned.instructions.startswith("Open https://example.org")

    # Pending routines do not run from A2A.
    text, data = await ask(key, 'Run "Excise list"')
    assert "waits for approval" in text and data["outcome"] == "failed"
    assert len(flowdesk.runs) == 1

    # A second routine learned with the same name gets a number.
    async with http(Authorization="Bearer admin-secret") as client:
        run_id = (await client.post("/flowdesk/routines/learn", json={"deviceId": device.id, "instructions": "again"})).json()["runId"]
    result = await routines_module.wait_run(run_id)
    assert result["learnedRoutineName"] == "Excise list (2)"


async def test_learned_steps_that_break_the_rules_are_not_kept(store, broker):
    device, _, _ = await computer(store, broker, learned={**LEARNED, "steps": [{"action": "open", "url": "file:///etc/passwd"}]})
    run_id = await routines_module.start_run(device.id, learn="do it")
    result = await routines_module.wait_run(run_id)
    assert result["outcome"] == "failed" and "cannot be kept" in result["message"]
    assert routines_module.get_routine_store().list() == []


async def test_learning_needs_a_model(store, broker, monkeypatch):
    device, _, _ = await computer(store, broker)
    monkeypatch.delenv("FLOWDESK_LLM_API_KEY")
    from flowdesk_server import config as config_module
    config_module.get_config.cache_clear()
    with pytest.raises(routines_module.RunRefused, match="needs the model"):
        await routines_module.start_run(device.id, learn="do it")


async def test_a_computer_only_answers_its_own_runs_once(store, broker):
    device, _, flowdesk = await computer(store, broker, answer=False)
    other, _ = store.pair("Other")
    item = saved()
    run_id = await routines_module.start_run(device.id, routine=item)
    intruder = FakeFlowDesk(broker, other)
    await intruder.send({"type": p.ROUTINE_RESULT, "routineResult": {"runId": run_id, "outcome": "succeeded", "message": "fake",
                                                                       "learned": LEARNED}})
    assert (await routines_module.check_run(run_id))["state"] == "running"
    assert routines_module.get_routine_store().list() == [item]  # nothing learned from another computer
    for message in ("first", "second"):
        await flowdesk.send({"type": p.ROUTINE_RESULT, "routineResult": {"runId": run_id, "outcome": "succeeded", "message": message}})
    state = await routines_module.check_run(run_id)
    assert state["result"]["message"] == "first"


# ---- the A2A agent -------------------------------------------------------------------------


def test_the_routines_card_lists_the_approved_routines(store):
    saved()
    saved({**ROUTINE, "name": "Not yet"}, approved=False)
    client = TestClient(app, base_url="https://agents.example.com")
    card = client.get("/flowdesk/a2a/routines/.well-known/agent-card.json").json()
    assert card == client.get("/flowdesk/a2a/routines/.well-known/agent.json").json()
    assert card["name"] == "FlowDesk web routines"
    assert [s["id"] for s in card["skills"]] == ["web-routine"] and card["skills"][0]["name"] == "Run a web routine"
    assert '"Legislation PDFs"' in card["description"] and 'category (default "Corporate Tax")' in card["description"]
    assert "Not yet" not in card["description"]
    assert [i["url"] for i in card["supportedInterfaces"]] == ["https://agents.example.com/flowdesk/a2a/routines"] * 2
    # The other agents' cards are unchanged.
    assert client.get("/flowdesk/a2a/.well-known/agent-card.json").json()["name"] == "FlowDesk"
    assert client.get("/flowdesk/a2a/search/.well-known/agent-card.json").json()["name"] == "FlowDesk web search"


async def test_a2a_runs_an_approved_routine_on_the_keys_computer(store, broker):
    _, key, flowdesk = await computer(store, broker)
    saved()
    text, data = await ask(key, 'Run "Legislation PDFs" with category = Excise Tax')
    assert text.startswith("Saved 2 files to C:\\Users\\me\\Downloads\\FlowDesk\\Excise Tax")
    assert "- Law-3.pdf: already there" in text
    assert data["outcome"] == "succeeded" and data["folder"].endswith("Excise Tax")
    assert [f["status"] for f in data["files"]] == ["saved", "saved", "alreadyThere"]
    assert data["modelCalls"] == 0 and data["durationSeconds"] == 3.5 and data["runId"]
    [run] = flowdesk.runs
    assert run["inputs"] == {"category": "Excise Tax"} and "llm" not in run

    # Streaming, and a data part instead of text.
    text, data = await ask(key, "", streaming=True, routine="legislation pdfs", inputs={"category": "VAT"}, folder="vat")
    assert data["outcome"] == "succeeded" and flowdesk.runs[-1]["folder"] == "vat"
    assert flowdesk.runs[-1]["inputs"] == {"category": "VAT"}


async def test_a2a_says_what_it_can_run_when_the_message_names_nothing_it_knows(store, broker):
    _, key, flowdesk = await computer(store, broker)
    saved()
    text, data = await ask(key, "", nothing=True)
    assert "Say what FlowDesk should do" in text and '"Legislation PDFs"' in text
    text, data = await ask(key, 'Run "Payroll export"')
    assert 'no web routine named "Payroll export"' in text and data["outcome"] == "failed"
    text, data = await ask(key, 'Run "Legislation PDFs" with category = ""')
    assert "Give a value for category" in text
    assert flowdesk.runs == []


async def test_a2a_learns_a_routine_and_saves_it(store, broker):
    _, key, flowdesk = await computer(store, broker)
    text, data = await ask(key, "Learn: open https://example.org/legislation, choose Excise Tax, search and download the PDFs")
    assert 'saved as the routine "Excise list": next time FlowDesk runs them without the model' in text
    assert data["learnedRoutineId"] and data["modelCalls"] == 7 and data["learnedRoutineApproved"] is True
    assert routines_module.get_routine_store().get(data["learnedRoutineId"]).approved
    assert flowdesk.runs[0]["learn"].startswith("open https://example.org")


async def test_a2a_needs_the_key_and_a_flowdesk_that_runs_routines(store, broker):
    async with http() as client:
        r = await client.post(URL, json={"jsonrpc": "2.0", "id": 1, "method": "message/send", "params": {}})
    assert r.status_code == 401

    _, key, flowdesk = await computer(store, broker, features=(p.FEATURE_WEB_SEARCH,))
    saved()
    text, data = await ask(key, 'Run "Legislation PDFs"')
    assert "cannot run web routines" in text and data["outcome"] == "failed"
    assert flowdesk.runs == []


async def test_an_offline_computer_is_reported(store, broker):
    device, _ = store.pair("Back office")
    _, key = store.create_a2a_key(device.id)
    saved()
    text, data = await ask(key, 'Run "Legislation PDFs"')
    assert "not connected" in text and data["outcome"] == "failed"


async def test_a_computer_that_disconnects_during_a_run_is_reported(store, broker, monkeypatch):
    monkeypatch.setattr(routines_module, "OFFLINE_GRACE_SECONDS", 0.0)
    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.05)
    device, key, flowdesk = await computer(store, broker, answer=False)
    item = saved()
    run_id = await routines_module.start_run(device.id, routine=item)
    await flowdesk.connect()  # FlowDesk restarted: its new connection began after the run was sent
    await asyncio.sleep(0.01)
    assert (await routines_module.check_run(run_id))["state"] == "running"
    await asyncio.sleep(0.01)
    result = await routines_module.wait_run(run_id)
    assert result["outcome"] == "failed" and "disconnected" in result["message"]
    assert get_device_store().get(device.id) is not None


# ---- requests in plain words ---------------------------------------------------------------

PROMPTS = (p.FEATURE_WEB_SEARCH, p.FEATURE_WEB_ROUTINES, p.FEATURE_WEB_ROUTINE_PROMPTS)


def test_candidates_are_the_approved_routines_of_the_sites_a_request_names(store):
    item = saved()
    other = saved({**ROUTINE, "name": "Other site", "steps": [{"action": "open", "url": "https://www.other.example/x"}]})
    saved({**ROUTINE, "name": "Pending"}, approved=False)
    routines = routines_module.get_routine_store().list()
    assert routines_module.candidates_for("Open https://example.org/legislation and get the PDFs", routines) == [item]
    assert routines_module.candidates_for("go to https://other.example/page", routines) == [other]
    assert routines_module.candidates_for("https://unknown.example/", routines) == []
    assert set(r.name for r in routines_module.candidates_for("get the legislation PDFs", routines)) == {item.name, other.name}


async def test_a_request_in_plain_words_goes_to_flowdesk_with_the_saved_routines_of_that_site(store, broker):
    _, key, flowdesk = await computer(store, broker, features=PROMPTS, progress=["Checking the saved routines…", "4. Collect: 21 links"],
                                      prompt_result=lambda run: {
        "outcome": "succeeded", "message": '"Legislation PDFs" finished: 21 file(s) saved.', "used": "Legislation PDFs",
        "usedInputs": {"category": "Excise Tax"}, "modelCalls": 1, "log": ["1. Open", "4. Collect"],
        "files": [{"name": "Law-1.pdf", "url": "https://example.org/files/Law-1.pdf", "status": "saved"}]})
    item = saved()
    saved({**ROUTINE, "name": "Elsewhere", "steps": [{"action": "open", "url": "https://elsewhere.example/"}]})
    prompt = "Open https://example.org/legislation, select the category Excise Tax, click search and download the PDF files"
    text, data = await ask(key, prompt)
    [run] = flowdesk.runs
    assert run["prompt"] == prompt and run["llm"]["apiKey"] == "test-api-key"
    assert [c["name"] for c in run["candidates"]] == ["Legislation PDFs"]  # only the routines of that site
    assert data["outcome"] == "succeeded" and data["usedRoutine"] == "Legislation PDFs" and data["modelCalls"] == 1
    assert 'Ran the saved routine "Legislation PDFs" with category = Excise Tax: 1 model call picked it, and its steps ran without the model.' in text
    assert "What FlowDesk did:\n- 1. Open" in text
    assert routines_module.get_routine_store().get(item.id).last_run["outcome"] == "succeeded"


async def test_a_stream_shows_each_step_and_ends_completed(store, broker):
    _, key, flowdesk = await computer(store, broker, features=PROMPTS, progress=["Opened https://example.org/legislation",
                                                                                   "Chose \"Excise Tax\" in \"Category\""])
    events = await stream(key, "Open https://example.org/legislation, choose Excise Tax and download the PDFs")
    assert events[0].task.status.state == pb.TaskState.TASK_STATE_WORKING
    working = [get_text_parts(e.status_update.status.message.parts)[0] for e in events[1:-1] if e.HasField("status_update")]
    assert working == ["Opened https://example.org/legislation", "Chose \"Excise Tax\" in \"Category\""]
    assert events[-1].status_update.status.state == pb.TaskState.TASK_STATE_COMPLETED
    [artifact] = [e.artifact_update.artifact for e in events if e.HasField("artifact_update")]
    data = get_data_parts(artifact.parts)[-1]
    assert data["learnedRoutineName"] == "Excise list" and data["learnedRoutineApproved"] is True
    assert routines_module.get_routine_store().find("Excise list").approved  # saved for next time
    # The task can be read afterwards.
    client = await create_client(URL, client_config=ClientConfig(httpx_client=http(key)))
    try:
        task = await client.get_task(pb.GetTaskRequest(id=events[0].task.id))
    finally:
        await client.close()
    assert task.status.state == pb.TaskState.TASK_STATE_COMPLETED and task.artifacts[0].name == "result"


async def test_a_learned_routine_that_replaces_a_failed_one_updates_it(store, broker):
    item = saved()
    _, key, _ = await computer(store, broker, features=PROMPTS, prompt_result=lambda run: {
        "outcome": "succeeded", "message": "Done again.", "used": "Legislation PDFs", "replaces": True,
        "learned": {**LEARNED, "name": "whatever the model called it"}, "modelCalls": 8})
    text, data = await ask(key, "Open https://example.org/legislation and download the Excise Tax PDFs")
    assert 'The routine "Legislation PDFs" now has these new steps.' in text
    routines = routines_module.get_routine_store().list()
    assert [r.name for r in routines] == ["Legislation PDFs"] and routines[0].id == item.id
    assert routines[0].steps[2] == {"action": "click", "label": "Search"}  # the learned steps


async def test_a_saved_routine_that_failed_and_could_not_be_learned_again_is_not_said_to_have_run(store, broker):
    item = saved()
    _, key, _ = await computer(store, broker, features=PROMPTS, prompt_result=lambda run: {
        "outcome": "failed", "used": "Legislation PDFs", "usedInputs": {"category": "Excise Tax"}, "modelCalls": 7,
        "message": 'The saved routine "Legislation PDFs" did not work this time (step 4), so FlowDesk did it again with the '
                   "model. The model said it was done, but nothing was collected or downloaded."})
    text, data = await ask(key, "Open https://example.org/legislation and download the Excise Tax PDFs")
    assert data["outcome"] == "failed" and "did not work this time" in text and "Ran the saved routine" not in text
    assert [r.id for r in routines_module.get_routine_store().list()] == [item.id]  # kept as it was


async def test_a_run_that_found_nothing_keeps_no_routine(store, broker):
    _, key, _ = await computer(store, broker, features=PROMPTS, prompt_result=lambda run: {
        "outcome": "failed", "message": 'Step 4 could not be done: the list was not found on the page.', "failedStep": 4})
    events = await stream(key, "Open https://example.org/legislation and download the PDFs")
    assert events[-1].status_update.status.state == pb.TaskState.TASK_STATE_FAILED
    assert "the list was not found" in get_text_parts(events[-1].status_update.status.message.parts)[0]
    assert routines_module.get_routine_store().list() == []


async def test_an_older_flowdesk_learns_a_request_in_plain_words(store, broker):
    _, key, flowdesk = await computer(store, broker)  # no webRoutinePrompts
    saved()
    text, data = await ask(key, "Open https://example.org/legislation, choose Excise Tax and download the PDFs")
    [run] = flowdesk.runs
    assert run["learn"].startswith("Open https://example.org") and "prompt" not in run and "candidates" not in run
    # A message naming a routine, with its inputs written out, still runs it there, as before.
    await ask(key, "Please download with the Legislation PDFs routine, category = VAT")
    assert flowdesk.runs[-1]["routine"]["name"] == "Legislation PDFs" and flowdesk.runs[-1]["inputs"] == {"category": "VAT"}


async def test_stop_ends_the_running_routine(store, broker, monkeypatch):
    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.05)
    _, key, flowdesk = await computer(store, broker, features=PROMPTS, delay=30)
    item = saved()
    run_id = await routines_module.start_run(flowdesk.device.id, routine=item)
    text, data = await ask(key, "stop")
    assert "Stopping" in text and data["runId"] == run_id and flowdesk.cancelled == [run_id]
    result = await routines_module.wait_run(run_id)
    assert result["outcome"] == "cancelled"
    text, _ = await ask(key, "stop")
    assert "not running a web routine" in text


async def test_cancel_task_stops_a_streamed_run(store, broker, monkeypatch):
    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.05)
    _, key, flowdesk = await computer(store, broker, features=PROMPTS, delay=30)
    run_id = await routines_module.start_run(flowdesk.device.id, prompt="Open https://example.org/ and get the PDFs")
    client = await create_client(URL, client_config=ClientConfig(httpx_client=http(key)))
    try:
        task = await client.cancel_task(pb.CancelTaskRequest(id=run_id))
        assert task.status.state == pb.TaskState.TASK_STATE_CANCELED and flowdesk.cancelled == [run_id]
        with pytest.raises(Exception):
            await client.cancel_task(pb.CancelTaskRequest(id=run_id))  # it has ended
        _, other_key = store.create_a2a_key(store.pair("Other")[0].id)
    finally:
        await client.close()
    other = await create_client(URL, client_config=ClientConfig(httpx_client=http(other_key)))
    try:
        with pytest.raises(Exception):
            await other.get_task(pb.GetTaskRequest(id=run_id))  # another computer's key does not reach it
    finally:
        await other.close()


async def test_progress_from_another_computer_is_ignored(store, broker):
    device, _, flowdesk = await computer(store, broker, answer=False)
    other, _ = store.pair("Other")
    run_id = await routines_module.start_run(device.id, routine=saved())
    await FakeFlowDesk(broker, other).send({"type": p.ROUTINE_PROGRESS, "routineProgress": {"runId": run_id, "text": "fake"}})
    await flowdesk.send({"type": p.ROUTINE_PROGRESS, "routineProgress": {"runId": run_id, "text": "1. Open"}})
    state = await routines_module.check_run(run_id)
    assert state == {"state": "running", "progress": ["1. Open"]}


async def test_a_blocking_caller_hears_it_is_still_going_and_gets_the_result_next_time(store, broker, monkeypatch):
    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.05)
    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "1")
    _, key, flowdesk = await computer(store, broker, features=PROMPTS, delay=1.5, progress=["Opened https://example.org/"])
    text, data = await ask(key, "Open https://example.org/ and download the PDFs")
    assert text.startswith("FlowDesk is still working on it. Its latest steps:\n- Opened https://example.org/")
    assert data["state"] == "working"
    text, data = await ask(key, "status")
    assert data["outcome"] == "succeeded" and text.startswith("Learned it.") and len(flowdesk.runs) == 1
    # Delivered: the next message is a new request.
    await ask(key, "Open https://example.org/ and download the PDFs")
    assert len(flowdesk.runs) == 2
