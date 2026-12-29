"""A model token in an A2A message's metadata: the run uses the caller's model gateway, and the token goes nowhere else."""

import json
import logging

import pytest

from flowdesk_server import desktop_task
from flowdesk_server import protocol as p
from flowdesk_server.gateway import gateway_url, take_token
from flowdesk_server.this_computer import ITSELF

from fakes import FakeFlowDesk
from test_a2a import computer, http
from test_routines import RoutineFlowDesk
from test_search import SearchingFlowDesk

pytest.importorskip("a2a")
from a2a.types import a2a_pb2 as pb  # noqa: E402

TOKEN = "-".join(["run", "token", "for", "the", "test"])
GATEWAY = f"http://{ITSELF}:9/flowdesk/gateway/v1"


@pytest.fixture
def gateway(monkeypatch):
    monkeypatch.setenv("FLOWDESK_MODEL_GATEWAY_URL", GATEWAY + "/")
    monkeypatch.delenv("FLOWDESK_MODEL_GATEWAY_MODEL", raising=False)


async def post(key: str, text: str, path: str = "/flowdesk/a2a", metadata: dict | None = None, task_id: str = "",
               **data) -> dict:
    message = {"messageId": f"m-{text[:12]}", "role": "user", "kind": "message", "parts": [{"kind": "text", "text": text}]}
    if data:
        message["parts"].append({"kind": "data", "data": data})
    if metadata is not None:
        message["metadata"] = metadata
    if task_id:
        message["taskId"] = task_id
    async with http(key) as h:
        r = await h.post(path, json={"jsonrpc": "2.0", "id": 1, "method": "message/send", "params": {"message": message}})
    body = r.json()
    assert "result" in body, body
    return body["result"]


def words(result: dict) -> str:
    parts = result.get("parts") or (result.get("status", {}).get("message") or {}).get("parts") or []
    return "\n".join(part.get("text", "") for part in parts if part.get("kind") == "text")


def token_metadata(**extra) -> dict:
    return {"flowdesk.modelToken": TOKEN, "trace": "kept", **extra}


async def all_events(broker, task_id: str) -> str:
    return json.dumps(await broker.read_events(task_id, 0))


# ---- desktop tasks -----------------------------------------------------------------------------


async def test_a_task_with_a_token_runs_on_the_gateway_with_that_token_and_no_other_model(store, broker, gateway, monkeypatch):
    monkeypatch.setattr(desktop_task, "current_vision_settings", lambda: {"provider": "openai-compatible", "model": "eye"})
    _, key, flowdesk = await computer(store, broker)
    result = await post(key, "Enter Ada", metadata=token_metadata(**{"flowdesk.model": "team-model"}))

    assert result["status"]["state"] == "completed"
    [start] = [m for m in flowdesk.received if m["type"] == p.START]
    assert start["task"]["llm"] == {"provider": "openai-compatible", "endpoint": GATEWAY, "model": "team-model",
                                    "apiKey": TOKEN, "modelGateway": True, "agentKind": "desktopTask"}
    assert "visionLlm" not in start["task"]  # the caller's model only
    events = await all_events(broker, start["task"]["taskId"])
    assert TOKEN not in events and TOKEN not in json.dumps(result)


async def test_without_a_token_a_task_uses_the_servers_own_model_as_before(store, broker, gateway):
    _, key, flowdesk = await computer(store, broker)
    await post(key, "Enter Ada", metadata={"trace": "kept"})

    [start] = [m for m in flowdesk.received if m["type"] == p.START]
    assert start["task"]["llm"]["apiKey"] == "test-api-key"
    assert "modelGateway" not in start["task"]["llm"]


async def test_the_gateways_model_name_can_come_from_the_environment(store, broker, gateway, monkeypatch):
    monkeypatch.setenv("FLOWDESK_MODEL_GATEWAY_MODEL", "house-model")
    _, key, flowdesk = await computer(store, broker)
    await post(key, "Enter Ada", metadata=token_metadata())
    [start] = [m for m in flowdesk.received if m["type"] == p.START]
    assert start["task"]["llm"]["model"] == "house-model"


