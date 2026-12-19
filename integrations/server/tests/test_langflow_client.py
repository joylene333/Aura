"""Langflow's A2A Agent component, as it calls a remote agent, against this server on a real port: the same code
(lfx's build_a2a_client and call_a2a_agent, with its SSRF checks and its x-api-key header), with a simulated
FlowDesk. Runs where Langflow's lfx package is installed (pip install lfx)."""

import asyncio
import socket
import threading

import pytest

from flowdesk_server import protocol as p
from flowdesk_server.server import app

from fakes import FakeFlowDesk
from test_langflow_flow import FLOW

pytest.importorskip("a2a")
lfx_a2a = pytest.importorskip("lfx.components.models_and_agents.a2a_agent")
ssrf = pytest.importorskip("lfx.utils.ssrf_protection")
uvicorn = pytest.importorskip("uvicorn")


@pytest.fixture
async def server_url():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    server = uvicorn.Server(uvicorn.Config(app, host="127.0.0.1", port=port, log_level="warning"))
    thread = threading.Thread(target=server.run, daemon=True)
    thread.start()
    while not server.started:
        await asyncio.sleep(0.05)
    yield f"http://127.0.0.1:{port}/flowdesk/a2a"
    server.should_exit = True
    await asyncio.to_thread(thread.join, 5)


async def langflow(url: str, key: str, text: str) -> str:
    """What Langflow's A2A Agent component does with its Agent URL, API key and message (_call_external_agent)."""
    url = lfx_a2a._agent_base_url(url)
    _, ips = await asyncio.to_thread(ssrf.validate_and_resolve_connector_url, url)
    client = lfx_a2a.build_a2a_client(url, ips, api_key=key, timeout=30)
    try:
        async with client:
            return await lfx_a2a.call_a2a_agent(url, text, httpx_client=client)
    except Exception as e:
        raise ValueError(f"Failed to call A2A agent at {url}: {e}") from e


async def test_langflow_relays_the_question_and_the_persons_answer(store, broker, server_url):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = FakeFlowDesk(broker, device, questions=[(p.KIND_APPROVAL, "Save customer Ada Lovelace?")])
    await flowdesk.connect()

    # The card URL from the admin page works as the Agent URL too.
    question = await asyncio.wait_for(langflow(server_url + "/.well-known/agent-card.json", key,
                                               "Open the ERP and enter customer Ada Lovelace, then save."), 30)
    assert question.startswith("FlowDesk on Front desk asks for approval: Save customer Ada Lovelace?")
    assert "Ask the person and send their answer back; do not answer for them." in question
    assert flowdesk.replies == []

    result = await asyncio.wait_for(langflow(server_url, key, "yes"), 30)
    assert flowdesk.replies[0]["kind"] == p.REPLY_APPROVED
    assert result.startswith("FlowDesk finished the task on Front desk.")
    assert "FlowDesk's summary: Saved customer Ada Lovelace." in result


async def test_langflow_shows_why_a_task_did_not_run_or_stopped_as_flowdesks_reply(store, broker, server_url):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    # Not an error of the tool call: FlowDesk's own word, so the agent can tell the person.
    offline = await asyncio.wait_for(langflow(server_url, key, "Enter Ada"), 30)
    assert offline.startswith("FlowDesk on Front desk is not connected")

    flowdesk = FakeFlowDesk(broker, device, questions=[(p.KIND_APPROVAL, "Save customer Ada Lovelace?")])
    await flowdesk.connect()
    await asyncio.wait_for(langflow(server_url, key, "Enter Ada"), 30)
    stopped = await asyncio.wait_for(langflow(server_url, key, "stop"), 30)
    assert stopped.startswith("FlowDesk stopped before finishing on Front desk.")

    with pytest.raises(ValueError, match="A2A key"):
        await asyncio.wait_for(langflow(server_url, "flowdesk_a2a_wrong", "Enter Ada"), 30)


