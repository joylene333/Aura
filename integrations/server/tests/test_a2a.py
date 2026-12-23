"""FlowDesk as an A2A agent: the card, the per-computer keys, and whole tasks through the A2A SDK's own client
(1.0, blocking and streaming) and raw 0.3 JSON-RPC, against a simulated FlowDesk."""

import asyncio
import json

import httpx
import pytest
from starlette.testclient import TestClient

from conftest import everything_stored
from flowdesk_server import a2a as a2a_module
from flowdesk_server import protocol as p
from flowdesk_server.cli import main as cli
from flowdesk_server.desktop_task import make_room
from flowdesk_server.server import app

from fakes import FakeFlowDesk

pytest.importorskip("a2a")
from a2a.client.client import ClientConfig  # noqa: E402
from a2a.client.client_factory import create_client  # noqa: E402
from a2a.helpers.proto_helpers import get_data_parts, get_text_parts, new_text_part  # noqa: E402
from a2a.types import a2a_pb2 as pb  # noqa: E402

BASE = "http://lg.test"
URL = BASE + "/flowdesk/a2a"
APPROVAL = (p.KIND_APPROVAL, "Save customer Ada Lovelace?")


class SilentFlowDesk(FakeFlowDesk):
    """Takes the task and works on it without finishing, until told to."""

    async def deliver(self, message: dict) -> None:
        self.received.append(message)
        if message["type"] == p.START:
            self.task, self.finished = message["task"], False
            await self.report_status()
            await self._progress("action", "Typing the customer")
        elif message["type"] == p.CANCEL and message.get("taskId") == self.current:
            await self._finish("cancelled", "Cancelled.")


async def computer(store, broker, cls=FakeFlowDesk, **kwargs):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = cls(broker, device, **kwargs)
    await flowdesk.connect()
    return device, key, flowdesk


def http(key: str | None = None, **headers) -> httpx.AsyncClient:
    if key:
        headers["x-api-key"] = key
    return httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url=BASE, headers=headers)


async def client(key: str, streaming: bool = False):
    return await create_client(URL, client_config=ClientConfig(streaming=streaming, httpx_client=http(key)))


def user(text: str, task_id: str = "", **data) -> pb.SendMessageRequest:
    message = pb.Message(message_id=f"m-{text[:10]}-{task_id[:6]}", role=pb.Role.ROLE_USER, parts=[new_text_part(text)])
    if task_id:
        message.task_id = task_id
    if data:
        from a2a.helpers.proto_helpers import new_data_part

        message.parts.append(new_data_part(data))
    return pb.SendMessageRequest(message=message)


async def send(key: str, text: str, task_id: str = "", streaming: bool = False, **data) -> list:
    c = await client(key, streaming)
    try:
        return [r async for r in c.send_message(user(text, task_id, **data))]
    finally:
        await c.close()


def ended_state(reply) -> str:
    """The state a blocking reply says a task ended in (a Message with a data part)."""
    assert reply.HasField("message"), reply
    return get_data_parts(reply.message.parts)[-1]["state"]


def texts(parts) -> str:
    return "\n".join(get_text_parts(parts))


async def rpc(key: str | None, method: str, params: dict, **headers) -> httpx.Response:
    async with http(key, **headers) as h:
        return await h.post("/flowdesk/a2a", json={"jsonrpc": "2.0", "id": 1, "method": method, "params": params})


# ---- the card and the keys -------------------------------------------------------------------


def test_the_agent_card_describes_one_computer_use_skill_and_the_key_header(monkeypatch):
    client = TestClient(app, base_url="https://agents.example.com")
    card = client.get("/flowdesk/a2a/.well-known/agent-card.json").json()
    assert card == client.get("/flowdesk/a2a/.well-known/agent.json").json()
    assert card["name"] == "FlowDesk"
    assert [(i["url"], i["protocolVersion"]) for i in card["supportedInterfaces"]] == [
        ("https://agents.example.com/flowdesk/a2a", "1.0"), ("https://agents.example.com/flowdesk/a2a", "0.3")]
    assert card["url"] == "https://agents.example.com/flowdesk/a2a"  # for 0.3 clients
    assert card["capabilities"]["streaming"] is True
    assert card["skills"][0]["id"] == "computer-use"
    scheme = card["securitySchemes"]["flowdeskKey"]["apiKeySecurityScheme"]
    assert (scheme["location"], scheme["name"]) == ("header", "x-api-key")

    monkeypatch.setenv("FLOWDESK_A2A_URL", "https://public.example.com/flowdesk/a2a/")
    card = client.get("/flowdesk/a2a/.well-known/agent-card.json").json()
    assert card["supportedInterfaces"][0]["url"] == "https://public.example.com/flowdesk/a2a"


