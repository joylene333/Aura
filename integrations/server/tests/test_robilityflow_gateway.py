"""RobilityFlow's model gateway (integrations/robilityflow/backend/flowdesk_gateway.py) with the FlowDesk component, this
server, a simulated computer that calls the gateway as FlowDesk does, and a stand-in for the model's provider. They check
that the token arrives, that the right model is asked for, and that the provider's key never reaches FlowDesk."""

import asyncio
import importlib.util
import json
import re
import socket
import sys
import threading
import time
from contextlib import asynccontextmanager
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace

import httpx
import pytest

pytest.importorskip("langflow")
pytest.importorskip("aiosqlite")
import uvicorn  # noqa: E402
from cryptography.fernet import Fernet  # noqa: E402
from fastapi import FastAPI, Request  # noqa: E402
from fastapi.responses import JSONResponse  # noqa: E402
from langchain_core.callbacks import BaseCallbackHandler  # noqa: E402
from langchain_openai import ChatOpenAI  # noqa: E402
from lfx.base.agents.token_callback import TokenUsageCallbackHandler  # noqa: E402
from lfx.base.models import unified_models  # noqa: E402
from pydantic import SecretStr  # noqa: E402
from sqlalchemy.ext.asyncio import create_async_engine  # noqa: E402
from sqlmodel.ext.asyncio.session import AsyncSession  # noqa: E402

from flowdesk_server import protocol as p  # noqa: E402
from flowdesk_server.config import get_config  # noqa: E402
from flowdesk_server.this_computer import ITSELF  # noqa: E402
from test_flowdesk_component import module, new_template, of, refresh  # noqa: E402
from test_robilityflow_components import SlowFlowDesk, paired, server  # noqa: E402, F401
from fakes import FakeFlowDesk  # noqa: E402

FILE = Path(__file__).parents[2] / "robilityflow" / "backend" / "flowdesk_gateway.py"
PROVIDER_KEY = "provider-" + "key-kept-in-robilityflow"
USER = "11111111-1111-1111-1111-111111111111"
MODEL = {"name": "test-model", "provider": "Test Provider", "metadata": {}}
PICTURE = "data:image/png;base64," + "QUJD" * 20
CLICK = {"type": "function", "function": {"name": "click", "description": "Clicks", "parameters": {
    "type": "object", "properties": {"x": {"type": "integer"}}}}}


@asynccontextmanager
async def serving(app):
    with socket.socket() as s:
        s.bind((ITSELF, 0))
        port = s.getsockname()[1]
    running = uvicorn.Server(uvicorn.Config(app, host=ITSELF, port=port, log_level="warning"))
    thread = threading.Thread(target=running.run, daemon=True)
    thread.start()
    while not running.started:
        await asyncio.sleep(0.02)
    try:
        yield f"http://{ITSELF}:{port}"
    finally:
        running.should_exit = True
        await asyncio.to_thread(thread.join, 5)


class Provider:
    """An OpenAI-compatible provider: notes each call and answers with `answer`, after `delay` seconds."""

    def __init__(self):
        self.calls: list[dict] = []
        self.keys: list[str] = []
        self.message = {"role": "assistant", "content": None, "tool_calls": [
            {"id": "call_1", "type": "function", "function": {"name": "click", "arguments": '{"x": 5}'}}]}
        self.status, self.delay = 200, 0.0
        self.error: dict = {}
        self.app = FastAPI()
        self.app.post("/v1/chat/completions")(self.answer)

    async def answer(self, request: Request):
        self.keys.append(request.headers.get("authorization", ""))
        self.calls.append(await request.json())
        await asyncio.sleep(self.delay)
        if self.status != 200:
            return JSONResponse({"error": self.error}, self.status)
        return {"id": "c", "object": "chat.completion", "created": 1, "model": "test-model",
                "choices": [{"index": 0, "message": self.message, "finish_reason": "stop"}],
                "usage": {"prompt_tokens": 120, "completion_tokens": 8, "total_tokens": 128}}


@pytest.fixture
async def provider():
    provider = Provider()
    async with serving(provider.app) as url:
        provider.url = url + "/v1"
        yield provider


@pytest.fixture
async def gateway(provider, tmp_path, monkeypatch):
    """The gateway file as RobilityFlow loads it, on a database of its own."""
    import langflow.api.v1

    spec = importlib.util.spec_from_file_location("langflow.api.v1.flowdesk_gateway", FILE)
    module = importlib.util.module_from_spec(spec)
    monkeypatch.setitem(sys.modules, spec.name, module)
    spec.loader.exec_module(module)
    monkeypatch.setattr(langflow.api.v1, "flowdesk_gateway", module, raising=False)

    @asynccontextmanager
    async def session_scope():
        engine = create_async_engine(f"sqlite+aiosqlite:///{tmp_path}/robilityflow.db", connect_args={"timeout": 10})
        async with AsyncSession(engine) as session:
            yield session
            await session.commit()
        await engine.dispose()

    module.opened = []

    def get_llm(**asked):
        module.opened.append(asked)
        if asked["model"][0]["provider"] != "Test Provider":
            raise ValueError("Test key is required when using that provider.")
        return ChatOpenAI(model=asked["model"][0]["name"], api_key=asked.get("api_key") or PROVIDER_KEY,
                          base_url=provider.url, max_tokens=asked.get("max_tokens"), max_retries=0)

    box = Fernet(Fernet.generate_key())
    monkeypatch.setattr(module, "session_scope", session_scope)
    monkeypatch.setattr(module, "get_llm", get_llm)
    monkeypatch.setattr(module, "encrypt_api_key", lambda text: box.encrypt(text.encode()).decode())
    monkeypatch.setattr(module, "decrypt_api_key", lambda text: box.decrypt(text.encode()).decode())
    monkeypatch.setattr(module, "REFUSED_SECONDS", 0.0)
    module.stored = lambda: (tmp_path / "robilityflow.db").read_bytes()
    app = FastAPI()
    app.include_router(module.router, prefix="/api/v1")
    async with serving(app) as url:
        module.address = f"{url}/api/v1/flowdesk/gateway/v1"
        monkeypatch.setenv("FLOWDESK_MODEL_GATEWAY_URL", module.address)
        yield module


