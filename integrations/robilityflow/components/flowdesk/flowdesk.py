"""FlowDesk: one component for every agent of a FlowDesk server. It reads the list of agents, their settings and their
time limits from the server (GET /flowdesk/agents), so an agent FlowDesk gains later needs no change here.

- As a step in a flow: choose the Agent, and connect the Instructions and the Result.
- FlowDesk works on the model the connected Agent uses, or one picked here, through this application's model gateway
  (docs/ROBILITYFLOW-GATEWAY.md). Until that is set up, FlowDesk uses the model of its own server, as before.
- As a tool of an Agent (Tool Mode): each FlowDesk agent is a tool of its own. One that FlowDesk gains later arrives
  switched off, so that an Agent never gains an ability nobody chose.

While a run works, its steps and the computer's screen show live in the Playground, and stay there until the chat is
opened again. Show Progress turns this off. The FlowDesk server's address is FLOWDESK_SERVER_URL in this server's
environment, or a global variable with that name.

The last list is kept in the flow, so a flow opens and runs while the list cannot be read. The computer's A2A key
chooses the computer; stopping the flow stops the work there.
"""

from __future__ import annotations

import asyncio
import importlib
import inspect
import json
import os
import re
import sys
import uuid
from contextlib import suppress
from datetime import datetime, timedelta, timezone

import httpx
from langchain_core.callbacks import AsyncCallbackManager
from langchain_core.language_models import BaseChatModel
from langchain_core.messages import AIMessage, HumanMessage
from langchain_core.outputs import ChatGeneration, LLMResult
from langchain_core.tools import StructuredTool
from pydantic import Field, create_model

from lfx.custom.custom_component.component import Component
from lfx.io import (
    BoolInput,
    DropdownInput,
    IntInput,
    MessageTextInput,
    ModelInput,
    MultilineInput,
    Output,
    SecretStrInput,
    StrInput,
)
from lfx.schema.dataframe import DataFrame
from lfx.schema.message import Message
from lfx.schema.properties import Properties, Source, Usage

# --- FlowDesk A2A client: the same in each FlowDesk component (a component's file must stand alone) ---------------

A2A_PATHS = {"desktop": "/flowdesk/a2a", "search": "/flowdesk/a2a/search", "routines": "/flowdesk/a2a/routines"}
FINAL_STATES = {"completed", "canceled", "failed", "rejected", "input-required", "auth-required"}
CONNECT_SECONDS = 15.0
SERVER_SETTING = "FLOWDESK_SERVER_URL"


class FlowDeskError(ValueError):
    """A problem the person can fix, in words for them."""


def flowdesk_address(server: str, agent: str) -> str:
    """The address of one of the FlowDesk server's agents. The server's own address is enough; a pasted agent or agent
    card address (…/flowdesk/a2a/…) works too."""
    server = (server or "").strip()
    if not server:
        raise FlowDeskError(f"Set {SERVER_SETTING} to the FlowDesk server's address, for example http://flowdesk.example.org:2033.")
    try:
        url = httpx.URL(server)
    except (httpx.InvalidURL, TypeError, ValueError):
        url = None
    if url is None or url.scheme not in ("http", "https") or not url.host:
        raise FlowDeskError(f"{SERVER_SETTING} must be a web address starting with http:// or https://, for example "
                            "http://flowdesk.example.org:2033.")
    if url.userinfo:
        raise FlowDeskError(f"Put the computer's A2A key in Computer Key, not in {SERVER_SETTING}.")
    path = url.path
    cut = path.find("/flowdesk/")
    base = path[:cut] if cut >= 0 else path.removesuffix("/flowdesk").rstrip("/")
    port = f":{url.port}" if url.port else ""
    host = f"[{url.host}]" if ":" in url.host else url.host
    return f"{url.scheme}://{host}{port}{base}{A2A_PATHS[agent]}"


def a2a_request(method: str, text: str, data: dict | None = None, metadata: dict | None = None,
                params: dict | None = None) -> dict:
    """A JSON-RPC call in A2A 0.3 form: a message (text, and a data part when there is data), or other params."""
    if params is None:
        parts: list[dict] = [{"kind": "text", "text": text}]
        if data:
            parts.append({"kind": "data", "data": data})
        message = {"kind": "message", "messageId": uuid.uuid4().hex, "role": "user", "parts": parts}
        if metadata:
            message["metadata"] = metadata
        params = {"message": message}
    return {"jsonrpc": "2.0", "id": uuid.uuid4().hex, "method": method, "params": params}


def http_client(seconds: float) -> httpx.AsyncClient:
    """The HTTP client for one call: no redirects (the key goes to the address given, and nowhere else)."""
    return httpx.AsyncClient(timeout=httpx.Timeout(seconds, connect=CONNECT_SECONDS), follow_redirects=False)


def key_headers(key: str) -> dict:
    key = (key or "").strip()
    if not key:
        raise FlowDeskError("Set A2A Key to the computer's A2A key from the FlowDesk admin page (best kept in a global "
                            "variable).")
    return {"x-api-key": key, "Content-Type": "application/json"}


def _refused(response: httpx.Response, url: str) -> FlowDeskError:
    if response.status_code == 401:
        return FlowDeskError("The FlowDesk server did not accept the A2A key. Copy the computer's A2A key from the "
                             "FlowDesk admin page into the A2A Key box (each computer has its own).")
    if response.status_code == 404:
        return FlowDeskError(f"There is no FlowDesk agent at {url}. Check {SERVER_SETTING}: it is the FlowDesk server's "
                             "address, for example http://flowdesk.example.org:2033.")
    return FlowDeskError(f"The FlowDesk server answered HTTP {response.status_code}.")


def _unreachable(url: str, error: Exception) -> FlowDeskError:
    if isinstance(error, httpx.TimeoutException):
        return FlowDeskError(f"The FlowDesk server at {url} did not answer in time.")
    return FlowDeskError(f"The FlowDesk server at {url} cannot be reached. Check {SERVER_SETTING}, and that the server "
                         "is running.")


def _result_of(payload, url: str) -> dict:
    if not isinstance(payload, dict):
        raise FlowDeskError(f"The answer from {url} is not from a FlowDesk server.")
    if isinstance(payload.get("error"), dict):
        raise FlowDeskError(f"FlowDesk: {payload['error'].get('message') or 'the request was refused.'}")
    result = payload.get("result")
    if not isinstance(result, dict):
        raise FlowDeskError(f"The answer from {url} is not from a FlowDesk server.")
    return result


