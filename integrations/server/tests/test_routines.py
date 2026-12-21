"""Web work in plain words at /flowdesk/a2a/routines: learned with the model the first time a request is made, then
known again by its words (with the same or other values) and replayed without the model; the store and its rules, the
admin list with Forget, and what FlowDesk sends back, against a simulated FlowDesk."""

import asyncio
import json

import httpx
import pytest
from starlette.testclient import TestClient

from flowdesk_server import protocol as p
from flowdesk_server import routines as routines_module
from flowdesk_server.routines import (describe_step, learned_for, match_request, parse_folder, parse_request, request_template,
                                      result_text, run_values, validate_routine)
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
    "name": "Document PDFs",
    "description": "Downloads the PDFs of one category from the example document library page.",
    "inputs": [{"name": "category", "default": "Reports", "label": "Category"}],
    "steps": [
        {"action": "open", "url": "https://example.org/documents"},
        {"action": "choose", "target": "#category", "label": "Category", "value": "{category}"},
        {"action": "click", "target": "#search", "label": "Search"},
        {"action": "collect", "target": "div.results > div.row", "where": "{category}", "fileTypes": ["pdf"]},
        {"action": "download"},
    ],
}

LEARNED = {
    "name": "Manuals list",
    "description": "Choose Manuals, search, download the PDFs.",
    "inputs": [{"name": "category", "default": "Manuals", "label": "Category"}],
    "steps": [
        {"action": "open", "url": "https://example.org/documents"},
        {"action": "choose", "target": "#category", "value": "{category}"},
        {"action": "click", "label": "Search"},
        {"action": "collect", "target": "div.results > div.row", "fileTypes": ["pdf"]},
        {"action": "download"},
    ],
}


class RoutineFlowDesk(FakeFlowDesk):
    """A FlowDesk that runs web routines: answers routine.start with routine.result (after `delay` seconds)."""

    def __init__(self, *args, features=(p.FEATURE_WEB_SEARCH, p.FEATURE_WEB_ROUTINES, p.FEATURE_WEB_ROUTINE_PROMPTS),
                 delay: float = 0.0, answer: bool = True, learned: dict | None = None, progress=(), prompt_result=None,
                 answer_cancel: bool = True, **kwargs):
        super().__init__(*args, **kwargs)
        self.status = {"features": list(features), **self.status}
        self.delay, self.answer, self.learned = delay, answer, learned
        self.progress, self.answer_cancel = list(progress), answer_cancel
        self.prompt_result = prompt_result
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
        if self.prompt_result is not None:
            result = {"runId": run["runId"], **self.prompt_result(run)}
        elif run.get("routine"):  # a request done before: its learned steps, replayed without the model
            category = {i["name"]: i.get("default") for i in run["routine"]["inputs"]} | (run.get("inputs") or {})
            category = category.get("category", "")
            result = {"runId": run["runId"], "outcome": "succeeded", "used": run["routine"]["name"],
                      "usedInputs": {"category": category},
                      "message": f"Saved 2 files to C:\\Users\\me\\Downloads\\FlowDesk\\{category} (1 already there).",
                      "folder": f"C:\\Users\\me\\Downloads\\FlowDesk\\{category}", "modelCalls": 0,
                      "duration": "00:00:03.5000000", "log": ["1. open", "2. choose", "3. click", "4. collect: 3 links"],
                      "files": [{"name": "Report-1.pdf", "url": "https://example.org/files/Report-1.pdf", "status": "saved", "bytes": 1200},
                                {"name": "Report-2.pdf", "url": "https://example.org/files/Report-2.pdf", "status": "saved", "bytes": 900},
                                {"name": "Report-3.pdf", "url": "https://example.org/files/Report-3.pdf", "status": "alreadyThere", "bytes": 800}],
                      "links": [{"url": "https://example.org/files/Report-1.pdf", "title": "Report 1"}]}
        else:  # a new request (or an older FlowDesk's learning run): done with the model, and its steps returned
            result = {"runId": run["runId"], "outcome": "succeeded", "message": "Learned it.",
                      "learned": self.learned or LEARNED, "modelCalls": 6, "duration": "00:01:05.0000000",
                      "log": ["Opened https://example.org/documents", "Chose \"Manuals\" in \"Category\""],
                      "files": [{"name": "A.pdf", "url": "https://example.org/a.pdf", "status": "saved"}]}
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


FIRST = "Open https://example.org/documents, choose Manuals as the category, click Search and download the PDF files"