async def test_a_token_without_a_gateway_set_is_refused_plainly_and_nothing_starts(store, broker, monkeypatch):
    monkeypatch.delenv("FLOWDESK_MODEL_GATEWAY_URL", raising=False)
    _, key, flowdesk = await computer(store, broker)
    result = await post(key, "Enter Ada", metadata=token_metadata())

    assert "no model gateway set (FLOWDESK_MODEL_GATEWAY_URL)" in words(result)
    assert TOKEN not in json.dumps(result)
    assert not [m for m in flowdesk.received if m["type"] == p.START]


@pytest.mark.parametrize("address, said", [
    ("http://gateway.example.com/v1", "must use https"),
    (f"ftp://{ITSELF}/v1", "is not a web address"),
    ("https://user:pw@gateway.example.com/v1", "cannot carry a user name"),
])
async def test_a_wrong_gateway_setting_is_named(store, broker, monkeypatch, address, said):
    monkeypatch.setenv("FLOWDESK_MODEL_GATEWAY_URL", address)
    _, key, flowdesk = await computer(store, broker)
    result = await post(key, "Enter Ada", metadata=token_metadata())
    assert said in words(result)
    assert not [m for m in flowdesk.received if m["type"] == p.START]


@pytest.mark.parametrize("token", ["has space", "x" * 5000, "line\nbreak"])
async def test_a_token_that_cannot_go_in_a_header_is_refused(store, broker, gateway, token):
    _, key, flowdesk = await computer(store, broker)
    result = await post(key, "Enter Ada", metadata={"flowdesk.modelToken": token})
    assert "not a valid token" in words(result)
    assert not [m for m in flowdesk.received if m["type"] == p.START]


async def test_stop_and_answers_still_reach_a_task_when_the_gateway_is_not_set(store, broker, monkeypatch):
    monkeypatch.delenv("FLOWDESK_MODEL_GATEWAY_URL", raising=False)
    _, key, flowdesk = await computer(store, broker, questions=[(p.KIND_QUESTION, "Which number?")])
    asked = await post(key, "Enter a customer")
    task_id = asked.get("taskId") or asked.get("id")

    stopped = await post(key, "stop", metadata=token_metadata(), task_id=task_id)
    assert "no model gateway" not in words(stopped)
    assert flowdesk.replies and flowdesk.replies[-1]["kind"] == p.REPLY_DISMISSED


# ---- web search and web routines --------------------------------------------------------------


async def test_a_search_with_a_token_writes_its_answer_through_the_gateway(store, broker, gateway):
    _, key, flowdesk = await computer(store, broker, cls=SearchingFlowDesk)
    await post(key, "Opening hours of the Lakeside library", path="/flowdesk/a2a/search", metadata=token_metadata())
    [sent] = flowdesk.searches
    assert sent["llm"]["agentKind"] == "webSearch" and sent["llm"]["apiKey"] == TOKEN
    assert sent["llm"]["endpoint"] == GATEWAY


async def test_a_search_with_a_token_but_no_gateway_fails_plainly(store, broker, monkeypatch):
    monkeypatch.delenv("FLOWDESK_MODEL_GATEWAY_URL", raising=False)
    _, key, flowdesk = await computer(store, broker, cls=SearchingFlowDesk)
    result = await post(key, "Opening hours of the Lakeside library", path="/flowdesk/a2a/search", metadata=token_metadata())
    assert "no model gateway set" in words(result)
    assert not flowdesk.searches


async def test_a_web_routine_with_a_token_is_learned_through_the_gateway(store, broker, gateway):
    _, key, flowdesk = await computer(store, broker, cls=RoutineFlowDesk)
    await post(key, "Collect the links of the reports on https://example.org/documents", path="/flowdesk/a2a/routines",
               metadata=token_metadata())
    [start] = [m for m in flowdesk.received if m["type"] == p.ROUTINE_START]
    assert start["routine"]["llm"]["agentKind"] == "webRoutine" and start["routine"]["llm"]["apiKey"] == TOKEN