async def rows(gateway, table: str) -> list[dict]:
    async with gateway.session_scope() as session:
        found = await (await session.connection()).execute(gateway.sa.select(getattr(gateway, table)))
    return [dict(r) for r in found.mappings().all()]


async def ask(gateway, token: str, address: str = "", **body) -> httpx.Response:
    """A model call as FlowDesk on a computer sends it."""
    message = {"role": "user", "content": [{"type": "text", "text": "The screen now."},
                                           {"type": "image_url", "image_url": {"url": PICTURE}}]}
    body = {"model": "test-model", "messages": [{"role": "system", "content": "You use a computer."}, message],
            "tools": [CLICK], "tool_choice": "auto", "parallel_tool_calls": False, "max_completion_tokens": 900, **body}
    async with httpx.AsyncClient(timeout=20) as client:
        return await client.post((address or gateway.address) + "/chat/completions", json=body, headers={
            "Authorization": f"Bearer {token}", "X-FlowDesk-Agent": "desktopTask", "X-FlowDesk-Step": "step 1"})


async def opened(gateway, **extra) -> str:
    return (await gateway.open_run(user_id=USER, flow_id="f1", minutes=30, **{"model": MODEL, **extra}))[0]


class ThinkingFlowDesk(FakeFlowDesk):
    """A computer whose steps are decided by the model it was given, as FlowDesk's are."""

    async def _next(self) -> None:
        llm = self.task["llm"]
        self.answers = [*getattr(self, "answers", []), await ask(None, llm["apiKey"], llm["endpoint"], model=llm["model"])]
        await super()._next()


class Seen(BaseCallbackHandler):
    """A tracer: what each model call of the flow's trace holds."""

    def __init__(self):
        self.calls: dict = {}

    def on_chat_model_start(self, serialized, messages, *, run_id, **kwargs):
        self.calls[run_id] = {"name": serialized["name"], "prompt": messages[0][0].content,
                              "model": kwargs["invocation_params"]["model"]}

    def on_llm_end(self, response, *, run_id, **kwargs):
        message = response.generations[0][0].message
        self.calls[run_id].update(reply=message.content, tokens=message.usage_metadata["total_tokens"])

    def on_llm_error(self, error, *, run_id, **kwargs):
        self.calls[run_id]["error"] = str(error)


def in_flow(c, template: dict | None = None, *more: dict, edge: str = "tools"):
    """Puts the component in a flow, with its output going into a block for each of the templates."""
    blocks = {f"Agent-{i}": t for i, t in enumerate([template, *more]) if t is not None}
    edges = [SimpleNamespace(source_id="FlowDesk-1", target_id=name, target_param=edge) for name in blocks]
    c._id, c._user_id = "FlowDesk-1", USER
    c._vertex = SimpleNamespace(id="FlowDesk-1", graph=SimpleNamespace(
        edges=edges, flow_id="f1", get_vertex=lambda name: SimpleNamespace(data={"node": {"template": blocks[name]}})))
    c.seen = Seen()
    c.get_langchain_callbacks = lambda: [c.seen]
    return c


AGENT = {"model": {"value": [MODEL]}, "api_key": {"value": "", "load_from_db": False}}


async def component(store, broker, server, agent=AGENT, cls=ThinkingFlowDesk, request="Enter a customer", **kwargs):
    key, flowdesk = await paired(store, broker, cls=cls, **kwargs)
    template = await refresh(new_template(), server, key)
    return in_flow(of(template, request=request), agent), flowdesk, template


# ---- a run, end to end ----------------------------------------------------------------------------