def saved(routine=LEARNED, request=FIRST):
    """Steps learned earlier, from `request`."""
    cleaned, error = validate_routine(routine)
    assert error is None
    item, error = routines_module.get_routine_store().add(cleaned, instructions=request, computer="Front desk", rename=True)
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
    assert "script" not in cleaned and cleaned["steps"] == [{"action": "open", "url": "https://example.org/documents"}]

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


def test_a_list_of_results_keeps_each_rows_main_link_and_the_answer_lists_the_links():
    steps = [ROUTINE["steps"][0], {"action": "collect", "target": "ol > li", "mainLink": True}]
    cleaned, error = validate_routine({**ROUTINE, "inputs": [], "steps": steps})
    assert error is None and cleaned["steps"][1] == {"action": "collect", "target": "ol > li", "mainLink": True}
    assert describe_step(cleaned["steps"][1]) == "Collect the main link of each row in the list, on every page"
    assert "mainLink" not in validate_routine({**ROUTINE, "inputs": [], "steps": [steps[0], {**steps[1], "mainLink": False}]})[0]["steps"][1]
    assert "true or false" in validate_routine({**ROUTINE, "inputs": [], "steps": [steps[0], {**steps[1], "mainLink": "yes"}]})[1]

    links = [{"url": f"https://example.org/item/{n}", "title": f"Item  {n}"} for n in range(1, 56)]
    text = result_text({"outcome": "succeeded", "message": "Done.", "folder": "/home/me/FlowDesk/Items", "links": links})
    assert "Links found: 55" in text
    assert "- Item 1: https://example.org/item/1" in text and "- Item 50: https://example.org/item/50" in text
    assert "item/51" not in text and "…and 5 more (all are in the data part)." in text
    assert "- https://example.org/x" in result_text({"outcome": "succeeded", "links": [{"url": "https://example.org/x"}]})
    # With files, the files are listed and not the links they came from.
    files = result_text({"outcome": "succeeded", "files": [{"name": "A.pdf", "status": "saved"}], "links": links})
    assert "A.pdf" in files and "Links found" not in files


def test_run_values_use_the_defaults_and_refuse_unknown_inputs():
    routine = validate_routine(ROUTINE)[0]
    assert run_values(routine, None) == ({"category": "Reports"}, None)
    assert run_values(routine, {"CATEGORY": " Manuals "}) == ({"category": "Manuals"}, None)
    assert "no input named month" in run_values(routine, {"month": "May"})[1]
    assert "one line" in run_values(routine, {"category": "a\nb"})[1]
    assert "Give a value for category" in run_values(routine, {"category": " "})[1]


# ---- knowing a request again ----------------------------------------------------------------

INPUTS = [{"name": "category", "default": "Manuals"}]


def test_a_request_is_known_again_by_its_words_with_its_values_free():
    template = request_template(FIRST, INPUTS)
    assert template[1] == ("input", "category")
    assert match_request(FIRST, template) == {"category": "Manuals"}
    # Another value; case, spacing and the punctuation around words do not matter; the value is kept as written.
    assert match_request("open https://example.org/documents  choose \"Annual Reviews\" as the category, click search "
                         "and download the pdf files.", template) == {"category": "Annual Reviews"}
    assert match_request(FIRST.replace("Manuals", "Q1 (draft), v2"), template) == {"category": "Q1 (draft), v2"}
    # Another request is not this one: more or other words, another address, or a "value" that is a sentence.
    assert match_request(FIRST + " and email them", template) is None
    assert match_request(FIRST.replace("example.org/documents", "example.org/other"), template) is None
    assert match_request(FIRST.replace("Manuals", "Manuals, then fill the form with my details and more"), template) is None
    assert match_request(FIRST.replace("choose Manuals", "choose"), template) is None
    assert match_request(FIRST.replace("Manuals", "two\nlines"), template) is None
    assert match_request("", template) is None


def test_values_said_twice_must_agree_and_side_by_side_inputs_only_match_word_for_word():
    request = "Open https://example.org/list, choose Manuals and keep only the Manuals rows"
    template = request_template(request, INPUTS)
    assert [k for k, _ in template] == ["words", "input", "words", "input", "words"]
    assert match_request(request.replace("Manuals", "Policies"), template) == {"category": "Policies"}
    assert match_request("Open https://example.org/list, choose Policies and keep only the Manuals rows", template) is None
    # The longer value wins where two overlap.
    template = request_template("choose Annual Reports now", [{"name": "a", "default": "Reports"},
                                                             {"name": "b", "default": "Annual Reports"}])
    assert template == [("words", ["choose"]), ("input", "b"), ("words", ["now"])]
    # Two values side by side could be split anywhere: the request is then only known word for word.
    template = request_template("choose March 2025", [{"name": "month", "default": "March"}, {"name": "year", "default": "2025"}])
    assert template == [("words", ["choose", "march", "2025"])]
    assert match_request("Choose March 2025.", template) == {} and match_request("choose April 2026", template) is None
    # An input whose value the request never said stays as learned.
    assert request_template("get the files", [{"name": "x", "default": "Reports"}]) == [("words", ["get", "the", "files"])]


