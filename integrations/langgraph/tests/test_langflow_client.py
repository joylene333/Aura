"""Langflow's A2A Agent component, as it calls a remote agent, against this server on a real port: the same code
(lfx's build_a2a_client and call_a2a_agent, with its SSRF checks and its x-api-key header), with a simulated
FlowDesk. Runs where Langflow's lfx package is installed (pip install lfx)."""

import asyncio
import socket
import threading

import pytest

from flowdesk_langgraph import protocol as p
from flowdesk_langgraph.server import app

from fakes import FakeFlowDesk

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


async def test_langflow_shows_why_a_task_did_not_run(store, broker, server_url):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    with pytest.raises(ValueError, match="REJECTED.*FlowDesk on Front desk is not connected"):
        await asyncio.wait_for(langflow(server_url, key, "Enter Ada"), 30)
    with pytest.raises(ValueError, match="A2A key"):
        await asyncio.wait_for(langflow(server_url, "flowdesk_a2a_wrong", "Enter Ada"), 30)