async def test_flowdesk_works_on_the_agents_model_and_never_gets_its_key(store, broker, server, gateway, provider, caplog):
    c, flowdesk, _ = await component(store, broker, server)
    [desktop, *_] = await c._get_tools()
    text = await asyncio.wait_for(desktop.ainvoke({"request": "Enter a customer"}), 30)
    assert "Saved customer Ada Lovelace." in text

    llm = flowdesk.task["llm"]
    assert llm["endpoint"] == gateway.address and llm["model"] == "test-model" and llm["apiKey"].startswith("fdm_")
    [answer] = flowdesk.answers
    [choice] = answer.json()["choices"]
    assert choice["message"]["tool_calls"][0]["function"] == {"name": "click", "arguments": '{"x": 5}'}
    assert choice["finish_reason"] == "tool_calls" and answer.json()["usage"]["total_tokens"] == 128

    [call] = provider.calls  # the same question, with the real key
    assert provider.keys == [f"Bearer {PROVIDER_KEY}"]
    assert call["messages"][1]["content"][1]["image_url"]["url"] == PICTURE and call["parallel_tool_calls"] is False
    assert call["tools"][0]["function"]["name"] == "click" and call["model"] == "test-model"
    assert (call.get("max_completion_tokens") or call.get("max_tokens")) == 900
    assert PROVIDER_KEY not in json.dumps(flowdesk.received) + answer.text + caplog.text + text

    # The trace has the call without the picture or the text; the token is over, and nothing is left of the run.
    [seen] = c.seen.calls.values()
    assert re.fullmatch(r"\[text not recorded\]\n\[took \d\.\d s\]", seen.pop("reply"))
    assert seen == {"name": "FlowDesk desktop task, step 1", "model": "test-model", "tokens": 128,
                    "prompt": "[text not recorded]\n[images left out: 1]"}
    assert await rows(gateway, "_runs") == [] == await rows(gateway, "_calls")
    assert (await ask(gateway, llm["apiKey"])).status_code == 401
    assert llm["apiKey"].encode() not in gateway.stored()


class OwnTrace(Seen):
    """Langflow's own tracer, as far as the component uses it: spans by run, and the finished ones."""

    def __init__(self):
        super().__init__()
        self._spans, self.parents, self.took, self.tracer = {}, {}, [], SimpleNamespace(completed_spans=[])

    def _start(self, run_id, parent_run_id):
        self._spans[run_id] = {"span_id": run_id, "start_time": datetime.now(timezone.utc)}
        self.parents[run_id] = parent_run_id

    def on_tool_start(self, serialized, input_str, *, run_id, parent_run_id=None, **kwargs):
        self.tool = run_id
        self._start(run_id, parent_run_id)

    def on_tool_end(self, output, *, run_id, **kwargs):
        self.tracer.completed_spans.append({"id": str(self._spans.pop(run_id)["span_id"]), "attributes": {}})

    def on_chat_model_start(self, serialized, messages, *, run_id, parent_run_id=None, **kwargs):
        super().on_chat_model_start(serialized, messages, run_id=run_id, **kwargs)
        self._start(run_id, parent_run_id)

    def on_llm_end(self, response, *, run_id, **kwargs):
        self.took.append((datetime.now(timezone.utc) - self._spans.pop(run_id)["start_time"]).total_seconds())
        super().on_llm_end(response, run_id=run_id, **kwargs)


async def test_an_agents_tool_call_holds_its_model_calls_with_their_time_and_tokens(store, broker, server, gateway, provider, monkeypatch):
    real = gateway.take_calls

    async def take_calls(*asked):
        return [{**call, "seconds": 4.2} for call in await real(*asked)]

    monkeypatch.setattr(gateway, "take_calls", take_calls)
    c, *_ = await component(store, broker, server)
    trace, answers, counter = OwnTrace(), Seen(), TokenUsageCallbackHandler()
    c.get_langchain_callbacks = lambda: [trace]
    [desktop, *_] = await c._get_tools()
    text = await asyncio.wait_for(desktop.ainvoke({"request": "Enter a customer"}, {"callbacks": [trace, answers, counter]}), 30)
    assert "Saved customer" in text
    [call] = trace.calls
    assert trace.parents[call] == trace.tool and trace.parents[trace.tool] is None
    assert 4.2 <= trace.took[0] < 5
    used = counter.get_usage()  # what the Playground shows for the Agent
    assert (used.input_tokens, used.output_tokens, used.total_tokens) == (120, 8, 128) and c._token_usage is None
    assert answers.calls == {}  # what shows an Agent's answer as it comes does not get FlowDesk's calls
    async with asyncio.timeout(5):
        while not trace.tracer.completed_spans[0]["attributes"]:
            await asyncio.sleep(0.02)
    assert trace.tracer.completed_spans == [{"id": str(trace.tool), "attributes": {
        "gen_ai.usage.input_tokens": 120, "gen_ai.usage.output_tokens": 8}}]


@pytest.mark.parametrize("as_tool", [False, True])
async def test_the_tokens_are_counted_without_a_trace_too(store, broker, server, gateway, provider, as_tool):
    c, *_ = await component(store, broker, server)
    c.get_langchain_callbacks = lambda: []
    counter = TokenUsageCallbackHandler()
    if as_tool:
        [desktop, *_] = await c._get_tools()
        await asyncio.wait_for(desktop.ainvoke({"request": "Enter a customer"}, {"callbacks": [counter]}), 30)
        used = counter.get_usage()
    else:
        await asyncio.wait_for(c.flowdesk_result(), 30)
        used = c._token_usage
    assert (used.input_tokens, used.output_tokens, used.total_tokens) == (120, 8, 128)


