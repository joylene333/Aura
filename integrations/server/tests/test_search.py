"""FlowDesk's web search as an A2A agent: the card, the key, and searches through the A2A SDK's own client (blocking and
streaming) and raw 0.3 JSON-RPC, against a simulated FlowDesk that answers them."""

import asyncio

import httpx
import pytest
from starlette.testclient import TestClient

from flowdesk_server import config as config_module
from flowdesk_server import protocol as p
from flowdesk_server import search as search_module
from flowdesk_server.server import app

from fakes import FakeFlowDesk

pytest.importorskip("a2a")
from a2a.client.client import ClientConfig  # noqa: E402
from a2a.client.client_factory import create_client  # noqa: E402
from a2a.helpers.proto_helpers import get_data_parts, get_text_parts, new_data_part, new_text_part  # noqa: E402
from a2a.types import a2a_pb2 as pb  # noqa: E402

BASE = "http://lg.test"
URL = BASE + "/flowdesk/a2a/search"
ANSWER = "Gustave Eiffel's company designed it [1].\n\n**Sources**\n1. [Eiffel Tower](https://example.org/tower)"


class SearchingFlowDesk(FakeFlowDesk):
    """A FlowDesk that can search the web: answers search.start with search.result (after `delay` seconds)."""

    def __init__(self, *args, features=(p.FEATURE_WEB_SEARCH,), delay: float = 0.0, answer: bool = True, **kwargs):
        super().__init__(*args, **kwargs)
        self.status = {"features": list(features), **self.status}
        self.delay, self.answer = delay, answer
        self.searches: list[dict] = []

    async def deliver(self, message: dict) -> None:
        if message["type"] != p.SEARCH_START:
            await super().deliver(message)
            return
        self.received.append(message)
        self.searches.append(message["search"])
        if self.answer:
            self._spawn(self._answer(message["search"]))

    async def _answer(self, search: dict) -> None:
        await asyncio.sleep(self.delay)
        await self.send({"type": p.SEARCH_RESULT, "searchResult": {
            "searchId": search["searchId"], "outcome": "succeeded", "answer": ANSWER, "engine": "Bing",
            "duration": "00:00:06.2500000", "fromCache": False,
            "timing": {"browser": "00:00:00.0100000", "searching": "00:00:01.5000000", "reading": "00:00:02.2500000",
                       "writing": "00:00:02.5000000"},
            "sources": [{"number": 1, "title": "Eiffel Tower", "url": "https://example.org/tower",
                         "snippet": "Built 1887-1889.", "read": True}]}})


async def computer(store, broker, cls=SearchingFlowDesk, **kwargs):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = cls(broker, device, **kwargs)
    await flowdesk.connect()
    return device, key, flowdesk


def http(key: str | None = None, **headers) -> httpx.AsyncClient:
    if key:
        headers["x-api-key"] = key
    return httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url=BASE, headers=headers)


async def search(key: str, text: str, streaming: bool = False, **data):
    client = await create_client(URL, client_config=ClientConfig(streaming=streaming, httpx_client=http(key)))
    message = pb.Message(message_id="m-1", role=pb.Role.ROLE_USER, context_id="ctx-1", parts=[new_text_part(text)])
    if data:
        message.parts.append(new_data_part(data))
    try:
        replies = [r async for r in client.send_message(pb.SendMessageRequest(message=message))]
    finally:
        await client.close()
    [reply] = replies
    assert reply.HasField("message"), reply
    return "\n".join(get_text_parts(reply.message.parts)), get_data_parts(reply.message.parts)[-1], reply.message