def test_the_closest_and_then_the_latest_learned_request_wins(store):
    general = saved(request="Open https://example.org/documents, choose Manuals as the category and download the PDF files")
    exact = saved({**LEARNED, "inputs": [{"name": "category", "default": "Policies"}]},
                  request="Open https://example.org/documents, choose Policies as the category and download the PDF files")
    store_ = routines_module.get_routine_store()
    store_.record_run(general.id, {"at": "2998-01-01T00:00:00+00:00", "outcome": "succeeded"})
    asked = "Open https://example.org/documents, choose Policies as the category and download the PDF files"
    # Both know it; the one learned with these very values wins, even though the other was used later.
    assert learned_for(asked, store_.list()) == (store_.get(exact.id), {"category": "Policies"})
    # Other values: the same words, so the one used last wins.
    found, values = learned_for(asked.replace("Policies", "Forms"), store_.list())
    assert found.id == general.id and values == {"category": "Forms"}
    store_.record_run(exact.id, {"at": "2999-01-01T00:00:00+00:00", "outcome": "succeeded"})
    assert learned_for(asked.replace("Policies", "Forms"), store_.list())[0].id == exact.id
    # A request with a word more is another request: only steps learned from it know it.
    closer = saved(request="Open https://example.org/documents, choose Manuals as the category and download the PDF files now")
    assert learned_for(asked.replace("files", "files now"), store_.list())[0].id == closer.id
    routines = store_.list()
    assert learned_for("Open https://example.org/documents and do something else", routines) == (None, {})
    # Steps kept without the request they came from (added by hand in earlier versions) are never matched.
    routines_module.get_routine_store().add(validate_routine({**LEARNED, "name": "By hand"})[0], source="admin")
    assert learned_for("By hand", routines_module.get_routine_store().list()) == (None, {})


def test_messages_are_requests_in_plain_words():
    assert parse_request("hello there", {}) == {"prompt": "hello there", "folder": None, "name": None}
    assert parse_request("", {}) == {}
    assert parse_request("", {"prompt": " Get the PDFs ", "folder": "x", "name": "Mine"}) == {
        "prompt": "Get the PDFs", "folder": "x", "name": "Mine"}
    assert parse_request("x", {"learn": "do it"})["prompt"] == "do it"  # a data part from earlier versions
    assert parse_request("Open https://example.org and get the PDFs, folder = reports/2026", {})["folder"] == "reports/2026"
    assert parse_folder('Get them, folder: "My files"; then stop') == "My files"
    assert parse_folder("open https://example.org:8080/folder/list") is None


# ---- learned once, then replayed ------------------------------------------------------------


async def test_the_first_request_is_learned_and_the_next_ones_run_without_the_model(store, broker):
    _, key, flowdesk = await computer(store, broker)
    text, data = await ask(key, FIRST)
    [run] = flowdesk.runs
    assert run["prompt"] == FIRST and run["llm"]["apiKey"] == "test-api-key"
    assert "routine" not in run and run["candidates"] == []
    assert data["outcome"] == "succeeded" and data["modelCalls"] == 6 and data["learnedRoutineName"] == "Manuals list"
    assert "the next request like this runs them without the model" in text
    [kept] = routines_module.get_routine_store().list()
    assert kept.instructions == FIRST and kept.computer == "Front desk" and kept.last_run["outcome"] == "succeeded"

    # The same request with another category: the steps learned, with that value, and no model call.
    text, data = await ask(key, FIRST.replace("Manuals", "Annual Policies"))
    run = flowdesk.runs[-1]
    assert run["routine"]["name"] == "Manuals list" and run["inputs"] == {"category": "Annual Policies"}
    assert run["candidates"] == [run["routine"]]  # for a FlowDesk that picks among candidates
    assert data["usedRoutine"] == "Manuals list" and data["modelCalls"] == 0 and "learnedRoutineName" not in data
    assert "Ran the steps FlowDesk learned the first time this was asked (with category = Annual Policies), without the model." in text
    assert text.startswith("Saved 2 files to C:\\Users\\me\\Downloads\\FlowDesk\\Annual Policies")
    assert "- Report-3.pdf: already there" in text and [f["status"] for f in data["files"]] == ["saved", "saved", "alreadyThere"]
    assert len(routines_module.get_routine_store().list()) == 1

    # Streamed, from another computer: the learned steps are shared by all the paired computers.
    _, other_key, other = await computer(store, broker)
    text, data = await ask(other_key, FIRST, streaming=True)
    assert other.runs[-1]["routine"]["name"] == "Manuals list" and other.runs[-1]["inputs"] == {"category": "Manuals"}