async def test_a_task_that_waits_for_an_answer_keeps_its_model(store, broker, server, gateway, provider):
    c, flowdesk, template = await component(store, broker, server, questions=[(p.KIND_QUESTION, "Which number?")])
    assert "Which number?" in (await asyncio.wait_for(c.flowdesk_result(), 30)).text
    [waiting] = await rows(gateway, "_runs")
    assert waiting["task_id"] and waiting["expires_at"] > time.time() + (30 + 30) * 60

    answer = in_flow(of(template, request="Number 42"), AGENT)
    assert "Saved customer" in (await asyncio.wait_for(answer.flowdesk_result(), 30)).text
    assert [a.status_code for a in flowdesk.answers] == [200, 200]  # still with the first run's token
    assert len(c.seen.calls) == 1 and len(answer.seen.calls) == 1  # each run's trace has its own calls
    assert await rows(gateway, "_runs") == []


async def test_a_message_to_a_working_task_does_not_end_its_token(store, broker, server, gateway):
    c, flowdesk, template = await component(store, broker, server, cls=SlowFlowDesk)
    first = asyncio.create_task(c.flowdesk_result())
    while not flowdesk.task:
        await asyncio.sleep(0.05)
    again = in_flow(of(template, request="How is it going?"), AGENT)
    await asyncio.wait_for(again.flowdesk_result(), 30)
    assert again.status == "working"
    [run] = await rows(gateway, "_runs")
    assert run["token_hash"] == gateway._hash(flowdesk.task["llm"]["apiKey"])
    first.cancel()  # Stop in the flow
    with pytest.raises(asyncio.CancelledError):
        await first
    for _ in range(100):
        if not (left := await rows(gateway, "_runs")):
            break
        await asyncio.sleep(0.05)
    assert left == [] and flowdesk.finished


@pytest.mark.parametrize("seconds", [0.0, 2.5])  # the trace writes a call's prompt when it sees the call: often before the answer
async def test_the_text_is_in_the_trace_only_when_asked_for_and_pictures_never(store, broker, server, gateway, provider, monkeypatch,
                                                                               seconds):
    monkeypatch.setenv("FLOWDESK_TRACE_TEXT", "true")
    provider.delay = seconds
    c, _, _ = await component(store, broker, server)
    await asyncio.wait_for(c.flowdesk_result(), 30)
    [seen] = c.seen.calls.values()
    assert seen["prompt"].startswith("system: You use a computer.\nuser: The screen now. [image omitted]")
    assert seen["reply"].startswith('click({"x": 5})\n[took ') and "base64" not in json.dumps(seen)
    assert b"The screen now" not in gateway.stored()


# ---- which model ------------------------------------------------------------------------------------


async def test_the_agents_own_key_and_the_older_agent_block(store, broker, server, gateway, provider, monkeypatch):
    own = {**AGENT, "api_key": {"value": "TEAM_KEY", "load_from_db": True}, "project_id": {"value": "p1"}}
    asked = []

    async def variable(**names):
        asked.append((str(names["user_id"]), names["name"]))
        return "the-teams-" + "key"

    monkeypatch.setattr(gateway, "get_variable_service", lambda: SimpleNamespace(get_variable=variable))
    c, flowdesk, template = await component(store, broker, server, agent=own)
    await asyncio.wait_for(c.flowdesk_result(), 30)
    assert set(asked) == {(USER, "TEAM_KEY")} and provider.keys == ["Bearer the-teams-key"]
    assert gateway.opened[-1]["watsonx_project_id"] == "p1" and gateway.opened[-1]["user_id"] == USER

    older = {"agent_llm": {"value": "Test Provider"}, "model_name": {"value": "test-model"}}
    c = in_flow(of(template, request="Again"), older)
    assert "Saved customer" in (await asyncio.wait_for(c.flowdesk_result(), 30)).text


async def test_a_key_left_in_a_hidden_setting_is_not_used_as_the_agent_does_not_use_it(store, broker, server, gateway, provider):
    left = {**AGENT, "api_key": {"value": "another-providers-" + "key", "load_from_db": False, "show": False},
            "base_url_ibm_watsonx": {"value": "https://watsonx.example.org", "show": False}}
    c, flowdesk, template = await component(store, broker, server, agent=left)
    await asyncio.wait_for(c.flowdesk_result(), 30)
    assert set(provider.keys) == {f"Bearer {PROVIDER_KEY}"} and "watsonx_url" not in gateway.opened[-1]


def test_a_hidden_setting_reaches_neither_langflows_agent_nor_flowdesk():
    """With Langflow's own Agent and its own reading of a flow, so that a change there is noticed."""
    from lfx.components.models_and_agents.agent import AgentComponent
    from lfx.graph.graph.base import Graph

    agent_model = module().agent_model
    for show in (True, False):
        node = AgentComponent().to_frontend_node()
        node["id"] = node["data"]["id"] = "Agent-1"
        template = node["data"]["node"]["template"]
        template["model"]["value"] = [MODEL]
        template["api_key"].update(value="TEAM_KEY", load_from_db=True, show=show)
        block = Graph.from_payload({"nodes": [node], "edges": []}, flow_id="f1", user_id=USER).get_vertex("Agent-1")
        block.build_params()
        assert bool(block.params.get("api_key")) is show
        assert ("api_key" in agent_model(block.data["node"]["template"])[1]) is show