def test_the_search_card_is_an_agent_of_its_own_at_its_own_address(monkeypatch):
    client = TestClient(app, base_url="https://agents.example.com")
    card = client.get("/flowdesk/a2a/search/.well-known/agent-card.json").json()
    assert card == client.get("/flowdesk/a2a/search/.well-known/agent.json").json()
    assert card["name"] == "FlowDesk web search"
    assert [i["url"] for i in card["supportedInterfaces"]] == ["https://agents.example.com/flowdesk/a2a/search"] * 2
    assert [s["id"] for s in card["skills"]] == ["web-search"]
    assert card["securitySchemes"]["flowdeskKey"]["apiKeySecurityScheme"]["name"] == "x-api-key"
    # The desktop agent's card is unchanged.
    assert client.get("/flowdesk/a2a/.well-known/agent-card.json").json()["name"] == "FlowDesk"

    monkeypatch.setenv("FLOWDESK_A2A_URL", "https://public.example.com/flowdesk/a2a/")
    card = client.get("/flowdesk/a2a/search/.well-known/agent-card.json").json()
    assert card["supportedInterfaces"][0]["url"] == "https://public.example.com/flowdesk/a2a/search"


async def test_a_search_runs_on_the_keys_computer_and_answers_with_its_sources(store, broker):
    _, key, flowdesk = await computer(store, broker)
    text, data, message = await search(key, "Who designed the Eiffel Tower?", maxPages=2)

    assert text == ANSWER
    assert message.context_id == "ctx-1"
    assert data["outcome"] == "succeeded" and data["engine"] == "Bing"
    assert data["query"] == "Who designed the Eiffel Tower?"
    assert data["durationSeconds"] == 6.25 and data["fromCache"] is False
    # Where the time went, in seconds: starting the browser, asking the engine, reading the pages, writing the answer.
    assert data["timingSeconds"] == {"browser": 0.01, "searching": 1.5, "reading": 2.25, "writing": 2.5}
    assert data["sources"] == [{"number": 1, "title": "Eiffel Tower", "url": "https://example.org/tower",
                                "snippet": "Built 1887-1889.", "read": True}]

    [sent] = flowdesk.searches
    assert sent["query"] == "Who designed the Eiffel Tower?" and sent["maxPages"] == 2
    assert sent["llm"]["apiKey"] == "test-api-key"  # the model set on the server writes the answer, on the computer
    # Nothing of it is left to follow as a task.
    assert await broker.get_value(f"a2a-current:{flowdesk.device.id}") is None


async def test_streaming_clients_get_the_same_single_answer(store, broker):
    _, key, _ = await computer(store, broker)
    text, data, _ = await search(key, "Eiffel Tower", streaming=True)
    assert text == ANSWER and data["outcome"] == "succeeded"


async def test_version_0_3_clients_search_too(store, broker):
    _, key, _ = await computer(store, broker)
    async with http(key) as h:
        r = await h.post("/flowdesk/a2a/search", json={"jsonrpc": "2.0", "id": 1, "method": "message/send", "params": {
            "message": {"messageId": "m1", "role": "user", "kind": "message",
                        "parts": [{"kind": "text", "text": "Eiffel Tower"}]}}})
    result = r.json()["result"]
    assert result["kind"] == "message" and result["parts"][0]["text"] == ANSWER


async def test_only_the_computers_a2a_key_can_search(store, broker):
    device, key, flowdesk = await computer(store, broker)
    _, token = store.pair("Other")
    for bad in (None, "flowdesk_a2a_wrong", token):
        async with http(bad) as h:
            r = await h.post("/flowdesk/a2a/search", json={"jsonrpc": "2.0", "id": 1, "method": "SendMessage",
                                                           "params": {}}, headers={"A2A-Version": "1.0"})
        assert r.status_code == 401
    assert flowdesk.searches == []


async def test_a_search_runs_beside_a_task_without_disturbing_it(store, broker):
    from test_a2a import send

    _, key, flowdesk = await computer(store, broker, questions=[(p.KIND_APPROVAL, "Save customer Ada Lovelace?")])
    [asked] = await send(key, "Enter Ada in the ERP")  # the task now waits for an answer
    task_id = flowdesk.task["taskId"]

    text, data, _ = await search(key, "Eiffel Tower")
    assert text == ANSWER
    assert not any(m["type"] == p.CANCEL for m in flowdesk.received)
    assert flowdesk.current == task_id and not flowdesk.finished
    assert await broker.get_value(f"a2a-current:{flowdesk.device.id}") == task_id