async def test_only_a_computers_a2a_key_opens_the_endpoint(store, broker):
    device, key, _ = await computer(store, broker)
    _, other_token = store.pair("Other")
    params = {"message": {"messageId": "m", "role": "ROLE_USER", "parts": [{"text": "hi"}]}}
    for bad in (None, "flowdesk_a2a_wrong", other_token):
        r = await rpc(bad, "SendMessage", params, **{"A2A-Version": "1.0"})
        assert r.status_code == 401, bad
    # A bearer token works as well as x-api-key.
    async with http(None, Authorization=f"Bearer {key}", **{"A2A-Version": "1.0"}) as h:
        r = await h.post("/flowdesk/a2a", json={"jsonrpc": "2.0", "id": 1, "method": "GetTask", "params": {"id": "nope"}})
    assert r.status_code == 200 and r.json()["error"]["code"] == -32001  # task not found, but let in

    # The A2A key is not a device token: FlowDesk cannot connect with it.
    assert store.find_by_token(key) is None
    assert key not in everything_stored(store.database) and store.get(device.id).a2a_key_hash

    store.revoke_a2a_key(device.id)
    assert (await rpc(key, "SendMessage", params, **{"A2A-Version": "1.0"})).status_code == 401


async def test_a_key_reaches_only_its_own_computers_a2a_tasks(store, broker):
    _, key, _ = await computer(store, broker, questions=[APPROVAL])
    [first] = await send(key, "Enter Ada in the ERP")
    task_id = first.message.task_id

    other, _ = store.pair("Back office")
    _, other_key = store.create_a2a_key(other.id)
    await FakeFlowDesk(broker, other).connect()
    c = await client(other_key)
    with pytest.raises(Exception, match="not found|TaskNotFound"):
        await c.get_task(pb.GetTaskRequest(id=task_id))
    await c.close()

    # A chat task on the same computer is not an A2A task.
    await broker.set_task_device("chat-task", store.find_by_a2a_key(key).id)
    await broker.append_event("chat-task", {"type": "dispatched", "via": "chat"})
    c = await client(key)
    with pytest.raises(Exception, match="not found|TaskNotFound"):
        await c.get_task(pb.GetTaskRequest(id="chat-task"))
    await c.close()


# ---- whole tasks -----------------------------------------------------------------------------


async def test_a_blocking_client_gets_the_question_then_the_result(store, broker):
    """Langflow's A2A Agent component sends one message and waits, and never sends a task id."""
    _, key, flowdesk = await computer(store, broker, questions=[APPROVAL])

    [first] = await asyncio.wait_for(send(key, "Open the ERP and enter Ada Lovelace, then save.",
                                          data={"name": "Ada Lovelace"}, application="ERP"), 10)
    start = flowdesk.received[0]["task"]
    assert start["instructions"] == "Open the ERP and enter Ada Lovelace, then save."
    assert start["data"] == {"name": "Ada Lovelace"} and start["application"] == "ERP"
    assert start["requireApproval"] is True and start["allowUserInput"] is True
    assert start["llm"]["apiKey"] == "test-api-key"

    # The question comes back as FlowDesk's message, which such a client shows as text.
    assert first.HasField("message")
    question = texts(first.message.parts)
    assert "asks for approval: Save customer Ada Lovelace?" in question
    assert "What FlowDesk sees: http://lg.test/flowdesk/screenshots/" in question
    assert "do not answer for them" in question
    assert get_data_parts(first.message.parts)[0]["state"] == "input-required"
    assert flowdesk.replies == []  # nothing is answered for the person

    [second] = await asyncio.wait_for(send(key, "yes"), 10)
    assert flowdesk.replies == [{"taskId": start["taskId"], "requestId": "req-2", "kind": "approved"}]  # a bare yes is the approval, not a note
    task = second.task
    assert task.id == start["taskId"]
    assert task.status.state == pb.TaskState.TASK_STATE_COMPLETED
    result = texts(task.artifacts[0].parts)
    assert "FlowDesk finished the task on Front desk." in result
    assert "Saved customer Ada Lovelace." in result
    assert "'Save customer Ada Lovelace?' -> approved" in result
    assert [m.role for m in task.history] == [pb.Role.ROLE_USER, pb.Role.ROLE_AGENT, pb.Role.ROLE_USER]
    assert "test-api-key" not in str(first) + str(second)

    # The next message starts a new task.
    [third] = await asyncio.wait_for(send(key, "Enter Bob"), 10)
    assert third.task.id != task.id and third.task.status.state == pb.TaskState.TASK_STATE_COMPLETED