async def test_the_key_the_running_agent_has_is_the_one_used(store, broker, server, gateway, provider):
    """Its saved block may hold another: a tweak, a connection or a variable has changed it since."""
    saved = {**AGENT, "api_key": {"value": "OLD_KEY", "load_from_db": True, "show": True}}
    c, flowdesk, template = await component(store, broker, server, agent=saved)
    get_vertex = c._vertex.graph.get_vertex
    running = SimpleNamespace(api_key=SecretStr("the-running-" + "key"))
    c._vertex.graph.get_vertex = lambda name: SimpleNamespace(data=get_vertex(name).data, custom_component=running)
    await asyncio.wait_for(c.flowdesk_result(), 30)
    assert set(provider.keys) == {"Bearer the-running-key"}
    running.api_key = None  # the Agent uses the one in Model Providers
    provider.keys.clear()
    c2 = of(template, request="Again")
    c2._id, c2._user_id, c2._vertex, c2.get_langchain_callbacks = c._id, USER, c._vertex, lambda: []
    await asyncio.wait_for(c2.flowdesk_result(), 30)
    assert set(provider.keys) == {f"Bearer {PROVIDER_KEY}"}


class OwnChatModel(ChatOpenAI):
    """A chat model class of an application built on Langflow."""


def called_by(c, llm):
    """Makes `llm` the model that the Agent, which is running and calls the component, answers with."""
    get_vertex = c._vertex.graph.get_vertex
    c._vertex.graph.get_vertex = lambda name: SimpleNamespace(data=get_vertex(name).data, custom_component=SimpleNamespace(llm=llm))


@pytest.mark.parametrize("way", ["overrides", "without overrides", "its own class"])
async def test_calls_go_where_the_running_agents_go(store, broker, server, gateway, provider, monkeypatch, way):
    """The application gives its Agent the provider's address and key in a way of its own: Langflow alone finds neither."""
    def get_llm(model, user_id, max_tokens=None, temperature=None, overrides=None):
        return ChatOpenAI(**{"model": model[0]["name"], "api_key": "another-" + "key", "max_tokens": max_tokens, **(overrides or {})})

    def get_llm_without(model, user_id, max_tokens=None, temperature=None):
        return get_llm(model, user_id, max_tokens)

    monkeypatch.setattr(gateway, "get_llm", get_llm if way == "overrides" else get_llm_without)
    kind = OwnChatModel if way == "its own class" else ChatOpenAI
    own = "-".join(("the", "agents", "key"))
    c, flowdesk, _ = await component(store, broker, server)
    called_by(c, kind(model="test-model", api_key=own, base_url=provider.url, streaming=True, temperature=0.2,
                      max_tokens=50, default_headers={"X-Team": "blue"}))
    answer = (await asyncio.wait_for(c.flowdesk_result(), 30)).text
    assert "Saved customer" in answer and provider.keys == ["Bearer the-agents-key"]
    [call] = provider.calls
    assert (call.get("max_completion_tokens") or call.get("max_tokens")) == 900 and not call.get("stream")
    assert b"the-agents-key" not in gateway.stored() and "the-agents-key" not in answer + json.dumps(flowdesk.received)
    provider.status, provider.error = 401, {"message": "No"}
    token = await opened(gateway, agent_llm=kind(model="test-model", api_key="k", base_url=provider.url))
    assert "sent with the address and key the Agent itself uses" in (await ask(gateway, token)).text


async def test_nothing_goes_to_openai_when_another_providers_address_is_missing(gateway, monkeypatch):
    monkeypatch.setattr(gateway, "get_llm", lambda model, **asked: ChatOpenAI(model="test-model", api_key="k"))
    with pytest.raises(gateway.GatewayError, match="no server address was found for Test Provider, so nothing was sent.*older one"):
        await opened(gateway)
    with pytest.raises(gateway.GatewayError, match="so nothing was sent.*Set the address in Settings"):
        await opened(gateway, agent_llm=None)
    assert await opened(gateway, model={**MODEL, "provider": "OpenAI"})


@pytest.mark.parametrize("known", [False, True])
async def test_a_picked_model_uses_the_agents_address_only_when_there_is_no_other(store, broker, server, gateway, provider, monkeypatch, known):
    of_settings, of_agent = "from-settings", "from-agent"

    def get_llm(model, user_id, max_tokens=None, temperature=None):
        return ChatOpenAI(model=model[0]["name"], api_key=of_settings, base_url=provider.url if known else None)

    monkeypatch.setattr(gateway, "get_llm", get_llm)
    c, flowdesk, template = await component(store, broker, server)
    template["model_source"]["value"] = "Choose a model"
    template["model"].update(show=True, value=[{**MODEL, "name": "other-model"}])
    c = in_flow(of(template, request="Enter a customer"), AGENT)
    called_by(c, ChatOpenAI(model="test-model", api_key=of_agent, base_url=provider.url).with_config(tags=["wrapped"]))
    await asyncio.wait_for(c.flowdesk_result(), 30)
    assert provider.calls[0]["model"] == "other-model"
    assert provider.keys == ["Bearer " + (of_settings if known else of_agent)]


def saves(monkeypatch, gateway, listed: dict, shared: dict | None = None) -> None:
    """The user's global variables, and those someone shares with them: Langflow finds these by name, but does not list them."""
    async def list_variables(user_id, session):
        assert str(user_id) == USER
        return [*listed]

    async def get_variable(user_id, name, field, session):
        if name not in (every := {**listed, **(shared or {})}):
            raise ValueError(f"{name} variable not found.")
        return SecretStr(every[name])

    monkeypatch.setattr(gateway, "get_variable_service", lambda: SimpleNamespace(list_variables=list_variables, get_variable=get_variable))