async def test_replaying_needs_no_model_but_learning_does(store, broker, monkeypatch):
    device, key, flowdesk = await computer(store, broker)
    saved()
    monkeypatch.delenv("FLOWDESK_LLM_API_KEY")
    from flowdesk_server import config as config_module
    config_module.get_config.cache_clear()
    await ask(key, FIRST.replace("Manuals", "Forms"))
    assert flowdesk.runs[-1]["routine"]["name"] == "Manuals list" and "llm" not in flowdesk.runs[-1]
    with pytest.raises(routines_module.RunRefused, match="needs FlowDesk's model"):
        await routines_module.start_run(device.id, "Open https://example.org/new and get everything")


async def test_new_steps_for_the_same_request_replace_the_old_ones(store, broker):
    item = saved()
    relearned = {**LEARNED, "name": "whatever it was called", "steps": [*LEARNED["steps"][:2], {"action": "click", "label": "Find"},
                                                                         *LEARNED["steps"][3:]]}
    _, key, _ = await computer(store, broker, prompt_result=lambda run: {
        "outcome": "succeeded", "message": "Done again.", "used": run["routine"]["name"], "replaces": True,
        "usedInputs": run["inputs"] or {"category": "Manuals"}, "learned": relearned, "modelCalls": 6})
    text, data = await ask(key, FIRST)
    assert "FlowDesk keeps the new steps for this request" in text and data["learnedRoutineId"] == item.id
    [kept] = routines_module.get_routine_store().list()
    assert kept.id == item.id and kept.name == "Manuals list" and kept.steps[2] == {"action": "click", "label": "Find"}
    # Other values and steps of another kind: the request was not the same, and the old steps are kept beside.
    other = {**LEARNED, "name": "Forms", "steps": [LEARNED["steps"][0], {"action": "fill", "label": "Name", "value": "x"},
                                                    {"action": "clickDownload", "label": "Get"}]}
    routines_module.get_routine_store()  # same store
    _, key2, _ = await computer(store, broker, prompt_result=lambda run: {
        "outcome": "succeeded", "message": "Done.", "used": "Manuals list", "replaces": True,
        "usedInputs": {"category": "Forms"}, "learned": other, "modelCalls": 5})
    await ask(key2, FIRST.replace("Manuals", "Forms"))
    assert sorted(r.name for r in routines_module.get_routine_store().list()) == ["Forms", "Manuals list"]


async def test_a_list_found_again_on_replay_updates_the_steps_but_not_the_request(store, broker):
    item = saved()
    repaired = {**LEARNED, "steps": [*LEARNED["steps"][:3], {**LEARNED["steps"][3], "target": "div.list > div.item"},
                                     LEARNED["steps"][4]]}
    _, key, _ = await computer(store, broker, prompt_result=lambda run: {
        "outcome": "succeeded", "message": "Finished.", "used": "Manuals list", "usedInputs": {"category": "Forms"},
        "replaces": True, "learned": repaired, "modelCalls": 0})
    await ask(key, FIRST.replace("Manuals", "Forms"))
    [kept] = routines_module.get_routine_store().list()
    assert kept.id == item.id and kept.steps[3]["target"] == "div.list > div.item" and kept.instructions == FIRST


# ---- the same job in other words --------------------------------------------------------------

REWORDED = "Go to https://www.example.org/documents and pick the category as Forms, then search and get all the PDF files"


def recognise(run, values=None):
    """What FlowDesk answers when the model recognised the request as the first learned task on the same website."""
    if not run.get("candidates"):
        return {"outcome": "succeeded", "message": "Learned it.", "learned": LEARNED, "modelCalls": 6}
    return {"outcome": "succeeded", "message": "Saved 2 files.", "used": run["candidates"][0]["name"],
            "usedInputs": values or {"category": "Forms"}, "modelCalls": 1}