async def test_a_no_with_a_note_rejects_the_step_and_other_questions_get_answers(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[APPROVAL, (p.KIND_QUESTION, "Which email?")])
    await send(key, "Enter Ada")
    [second] = await asyncio.wait_for(send(key, "No, fix the email first"), 10)
    assert flowdesk.replies[0]["kind"] == "rejected" and flowdesk.replies[0]["text"] == "No, fix the email first"
    assert "has a question: Which email?" in texts(second.message.parts)
    [third] = await asyncio.wait_for(send(key, "ada@example.com"), 10)
    assert (flowdesk.replies[1]["kind"], flowdesk.replies[1]["text"]) == ("answered", "ada@example.com")
    assert third.task.status.state == pb.TaskState.TASK_STATE_COMPLETED


async def test_a_streaming_client_sees_each_step_and_answers_on_the_task(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[APPROVAL])
    events = await asyncio.wait_for(send(key, "Enter Ada", streaming=True), 10)

    assert events[0].task.status.state == pb.TaskState.TASK_STATE_SUBMITTED
    task_id = events[0].task.id
    updates = [e.status_update for e in events[1:] if e.HasField("status_update")]
    assert updates[0].status.state == pb.TaskState.TASK_STATE_WORKING
    shots = [part.url for u in updates for part in u.status.message.parts if part.url]
    assert shots and shots[0].startswith("http://lg.test/flowdesk/screenshots/")
    assert any("Step 1: Clicked left at (100, 200)" in texts(u.status.message.parts) for u in updates)
    assert updates[-1].status.state == pb.TaskState.TASK_STATE_INPUT_REQUIRED  # and the stream ends there

    events = await asyncio.wait_for(send(key, "yes", task_id=task_id, streaming=True), 10)
    assert flowdesk.replies[0]["kind"] == "approved"
    artifact = next(e.artifact_update for e in events if e.HasField("artifact_update"))
    assert "Saved customer Ada Lovelace." in texts(artifact.artifact.parts)
    assert events[-1].status_update.status.state == pb.TaskState.TASK_STATE_COMPLETED

    # An ended task takes no more messages.
    c = await client(key)
    with pytest.raises(Exception, match="has ended"):
        [r async for r in c.send_message(user("again", task_id))]
    await c.close()


async def test_stop_ends_a_waiting_or_running_task(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[APPROVAL])
    await send(key, "Enter Ada")
    [stopped] = await asyncio.wait_for(send(key, "stop"), 10)
    assert flowdesk.replies[-1]["kind"] == "dismissed"
    # A blocking client gets FlowDesk's word on it as a message (Langflow takes any other final task as its own error).
    assert ended_state(stopped) == "canceled" and "FlowDesk stopped before finishing" in texts(stopped.message.parts)
    c = await client(key)
    task = await c.get_task(pb.GetTaskRequest(id=stopped.message.task_id))
    await c.close()
    assert task.status.state == pb.TaskState.TASK_STATE_CANCELED

    _, key2, silent = await computer(store, broker, cls=SilentFlowDesk)
    c = await client(key2)
    request = user("Enter Bob")
    request.configuration.return_immediately = True
    [started] = [r async for r in c.send_message(request)]
    task = await asyncio.wait_for(c.cancel_task(pb.CancelTaskRequest(id=started.task.id)), 10)
    await c.close()
    assert task.status.state == pb.TaskState.TASK_STATE_CANCELED
    assert any(m["type"] == p.CANCEL for m in silent.received)