@pytest.mark.parametrize("where", ["provider settings", "saved variables", "shared variables"])
async def test_a_picked_model_works_without_an_agent_by_the_providers_own_address(store, broker, server, gateway, provider, monkeypatch, where):
    """Also when Langflow does not know the provider's settings: they are variables with the provider's name in theirs."""
    own = "from-settings"
    monkeypatch.setattr(gateway, "get_llm", lambda model, user_id, max_tokens=None, temperature=None: ChatOpenAI(
        model=model[0]["name"], api_key=own if where == "provider settings" else gateway.NO_KEY, max_tokens=max_tokens))
    if where == "provider settings":
        monkeypatch.setattr(unified_models, "get_all_variables_for_provider", lambda user_id, name: {"TEST_KEY": own, "TEST_PLACE": provider.url})
    elif where == "saved variables":
        wrong = "http://other.example.org/v1"
        saves(monkeypatch, gateway, {"OTHER_API_BASE": wrong, "LATEST_PROVIDERS_URL": wrong, "TEST_PROVIDER_EMBEDDINGS_URL": wrong,
                                     "Test Provider server": provider.url, "TEST_PROVIDER_API_KEY": own})
    else:
        saves(monkeypatch, gateway, {}, {"TEST_PROVIDER_API_BASE": provider.url, "TEST_PROVIDER_API_KEY": own})
    c, _, template = await component(store, broker, server)
    template["model_source"]["value"] = "Choose a model"
    template["model"].update(show=True, value=[{**MODEL, "name": "other-model"}])
    c = in_flow(of(template, request="Enter a customer"))
    assert "Saved customer" in (await asyncio.wait_for(c.flowdesk_result(), 30)).text
    assert provider.calls[0]["model"] == "other-model" and provider.keys == ["Bearer " + own]


async def test_a_picked_model_works_without_an_agent_the_way_an_agent_opens_it(store, broker, server, gateway, provider, monkeypatch):
    """Only the application's Agent block knows the provider's address and key: here its class is asked."""
    from lfx.components.models_and_agents.agent import AgentComponent

    of_agent, asked = "from-agent", []

    def of_the_agent(agent):
        asked.append((str(agent.user_id), agent.model))
        return ChatOpenAI(model=agent.model[0]["name"], api_key=of_agent, base_url=provider.url if len(asked) == 1 else None)

    monkeypatch.setattr(AgentComponent, "_get_llm", of_the_agent)
    monkeypatch.setattr(gateway, "get_llm", lambda model, user_id, max_tokens=None, temperature=None: ChatOpenAI(
        model=model[0]["name"], api_key="another-" + "key"))
    c, _, template = await component(store, broker, server)
    template["model_source"]["value"] = "Choose a model"
    picked = {**MODEL, "name": "other-model"}
    template["model"].update(show=True, value=[picked])
    assert "Saved customer" in (await asyncio.wait_for(in_flow(of(template, request="Enter a customer")).flowdesk_result(), 30)).text
    assert provider.calls[0]["model"] == "other-model" and provider.keys == ["Bearer " + of_agent]
    assert asked == [(str(USER), [picked])]
    with pytest.raises(ValueError, match="no server address was found for Test Provider, so nothing was sent"):
        await in_flow(of(template, request="Enter a customer")).flowdesk_result()  # it has no address either
    assert len(provider.calls) == 1


async def test_the_message_names_the_saved_variables_that_hold_an_address(gateway, monkeypatch):
    place, secret = "http://model.example.org/v1", "from-settings"
    monkeypatch.setattr(gateway, "get_llm", lambda model, **asked: ChatOpenAI(model="test-model", api_key="k"))
    monkeypatch.setenv("TEST_PROVIDER_BASE_URL", place)  # a provider's details have no place in the environment
    for listed, words in (({"TEAM_MODEL": place, "SOME_KEY": secret}, "Of this user's 2 global variables, these hold a web address: TEAM_MODEL[.]"),
                          ({"SOME_KEY": secret}, "Of this user's 1 global variables, none holds a web address"),
                          ({}, "This user has no saved global variables")):
        saves(monkeypatch, gateway, listed)
        with pytest.raises(gateway.GatewayError, match="no server address was found for Test Provider.*It has no settings here. " + words) as told:
            await opened(gateway, agent_llm=None)
        assert place not in str(told.value) and secret not in str(told.value)


async def test_a_provider_without_an_address_is_told_by_the_names_of_its_settings(gateway, monkeypatch):
    own = "from-settings"
    monkeypatch.setattr(gateway, "get_llm", lambda model, **asked: ChatOpenAI(model="test-model", api_key=own))
    monkeypatch.setattr(unified_models, "get_all_variables_for_provider", lambda user_id, name: {"TEST_KEY": own})
    with pytest.raises(gateway.GatewayError, match="Its settings here are TEST_KEY: none is a web address") as told:
        await opened(gateway, agent_llm=None)
    assert own not in str(told.value)


async def test_an_older_gateway_file_is_told(store, broker, server, gateway, provider, monkeypatch):
    async def open_run(*, user_id, flow_id, model, options=None, minutes):
        raise AssertionError

    monkeypatch.setattr(gateway, "open_run", open_run)
    c, *_ = await component(store, broker, server)
    called_by(c, ChatOpenAI(model="test-model", api_key="k", base_url=provider.url))
    with pytest.raises(ValueError, match="flowdesk_gateway.py is older than this component"):
        await c.flowdesk_result()