async def a2a_call(client: httpx.AsyncClient, url: str, key: str, body: dict) -> dict:
    """One JSON-RPC call; its result, or FlowDeskError."""
    try:
        response = await client.post(url, headers=key_headers(key), json=body)
    except httpx.HTTPError as error:
        raise _unreachable(url, error) from error
    if response.status_code != 200:
        raise _refused(response, url)
    try:
        payload = response.json()
    except ValueError as error:
        raise FlowDeskError(f"The answer from {url} is not from a FlowDesk server.") from error
    return _result_of(payload, url)


async def a2a_stream(client: httpx.AsyncClient, url: str, key: str, body: dict):
    """A streaming JSON-RPC call (server-sent events): yields each event's result."""
    headers = key_headers(key) | {"Accept": "text/event-stream"}
    try:
        async with client.stream("POST", url, headers=headers, json=body) as response:
            if response.status_code != 200:
                await response.aread()
                raise _refused(response, url)
            data: list[str] = []
            async for line in response.aiter_lines():
                if line.startswith("data:"):
                    data.append(line[5:].strip())
                elif not line.strip() and data:
                    try:
                        payload = json.loads("\n".join(data))
                    except ValueError as error:
                        raise FlowDeskError(f"The answer from {url} is not from a FlowDesk server.") from error
                    data = []
                    yield _result_of(payload, url)
            if data:
                try:
                    yield _result_of(json.loads("\n".join(data)), url)
                except ValueError as error:
                    raise FlowDeskError(f"The answer from {url} is not from a FlowDesk server.") from error
    except httpx.HTTPError as error:
        raise _unreachable(url, error) from error


def event_parts(result: dict) -> tuple[str, list[dict]]:
    """An event's state (or its kind, for a message or an artifact) and its parts."""
    kind = result.get("kind")
    if kind in ("task", "status-update"):
        status = result.get("status") or {}
        return str(status.get("state") or ""), list((status.get("message") or {}).get("parts") or [])
    if kind == "artifact-update":
        return "artifact", list((result.get("artifact") or {}).get("parts") or [])
    return "message", list(result.get("parts") or [])


def text_of(parts: list[dict]) -> str:
    return "\n".join(str(p.get("text")) for p in parts if p.get("kind") == "text" and p.get("text")).strip()


def data_of(parts: list[dict]) -> dict:
    found: dict = {}
    for part in parts:
        if part.get("kind") == "data" and isinstance(part.get("data"), dict):
            found.update(part["data"])
    return found


async def cancel_task(url: str, key: str, task_id: str) -> None:
    """Asks the FlowDesk server to stop a task (the flow was stopped, or ran out of time); best effort."""
    try:
        async with http_client(20.0) as client:
            await a2a_call(client, url, key, a2a_request("tasks/cancel", "", params={"id": task_id}))
    except (FlowDeskError, httpx.HTTPError):
        pass


# --- end of the FlowDesk A2A client ----------------------------------------------------------------------------------


LIST_PATH = "/flowdesk/agents"
LIST_VERSION = 1
LIST_SECONDS = 10.0
MAX_AGENTS = 50
MAX_SETTINGS = 30
MINUTE = 60.0
"""Seconds in a minute of Time Limit."""

AGENT_ID = re.compile(r"[a-z][a-z0-9_]{0,39}")
SETTING_NAME = re.compile(r"[A-Za-z][A-Za-z0-9_]{0,39}")
AGENT_PATH = re.compile(r"/flowdesk/a2a(?:/[A-Za-z0-9_-]{1,60}){0,3}")
"""An agent is on the FlowDesk server itself: the list can never send a key to another address."""

FILE_COLUMNS = ("name", "status", "url", "bytes", "title", "error")
LINK_COLUMNS = ("title", "url")
STEP_COLUMNS = ("step", "text")
STATUS_OF_STATE = {"completed": "succeeded", "canceled": "cancelled", "input-required": "needs-input"}
SAME_MODEL, PICK_MODEL = "Same as the Agent", "Choose a model"
NO_KEY, NO_AGENTS = "Set Computer Key first", "FlowDesk's agents could not be read"  # in place of the list
MODEL_OPTIONS = (("api_key", "api_key"), ("base_url_ibm_watsonx", "watsonx_url"), ("project_id", "watsonx_project_id"),
                 ("ollama_base_url", "ollama_base_url"))
"""The Agent's own settings for its model, and what they are called when the model is opened."""
TRACE_SECONDS = 1.0
"""How often a run's model calls are looked up for its trace."""
DO_NOT_REPEAT = "Do not send the same request again: tell the person what happened, and let them decide."


# ---- the list of agents ----


def read_settings(raw) -> list[dict]:
    """An agent's settings this component can show; any other kind is left out."""
    settings = []
    for item in raw if isinstance(raw, list) else []:
        if not isinstance(item, dict) or not SETTING_NAME.fullmatch(str(item.get("name") or "")) or item["name"] == "request":
            continue
        kind = item.get("type")
        setting = {"name": item["name"], "label": str(item.get("label") or item["name"])[:80], "type": kind,
                   "required": item.get("required") is True, "help": str(item.get("help") or "")[:500]}
        if kind == "choice":
            setting["options"] = [str(o)[:200] for o in item.get("options") or []][:200]
            if not setting["options"]:
                continue
        elif kind == "number":
            for limit in ("minimum", "maximum"):
                if isinstance(item.get(limit), int) and not isinstance(item[limit], bool):
                    setting[limit] = item[limit]
        elif kind not in ("text", "longText", "boolean"):
            continue
        settings.append(setting)
    return settings[:MAX_SETTINGS]