async def test_a_long_task_answers_still_working_and_the_next_message_checks_on_it(store, broker, monkeypatch):
    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "1")
    monkeypatch.setattr(a2a_module, "POLL_SECONDS", 0.1)
    _, key, silent = await computer(store, broker, cls=SilentFlowDesk)

    [first] = await asyncio.wait_for(send(key, "Enter 500 customers"), 10)
    assert "FlowDesk is still working on Front desk. Last step (0): Typing the customer" in texts(first.message.parts)
    [second] = await asyncio.wait_for(send(key, "Enter Bob too"), 10)
    assert texts(second.message.parts).startswith("FlowDesk is still working on the earlier task, so this message did not start a new one.")
    assert [m["type"] for m in silent.received] == [p.START]  # still one task

    # It ends while nobody waits: the next message gets that end instead of starting a new task.
    timing = {"model": "00:01:10", "modelTurns": 14, "acting": "00:00:20", "readingScreen": "00:00:05", "waitingForPeople": "00:00:00"}
    await silent._finish("succeeded", "Entered 500 customers.", timing)
    [third] = await asyncio.wait_for(send(key, "how is it going?"), 10)
    assert third.task.status.state == pb.TaskState.TASK_STATE_COMPLETED
    assert "Entered 500 customers." in texts(third.task.artifacts[0].parts)
    # Where the time went comes with the result, for a client that wants to show it.
    [data] = get_data_parts(third.task.artifacts[0].parts)
    assert data["timing"] == timing
    assert [m["type"] for m in silent.received] == [p.START]


QUESTION = (p.KIND_QUESTION, "Which email?")


async def send_in(key: str, text: str, context_id: str) -> list:
    """A message from a client that names its conversation."""
    c = await client(key)
    try:
        request = user(text)
        request.message.context_id = context_id
        return [r async for r in c.send_message(request)]
    finally:
        await c.close()


async def test_a_message_taken_as_the_answer_says_so_but_a_bare_yes_does_not(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[QUESTION, APPROVAL])
    await send(key, "Enter Ada")
    [second] = await asyncio.wait_for(send(key, "Open the browser and fill in the sign-up form"), 10)
    assert flowdesk.replies[0] == {"taskId": flowdesk.task["taskId"], "requestId": "req-2", "kind": "answered",
                                   "text": "Open the browser and fill in the sign-up form"}
    text = texts(second.message.parts)
    assert text.startswith('Your message was taken as the answer to FlowDesk\'s question "Which email?". If you meant it '
                           'as a new task, send it again starting with "new task:"')
    assert "asks for approval: Save customer Ada Lovelace?" in text  # what FlowDesk says next follows
    [third] = await asyncio.wait_for(send(key, "yes"), 10)
    assert "taken as the answer" not in texts(third.task.artifacts[0].parts)


async def test_a_new_task_while_one_waits_is_asked_about_and_yes_replaces_it(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[QUESTION])
    await send(key, "Enter Ada")
    first = flowdesk.task["taskId"]
    [asked] = await asyncio.wait_for(send(key, "New task: Open the notes app and write hello"), 10)
    text = texts(asked.message.parts)
    assert text.startswith('FlowDesk on Front desk is busy with a task: "Enter Ada", and is waiting for an answer to: '
                           '"Which email?". It only does one task at a time.')
    assert 'Stop that task and start your new one ("Open the notes app and write hello")? Reply yes' in text
    [data] = get_data_parts(asked.message.parts)
    assert (data["state"], data["kind"], data["taskId"]) == ("input-required", "confirm-new-task", first)
    assert flowdesk.replies == [] and [m["type"] for m in flowdesk.received] == [p.START]  # nothing stopped yet

    [started] = await asyncio.wait_for(send(key, "yes"), 10)
    assert flowdesk.replies == [{"taskId": first, "requestId": "req-2", "kind": "dismissed"}]
    second = [m["task"] for m in flowdesk.received if m["type"] == p.START][-1]
    assert second["instructions"] == "Open the notes app and write hello" and second["taskId"] != first
    assert started.task.id == second["taskId"] and started.task.status.state == pb.TaskState.TASK_STATE_COMPLETED
    assert flowdesk.results[0]["outcome"] == "cancelled"