async def test_a_model_picked_on_the_component_is_used_instead_of_the_agents(store, broker, server, gateway, provider):
    c, flowdesk, template = await component(store, broker, server)
    for field in ("model_source", "model"):
        assert template[field]["show"] is (field == "model_source")
    template["model_source"]["value"] = "Choose a model"
    template["model"].update(show=True, value=[{**MODEL, "name": "other-model"}])
    c = in_flow(of(template, request="Enter a customer"), AGENT)
    await asyncio.wait_for(c.flowdesk_result(), 30)
    assert flowdesk.task["llm"]["model"] == provider.calls[0]["model"] == "other-model"


async def test_without_a_model_the_run_does_not_start_and_says_so(store, broker, server, gateway):
    c, flowdesk, template = await component(store, broker, server, agent=None)

    async def said(*agents, **extra) -> str:
        with pytest.raises(ValueError) as refused:
            await in_flow(of(template, request="Enter a customer", **extra), *agents).flowdesk_result()
        return str(refused.value)

    assert "Choose a model. No Agent is connected" in await said()
    assert "comes from a connected model block" in await said({"model": {"value": "connect_other_models"}})
    assert "use different models" in await said(AGENT, {"model": {"value": [{**MODEL, "name": "other"}]}})
    assert "pick one in FlowDesk's Model" in await said(AGENT, model_source="Choose a model", model=None)
    other = {"model": {"value": [{**MODEL, "provider": "Unset Provider"}]}}
    assert "Unset Provider / test-model cannot be used: Test key is required" in await said(other)
    [desktop, *_] = await in_flow(of(template))._get_tools()
    assert "Choose a model" in await desktop.ainvoke({"request": "Enter a customer"})
    assert flowdesk.task is None


async def test_without_the_gateway_flowdesk_uses_its_own_model_as_before(store, broker, server, gateway, monkeypatch):
    monkeypatch.delenv("FLOWDESK_MODEL_GATEWAY_URL")
    c, flowdesk, template = await component(store, broker, server, cls=FakeFlowDesk)
    assert "Saved customer" in (await asyncio.wait_for(c.flowdesk_result(), 30)).text
    assert not flowdesk.task["llm"].get("modelGateway") and gateway.opened == []
    with pytest.raises(ValueError, match="needs the model gateway"):
        await in_flow(of(template, request="x", model_source="Choose a model", model=[MODEL])).flowdesk_result()

    # The setting without the file: said, never passed over.
    import langflow.api.v1

    monkeypatch.setenv("FLOWDESK_MODEL_GATEWAY_URL", gateway.address)
    monkeypatch.setitem(sys.modules, "langflow.api.v1.flowdesk_gateway", None)
    monkeypatch.delattr(langflow.api.v1, "flowdesk_gateway")
    with pytest.raises(ValueError, match="this server has no model gateway"):
        await in_flow(of(template, request="x"), AGENT).flowdesk_result()


async def test_the_flowdesk_server_needs_no_model_of_its_own(store, broker, server, gateway, provider, monkeypatch):
    monkeypatch.delenv("FLOWDESK_LLM_API_KEY")
    get_config.cache_clear()
    c, flowdesk, _ = await component(store, broker, server)
    text = (await asyncio.wait_for(c.flowdesk_result(), 30)).text
    assert text.startswith("FlowDesk finished the task") and flowdesk.task["llm"]["endpoint"] == gateway.address
    assert [a.status_code for a in flowdesk.answers] == [200] * len(flowdesk.answers) and flowdesk.answers

    monkeypatch.delenv("FLOWDESK_MODEL_GATEWAY_URL")  # not in RobilityFlow's .env: the words say so
    c, *_ = await component(store, broker, server)
    text = (await asyncio.wait_for(c.flowdesk_result(), 30)).text
    assert "FLOWDESK_MODEL_GATEWAY_URL must be in the .env that RobilityFlow's backend reads" in text


async def test_the_gateway_is_found_in_a_backend_package_of_another_name(store, broker, server, gateway, monkeypatch):
    import langflow.api.v1

    monkeypatch.setitem(sys.modules, "langflow.api.v1.flowdesk_gateway", None)
    monkeypatch.delattr(langflow.api.v1, "flowdesk_gateway")
    monkeypatch.setitem(sys.modules, "otherflow.api.v1.flowdesk_gateway", gateway)
    _, flowdesk, template = await component(store, broker, server, cls=FakeFlowDesk)
    assert "Saved customer" in (await asyncio.wait_for(in_flow(of(template, request="x"), AGENT).flowdesk_result(), 30)).text
    assert flowdesk.task["llm"]["endpoint"] == gateway.address and gateway.opened


# ---- what the gateway refuses -------------------------------------------------------------------------