async def test_a_request_in_other_words_is_checked_against_the_tasks_learned_on_its_website(store, broker):
    item = saved()
    elsewhere = saved({**LEARNED, "name": "Elsewhere", "steps": [{**LEARNED["steps"][0], "url": "https://other.example/x"},
                                                                 *LEARNED["steps"][1:]]}, "Open https://other.example/x and get the PDFs")
    _, key, flowdesk = await computer(store, broker, prompt_result=recognise)
    text, data = await ask(key, REWORDED)
    [run] = flowdesk.runs
    # Not known by its words: FlowDesk asks its model once, with the tasks learned on example.org (www. aside) only.
    assert "routine" not in run and run["prompt"] == REWORDED and "llm" in run
    assert [c["name"] for c in run["candidates"]] == ["Manuals list"] and "id" not in run["candidates"][0]
    assert data["usedRoutine"] == "Manuals list" and data["recognisedAs"] == "Manuals list" and data["modelCalls"] == 1
    assert 'FlowDesk recognised this request as "Manuals list", done before in other words' in text
    assert 'Recognised as "Manuals list", asked before in other words (one short model call)' in text
    kept = routines_module.get_routine_store().get(item.id)
    assert kept.instructions == FIRST and kept.last_run["outcome"] == "succeeded"
    assert kept.wordings == [{"request": REWORDED, "values": {"category": "Forms"}}]
    assert kept.public()["wordings"] == [REWORDED]
    assert routines_module.get_routine_store().get(elsewhere.id).wordings == []

    # The next request in those words, with another value, is known by its words: replayed with no model call.
    again = REWORDED.replace("Forms", "Annual Policies")
    await ask(key, again)
    run = flowdesk.runs[-1]
    assert run["routine"]["name"] == "Manuals list" and run["inputs"] == {"category": "Annual Policies"}
    # And words FlowDesk knows already are not kept twice.
    await ask(key, REWORDED)
    assert routines_module.get_routine_store().get(item.id).wordings == kept.wordings


async def test_without_a_task_learned_on_the_website_nothing_is_checked(store, broker):
    saved()
    _, key, flowdesk = await computer(store, broker, prompt_result=recognise)
    await ask(key, "Go to https://shop.example/orders and get all the invoices")
    await ask(key, "Get all the PDF files from the documents page")  # no web address
    assert [r["candidates"] for r in flowdesk.runs] == [[], []]
    # An older FlowDesk is sent no candidates: it learns, as before.
    _, old_key, old = await computer(store, broker, features=(p.FEATURE_WEB_SEARCH, p.FEATURE_WEB_ROUTINES))
    await ask(old_key, REWORDED)
    assert old.runs[-1].get("learn") == REWORDED and "candidates" not in old.runs[-1]


async def test_a_recognised_task_whose_steps_failed_is_learned_again_under_the_new_words(store, broker):
    item = saved()
    relearned = {**LEARNED, "inputs": [{"name": "category", "default": "Forms"}]}
    _, key, _ = await computer(store, broker, prompt_result=lambda run: {
        "outcome": "succeeded", "message": "Done again.", "used": run["candidates"][0]["name"], "replaces": True,
        "usedInputs": {"category": "Forms"}, "learned": relearned, "modelCalls": 7})
    text, data = await ask(key, REWORDED)
    assert data["learnedRoutineId"] == item.id and "recognisedAs" not in data
    [kept] = routines_module.get_routine_store().list()
    # The new words are the request now; the old ones are still a way of asking, with the value they said.
    assert kept.instructions == REWORDED
    assert kept.wordings == [{"request": FIRST, "values": {"category": "Manuals"}}]
    assert learned_for(FIRST.replace("Manuals", "Forms"), [kept]) == (kept, {"category": "Forms"})


async def test_a_failed_run_keeps_no_new_words(store, broker):
    item = saved()
    _, key, _ = await computer(store, broker, prompt_result=lambda run: {
        "outcome": "failed", "message": "The page did not load.", "used": run["candidates"][0]["name"], "modelCalls": 1})
    _, data = await ask(key, REWORDED)
    assert data["outcome"] == "failed" and routines_module.get_routine_store().get(item.id).wordings == []


def test_other_wordings_are_kept_once_and_at_most_twenty(store):
    item = saved()
    routines = routines_module.get_routine_store()
    assert not routines.add_wording(item.id, FIRST.upper())  # the request it was learned from
    assert routines.add_wording(item.id, REWORDED, {"category": "Forms", "year": "2020"})
    assert not routines.add_wording(item.id, REWORDED + "!")
    assert not routines.add_wording("no-such-id", REWORDED)
    assert routines.get(item.id).wordings == [{"request": REWORDED, "values": {"category": "Forms"}}]  # values it says only
    for n in range(25):
        routines.add_wording(item.id, f"Open https://example.org/documents and get set {n} of the PDF files")
    kept = routines.get(item.id).wordings
    assert len(kept) == routines_module.MAX_WORDINGS and kept[-1]["request"].endswith("set 24 of the PDF files")
    # Kept in the file: a new store reads them back.
    routines_module.reset_routine_store()
    assert routines_module.get_routine_store().get(item.id).wordings == kept