async def test_no_keeps_the_earlier_task_and_shows_its_question_again(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[QUESTION])
    await send(key, "Enter Ada")
    await send(key, "new task - Open the notes app")
    [kept] = await asyncio.wait_for(send(key, "no"), 10)
    text = texts(kept.message.parts)
    assert text.startswith("The earlier task goes on; the new task was not started.")
    assert "has a question: Which email?" in text
    [done] = await asyncio.wait_for(send(key, "ada@example.com"), 10)
    assert (flowdesk.replies[0]["kind"], flowdesk.replies[0]["text"]) == ("answered", "ada@example.com")
    assert done.task.status.state == pb.TaskState.TASK_STATE_COMPLETED
    assert [m["type"] for m in flowdesk.received] == [p.START, p.REPLY]  # one task, one answer


async def test_another_message_drops_the_new_task_and_goes_to_the_earlier_one(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[QUESTION])
    await send(key, "Enter Ada")
    await send(key, "new task: Open the notes app")
    [done] = await asyncio.wait_for(send(key, "ada@example.com"), 10)
    assert (flowdesk.replies[0]["kind"], flowdesk.replies[0]["text"]) == ("answered", "ada@example.com")
    assert done.task.status.state == pb.TaskState.TASK_STATE_COMPLETED
    # The dropped new task does not come back on a later yes.
    [next_task] = await asyncio.wait_for(send(key, "Enter Bob"), 10)
    assert [m["task"]["instructions"] for m in flowdesk.received if m["type"] == p.START] == ["Enter Ada", "Enter Bob"]
    assert next_task.task.status.state == pb.TaskState.TASK_STATE_COMPLETED


async def test_a_new_task_while_one_runs_is_asked_about_and_yes_stops_it(store, broker, monkeypatch):
    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "1")
    monkeypatch.setattr(a2a_module, "POLL_SECONDS", 0.1)
    _, key, silent = await computer(store, broker, cls=SilentFlowDesk)
    await send(key, "Enter 500 customers")
    [still] = await asyncio.wait_for(send(key, "Enter Bob too"), 10)
    assert 'To start it as a new task, send it again starting with "new task:"' in texts(still.message.parts)
    [asked] = await asyncio.wait_for(send(key, "new task: Enter Bob"), 10)
    assert 'is busy with a task: "Enter 500 customers", and is still working on it.' in texts(asked.message.parts)
    assert [m["type"] for m in silent.received] == [p.START]
    await asyncio.wait_for(send(key, "yes"), 10)
    assert [m["type"] for m in silent.received] == [p.START, p.CANCEL, p.START]
    assert silent.received[-1]["task"]["instructions"] == "Enter Bob"


async def test_new_task_with_nothing_running_just_starts_it(store, broker):
    _, key, flowdesk = await computer(store, broker)
    [done] = await asyncio.wait_for(send(key, "new task: Enter Ada"), 10)
    assert flowdesk.received[0]["task"]["instructions"] == "Enter Ada"
    assert done.task.status.state == pb.TaskState.TASK_STATE_COMPLETED


async def test_a_message_from_another_conversation_is_asked_about_once_the_client_keeps_its_conversation(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[QUESTION, QUESTION])
    await send_in(key, "Enter Ada", "chat-1")
    await send_in(key, "ada@example.com", "chat-1")  # the same conversation again: this client keeps its id
    assert len(flowdesk.replies) == 1
    [asked] = await asyncio.wait_for(send_in(key, "Open the notes app", "chat-2"), 10)
    assert texts(asked.message.parts).startswith('FlowDesk on Front desk is busy with a task from another conversation: "Enter Ada"')
    assert len(flowdesk.replies) == 1  # not taken as the answer
    [kept] = await asyncio.wait_for(send_in(key, "no", "chat-2"), 10)
    assert "has a question: Which email?" in texts(kept.message.parts)


async def test_a_client_with_a_new_conversation_id_each_time_still_answers(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[QUESTION])
    await send_in(key, "Enter Ada", "id-1")
    [done] = await asyncio.wait_for(send_in(key, "ada@example.com", "id-2"), 10)
    assert (flowdesk.replies[0]["kind"], flowdesk.replies[0]["text"]) == ("answered", "ada@example.com")
    assert done.task.status.state == pb.TaskState.TASK_STATE_COMPLETED