def read_agents(payload) -> list[dict]:
    """The agents of a list, checked: what is not a FlowDesk agent on the same server is left out."""
    if not isinstance(payload, dict) or not isinstance(payload.get("agents"), list):
        raise FlowDeskError(f"The answer is not a FlowDesk server's list of agents. Check {SERVER_SETTING}.")
    if payload.get("version") != LIST_VERSION:
        raise FlowDeskError("The FlowDesk server is newer than this component. Update the FlowDesk component.")
    agents, ids, names = [], set(), set()
    for item in payload["agents"][:MAX_AGENTS]:
        if not isinstance(item, dict):
            continue
        agent, path = str(item.get("id") or ""), str(item.get("path") or "")
        name = " ".join(str(item.get("name") or "").split())[:80]
        if not AGENT_ID.fullmatch(agent) or not AGENT_PATH.fullmatch(path) or not name or agent in ids or name in names:
            continue
        minutes = item.get("timeLimitMinutes")
        ids.add(agent)
        names.add(name)
        agents.append({"id": agent, "name": name, "description": str(item.get("description") or "")[:3000], "path": path,
                       "minutes": minutes if isinstance(minutes, int) and not isinstance(minutes, bool) and minutes > 0 else 30,
                       "settings": read_settings(item.get("settings"))})
    if not agents:
        raise FlowDeskError("The FlowDesk server listed no agents.")
    return agents


def saved_agents(text) -> list[dict]:
    """The list kept in the flow ([] when there is none). It is checked again: a flow can come from anywhere."""
    try:
        agents = json.loads(text) if isinstance(text, str) and text else []
        return read_agents({"version": LIST_VERSION, "agents": [{**a, "timeLimitMinutes": a.get("minutes")} for a in agents]})
    except (AttributeError, TypeError, ValueError):
        return []


async def fetch_agents(server: str, key: str) -> list[dict]:
    url = flowdesk_address(server, "desktop").removesuffix(A2A_PATHS["desktop"]) + LIST_PATH
    try:
        async with http_client(LIST_SECONDS) as client:
            response = await client.get(url, headers=key_headers(key))
    except httpx.HTTPError as error:
        raise _unreachable(url, error) from error
    if response.status_code == 404:
        raise FlowDeskError(f"There is no list of agents at {url}. Check {SERVER_SETTING}, and update the FlowDesk server "
                            "if it is an older one.")
    if response.status_code != 200:
        raise _refused(response, url)
    try:
        return read_agents(response.json())
    except json.JSONDecodeError as error:
        raise FlowDeskError(f"The answer from {url} is not from a FlowDesk server.") from error


# ---- the model ----


def model_gateway():
    """This application's model gateway (backend/flowdesk_gateway.py), or None when it is not set up. Its router has
    loaded it under this application's own package name, which is not langflow in every copy of Langflow."""
    if not os.getenv("FLOWDESK_MODEL_GATEWAY_URL", "").strip():
        return None
    for name, module in list(sys.modules.items()):
        if name.endswith(".flowdesk_gateway") and hasattr(module, "open_run"):
            return module
    try:
        from langflow.api.v1 import flowdesk_gateway
    except ImportError as error:
        raise FlowDeskError("FLOWDESK_MODEL_GATEWAY_URL is set, but this server has no model gateway: "
                            f"flowdesk_gateway.py is not in the backend's api/v1 folder, or router.py does not load it ({error}).") from error
    return flowdesk_gateway


def agent_model(template: dict, running=None) -> tuple[dict, dict] | None:
    """The model an Agent block uses (name, provider, metadata) and its own settings for it. None when it is not picked
    in the Agent's list: a connected model block gives no provider to look up. `running` is the Agent that called this
    component: its settings are the ones it uses itself, with variables, tweaks and connections already filled in."""
    def field(name: str) -> dict:
        return template.get(name) if isinstance(template.get(name), dict) else {}

    picked = field("model").get("value")
    if isinstance(picked, list) and picked and isinstance(picked[0], dict):
        model = picked[0]
    elif "model" not in template:  # the older Agent block keeps them in two settings
        model = {"provider": field("agent_llm").get("value"), "name": field("model_name").get("value"), "metadata": {}}
    else:
        return None
    if not model.get("provider") or not model.get("name"):
        return None
    options = {}
    for name, option in MODEL_OPTIONS:
        if name not in template or field(name).get("show") is False:
            continue  # Langflow leaves a hidden setting out, whatever was once saved in it: so the Agent never uses it
        value, variable = field(name).get("value"), bool(field(name).get("load_from_db"))
        if running is not None:
            value, variable = getattr(running, name, None), False
        value = value.get_secret_value() if hasattr(value, "get_secret_value") else value
        if isinstance(value, str) and value.strip():
            options[option] = {"value": value.strip(), "variable": variable}
    return model, options


def answering_model(running):
    """The chat model the running Agent answers with. None when it cannot be told: then its settings are used."""
    def bare(model):
        for _ in range(5):  # wrapped, such as by with_config or with_retry
            if isinstance(model, BaseChatModel):
                return model
            model = getattr(model, "bound", None)
        return None

    model = bare(getattr(running, "llm", None))
    if model is None:
        with suppress(Exception):
            model = bare(running._get_llm())  # noqa: SLF001
    held = getattr(running, "_attributes", None)
    return model or next(filter(None, map(bare, held.values() if isinstance(held, dict) else ())), None)


def model_as_an_agent_opens_it(user_id, picked: dict):
    """The chat model this application's own Agent block makes of a model picked here, for a flow without an Agent: the
    application may give its Agent the provider's address in a way of its own. None when that gives no address."""
    for place in ("lfx.components.models_and_agents.agent", "lfx.components.agents.agent"):
        with suppress(Exception):
            agent = importlib.import_module(place).AgentComponent(_user_id=str(user_id))
            agent.set(model=[picked])
            model = answering_model(agent)
            address = str(getattr(getattr(model, "root_client", None), "base_url", ""))
            if model is not None and ("openai" in str(picked.get("provider")).lower() or "://api.openai.com" not in address):
                return model
    return None


# ---- progress in the chat ----

SHOW_SECONDS = 1.0  # at most one update of the chat in this time
SHOWN_STEPS = 6
SCREEN = re.compile(r"Screenshot: (https?://[^\s()<>\[\]\"'\\]+)")


def plain(words: str, most: int = 240) -> str:
    """Words from a screen or a web page as one line of plain text: nothing in them becomes a picture or HTML."""
    line = " ".join(words.split())
    line = line if len(line) <= most else line[:most].rstrip() + "…"
    return re.sub(r"([\\`*_{}\[\]()#+\-.:!|~$>])", r"\\\1", line.replace("&", "&amp;").replace("<", "&lt;"))