async def test_only_a_live_token_for_its_own_model_is_served(gateway, provider, monkeypatch):
    token = await opened(gateway)
    assert (await ask(gateway, token)).status_code == 200
    for wrong in ("x", "fdm_short", "fdm_" + "a" * 43, PROVIDER_KEY):
        refused = await ask(gateway, wrong)
        assert refused.status_code == 401 and "has ended" in refused.json()["error"]["message"]
    assert (await ask(gateway, token, model="another-model")).status_code == 400
    assert (await ask(gateway, token, stream=True)).status_code == 400
    assert (await ask(gateway, token, messages="hello")).status_code == 400
    assert (await ask(gateway, token, messages=[{"role": "nobody", "content": "x"}])).status_code == 400
    monkeypatch.setattr(gateway, "MAX_BODY", 100)
    assert (await ask(gateway, token)).status_code == 413
    assert len(provider.calls) == 1

    now = time.time
    monkeypatch.setattr(gateway, "time", SimpleNamespace(time=lambda: now() + 36 * 60))  # 30 minutes, and 5 more
    assert (await ask(gateway, token)).status_code == 401
    await opened(gateway)
    assert len(await rows(gateway, "_runs")) == 1  # a token that was never cancelled goes when the next one is made


async def test_a_run_has_a_limit_of_calls(gateway, provider, monkeypatch):
    monkeypatch.setenv("FLOWDESK_MODEL_MAX_CALLS", "2")
    token = await opened(gateway)
    assert [(await ask(gateway, token)).status_code for _ in range(3)] == [200, 200, 403]
    assert len(provider.calls) == 2


async def test_the_providers_failures_are_told_without_its_key(gateway, provider):
    token = await opened(gateway)
    provider.status, provider.error = 429, {"message": f"Slow down, {PROVIDER_KEY}"}
    limited = await ask(gateway, token)
    assert limited.status_code == 429 and limited.json()["error"]["message"] == "Slow down, [hidden]"
    provider.status, provider.error = 401, {"message": f"Bad key {PROVIDER_KEY}"}
    refused = await ask(gateway, token)  # not a 401: that would read as the end of FlowDesk's own token
    assert refused.status_code == 400 and PROVIDER_KEY not in refused.text
    assert refused.json()["error"]["message"] == ("Test Provider refused the request (HTTP 401), which was sent with the key in "
                                                  "Settings, Model Providers. It said: Bad key [hidden]")
    part, digest = "sk-" + "...wxyz", "0f" * 32
    provider.status, provider.error = 403, {"message": f"Key {part} ({digest}) may not send images"}
    own = await ask(gateway, await opened(gateway, options={"api_key": {"value": "the-agents-" + "key", "variable": False}}))
    assert own.json()["error"]["message"] == ("Test Provider refused the request (HTTP 403), which was sent with the API Key set "
                                              "on the Agent block. It said: Key [hidden] ([hidden]) may not send images")
    provider.status = 401
    no_key = await opened(gateway, options={"api_key": {"value": "EMPTY", "variable": False}})  # as Langflow opens vLLM without one
    missing = await ask(gateway, no_key)
    assert missing.status_code == 400 and "Test Provider asks for a key, and none is set" in missing.text
    provider.status, provider.error = 400, {"message": "This model does not accept images."}
    assert "does not accept images" in (await ask(gateway, token)).json()["error"]["message"]


async def test_text_and_arguments_that_are_not_json_pass_through(gateway, provider):
    token = await opened(gateway)
    provider.message = {"role": "assistant", "content": "It is done."}
    [choice] = (await ask(gateway, token)).json()["choices"]
    assert choice["message"] == {"role": "assistant", "content": "It is done."} and choice["finish_reason"] == "stop"
    provider.message = {"role": "assistant", "content": None, "tool_calls": [
        {"id": "c1", "type": "function", "function": {"name": "click", "arguments": '{"x": '}}]}
    [choice] = (await ask(gateway, token)).json()["choices"]
    assert choice["message"]["tool_calls"][0]["function"] == {"name": "click", "arguments": '{"x": '}


async def test_the_turns_of_a_task_reach_the_model_as_flowdesk_sends_them(gateway, provider):
    """From its second step on, FlowDesk sends back the model's own turns: tool calls alone, with no content field."""
    called = {"id": "c1", "type": "function", "function": {"name": "click", "arguments": '{"x": 5}'}}
    answer = await ask(gateway, await opened(gateway), messages=[
        {"role": "system", "content": "You use a computer."}, {"role": "user", "content": "Go on."},
        {"role": "assistant", "tool_calls": [called]}, {"role": "tool", "tool_call_id": "c1", "content": "Clicked."},
        {"role": "user", "content": [{"type": "image_url", "image_url": {"url": PICTURE}}]}])
    assert answer.status_code == 200, answer.text
    sent = provider.calls[0]["messages"]
    assert [m["role"] for m in sent] == ["system", "user", "assistant", "tool", "user"]
    assert sent[2]["tool_calls"] == [called] and not sent[2]["content"] and sent[3]["tool_call_id"] == "c1"


async def test_a_stopped_call_ends_the_models_work(gateway, provider):
    token = await opened(gateway)
    provider.delay = 8.0
    call = asyncio.create_task(ask(gateway, token))
    while not provider.calls:
        await asyncio.sleep(0.05)
    call.cancel()
    before = time.monotonic()
    while not (await rows(gateway, "_calls"))[0]["error"]:
        await asyncio.sleep(0.1)
        assert time.monotonic() - before < 5
    assert (await rows(gateway, "_calls"))[0]["error"] == "Stopped."