async def test_get_task_subscribe_and_return_immediately(store, broker):
    _, key, silent = await computer(store, broker, cls=SilentFlowDesk)
    c = await client(key)
    request = user("Enter Ada")
    request.configuration.return_immediately = True
    [r] = [r async for r in c.send_message(request)]
    task_id = r.task.id
    assert r.task.status.state in (pb.TaskState.TASK_STATE_SUBMITTED, pb.TaskState.TASK_STATE_WORKING)

    got = await c.get_task(pb.GetTaskRequest(id=task_id, history_length=1))
    assert got.status.state == pb.TaskState.TASK_STATE_WORKING and len(got.history) == 1
    await c.close()

    async def finish_soon():
        await asyncio.sleep(0.3)
        await silent._finish("succeeded", "Done.")

    finisher = asyncio.create_task(finish_soon())
    c = await client(key, streaming=True)
    events = await asyncio.wait_for(_collect(c.subscribe(pb.SubscribeToTaskRequest(id=task_id))), 10)
    await c.close()
    await finisher
    assert events[0].task.id == task_id
    assert events[-1].status_update.status.state == pb.TaskState.TASK_STATE_COMPLETED


async def _collect(stream) -> list:
    return [e async for e in stream]


async def test_an_offline_or_busy_computer_turns_the_task_away(store, broker):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    [r] = await send(key, "Enter Ada")
    assert ended_state(r) == "rejected"
    assert "FlowDesk on Front desk is not connected" in texts(r.message.parts)
    [r] = await send(key, "Enter Ada", streaming=True)          # streaming clients get the rejected task itself
    assert r.task.status.state == pb.TaskState.TASK_STATE_REJECTED

    # Busy with another task this server sent (from another server process, say) that waits for an answer.
    flowdesk = FakeFlowDesk(broker, device)
    await flowdesk.connect()
    await broker.set_task_device("other-1", device.id)
    await broker.append_event("other-1", {"type": "dispatched", "via": "a2a"})
    await broker.append_event("other-1", {"type": p.INPUT_REQUEST, "request": {"prompt": "Save?"}})
    flowdesk.task = {"taskId": "other-1"}
    await flowdesk.report_status()
    [r] = await send(key, "Enter Ada")
    assert ended_state(r) == "rejected"
    assert "is waiting for an answer to an earlier task ('Save?')" in texts(r.message.parts)
    assert not [m for m in flowdesk.received if m["type"] in (p.START, p.CANCEL)]


async def test_a_task_the_server_no_longer_knows_is_stopped_to_make_room(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[APPROVAL])
    await send(key, "Enter Ada")
    status = (await broker.list_statuses())[flowdesk.device.id]
    busy = await make_room(broker, flowdesk.device.id, status)
    assert busy == ("FlowDesk on Front desk is waiting for an answer to an earlier task ('Save customer Ada Lovelace?'). "
                    "Answer it, or send stop, or press Stop in FlowDesk, before a new task can start.")
    assert not [m for m in flowdesk.received if m["type"] == p.CANCEL]  # a task someone can still answer is kept

    # After a restart with the in-memory broker, the server no longer knows the task FlowDesk is on.
    flowdesk.task = {"taskId": "forgotten"}
    await flowdesk.report_status()
    status = (await broker.list_statuses())[flowdesk.device.id]
    assert await make_room(broker, flowdesk.device.id, status) is None
    assert [m["taskId"] for m in flowdesk.received if m["type"] == p.CANCEL] == ["forgotten"]


async def test_a_lost_task_fails_instead_of_waiting_forever(store, broker, monkeypatch):
    monkeypatch.setattr(a2a_module, "POLL_SECONDS", 0.05)
    monkeypatch.setattr(a2a_module, "LOST_TASK_GRACE_SECONDS", 0.2)
    _, key, silent = await computer(store, broker, cls=SilentFlowDesk)

    async def restart():
        while silent.task is None:
            await asyncio.sleep(0.01)
        await asyncio.sleep(0.05)
        silent.task = None  # FlowDesk restarted and says hello without the task
        await silent.connect()

    restarter = asyncio.create_task(restart())
    [r] = await asyncio.wait_for(send(key, "Enter Ada"), 10)
    await restarter
    assert ended_state(r) == "failed"
    assert "restarted or reconnected without this task" in texts(r.message.parts)