class ChatProgress:
    """One message in the Playground with a run's latest steps and the computer's screen, updated as they come. It stays at
    the end, but it is only shown, never saved: the chat's history, and so an Agent's memory, does not get it."""

    def __init__(self, component: Component, about: str):
        graph, self._events = getattr(component, "graph", None), {}
        self._message = self._timer = None
        self._next, self._shown, self._about = 0.0, False, about
        self._steps, self._count, self._step, self._screen = [], 0, 0, ""
        if getattr(component, "show_progress", True) is not True:
            return
        events = getattr(getattr(component, "_event_manager", None), "events", None)
        # A program that calls the flow and streams its answer cannot take a message back: it would get the steps as
        # part of the answer, so it gets none.
        if not isinstance(events, dict) or not {"on_message", "on_remove_message"} <= events.keys():
            return
        flow, session = getattr(graph, "flow_id", None), getattr(graph, "session_id", None)
        if not flow or not session:
            return
        self._events = events
        self._message = Message(text="", sender="Machine", sender_name="FlowDesk", session_id=str(session), flow_id=str(flow),
                                properties=Properties(source=Source(id=component.get_id(), display_name="FlowDesk", source="FlowDesk")))
        self._ids = {"id": str(uuid.uuid4()), "session_id": str(session), "flow_id": str(flow)}
        self._changed()

    def step(self, words: str) -> None:
        self._count += 1
        number = re.match(r"Step (\d+)\b", words)  # a step may have several lines
        self._step = max(self._step, int(number[1]) if number else 0)
        self._steps = [*self._steps, plain(words)][-SHOWN_STEPS:]
        self._changed()

    def screen(self, words: str) -> None:
        found = SCREEN.fullmatch(words.strip())
        if found:
            self._screen = found[1]
            self._changed()

    def _changed(self) -> None:
        if self._message is not None and self._timer is None:
            loop = asyncio.get_running_loop()
            self._timer = loop.call_later(max(0.0, self._next - loop.time()), self._show)

    def _show(self, over: bool = False) -> None:
        self._timer, self._next = None, asyncio.get_running_loop().time() + SHOW_SECONDS
        count = self._step or self._count
        count = f"{count} step{'' if count == 1 else 's'}"
        # True also when it stays: after Stop the Playground no longer listens, and shows it until the chat is opened again.
        lines = [f"**{plain(self._about)}**, {count if over else 'latest steps'}:", ""]
        if self._count > len(self._steps):
            lines.append(f"- *{self._count - len(self._steps)} earlier*")
        lines += [f"- {step}" for step in self._steps] or ["- Starting on the computer"]
        if self._screen:
            lines += ["", f"![The computer's screen]({self._screen})"]
        with suppress(Exception):  # showing progress never stops a run
            self._message.text = "\n".join(lines)
            self._events["on_message"](data={**self._message.model_dump(), **self._ids})
            self._shown = True

    def close(self) -> None:
        if self._timer is not None:
            self._timer.cancel()
        if self._message is not None and self._count:
            self._show(over=True)
        elif self._shown:  # nothing was done, so there is nothing to read
            with suppress(Exception):
                self._events["on_remove_message"](data=self._ids)
        self._message = None


def took(handlers: list, run_id, seconds: float) -> None:
    """Gives Langflow's own trace the time a model call really took: it measures from when it hears of the call."""
    for handler in handlers:
        with suppress(Exception):
            handler._spans[run_id]["start_time"] = datetime.now(timezone.utc) - timedelta(seconds=seconds)


def add_tokens_later(handlers: list, run_id, tokens: list[int], over: asyncio.Event) -> None:
    """Puts a run's tokens on its tool call in Langflow's own trace, which has none for tools. That call is written down
    just after the run is over. The trace's total counts only the model calls, so nothing is counted twice."""
    async def add(tracer, span_id: str) -> None:
        await over.wait()
        for _ in range(100):
            for span in tracer.completed_spans:
                if span["id"] == span_id:
                    span["attributes"].update({"gen_ai.usage.input_tokens": tokens[0], "gen_ai.usage.output_tokens": tokens[1]})
                    return
            await asyncio.sleep(0.05)

    for handler in handlers:
        with suppress(Exception):
            task = asyncio.create_task(add(handler.tracer, str(handler._spans[run_id]["span_id"])))
            _adding.add(task)
            task.add_done_callback(_adding.discard)


_adding: set[asyncio.Task] = set()
"""Kept here while they run: the event loop itself holds no strong reference to a task."""


class ModelAccess:
    """One run's token for the model gateway, and the task it is for."""

    def __init__(self, gateway, token: str, model: str):
        self.gateway, self.token, self.model, self.task_id = gateway, token, model, ""

    @property
    def metadata(self) -> dict:
        return {"flowdesk.modelToken": self.token, "flowdesk.model": self.model}

    async def started(self, task_id: str) -> None:
        self.task_id = task_id
        with suppress(Exception):  # the work goes on; only a later answer could miss its model
            await self.gateway.link_run(self.token, task_id)

    async def ended(self, state: str) -> None:
        """Cancels the token. A task that waits for an answer goes on with it, so then it stays."""
        with suppress(Exception):  # the work is done; a token that could not be cancelled ends by itself
            if state == "input-required" and self.task_id:
                await self.gateway.keep_run(self.token, self.task_id)
            else:
                over = state in FINAL_STATES or state == "stopped"
                await self.gateway.close_run(self.token, self.task_id if over else "")


# ---- an agent's settings ----


def field_name(agent: dict, setting: dict) -> str:
    """The component's field for a setting: each agent has its own, so two agents' settings never mix."""
    return f"{agent['id']}__{setting['name']}"


def setting_field(agent: dict, setting: dict, show: bool, value=None) -> dict:
    """The field for a setting, as Langflow keeps it in a flow."""
    common = {"name": field_name(agent, setting), "display_name": setting["label"], "info": setting["help"], "show": show,
              "required": setting["required"] and show}
    kind = setting["type"]
    if kind == "number" and setting.get("minimum", 0) > 0:
        common["info"] = f"{setting['help']} 0 leaves it to FlowDesk.".strip()
    if kind == "boolean":
        field = BoolInput(**common, value=value is True)
    elif kind == "number":
        field = IntInput(**common, value=value if isinstance(value, int) else 0)
    elif kind == "choice":
        field = DropdownInput(**common, options=setting["options"], value=value if value in setting["options"] else "")
    elif kind == "longText":
        field = MultilineInput(**common, value=value or "")
    else:
        field = MessageTextInput(**common, value=value or "")
    return field.to_dict()