async def test_an_offline_or_older_flowdesk_is_answered_plainly(store, broker):
    device, key = store.pair("Laptop")[0], None
    _, key = store.create_a2a_key(device.id)
    text, data, _ = await search(key, "Eiffel Tower")
    assert "FlowDesk on Laptop is not connected" in text and data["outcome"] == "failed"

    _, key, flowdesk = await computer(store, broker, features=())
    text, data, _ = await search(key, "Eiffel Tower")
    assert "cannot search the web. Update FlowDesk" in text and data["outcome"] == "failed"
    assert flowdesk.searches == []


async def test_without_a_model_flowdesk_lists_what_it_found(store, broker, monkeypatch):
    monkeypatch.delenv("FLOWDESK_LLM_API_KEY")
    monkeypatch.delenv("OPENAI_API_KEY", raising=False)
    monkeypatch.delenv("ANTHROPIC_API_KEY", raising=False)
    config_module.get_config.cache_clear()
    _, key, flowdesk = await computer(store, broker)
    await search(key, "Eiffel Tower")
    assert "llm" not in flowdesk.searches[0]


async def test_bad_requests_are_refused(store, broker):
    _, key, flowdesk = await computer(store, broker)
    for text, data in (("", {}), ("x" * 1001, {}), ("Eiffel", {"maxPages": 9}), ("Eiffel", {"maxPages": True})):
        with pytest.raises(Exception) as error:
            await search(key, text, **data)
        assert "search" in str(error.value).lower() or "maxpages" in str(error.value).lower()
    assert flowdesk.searches == []
    # A data part may carry the query.
    text, _, _ = await search(key, "", query="Eiffel Tower")
    assert text == ANSWER and flowdesk.searches[0]["query"] == "Eiffel Tower"


async def test_answers_only_count_from_the_computer_the_search_went_to(store, broker):
    _, key, flowdesk = await computer(store, broker, delay=0.3)
    other_device, _ = store.pair("Other")
    other = SearchingFlowDesk(broker, other_device)

    async def impostor():
        while not flowdesk.searches:
            await asyncio.sleep(0.01)
        await other.send({"type": p.SEARCH_RESULT, "searchResult": {
            "searchId": flowdesk.searches[0]["searchId"], "outcome": "succeeded", "answer": "Forged"}})

    forged = asyncio.create_task(impostor())
    text, _, _ = await search(key, "Eiffel Tower")
    await forged
    assert text == ANSWER


async def test_a_flowdesk_that_drops_off_mid_search_is_reported(store, broker, monkeypatch):
    monkeypatch.setattr(search_module, "POLL_SECONDS", 0.05)
    monkeypatch.setattr(search_module, "OFFLINE_GRACE_SECONDS", 0.2)
    monkeypatch.setattr(search_module, "wait_seconds", lambda: 5.0)
    device, key, flowdesk = await computer(store, broker, answer=False)

    async def drop():
        while not flowdesk.searches:
            await asyncio.sleep(0.01)
        connection = broker._devices[device.id][0]  # the delivery the connection registered
        await broker.detach_device(device.id, connection)

    dropper = asyncio.create_task(drop())
    text, data, _ = await search(key, "Eiffel Tower")
    await dropper
    assert "disconnected during the search" in text and data["outcome"] == "failed"


async def test_a_search_that_takes_too_long_is_reported(store, broker, monkeypatch):
    monkeypatch.setattr(search_module, "POLL_SECONDS", 0.05)
    monkeypatch.setattr(search_module, "wait_seconds", lambda: 0.3)
    _, key, _ = await computer(store, broker, answer=False)
    text, data, _ = await search(key, "Eiffel Tower")
    assert "did not answer the search within" in text and data["outcome"] == "failed"


def test_durations_from_flowdesk_become_seconds():
    assert search_module._seconds("00:00:12.3456789") == 12.35
    assert search_module._seconds("1.02:03:04.5") == 93784.5
    assert search_module._seconds("nonsense") is None and search_module._seconds(None) is None