async def test_version_0_3_clients_use_the_same_endpoint(store, broker):
    _, key, flowdesk = await computer(store, broker)
    r = await rpc(key, "message/send", {"message": {"messageId": "m1", "role": "user", "kind": "message",
                                                    "parts": [{"kind": "text", "text": "Enter Ada"}]}})
    result = r.json()["result"]
    assert result["kind"] == "task" and result["status"]["state"] == "completed"
    assert "Saved customer Ada Lovelace." in result["artifacts"][0]["parts"][0]["text"]
    r = await rpc(key, "tasks/get", {"id": result["id"]})
    assert r.json()["result"]["status"]["state"] == "completed"


async def test_approvals_can_be_switched_off_for_a2a(store, broker, monkeypatch):
    monkeypatch.setenv("FLOWDESK_A2A_REQUIRE_APPROVAL", "false")
    _, key, flowdesk = await computer(store, broker)
    await send(key, "Enter Ada")
    assert flowdesk.received[0]["task"]["requireApproval"] is False


async def test_a_task_may_say_how_many_steps_it_takes(store, broker, monkeypatch):
    _, key, flowdesk = await computer(store, broker)
    await send(key, "Play the game", maxSteps=150, application="Chrome")
    task = flowdesk.received[0]["task"]
    assert task["maxSteps"] == 150 and task["application"] == "Chrome" and "data" not in task

    with pytest.raises(Exception, match="maxSteps must be a whole number from 1 to 500"):
        await send(key, "Play the game", maxSteps=0)

    # Without one, the server's own limit, if it has one.
    monkeypatch.setenv("FLOWDESK_MAX_STEPS", "120")
    from flowdesk_server.config import get_config

    get_config.cache_clear()
    await send(key, "Play again")
    assert [m["task"].get("maxSteps") for m in flowdesk.received if m["type"] == p.START] == [150, 120]


# ---- admin page and CLI ----------------------------------------------------------------------


def test_the_admin_api_creates_replaces_and_deletes_a_computers_a2a_key(store):
    device, _ = store.pair("Front desk")
    client = TestClient(app)
    admin = {"Authorization": "Bearer admin-secret"}
    assert client.post(f"/flowdesk/devices/{device.id}/a2a-key").status_code == 401
    first = client.post(f"/flowdesk/devices/{device.id}/a2a-key", headers=admin).json()["a2aKey"]
    second = client.post(f"/flowdesk/devices/{device.id}/a2a-key", headers=admin).json()["a2aKey"]
    assert first.startswith("flowdesk_a2a_") and first != second
    assert store.find_by_a2a_key(first) is None and store.find_by_a2a_key(second).id == device.id

    listed = client.get("/flowdesk/devices", headers=admin)
    assert listed.json()[0]["hasA2aKey"] is True and second not in listed.text
    assert client.delete(f"/flowdesk/devices/{device.id}/a2a-key", headers=admin).status_code == 204
    assert store.find_by_a2a_key(second) is None
    assert client.delete(f"/flowdesk/devices/{device.id}/a2a-key", headers=admin).status_code == 404
    assert client.post("/flowdesk/devices/nope/a2a-key", headers=admin).status_code == 404


def test_the_cli_creates_and_deletes_a2a_keys(tmp_path, capsys):
    path = str(tmp_path / "cli" / "devices.json")
    cli(["--store", path, "pair", "Laptop"])
    device_id = capsys.readouterr().out.split("(id ")[1].split(")")[0]
    assert cli(["--store", path, "a2a-key", device_id]) == 0
    key = next(line for line in capsys.readouterr().out.splitlines() if line.startswith("flowdesk_a2a_"))
    from flowdesk_server.devices import DeviceStore

    assert DeviceStore(path).find_by_a2a_key(key).id == device_id
    assert cli(["--store", path, "a2a-key", device_id, "--revoke"]) == 0
    assert DeviceStore(path).find_by_a2a_key(key) is None