def setting_values(agent: dict, given: dict) -> dict:
    """The settings to send: the ones filled in, checked. An empty one is left to FlowDesk."""
    values = {}
    for setting in agent["settings"]:
        name, kind, value = setting["name"], setting["type"], given.get(setting["name"])
        value = getattr(value, "text", value)
        if kind == "boolean":
            if value is not None:
                values[name] = value is True or str(value).strip().lower() == "true"
            continue
        value = "" if value is None else str(value).strip()
        if kind == "number" and value:
            try:
                number = int(float(value))
            except ValueError as error:
                raise FlowDeskError(f"{setting['label']} must be a whole number.") from error
            low, high = setting.get("minimum"), setting.get("maximum")
            if number == 0 and not (low is not None and low <= 0):
                value = ""  # 0 is an empty number box
            elif (low is not None and number < low) or (high is not None and number > high):
                limits = f"from {low} to {high}" if low is not None and high is not None else f"at least {low}" if high is None else f"at most {high}"
                raise FlowDeskError(f"{setting['label']} must be {limits}.")
            else:
                values[name] = number
                continue
        if not value:
            if setting["required"]:
                raise FlowDeskError(f"Fill in {setting['label']}.")
            continue
        if kind == "choice" and value not in setting["options"]:
            raise FlowDeskError(f"{setting['label']} must be one of: {', '.join(setting['options'])}.")
        values[name] = value
    return values


def tool_arguments(agent: dict):
    """What the Agent fills in when it uses the tool: the request, and the agent's settings. The types are plain ones
    with an empty default, which small models handle best."""
    fields: dict = {"request": (str, Field(description="What to do, in plain words, with every value it needs. To answer a "
                                                       "question FlowDesk asked, the person's answer."))}
    for setting in agent["settings"]:
        kind = {"boolean": (bool, False), "number": (int, 0)}.get(setting["type"], (str, ""))
        words = setting["help"] or setting["label"]
        if setting["type"] == "choice":
            words += f" One of: {', '.join(setting['options'])}."
        if not setting["required"]:
            words += " Leave it out unless the person asked for it."
        fields[setting["name"]] = (kind[0], Field(description=words) if setting["required"] else Field(default=kind[1], description=words))
    return create_model(f"FlowDesk_{agent['id']}", **fields)