def test_the_website_of_a_request_and_the_closest_candidates_first():
    assert routines_module.request_site("Open https://WWW.Example.org/a?b=1, then") == "example.org"
    assert routines_module.request_site("open example.org") == ""
    near = routines_module.WebRoutine(id="1", name="near", description="", inputs=[], steps=LEARNED["steps"],
                                      instructions="choose the category and download the PDF files")
    far = routines_module.WebRoutine(id="2", name="far", description="", inputs=[], steps=LEARNED["steps"],
                                     instructions="sign in", last_run={"at": "2999-01-01T00:00:00Z"})
    many = [far, near] + [routines_module.WebRoutine(id=str(n), name=str(n), description="", inputs=[], steps=LEARNED["steps"])
                          for n in range(3, 10)]
    found = routines_module.same_site_candidates(REWORDED, many)
    assert [r.name for r in found][:2] == ["near", "far"] and len(found) == routines_module.MAX_CANDIDATES


async def test_the_same_request_learned_twice_is_kept_once(store, broker):
    _, key, flowdesk = await computer(store, broker, features=(p.FEATURE_WEB_SEARCH, p.FEATURE_WEB_ROUTINES))
    for _ in range(2):
        await ask(key, FIRST)  # an older FlowDesk: it learns each time
    assert [r.get("learn") for r in flowdesk.runs] == [FIRST, FIRST] and "routine" not in flowdesk.runs[1]
    assert len(routines_module.get_routine_store().list()) == 1


async def test_failures_keep_the_learned_steps_as_they_were(store, broker):
    item = saved()
    _, key, _ = await computer(store, broker, prompt_result=lambda run: {
        "outcome": "failed", "used": "Manuals list", "usedInputs": {"category": "Manuals"}, "modelCalls": 7,
        "message": 'The learned steps of "Manuals list" did not work this time (step 4), so FlowDesk did it again with the '
                   "model. The model said it was done, but nothing was collected or downloaded."})
    text, data = await ask(key, FIRST)
    assert data["outcome"] == "failed" and "did not work this time" in text and "Ran the steps" not in text
    [kept] = routines_module.get_routine_store().list()
    assert kept.id == item.id and kept.steps == item.steps and kept.last_run["outcome"] == "failed"


async def test_a_run_that_found_nothing_keeps_nothing(store, broker):
    _, key, _ = await computer(store, broker, prompt_result=lambda run: {
        "outcome": "failed", "message": "Step 4 could not be done: the list was not found on the page.", "failedStep": 4})
    events = await stream(key, "Open https://example.org/documents and download the PDFs")
    assert events[-1].status_update.status.state == pb.TaskState.TASK_STATE_FAILED
    assert "the list was not found" in get_text_parts(events[-1].status_update.status.message.parts)[0]
    assert routines_module.get_routine_store().list() == []


async def test_learned_steps_that_break_the_rules_are_not_kept(store, broker):
    device, _, _ = await computer(store, broker, learned={**LEARNED, "steps": [{"action": "open", "url": "file:///etc/passwd"}]})
    run_id = await routines_module.start_run(device.id, "Open https://example.org/ and get the files")
    result = await routines_module.wait_run(run_id)
    assert result["outcome"] == "failed" and "cannot be kept" in result["message"]
    assert routines_module.get_routine_store().list() == []


async def test_a_computer_only_answers_its_own_runs_once(store, broker):
    device, _, flowdesk = await computer(store, broker, answer=False)
    other, _ = store.pair("Other")
    run_id = await routines_module.start_run(device.id, FIRST)
    intruder = FakeFlowDesk(broker, other)
    await intruder.send({"type": p.ROUTINE_RESULT, "routineResult": {"runId": run_id, "outcome": "succeeded", "message": "fake",
                                                                       "learned": LEARNED}})
    assert (await routines_module.check_run(run_id))["state"] == "running"
    assert routines_module.get_routine_store().list() == []  # nothing learned from another computer
    for message in ("first", "second"):
        await flowdesk.send({"type": p.ROUTINE_RESULT, "routineResult": {"runId": run_id, "outcome": "succeeded", "message": message}})
    state = await routines_module.check_run(run_id)
    assert state["result"]["message"] == "first"