async def test_the_shipped_flows_a2a_agent_reaches_flowdesk(store, broker, server_url):
    """The A2A Agent component with the settings in integrations/langflow/flowdesk-flow.json, run as Langflow runs it."""
    import json
    from urllib.parse import urlsplit

    flow = json.loads(FLOW.read_text())
    [node] = [n["data"]["node"] for n in flow["data"]["nodes"] if n["id"] == "A2AAgent-FlwDk"]
    t = node["template"]
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = FakeFlowDesk(broker, device, questions=[(p.KIND_APPROVAL, "Save customer Ada Lovelace?")])
    await flowdesk.connect()

    component = lfx_a2a.A2AAgentComponent()
    # The flow's own Agent URL path, on this test server's port; the key Langflow would read from FLOWDESK_A2A_KEY.
    url = urlsplit(server_url)._replace(path=urlsplit(t["agent_url"]["value"]).path).geturl()
    component.set_attributes({"mode": t["mode"]["value"], "agent_url": url, "api_key": key,
                              "timeout": t["timeout"]["value"], "input_value": "Enter customer Ada Lovelace, then save."})
    question = await asyncio.wait_for(component.send_to_agent(), 30)
    assert "asks for approval: Save customer Ada Lovelace?" in str(getattr(question, "text", question))
    component.set_attributes({"input_value": "yes"})
    done = await asyncio.wait_for(component.send_to_agent(), 30)
    assert "FlowDesk finished the task on Front desk." in str(getattr(done, "text", done))


async def test_the_shipped_flows_web_search_tool_reaches_flowdesk(store, broker, server_url):
    """The flow's second A2A Agent (web search), run as Langflow runs it: FlowDesk's answer is the tool's reply."""
    import json
    from urllib.parse import urlsplit

    from test_search import ANSWER, SearchingFlowDesk

    flow = json.loads(FLOW.read_text())
    [node] = [n["data"]["node"] for n in flow["data"]["nodes"] if n["id"] == "A2AAgent-WbSrc"]
    t = node["template"]
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = SearchingFlowDesk(broker, device)
    await flowdesk.connect()

    component = lfx_a2a.A2AAgentComponent()
    url = urlsplit(server_url)._replace(path=urlsplit(t["agent_url"]["value"]).path).geturl()
    component.set_attributes({"mode": t["mode"]["value"], "agent_url": url, "api_key": key,
                              "timeout": t["timeout"]["value"], "input_value": "Who designed the Eiffel Tower?"})
    answer = await asyncio.wait_for(component.send_to_agent(), 30)
    assert str(getattr(answer, "text", answer)).strip() == ANSWER
    assert flowdesk.searches[0]["query"] == "Who designed the Eiffel Tower?"

    # The card URL works as the Agent URL too.
    assert (await asyncio.wait_for(langflow(url + "/.well-known/agent-card.json", key, "Eiffel Tower"), 30)).strip() == ANSWER


async def test_stopping_the_flow_while_flowdesk_works_stops_flowdesk(store, broker, server_url, monkeypatch):
    """Stop in Langflow (or Robility Flow) cancels the running flow, which closes its call to this server: nothing else
    reaches FlowDesk, so the hang-up itself stops the task on the computer."""
    from flowdesk_server import a2a as a2a_module
    from test_a2a import SilentFlowDesk

    monkeypatch.setattr(a2a_module, "POLL_SECONDS", 0.1)

    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = SilentFlowDesk(broker, device)
    await flowdesk.connect()

    call = asyncio.ensure_future(langflow(server_url, key, "Enter 500 customers"))
    for _ in range(100):
        if any(m["type"] == p.START for m in flowdesk.received):
            break
        await asyncio.sleep(0.05)
    call.cancel()  # the person presses Stop
    with pytest.raises(asyncio.CancelledError):
        await call

    for _ in range(100):
        if any(m["type"] == p.CANCEL for m in flowdesk.received):
            break
        await asyncio.sleep(0.05)
    assert [m["type"] for m in flowdesk.received] == [p.START, p.CANCEL]

    # The person knows it stopped: their next message starts a new task rather than reporting the old one's end.
    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "1")
    nxt = await asyncio.wait_for(langflow(server_url, key, "Enter Bob"), 30)
    assert "FlowDesk stopped before finishing" not in nxt and "FlowDesk is still working" in nxt
    assert [m["type"] for m in flowdesk.received].count(p.START) == 2