class FlowDeskComponent(Component):
    display_name = "FlowDesk Agent"
    description = (
        "Works on a paired Windows, Mac or Linux computer with FlowDesk: tasks in its applications, web searches, web "
        "work, and whatever agents your FlowDesk server has. As an Agent's tools, each FlowDesk agent is a tool."
    )
    documentation = ""
    icon = "bot"
    name = "FlowDesk"

    inputs = [
        SecretStrInput(
            name="a2a_key",
            display_name="Computer Key",
            info="The A2A key of the computer that does the work, from the FlowDesk menu. Keep it in a global variable.",
            required=True,
            real_time_refresh=True,
        ),
        DropdownInput(
            name="agent",
            display_name="Agent",
            info="Which FlowDesk agent does the work. The list comes from the FlowDesk server: refresh it to see new ones.",
            options=[NO_KEY],
            value="",
            placeholder=NO_KEY,
            real_time_refresh=True,
            refresh_button=True,
        ),
        MultilineInput(
            name="request",
            display_name="Instructions",
            info="What FlowDesk should do, in plain words. To answer a question FlowDesk asked, send the answer. In Tool Mode "
               + "the Agent fills this in.",
            tool_mode=True,
            required=True,
        ),
        DropdownInput(
            name="model_source",
            display_name="Model",
            info="The model FlowDesk works with. Desktop tasks need one that accepts images.",
            options=[SAME_MODEL, PICK_MODEL],
            value=SAME_MODEL,
            real_time_refresh=True,
        ),
        ModelInput(
            name="model",
            display_name="FlowDesk's Model",
            info="The model FlowDesk works with. Desktop tasks need one that accepts images.",
            real_time_refresh=True,
            required=False,
            show=False,
            external_options={},
        ),
        IntInput(
            name="time_limit",
            display_name="Time Limit (minutes)",
            info="How long to wait. When it runs out, the work is stopped on the computer. 0 uses the agent's own limit.",
            value=0,
            advanced=True,
        ),
        BoolInput(
            name="show_progress",
            display_name="Show Progress",
            info="While FlowDesk works, the Playground shows its latest steps and, for a desktop task, the computer's screen. They "
               + "stay when the run ends, until the chat is opened again, and are not saved with it. Everyone who follows the chat "
               + "sees that screen.",
            value=True,
            advanced=True,
        ),
        # The last list of agents read from the server, kept in the flow. It holds no key.
        StrInput(name="agent_list", display_name="Agent List", value="", show=False, override_skip=True),
    ]

    outputs = [
        Output(display_name="Result", name="result", method="flowdesk_result"),
        Output(display_name="Files", name="files", method="flowdesk_files", tool_mode=False),
        Output(display_name="Links", name="links", method="flowdesk_links", tool_mode=False),
        Output(display_name="Steps", name="steps", method="flowdesk_steps", tool_mode=False),
        Output(display_name="Status", name="status_text", method="flowdesk_status", tool_mode=False),
    ]

    # ---- the outputs ----

    async def flowdesk_result(self) -> Message:
        outcome = await self._outcome()
        self.status = outcome["status"]
        return Message(text=outcome["text"])

    async def flowdesk_files(self) -> DataFrame:
        return self._table((await self._outcome())["files"], FILE_COLUMNS)

    async def flowdesk_links(self) -> DataFrame:
        return self._table((await self._outcome())["links"], LINK_COLUMNS)

    async def flowdesk_steps(self) -> DataFrame:
        return self._table((await self._outcome())["steps"], STEP_COLUMNS)

    async def flowdesk_status(self) -> Message:
        return Message(text=(await self._outcome())["status"])

    @staticmethod
    def _table(rows: list, columns: tuple) -> DataFrame:
        rows = [{c: row.get(c) for c in columns} for row in rows if isinstance(row, dict)]
        return DataFrame(rows or [dict.fromkeys(columns)])

    async def _outcome(self) -> dict:
        """Runs the request once, for whichever outputs are used."""
        if getattr(self, "_flowdesk_outcome", None) is None:
            agents = await self._agents()
            agent = next((a for a in agents if a["name"] == self.agent), None)
            if agent is None:
                raise FlowDeskError("Choose an Agent." if not self.agent else
                                    f"The FlowDesk server no longer lists {self.agent}. Refresh the list and choose an Agent.")
            attributes = getattr(self, "_attributes", {})
            given = {s["name"]: attributes.get(field_name(agent, s)) for s in agent["settings"]}
            self._flowdesk_outcome = await self._run(agent, self.request, given)
        return self._flowdesk_outcome

    # ---- the list ----

    async def _server(self) -> str:
        """The FlowDesk server's address: from this server's environment, or else from a global variable."""
        address = os.getenv(SERVER_SETTING, "").strip()
        if not address:
            with suppress(Exception):  # there is none
                address = str(await self.get_variables(SERVER_SETTING, "server_url") or "").strip()
        return address

    async def _agents(self) -> list[dict]:
        """The agents of the list kept in the flow, or (when there is none yet) of the server."""
        if not getattr(self, "_flowdesk_agents", None):
            self._flowdesk_agents = (saved_agents(getattr(self, "agent_list", ""))
                                     or await fetch_agents(await self._server(), self.a2a_key))
        return self._flowdesk_agents

    async def update_build_config(self, build_config: dict, field_value, field_name: str | None = None) -> dict:
        """Reads the list when the key or the agent changes (or Refresh is pressed), and shows the chosen
        agent's settings. A list that cannot be read is said on the component; the last one stays."""
        tool_mode = bool(field_value) if field_name == "tool_mode" else "tools_metadata" in build_config
        before = saved_agents(build_config["agent_list"].get("value"))
        agents, problem = before, ""
        if field_name in ("a2a_key", "agent") or not before:
            if not (self.a2a_key or "").strip():
                problem = NO_KEY
            else:
                try:
                    agents = await fetch_agents(await self._server(), self.a2a_key)
                except FlowDeskError as error:
                    problem = str(error)
        self._flowdesk_agents = agents
        self._show(build_config, before, agents, problem, tool_mode)
        return self._show_models(build_config, field_value, field_name)

    async def update_frontend_node(self, new_frontend_node: dict, current_frontend_node: dict) -> dict:
        """When Update is pressed in a flow, Langflow makes the component anew and keeps the values of the fields it knows.
        The list of agents, their settings and what was chosen for the actions are not in the code: they are kept here."""
        node = await super().update_frontend_node(new_frontend_node, current_frontend_node)
        fields, before = node.get("template") or {}, (current_frontend_node or {}).get("template") or {}
        agents = saved_agents((before.get("agent_list") or {}).get("value"))
        if agents:
            self._flowdesk_agents = agents
            for name, field in before.items():
                if "__" in name and AGENT_ID.fullmatch(name.split("__")[0]):
                    fields.setdefault(name, field)
            self._show(fields, agents, agents, "", bool(node.get("tool_mode")))
        actions = (before.get("tools_metadata") or {}).get("value")
        if actions and isinstance(actions, list):
            self.tools_metadata = actions
        if (before.get("model_source") or {}).get("value") == PICK_MODEL and before.get("model"):
            fields["model"].update({k: before["model"][k] for k in ("options", "show", "required") if k in before["model"]})
        return node

    def _show_models(self, build_config: dict, field_value, field_name: str | None) -> dict:
        """The list of models, when one is picked here."""
        pick = build_config["model_source"].get("value") == PICK_MODEL
        build_config["model"]["show"] = build_config["model"]["required"] = pick
        if not pick:
            return build_config
        from lfx.base.models.unified_models import handle_model_input_update

        return handle_model_input_update(self, build_config, field_value if field_name == "model" else None,
                                         field_name or "model_source")

    def _show(self, build_config: dict, before: list[dict], agents: list[dict], problem: str, tool_mode: bool) -> None:
        build_config["agent_list"]["value"] = json.dumps(agents, ensure_ascii=False) if agents else ""
        box = build_config["agent"]
        if box.get("value") in (NO_KEY, NO_AGENTS):
            box["value"] = ""
        chosen = next((a["id"] for a in [*agents, *before] if a["name"] == box.get("value")), None)
        agent = next((a for a in agents if a["id"] == chosen), None)  # still the same agent when its name was reworded
        if agent:
            box["value"] = agent["name"]
        elif agents and not box.get("value"):
            agent, box["value"] = agents[0], agents[0]["name"]
        # Never empty: Langflow reads an empty list again each time it appears. When Tool Mode is turned on meanwhile, that
        # answer turns it off and on again without end.
        box["options"] = [a["name"] for a in agents] or [NO_KEY if problem == NO_KEY else NO_AGENTS]
        box["placeholder"] = problem or "Choose an agent"
        box["helper_text"] = problem or None
        box["show"], box["required"] = not tool_mode, not tool_mode
        # In Tool Mode there is no agent to choose; Langflow reads the list again each time the flow is opened.
        build_config["a2a_key"]["helper_text"] = (problem or None) if tool_mode else None

        wanted = {}
        for a in agents:
            for setting in a["settings"]:
                name = field_name(a, setting)
                show = not tool_mode and a is agent
                wanted[name] = setting_field(a, setting, show, (build_config.get(name) or {}).get("value"))
        for name in [n for n in build_config if "__" in n and AGENT_ID.fullmatch(n.split("__")[0])]:
            if name not in wanted:
                del build_config[name]
        build_config.update(wanted)

    # ---- as an Agent's tools ----

    async def _get_tools(self) -> list:
        return [self._tool(agent) for agent in await self._agents()]

    def _tool(self, agent: dict) -> StructuredTool:
        async def run(request: str, callbacks=None, **settings) -> str:  # LangChain passes the callbacks of this tool call
            try:
                outcome = await self._run(agent, request, settings, callbacks)
            except FlowDeskError as error:
                return f"FlowDesk could not do this: {error} {DO_NOT_REPEAT}"
            return outcome["text"] + (f"\n\n{DO_NOT_REPEAT}" if outcome["status"] in ("failed", "cancelled") else "")

        name = f"flowdesk_{agent['id']}"
        return StructuredTool(
            name=name,
            description=agent["description"] or f"FlowDesk {agent['name']}",
            coroutine=run,
            args_schema=tool_arguments(agent),
            tags=[name],
            metadata={"display_name": f"FlowDesk {agent['name']}", "display_description": agent["description"]},
        )

    async def _build_tools_metadata_input(self):
        """The tools as the component shows them. What was chosen for each stays when the list changes, and a tool that
        was not there before arrives switched off."""
        saved = getattr(self, "tools_metadata", None)
        before = {t["tags"][0]: t for t in saved if isinstance(t, dict) and t.get("tags")} if isinstance(saved, list) else {}
        built = await super()._build_tools_metadata_input()
        if not built.value:
            built.placeholder = NO_AGENTS if (self.a2a_key or "").strip() else NO_KEY
        for tool in built.value if before and isinstance(built.value, list) else []:
            old = before.get(tool["tags"][0])
            if old is None:
                tool["status"] = False
                continue
            tool["status"] = old.get("status", True)
            tool["approval_actions"] = old.get("approval_actions") or []
            tool["name"] = old.get("name") or tool["name"]
            if old.get("description") and old["description"] != old.get("display_description"):
                tool["description"] = old["description"]  # reworded by the flow's owner
        self.tools_metadata = built.value
        return built

    # ---- the model ----

    def _model(self) -> tuple[dict, dict, object]:
        """The model of this run, its settings and the Agent that is running it: the one picked here (then only an Agent
        that uses the same provider), or the connected Agent's."""
        picked = None
        if getattr(self, "model_source", None) == PICK_MODEL:
            picked = getattr(self, "model", None)
            if not (isinstance(picked, list) and picked and isinstance(picked[0], dict)):
                raise FlowDeskError("Choose a model: pick one in FlowDesk's Model.")
            picked = picked[0]
        graph, found, running, blocks = getattr(self, "graph", None), [], None, 0
        edges = getattr(graph, "edges", None) or []  # none when the component runs outside a flow
        for target in {e.target_id for e in edges if e.source_id == self.get_id()}:
            block = graph.get_vertex(target)
            template = (block.data.get("node") or {}).get("template") or {}
            if "model" not in template and "agent_llm" not in template:
                continue
            blocks += 1
            connected = any(e.target_id == target and getattr(e, "target_param", None) in ("model", "agent_llm") for e in edges)
            calls = any(e.target_id == target and e.source_id == self.get_id() and getattr(e, "target_param", None) == "tools"
                        for e in edges)  # as its tool: then the Agent is running now
            agent = getattr(block, "custom_component", None) if calls else None
            model = None if connected else agent_model(template, agent)
            if picked is None or (model and model[0].get("provider") == picked.get("provider")):
                running = running or agent
            if model and model not in found:
                found.append(model)
        if picked is not None:
            return picked, {}, running
        if len(found) == 1:
            return *found[0], running
        why = ("No Agent is connected to this component" if not blocks else
               "The connected Agents use different models" if found else
               "The Agent's model comes from a connected model block, which does not say whose model it is")
        raise FlowDeskError(f'Choose a model. {why}: set Model to "{PICK_MODEL}" and pick one.')

    async def _model_access(self, minutes: int) -> ModelAccess | None:
        """The token for this run, or None when there is no gateway: then FlowDesk uses its own server's model."""
        gateway = model_gateway()
        if gateway is None:
            if getattr(self, "model_source", None) == PICK_MODEL:
                raise FlowDeskError("A model picked here needs the model gateway, which is not set up on this server "
                                    f'(FLOWDESK_MODEL_GATEWAY_URL). Until it is, set Model to "{SAME_MODEL}": FlowDesk then '
                                    "uses the model set on its own server.")
            return None
        model, options, running = self._model()
        if running is not None:
            llm = await asyncio.to_thread(answering_model, running)
        else:
            llm = await asyncio.to_thread(model_as_an_agent_opens_it, self.user_id, model) if not options else None
        current = "spare" in inspect.signature(gateway.open_run).parameters
        if llm is not None and not current:
            raise FlowDeskError("RobilityFlow's flowdesk_gateway.py is older than this component: copy the new one there and "
                                "restart its backend.")
        try:
            token, name = await gateway.open_run(user_id=self.user_id, flow_id=getattr(getattr(self, "graph", None), "flow_id", None),
                                                 model=model, options=options, minutes=minutes,
                                                 **({"agent_llm": llm, "spare": getattr(self, "model_source", None) == PICK_MODEL}
                                                    if current else {}))
        except gateway.GatewayError as error:
            unread = (f" (The model of the running {type(running).__name__} could not be read.)"
                      if running is not None and llm is None else "")
            raise FlowDeskError(f"{model.get('provider')} / {model.get('name')} cannot be used: {error}{unread}") from error
        return ModelAccess(gateway, token, name)

    async def _trace(self, access: ModelAccess, over: asyncio.Event, tool=None) -> None:
        """Adds each model call of the run to the flow's trace, as it happens: under the tool call when an Agent made one,
        with the run's tokens on that too. The Playground's count gets the tokens as well. This never stops a run."""
        with suppress(Exception):
            handlers, parent, tokens = self.get_langchain_callbacks(), None, [0, 0]
            # Of the Agent's own handlers only those that trace: the others would show these calls as the Agent's answer.
            tracing = [h for h in getattr(tool, "handlers", None) or [] if type(h) in {type(own) for own in handlers}]
            if tracing:
                handlers, parent = tracing, tool.parent_run_id
                add_tokens_later(handlers, parent, tokens, over)
            # What the Agent counts its own tokens with, for the number the Playground shows. It works without a trace too.
            counting = [h for h in getattr(tool, "handlers", None) or [] if callable(getattr(h, "get_usage", None))]
            manager, running = AsyncCallbackManager(handlers=handlers, parent_run_id=parent), {}
            while True:
                last = over.is_set()
                for call in await access.gateway.take_calls(access.token, access.task_id):
                    if call["id"] not in running:
                        about = f"FlowDesk {call['agent']}".strip() + (f", {call['step']}" if call["step"] else "")
                        words = call.get("prompt") or "[text not recorded]"
                        if call["images"]:
                            words += f"\n[images left out: {call['images']}]"
                        running[call["id"]] = (await manager.on_chat_model_start(
                            {"name": about, "id": ["flowdesk", about]}, [[HumanMessage(words)]], name=about,
                            invocation_params={"model": call["model"]}))[0]
                    if call["finished_at"] is None:
                        continue
                    span = running.pop(call["id"])
                    took(handlers, span.run_id, call["seconds"])
                    if call["error"]:
                        await span.on_llm_error(RuntimeError(call["error"]))
                        continue
                    sent, got = call["input_tokens"] or 0, call["output_tokens"] or 0
                    tokens[0], tokens[1] = tokens[0] + sent, tokens[1] + got
                    words = f"{call.get('reply') or '[text not recorded]'}\n[took {call['seconds']} s]"
                    reply = AIMessage(words, usage_metadata={
                        "input_tokens": sent, "output_tokens": got, "total_tokens": sent + got})
                    ended = LLMResult(generations=[[ChatGeneration(message=reply)]])
                    await span.on_llm_end(ended)
                    for counter in counting:
                        with suppress(Exception):
                            counter.on_llm_end(ended)
                    if tool is None:  # a step of the flow: Langflow adds up what its steps used
                        self._token_usage = Usage(input_tokens=tokens[0], output_tokens=tokens[1], total_tokens=sum(tokens))
                if last:
                    break
                with suppress(asyncio.TimeoutError):
                    await asyncio.wait_for(over.wait(), TRACE_SECONDS)
            for span in running.values():
                await span.on_llm_error(RuntimeError("Stopped."))

    # ---- a run ----

    async def _run(self, agent: dict, request: str, given: dict, tool=None) -> dict:
        """Sends the request to the agent and follows it to its end: {"status", "text", "files", "links", "steps"}."""
        request = (request or "").strip()
        if not request:
            raise FlowDeskError("Say what FlowDesk should do in Instructions.")
        url = flowdesk_address(await self._server(), "desktop").removesuffix(A2A_PATHS["desktop"]) + agent["path"]
        minutes = int(self.time_limit or 0) if int(self.time_limit or 0) > 0 else agent["minutes"]
        data = setting_values(agent, given)
        access = await self._model_access(minutes)
        if access is None:
            return (await self._follow(url, minutes, a2a_request("message/stream", request, data), None, agent["name"]))[1]
        over, state = asyncio.Event(), "stopped"
        trace = asyncio.create_task(self._trace(access, over, tool))
        try:
            state, outcome = await self._follow(
                url, minutes, a2a_request("message/stream", request, data, access.metadata), access, agent["name"])
            return outcome
        finally:
            over.set()

            async def finish() -> None:
                await trace
                await access.ended(state)

            await asyncio.shield(asyncio.create_task(finish()))

    async def _follow(self, url: str, minutes: int, body: dict, access: ModelAccess | None,
                      name: str) -> tuple[str, dict]:
        """Sends the message and follows its run: the state it ended in ("stopped" when it ran out of time), and the outcome."""
        progress: list[str] = []
        notes: list[str] = []
        found: dict = {"state": "", "text": "", "data": {}}
        snapshot: dict | None = None
        task_id = None
        chat = ChatProgress(self, f"FlowDesk {name}")

        async def follow() -> None:
            nonlocal task_id, snapshot
            async with http_client(minutes * MINUTE) as client:
                async for event in a2a_stream(client, url, self.a2a_key, body):
                    task_id = (event.get("id") if event.get("kind") == "task" else event.get("taskId")) or task_id
                    if access and task_id and access.task_id != task_id:
                        await access.started(task_id)
                    kind, parts = event_parts(event)
                    words, data = text_of(parts), data_of(parts)
                    if kind == "artifact":
                        found.update(text=words, data=data)
                    elif kind == "message":  # the whole answer in one message
                        found.update(state="message", text=words, data=data)
                        return
                    elif data.get("note"):  # how the server took the message, such as an answer to a question
                        notes.append(words)
                        self.log(words, name="FlowDesk")
                    elif event.get("kind") == "task" and kind == "input-required":
                        # Where the task stood when this message came: the question it answers, not a new one.
                        snapshot = {"state": kind, "text": words, "data": data}
                    elif kind in FINAL_STATES:
                        found.update(state=kind, text=found["text"] or words, data=found["data"] or data)
                        return
                    elif words.startswith("Screenshot: "):
                        chat.screen(words)
                    elif words and event.get("kind") == "status-update":
                        progress.append(words)
                        chat.step(words)
                        self.log(words, name=f"Step {len(progress)}")

        def ended(status: str, text: str, data: dict | None = None) -> dict:
            data = data or {}
            steps = data.get("steps") or [{"step": i, "text": line} for i, line in enumerate(progress, 1)]
            return {"status": status, "text": text, "files": data.get("files") or [], "links": data.get("links") or [],
                    "steps": steps}

        try:
            await asyncio.wait_for(follow(), timeout=minutes * MINUTE)
        except asyncio.TimeoutError:
            if task_id:
                await asyncio.shield(cancel_task(url, self.a2a_key, task_id))
            return "stopped", ended("failed", f"FlowDesk did not finish within {minutes} minutes, so the work was stopped.")
        except asyncio.CancelledError:
            if task_id:  # the flow was stopped: stop the work on the computer too
                await asyncio.shield(cancel_task(url, self.a2a_key, task_id))
            raise
        finally:
            chat.close()
        if not found["state"] and snapshot is not None:  # where the task stands, and nothing after it
            found = snapshot
        if not found["state"]:
            return "", ended("failed", "The FlowDesk server ended the run's stream early.")
        data = found["data"]
        status = str(data.get("status") or STATUS_OF_STATE.get(found["state"], "failed"))
        text = "\n\n".join([*notes, found["text"] or str(data.get("text") or f"FlowDesk ended the run: {status}.")])
        if data.get("taskPage"):
            text += f"\n\nEvery step, live: {data['taskPage']}"
        return found["state"], ended(status, text, data)