async def test_a_web_routine_with_a_token_but_no_gateway_is_refused_and_stop_still_works(store, broker, monkeypatch):
    monkeypatch.delenv("FLOWDESK_MODEL_GATEWAY_URL", raising=False)
    _, key, flowdesk = await computer(store, broker, cls=RoutineFlowDesk)
    result = await post(key, "Collect the links of the reports on https://example.org/documents",
                        path="/flowdesk/a2a/routines", metadata=token_metadata())
    assert "no model gateway set" in words(result)
    assert not [m for m in flowdesk.received if m["type"] == p.ROUTINE_START]
    stopped = await post(key, "stop", path="/flowdesk/a2a/routines", metadata=token_metadata())
    assert "not running a web routine" in words(stopped)


# ---- the token goes nowhere else ---------------------------------------------------------------


async def test_the_token_is_hidden_in_the_a2a_librarys_debug_log(store, broker, gateway, caplog):
    _, key, _ = await computer(store, broker)
    with caplog.at_level(logging.DEBUG):
        await post(key, "Enter Ada", metadata=token_metadata())
    assert TOKEN not in caplog.text
    assert "'flowdesk.modelToken': '[hidden]'" in caplog.text


@pytest.mark.parametrize("body", ['{"flowdesk.modelToken": "%s", "x": 1}', '{"flowdesk.modelToken":"%s"}',
                                  "{'flowdesk.modelToken': '%s', 'x': 1}", '{"flowdesk.modelToken": "a\\"%s"}'])
def test_the_log_filter_hides_tokens_in_json_and_in_a_dicts_repr(body):
    from flowdesk_server.gateway import _RedactTokens

    record = logging.LogRecord("a2a", logging.DEBUG, __file__, 1, "Request body: %s", (body % TOKEN,), None)
    _RedactTokens().filter(record)
    assert TOKEN not in record.getMessage() and "[hidden]" in record.getMessage()


def test_the_token_and_model_are_taken_out_of_the_message_and_the_rest_is_kept():
    message = pb.Message(message_id="m")
    message.metadata.update({"flowdesk.modelToken": f"  {TOKEN} ", "flowdesk.model": "m1", "trace": "kept"})
    assert take_token(message) == (TOKEN, "m1")
    assert dict(message.metadata) == {"trace": "kept"}
    assert take_token(pb.Message(message_id="n")) == ("", "")


@pytest.mark.parametrize("address, expected", [
    ("", ""),
    ("http://robilityflow:7860/api/v1/flowdesk/gateway/v1/", "http://robilityflow:7860/api/v1/flowdesk/gateway/v1"),
    ("http://10.0.0.5:7860/gw", "http://10.0.0.5:7860/gw"),
    ("https://flows.example.org/api/gw", "https://flows.example.org/api/gw"),
    ("http://flows.example.org/gw", ""),
    ("https://flows.example.org/gw?key=1", ""),
])
def test_the_gateway_address_is_checked_like_the_model_address(monkeypatch, address, expected):
    monkeypatch.setenv("FLOWDESK_MODEL_GATEWAY_URL", address)
    url, problem = gateway_url()
    assert url == expected
    assert (problem is None) == (expected != "" or address == "")


async def test_a_replacing_task_takes_the_token_of_the_yes_and_the_kept_new_task_holds_none(store, broker, gateway):
    _, key, flowdesk = await computer(store, broker, questions=[(p.KIND_QUESTION, "Which number?")])
    await post(key, "Enter a customer")
    other = "-".join(["first", "token"])
    asked = await post(key, "new task: Open the notes app and write hello", metadata={"flowdesk.modelToken": other})
    assert "Stop that task and start your new one" in words(asked)
    from flowdesk_server.a2a import _pending_key

    pending = await broker.get_value(_pending_key(flowdesk.device.id))
    assert pending and other not in pending and TOKEN not in pending

    await post(key, "yes", metadata=token_metadata())
    second = [m["task"] for m in flowdesk.received if m["type"] == p.START][-1]
    assert second["instructions"] == "Open the notes app and write hello"
    assert second["llm"]["apiKey"] == TOKEN  # the confirming message's own token