def test_a_full_store_makes_room_by_forgetting_the_least_recently_used(store, monkeypatch):
    monkeypatch.setattr(routines_module, "MAX_ROUTINES", 2)
    first, second = saved(request="a"), saved(request="b")
    routines_module.get_routine_store().record_run(first.id, {"at": "2999-01-01T00:00:00+00:00"})
    saved(request="c")
    assert [r.instructions for r in routines_module.get_routine_store().list()] == ["a", "c"]
    assert second.id not in {r.id for r in routines_module.get_routine_store().list()}


# ---- the admin list -------------------------------------------------------------------------


def test_the_admin_page_lists_the_learned_requests_and_forgets_one(tmp_path):
    client = TestClient(app)
    assert client.get("/flowdesk/routines").status_code == 401
    assert client.get("/flowdesk/routines", headers={"Authorization": "Bearer wrong"}).status_code == 401
    item = saved()
    [listed] = client.get("/flowdesk/routines", headers=ADMIN).json()
    assert listed["id"] == item.id and listed["request"] == FIRST and listed["computer"] == "Front desk"
    assert listed["stepsInWords"][1] == 'Choose {category} in "#category"' and "approved" not in listed
    with open(tmp_path / "web-routines.json", encoding="utf-8") as f:  # kept beside the paired computers
        assert json.load(f)[0]["instructions"] == FIRST
    # Nothing is added, edited, approved or run by hand any more.
    assert client.post("/flowdesk/routines", json=LEARNED, headers=ADMIN).status_code == 405
    assert client.put(f"/flowdesk/routines/{item.id}", json={}, headers=ADMIN).status_code == 405
    assert client.post(f"/flowdesk/routines/{item.id}/run", json={}, headers=ADMIN).status_code == 404
    assert client.post("/flowdesk/routines/learn", json={}, headers=ADMIN).status_code == 405
    assert client.delete(f"/flowdesk/routines/{item.id}", headers={"Authorization": "Bearer wrong"}).status_code == 401
    assert client.delete(f"/flowdesk/routines/{item.id}", headers=ADMIN).status_code == 204
    assert client.delete(f"/flowdesk/routines/{item.id}", headers=ADMIN).status_code == 404
    assert client.get("/flowdesk/routines", headers=ADMIN).json() == []
    assert client.get("/flowdesk/routines/runs/unknown", headers=ADMIN).status_code == 404


async def test_the_admin_page_reads_how_a_run_went(store, broker):
    device, _, _ = await computer(store, broker)
    run_id = await routines_module.start_run(device.id, FIRST, folder="manuals")
    async with http(Authorization="Bearer admin-secret") as client:
        for _ in range(50):
            state = (await client.get(f"/flowdesk/routines/runs/{run_id}")).json()
            if state["state"] == "done":
                break
            await asyncio.sleep(0.02)
    assert state["state"] == "done" and state["result"]["outcome"] == "succeeded"
    assert state["result"]["durationSeconds"] == 65.0 and state["result"]["modelCalls"] == 6


# ---- the A2A agent -------------------------------------------------------------------------


def test_the_routines_card_says_how_to_ask(store):
    saved()
    client = TestClient(app, base_url="https://agents.example.com")
    card = client.get("/flowdesk/a2a/routines/.well-known/agent-card.json").json()
    assert card == client.get("/flowdesk/a2a/routines/.well-known/agent.json").json()
    assert card["name"] == "FlowDesk web routines"
    assert [s["id"] for s in card["skills"]] == ["web-routine"] and card["skills"][0]["name"] == "Do web work"
    assert "the steps run without the model" in card["description"] and "Manuals list" not in card["description"]
    assert [i["url"] for i in card["supportedInterfaces"]] == ["https://agents.example.com/flowdesk/a2a/routines"] * 2
    # The other agents' cards are unchanged.
    assert client.get("/flowdesk/a2a/.well-known/agent-card.json").json()["name"] == "FlowDesk"
    assert client.get("/flowdesk/a2a/search/.well-known/agent-card.json").json()["name"] == "FlowDesk web search"


async def test_an_empty_message_says_how_to_ask(store, broker):
    _, key, flowdesk = await computer(store, broker)
    text, data = await ask(key, "", nothing=True)
    assert "Say what FlowDesk should do" in text and data["outcome"] == "failed"
    text, data = await ask(key, "", routine="Manuals list")  # by name, as earlier versions allowed: no longer
    assert "Say what FlowDesk should do" in text
    assert flowdesk.runs == []


async def test_a2a_needs_the_key_and_a_flowdesk_that_does_web_work(store, broker):
    async with http() as client:
        r = await client.post(URL, json={"jsonrpc": "2.0", "id": 1, "method": "message/send", "params": {}})
    assert r.status_code == 401

    _, key, flowdesk = await computer(store, broker, features=(p.FEATURE_WEB_SEARCH,))
    text, data = await ask(key, FIRST)
    assert "cannot do web work" in text and data["outcome"] == "failed"
    assert flowdesk.runs == []