async def test_a_caller_that_stays_does_not_stop_the_task(store, broker, server_url, monkeypatch):
    from flowdesk_server import a2a as a2a_module

    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "1")
    monkeypatch.setattr(a2a_module, "POLL_SECONDS", 0.1)
    from test_a2a import SilentFlowDesk

    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = SilentFlowDesk(broker, device)
    await flowdesk.connect()
    working = await asyncio.wait_for(langflow(server_url, key, "Enter 500 customers"), 30)
    assert "FlowDesk is still working" in working
    await asyncio.sleep(1)
    assert p.CANCEL not in [m["type"] for m in flowdesk.received]


async def test_langflows_a2a_agent_does_web_work_in_plain_words(store, broker, server_url):
    """An A2A Agent component whose Agent URL ends in /routines, asked in plain words, as in a Robility Flow playground."""
    from test_routines import PROMPTS, RoutineFlowDesk

    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = RoutineFlowDesk(broker, device, features=PROMPTS, progress=["Opened https://example.org/legislation"])
    await flowdesk.connect()
    prompt = ("Open https://example.org/legislation, select the category as Corporate Tax, click Search and download "
              "the PDF files")
    component = lfx_a2a.A2AAgentComponent()
    component.set_attributes({"mode": "External", "agent_url": server_url + "/routines", "api_key": key, "timeout": 900,
                              "input_value": prompt})
    answer = str(getattr(reply := await asyncio.wait_for(component.send_to_agent(), 30), "text", reply))
    assert answer.startswith("Learned it.") and "saved as the routine" in answer and "- A.pdf: saved" in answer
    assert flowdesk.runs[0]["prompt"] == prompt


async def test_stopping_the_flow_stops_the_web_routine(store, broker, server_url, monkeypatch):
    """Stop in Langflow (or Robility Flow) hangs up the call, which stops the routine on the computer."""
    from flowdesk_server import routines as routines_module
    from test_routines import PROMPTS, RoutineFlowDesk

    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.1)
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = RoutineFlowDesk(broker, device, features=PROMPTS, delay=60)
    await flowdesk.connect()
    call = asyncio.ensure_future(langflow(server_url + "/routines", key, "Open https://example.org/ and get the PDFs"))
    for _ in range(100):
        if flowdesk.runs:
            break
        await asyncio.sleep(0.05)
    call.cancel()  # the person presses Stop
    with pytest.raises(asyncio.CancelledError):
        await call
    for _ in range(100):
        if flowdesk.cancelled:
            break
        await asyncio.sleep(0.05)
    assert flowdesk.cancelled == [flowdesk.runs[0]["runId"]]


async def test_closing_a_routine_stream_stops_the_run(store, broker, server_url, monkeypatch):
    import httpx
    from a2a.client.client import ClientConfig
    from a2a.client.client_factory import create_client
    from a2a.helpers.proto_helpers import new_text_part
    from a2a.types import a2a_pb2 as pb

    from flowdesk_server import routines as routines_module
    from test_routines import PROMPTS, RoutineFlowDesk

    monkeypatch.setattr(routines_module, "POLL_SECONDS", 0.1)
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = RoutineFlowDesk(broker, device, features=PROMPTS, delay=60, progress=["Opened the page"])
    await flowdesk.connect()
    client = await create_client(server_url + "/routines", client_config=ClientConfig(
        streaming=True, httpx_client=httpx.AsyncClient(headers={"x-api-key": key}, timeout=30)))
    message = pb.Message(message_id="m-1", role=pb.Role.ROLE_USER, parts=[new_text_part("Open https://example.org/ and get the PDFs")])
    try:
        async for event in client.send_message(pb.SendMessageRequest(message=message)):
            if event.HasField("status_update"):
                break  # the caller goes away after the first step
    finally:
        await client.close()
    for _ in range(100):
        if flowdesk.cancelled:
            break
        await asyncio.sleep(0.05)
    assert flowdesk.cancelled == [flowdesk.runs[0]["runId"]]