async def test_an_offline_computer_is_reported(store, broker):
    device, _ = store.pair("Back office")
    _, key = store.create_a2a_key(device.id)
    text, data = await ask(key, FIRST)
    assert "not connected" in text and data["outcome"] == "failed"


async def test_a_computer_that_disconnects_during_a_run_is_reported(store, broker, monkeypatch):
    monkeypatch.setattr(routines_module, "OFFLINE_GRACE_SECONDS", 0.0)
    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.05)
    device, key, flowdesk = await computer(store, broker, answer=False)
    run_id = await routines_module.start_run(device.id, FIRST)
    await flowdesk.connect()  # FlowDesk restarted: its new connection began after the run was sent
    await asyncio.sleep(0.01)
    assert (await routines_module.check_run(run_id))["state"] == "running"
    await asyncio.sleep(0.01)
    result = await routines_module.wait_run(run_id)
    assert result["outcome"] == "failed" and "disconnected" in result["message"]
    assert get_device_store().get(device.id) is not None


async def test_a_stream_shows_each_step_and_ends_completed(store, broker):
    _, key, flowdesk = await computer(store, broker, progress=["Opened https://example.org/documents",
                                                               "Chose \"Manuals\" in \"Category\""])
    events = await stream(key, FIRST)
    assert events[0].task.status.state == pb.TaskState.TASK_STATE_WORKING
    working = [get_text_parts(e.status_update.status.message.parts)[0] for e in events[1:-1] if e.HasField("status_update")]
    assert working == ["Opened https://example.org/documents", "Chose \"Manuals\" in \"Category\""]
    assert events[-1].status_update.status.state == pb.TaskState.TASK_STATE_COMPLETED
    [artifact] = [e.artifact_update.artifact for e in events if e.HasField("artifact_update")]
    data = get_data_parts(artifact.parts)[-1]
    assert data["learnedRoutineName"] == "Manuals list" and "learnedRoutineApproved" not in data
    # The task can be read afterwards.
    client = await create_client(URL, client_config=ClientConfig(httpx_client=http(key)))
    try:
        task = await client.get_task(pb.GetTaskRequest(id=events[0].task.id))
    finally:
        await client.close()
    assert task.status.state == pb.TaskState.TASK_STATE_COMPLETED and task.artifacts[0].name == "result"


async def test_stop_ends_the_running_request(store, broker, monkeypatch):
    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.05)
    _, key, flowdesk = await computer(store, broker, delay=30)
    run_id = await routines_module.start_run(flowdesk.device.id, FIRST)
    text, data = await ask(key, "stop")
    assert "Stopping" in text and data["runId"] == run_id and flowdesk.cancelled == [run_id]
    result = await routines_module.wait_run(run_id)
    assert result["outcome"] == "cancelled"
    text, _ = await ask(key, "stop")
    assert "not running a web routine" in text


async def test_cancel_task_stops_a_streamed_run(store, broker, monkeypatch):
    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.05)
    _, key, flowdesk = await computer(store, broker, delay=30)
    run_id = await routines_module.start_run(flowdesk.device.id, "Open https://example.org/ and get the PDFs")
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
    run_id = await routines_module.start_run(device.id, FIRST)
    await FakeFlowDesk(broker, other).send({"type": p.ROUTINE_PROGRESS, "routineProgress": {"runId": run_id, "text": "fake"}})
    await flowdesk.send({"type": p.ROUTINE_PROGRESS, "routineProgress": {"runId": run_id, "text": "1. Open"}})
    state = await routines_module.check_run(run_id)
    assert state == {"state": "running", "progress": ["1. Open"]}


async def test_a_blocking_caller_hears_it_is_still_going_and_gets_the_result_next_time(store, broker, monkeypatch):
    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.05)
    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "1")
    _, key, flowdesk = await computer(store, broker, delay=1.5, progress=["Opened https://example.org/"])
    text, data = await ask(key, "Open https://example.org/ and download the PDFs")
    assert text.startswith("FlowDesk is still working on it. Its latest steps:\n- Opened https://example.org/")
    assert data["state"] == "working"
    text, data = await ask(key, "status")
    assert data["outcome"] == "succeeded" and text.startswith("Learned it.") and len(flowdesk.runs) == 1
    # Delivered: the next message is a new request.
    await ask(key, "Open https://example.org/ and download the PDFs")
    assert len(flowdesk.runs) == 2
