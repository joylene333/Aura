"""Web routines: work on websites that a paired computer does in its own browser, and repeats without a model, such
as "open this page, choose a category, search, and download every PDF in the list".

A routine is data, never code: a short list of steps from a fixed set (open, fill, choose, click, waitFor, collect,
download, clickDownload), with named inputs such as {category}. FlowDesk replays it in its own hidden Edge or Chrome
on the computer, with Playwright, and saves the files in the download folder set in FlowDesk on that computer. A run
makes no model call.

How agents use it, as they use desktop tasks: a request in plain words ("Open https://…, choose Reports as the
category, click Search and download the PDF files"). The server sends it with the approved routines of that site; on
the computer, one model call picks the routine that does the job and its inputs, and FlowDesk replays it. When none
does (or the one it picked no longer works), FlowDesk does the request with the model, downloads the files in that
run, and returns the steps that worked, which are kept as a routine: approved at once (FLOWDESK_ROUTINE_AUTO_SAVE,
default on), or pending until a person approves it on the admin page. Only runs that did the job return steps: a list
that gives nothing fails at its step with the reason.

Routes (see server.py for the others):
- GET  /flowdesk/a2a/routines/.well-known/agent-card.json  The agent card (also at .../agent.json); its description
                                                           lists the approved routines and their inputs
- POST /flowdesk/a2a/routines                              JSON-RPC: SendMessage, SendStreamingMessage, GetTask and
                                                           CancelTask (A2A 1.0), and their 0.3 names
- GET/POST /flowdesk/routines                              The routines (admin token)
- PUT/DELETE /flowdesk/routines/{id}                       Change, approve or delete one (admin token)
- POST /flowdesk/routines/{id}/run {deviceId, inputs, folder}  Try one on a computer; returns a runId (admin token)
- POST /flowdesk/routines/learn {deviceId, instructions, name} Learn one on a computer; returns a runId (admin token)
- GET  /flowdesk/routines/runs/{runId}                     How that run goes, with its steps so far (admin token)

The same A2A key as the computer's desktop tasks chooses the computer. Besides a request in plain words (text, or a
data part {"prompt": ...}), `Run "Document library" with category = Manuals` (or a data part {"routine": name,
"inputs": {...}, "folder": ...}) runs a saved routine by name, and `Learn: <what to do on which site>` only learns.
`stop` stops the running routine. A blocking SendMessage is answered with one Message (text: what happened, the files
and the steps; data: outcome, message, folder, files, links, log, failedStep, modelCalls, durationSeconds,
usedRoutine, usedInputs, learnedRoutineId, learnedRoutineName, learnedRoutineApproved), or, after
FLOWDESK_A2A_WAIT_SECONDS, with word that FlowDesk is still working (the next message gets the result). A stream is a
task whose id is the run's: each step is a `working` update, and it ends `completed`, `failed` or `canceled` with the
`result` artifact. FlowDesk's model and key never appear in A2A messages.

The routines are kept in a JSON file beside the paired computers (web-routines.json). They hold no keys.
"""

from __future__ import annotations

import asyncio
import json
import logging
import os
import re
import threading
import time
import uuid
from collections.abc import AsyncGenerator
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from urllib.parse import urlsplit

from starlette.requests import Request
from starlette.responses import JSONResponse, Response
from starlette.routing import Route

from a2a.helpers.proto_helpers import get_data_parts, get_text_parts, new_data_part, new_text_part
from a2a.server.request_handlers.request_handler import RequestHandler
from a2a.server.request_handlers.response_helpers import agent_card_to_dict
from a2a.server.routes.jsonrpc_dispatcher import JsonRpcDispatcher
from a2a.types import a2a_pb2 as pb
from a2a.utils.errors import (
    ExtendedAgentCardNotConfiguredError,
    InvalidParamsError,
    PushNotificationNotSupportedError,
    TaskNotCancelableError,
    TaskNotFoundError,
    UnsupportedOperationError,
)

from . import protocol as p
from .a2a import (
    A2A_PATH,
    CANCEL_WAIT_SECONDS,
    CARD_PATHS,
    STOP_WORDS,
    _api_key,
    _caller_left,
    _ContextBuilder,
    _is_blocking_send,
    stop_when_caller_leaves,
)
from .a2a import wait_seconds as a2a_wait_seconds
from .broker import get_broker
from .config import env, get_config
from .desktop_task import model_problem
from .settings import current_llm_settings

logger = logging.getLogger("flowdesk_server")

ROUTINES_PATH = A2A_PATH + "/routines"
POLL_SECONDS = 2.0
OFFLINE_GRACE_SECONDS = 15.0
"""How long a result may take to arrive after FlowDesk disconnected or reconnected during a run."""

# The same limits as FlowDesk's own (FlowDesk.Agent.Routines.WebRoutineRules).
ACTIONS = ("open", "fill", "choose", "click", "waitFor", "collect", "download", "clickDownload")
MAX_NAME = 100
MAX_DESCRIPTION = 1000
MAX_STEPS = 60
MAX_INPUTS = 20
MAX_TEXT = 2000
MAX_INPUT_VALUE = 500
MAX_INSTRUCTIONS = 4000
MAX_FOLDER = 200
MAX_ROUTINES = 300
MAX_CARD_ROUTINES = 40
MAX_CANDIDATES = 15
MAX_PROGRESS = 2000
_URL = re.compile(r"https?://[^\s\"'<>()\[\]]+", re.IGNORECASE)
TEXT_FIELDS = ("url", "target", "label", "kind", "value", "text", "where", "links")
INPUT_NAME = re.compile(r"^[A-Za-z_][A-Za-z0-9_]{0,39}$")
PLACEHOLDER = re.compile(r"\{([A-Za-z_][A-Za-z0-9_]{0,39})\}")


def wait_seconds() -> float:
    """The longest a run may take (FLOWDESK_ROUTINE_WAIT_SECONDS, default 1860). FlowDesk stops a run after 30 minutes
    and a learning run after 20."""
    try:
        return max(10.0, float(env("ROUTINE_WAIT_SECONDS") or 1860))
    except ValueError:
        return 1860.0


def auto_save() -> bool:
    """FLOWDESK_ROUTINE_AUTO_SAVE (default on): the steps FlowDesk learned while doing a request are kept as an
    approved routine at once, so the next request like it runs them without the model. Only runs that did what was
    asked are kept (FlowDesk does not return the steps of a run that found nothing). Off: they wait, as pending, until
    a person approves them on the admin page."""
    return (env("ROUTINE_AUTO_SAVE") or "true").strip().lower() not in ("0", "false", "no", "off")


def _now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def _clean(text) -> str:
    return " ".join(str(text or "").split())


# ---- what a routine may contain ------------------------------------------------------------


def _fill(text: str, values: dict[str, str]) -> str:
    lower = {k.lower(): v for k, v in values.items()}
    return PLACEHOLDER.sub(lambda m: lower.get(m.group(1).lower(), m.group(0)), text)


def _is_web_address(url: str) -> bool:
    try:
        parts = urlsplit(url.strip())
    except ValueError:
        return False
    return parts.scheme in ("http", "https") and bool(parts.hostname)


def validate_routine(body) -> tuple[dict | None, str | None]:
    """The routine as FlowDesk takes it (name, description, inputs, steps), cleaned up, or what is wrong with it."""
    if not isinstance(body, dict):
        return None, "Send the routine as a JSON object."
    name = _clean(body.get("name"))
    if not name or len(name) > MAX_NAME:
        return None, f"A routine needs a name of at most {MAX_NAME} characters."
    description = _clean(body.get("description"))[:MAX_DESCRIPTION]

    raw_inputs = body.get("inputs") or []
    if not isinstance(raw_inputs, list) or len(raw_inputs) > MAX_INPUTS:
        return None, f"inputs is a list of at most {MAX_INPUTS} inputs."
    inputs, names = [], set()
    for raw in raw_inputs:
        if not isinstance(raw, dict) or not isinstance(raw.get("name"), str) or not INPUT_NAME.match(raw["name"]):
            return None, "Input names are letters, digits and underscores, such as category."
        if raw["name"].lower() in names:
            return None, f"The input {raw['name']} is named twice."
        names.add(raw["name"].lower())
        default = raw.get("default")
        if default is not None and (not isinstance(default, str) or len(default) > MAX_INPUT_VALUE):
            return None, f"The default of {raw['name']} must be text of at most {MAX_INPUT_VALUE} characters."
        item = {"name": raw["name"]}
        if default is not None:
            item["default"] = default
        if isinstance(raw.get("label"), str) and raw["label"].strip():
            item["label"] = _clean(raw["label"])[:MAX_NAME]
        inputs.append(item)
    defaults = {i["name"]: i.get("default", "") for i in inputs}

    raw_steps = body.get("steps")
    if not isinstance(raw_steps, list) or not raw_steps:
        return None, "The routine has no steps."
    if len(raw_steps) > MAX_STEPS:
        return None, f"A routine has at most {MAX_STEPS} steps."
    steps = []
    for number, raw in enumerate(raw_steps, 1):
        at = f"Step {number}"
        if not isinstance(raw, dict) or raw.get("action") not in ACTIONS:
            return None, f"{at}: the action must be one of {', '.join(ACTIONS)}."
        step = {"action": raw["action"]}
        for key in TEXT_FIELDS:
            value = raw.get(key)
            if value is None:
                continue
            if not isinstance(value, str):
                return None, f"{at}: {key} must be text."
            if len(value) > MAX_TEXT:
                return None, f"{at} is too long."
            step[key] = value
        if raw.get("fileTypes") is not None:
            types = raw["fileTypes"]
            if not isinstance(types, list) or len(types) > 20 or not all(isinstance(t, str) and 0 < len(t) <= 20 for t in types):
                return None, f"{at}: fileTypes is a list of file types such as pdf."
            step["fileTypes"] = [t.strip().lstrip(".").lower() for t in types]
        if raw.get("allPages") is not None:
            if not isinstance(raw["allPages"], bool):
                return None, f"{at}: allPages is true or false."
            step["allPages"] = raw["allPages"]
        if raw.get("maxPages") is not None:
            pages = raw["maxPages"]
            if isinstance(pages, bool) or not isinstance(pages, int) or not 1 <= pages <= 1000:
                return None, f"{at}: maxPages must be 1 or more."
            step["maxPages"] = pages
        for m in PLACEHOLDER.finditer("\n".join(step.get(k) or "" for k in ("url", "value", "where", "text"))):
            if m.group(1).lower() not in names:
                return None, f"{at} uses {{{m.group(1)}}}, which is not one of the routine's inputs."
        action = step["action"]
        has_element = bool((step.get("target") or "").strip() or (step.get("label") or "").strip())
        if action == "open" and not _is_web_address(_fill(step.get("url") or "", defaults)):
            return None, f"{at}: open needs a web address starting with https:// or http://."
        if action in ("fill", "choose") and step.get("value") is None:
            return None, f"{at}: {action} needs a value."
        if action in ("fill", "choose", "click", "clickDownload") and not has_element:
            return None, f"{at}: {action} needs the element's selector or label."
        if action == "waitFor" and not ((step.get("target") or "").strip() or (step.get("text") or "").strip()):
            return None, f"{at}: waitFor needs a selector or a text."
        if action == "collect" and not (step.get("target") or "").strip():
            return None, f"{at}: collect needs the list's rows (a CSS selector)."
        steps.append(step)
    if steps[0]["action"] != "open":
        return None, "A routine starts by opening a page."
    return {"name": name, "description": description, "inputs": inputs, "steps": steps}, None


def run_values(routine: dict, given) -> tuple[dict | None, str | None]:
    """The values a run uses: the routine's defaults, replaced by the given ones (input names in any case)."""
    by_lower = {i["name"].lower(): i["name"] for i in routine.get("inputs") or []}
    values = {i["name"]: i.get("default") or "" for i in routine.get("inputs") or []}
    if given is not None and not isinstance(given, dict):
        return None, "inputs is an object of input names and values."
    for key, value in (given or {}).items():
        name = by_lower.get(str(key).lower())
        if name is None:
            known = ", ".join(values) or "(none)"
            return None, f'"{routine["name"]}" has no input named {key}. Its inputs are: {known}.'
        if isinstance(value, (int, float)) and not isinstance(value, bool):
            value = str(value)
        if not isinstance(value, str) or "\n" in value or len(value) > MAX_INPUT_VALUE:
            return None, f"The value of {name} must be one line of at most {MAX_INPUT_VALUE} characters."
        values[name] = value.strip()
    missing = [k for k, v in values.items() if not v.strip()]
    if missing:
        return None, f"Give a value for {', '.join(missing)}."
    return values, None


def describe_step(step: dict) -> str:
    """A step in words, for the admin page and the agent card."""
    action = step.get("action")
    what = step.get("label") or step.get("target") or ""
    if action == "open":
        return f"Open {step.get('url')}"
    if action == "fill":
        return f'Type {step.get("value")} in "{what}"'
    if action == "choose":
        return f'Choose {step.get("value")} in "{what}"'
    if action == "click":
        return f'Click "{what}"'
    if action == "clickDownload":
        return f'Click "{what}" and save the file'
    if action == "waitFor":
        return f'Wait for "{step.get("text") or what}"'
    if action == "collect":
        types = ", ".join(step.get("fileTypes") or []) or "all"
        where = f' whose text has "{step["where"]}"' if step.get("where") else ""
        pages = "on every page" if step.get("allPages", True) else "on this page"
        return f"Collect the {types} links in the list{where}, {pages}"
    if action == "download":
        return "Download the collected files"
    return str(action)


# ---- the store -----------------------------------------------------------------------------


@dataclass
class WebRoutine:
    id: str
    name: str
    description: str
    inputs: list
    steps: list
    approved: bool
    source: str  # "admin" or "learned"
    computer: str | None = None
    instructions: str | None = None
    created_at: str = field(default_factory=_now)
    updated_at: str = field(default_factory=_now)
    last_run: dict | None = None

    def routine(self) -> dict:
        """What FlowDesk gets."""
        return {"name": self.name, "description": self.description, "inputs": self.inputs, "steps": self.steps}

    def public(self) -> dict:
        return {"id": self.id, **self.routine(), "approved": self.approved, "source": self.source,
                "computer": self.computer, "instructions": self.instructions, "createdAt": self.created_at,
                "updatedAt": self.updated_at, "lastRun": self.last_run,
                "stepsInWords": [describe_step(s) for s in self.steps]}


class RoutineStore:
    def __init__(self, path: str | os.PathLike):
        self._path = os.fspath(path)
        self._lock = threading.Lock()
        self._items: list[WebRoutine] = []
        self._load()

    def _load(self) -> None:
        try:
            with open(self._path, encoding="utf-8") as f:
                raw = json.load(f)
        except FileNotFoundError:
            return
        except (OSError, ValueError):
            raw = []
        known = WebRoutine.__dataclass_fields__
        self._items = [WebRoutine(**{k: v for k, v in item.items() if k in known})
                       for item in raw if isinstance(item, dict)]

    def _save(self) -> None:
        os.makedirs(os.path.dirname(self._path) or ".", exist_ok=True)
        temporary = self._path + ".tmp"
        with open(temporary, "w", encoding="utf-8") as f:
            json.dump([asdict(r) for r in self._items], f, ensure_ascii=False, indent=1)
        os.replace(temporary, self._path)

    def list(self) -> list[WebRoutine]:
        with self._lock:
            return list(self._items)

    def get(self, routine_id: str) -> WebRoutine | None:
        with self._lock:
            return next((r for r in self._items if r.id == routine_id), None)

    def find(self, name: str) -> WebRoutine | None:
        with self._lock:
            return next((r for r in self._items if r.name.lower() == _clean(name).lower()), None)

    def _taken(self, name: str, other_than: str | None = None) -> bool:
        return any(r.name.lower() == name.lower() and r.id != other_than for r in self._items)

    def add(self, routine: dict, *, approved: bool, source: str, computer: str | None = None,
            instructions: str | None = None, rename: bool = False) -> tuple[WebRoutine | None, str | None]:
        """Adds a routine. A name already in use is an error, or (rename) gets a number: "Name (2)"."""
        with self._lock:
            if len(self._items) >= MAX_ROUTINES:
                return None, f"There are already {MAX_ROUTINES} routines. Delete some first."
            name = routine["name"]
            if self._taken(name):
                if not rename:
                    return None, f'There is already a routine named "{name}".'
                number = 2
                while self._taken(f"{name[:MAX_NAME - 6]} ({number})"):
                    number += 1
                name = f"{name[:MAX_NAME - 6]} ({number})"
            item = WebRoutine(id=uuid.uuid4().hex[:12], name=name, description=routine["description"],
                              inputs=routine["inputs"], steps=routine["steps"], approved=approved, source=source,
                              computer=computer, instructions=instructions)
            self._items.append(item)
            self._save()
            return item, None

    def update(self, routine_id: str, routine: dict | None, approved: bool) -> tuple[WebRoutine | None, str | None]:
        with self._lock:
            item = next((r for r in self._items if r.id == routine_id), None)
            if item is None:
                return None, "not found"
            if routine is not None:
                if self._taken(routine["name"], other_than=routine_id):
                    return None, f'There is already a routine named "{routine["name"]}".'
                item.name, item.description = routine["name"], routine["description"]
                item.inputs, item.steps = routine["inputs"], routine["steps"]
            item.approved, item.updated_at = approved, _now()
            self._save()
            return item, None

    def record_run(self, routine_id: str, run: dict) -> None:
        with self._lock:
            item = next((r for r in self._items if r.id == routine_id), None)
            if item is not None:
                item.last_run = run
                self._save()

    def delete(self, routine_id: str) -> bool:
        with self._lock:
            before = len(self._items)
            self._items = [r for r in self._items if r.id != routine_id]
            if len(self._items) == before:
                return False
            self._save()
            return True


_store: RoutineStore | None = None
_store_lock = threading.Lock()


def get_routine_store() -> RoutineStore:
    """The routines, kept beside the paired computers."""
    from .server import get_device_store

    global _store
    with _store_lock:
        if _store is None:
            folder = os.path.dirname(os.path.abspath(get_device_store().path))
            _store = RoutineStore(os.path.join(folder, "web-routines.json"))
        return _store


def reset_routine_store() -> None:
    global _store
    with _store_lock:
        _store = None


# ---- runs ----------------------------------------------------------------------------------


def _key(run_id: str) -> str:
    return f"routine:{run_id}"


def _info_key(run_id: str) -> str:
    return f"routine-run:{run_id}"


class RunRefused(Exception):
    """A run that could not start, with the reason in words."""


async def _computer(device_id: str) -> tuple[dict | None, str]:
    from .server import get_device_store

    status = (await get_broker().list_statuses()).get(device_id)
    device = get_device_store().get(device_id)
    return status, (status or {}).get("name") or (device.name if device else device_id)


def _host(url: str) -> str:
    try:
        return (urlsplit(url.strip()).hostname or "").lower().removeprefix("www.")
    except ValueError:
        return ""


def candidates_for(prompt: str, routines: list[WebRoutine]) -> list[WebRoutine]:
    """The approved routines a request may be: those on the sites its addresses name (all of them when it names
    none), the most recently used first."""
    hosts = {_host(u) for u in _URL.findall(prompt)} - {""}
    found = [r for r in routines if r.approved]
    if hosts:
        found = [r for r in found
                 if hosts & {_host(s.get("url") or "") for s in r.steps if s.get("action") == "open"}]
    found.sort(key=lambda r: (r.last_run or {}).get("at") or r.updated_at, reverse=True)
    return found[:MAX_CANDIDATES]


def supports_prompts(status: dict | None) -> bool:
    return p.FEATURE_WEB_ROUTINE_PROMPTS in ((status or {}).get("features") or [])


def _current_key(device_id: str) -> str:
    return f"routine-current:{device_id}"


def _waiting_key(device_id: str) -> str:
    """The run a blocking caller was last told is still going, on this computer."""
    return f"routine-waiting:{device_id}"


CHECK_WORDS = {"", "status", "check", "update", "any update", "progress", "how is it going", "is it done", "done",
               "continue", "go on", "wait", "check again", "and now", "still working"}


async def start_run(device_id: str, *, routine: WebRoutine | None = None, inputs: dict | None = None,
                    folder: str | None = None, learn: str | None = None, name: str | None = None,
                    prompt: str | None = None) -> str:
    """Sends a routine, a learning run, or a request in plain words (`prompt`: the saved routine it matches runs,
    else FlowDesk does it with the model and keeps the steps) to the computer and returns the run's id; raises
    RunRefused."""
    broker = get_broker()
    status, computer = await _computer(device_id)
    if status is None:
        raise RunRefused(f"FlowDesk on {computer} is not connected, so it cannot run web routines right now. Start "
                         "FlowDesk on that computer (it runs in the system tray), then try again.")
    if p.FEATURE_WEB_ROUTINES not in (status.get("features") or []):
        raise RunRefused(f"FlowDesk on {computer} is a version that cannot run web routines. Update FlowDesk on that "
                         "computer, then try again.")
    if folder is not None and (not isinstance(folder, str) or len(folder) > MAX_FOLDER or "\n" in folder):
        raise RunRefused(f"folder is the name of a folder (at most {MAX_FOLDER} characters) inside the download folder "
                         "set in FlowDesk on the computer.")

    run_id = uuid.uuid4().hex
    request: dict = {"runId": run_id}
    if folder and folder.strip():
        request["folder"] = folder.strip()
    if prompt is not None:
        prompt = prompt.strip()
        if not prompt or len(prompt) > MAX_INSTRUCTIONS:
            raise RunRefused(f"Say what FlowDesk should do, and on which web address, in at most {MAX_INSTRUCTIONS} "
                             "characters.")
        llm = current_llm_settings(get_config())
        if problem := model_problem(llm):
            raise RunRefused(f"Doing this needs FlowDesk's model: {problem}")
        if supports_prompts(status):
            request.update({"prompt": prompt, "llm": llm,
                            "candidates": [r.routine() for r in candidates_for(prompt, get_routine_store().list())]})
        else:  # an older FlowDesk: it learns (and does) the request
            request.update({"learn": prompt, "llm": llm})
        if name and _clean(name):
            request["name"] = _clean(name)[:MAX_NAME]
    elif learn is not None:
        learn = learn.strip()
        if not learn or len(learn) > MAX_INSTRUCTIONS:
            raise RunRefused(f"Say what FlowDesk should do, and on which site, in at most {MAX_INSTRUCTIONS} characters.")
        llm = current_llm_settings(get_config())
        if problem := model_problem(llm):
            raise RunRefused(f"Learning a routine needs the model: {problem}")
        request.update({"learn": learn, "llm": llm})
        if name and _clean(name):
            request["name"] = _clean(name)[:MAX_NAME]
    else:
        assert routine is not None
        values, problem = run_values(routine.routine(), inputs)
        if problem:
            raise RunRefused(problem)
        request.update({"routine": routine.routine(), "inputs": values})

    info = {"deviceId": device_id, "computer": computer, "sentAt": time.time(), "routineId": routine.id if routine else None,
            "name": routine.name if routine else (request.get("name") or None), "learn": learn is not None,
            "prompt": prompt is not None, "instructions": learn if learn is not None else prompt}
    await broker.set_value(_info_key(run_id), json.dumps(info))
    await broker.set_task_device(_key(run_id), device_id)
    if not await broker.send_to_device(device_id, {"type": p.ROUTINE_START, "routine": request}):
        raise RunRefused(f"FlowDesk on {computer} went offline before the routine could start. Try again once it is back.")
    await broker.set_value(_current_key(device_id), run_id)
    logger.info("Web routine %s (%s) sent to %s", run_id,
                "a request" if prompt is not None else "learning" if learn is not None else routine.name, computer)
    return run_id


async def cancel_run(run_id: str) -> bool:
    """Asks the computer to stop a run; False when the run is unknown or has ended."""
    info = await _info(run_id)
    if info is None or _result_event(await get_broker().read_events(_key(run_id), 0)) is not None:
        return False
    await get_broker().send_to_device(info["deviceId"], {"type": p.ROUTINE_CANCEL, "runId": run_id})
    logger.info("Asked FlowDesk on %s to stop web routine %s", info.get("computer"), run_id)
    return True


def _result_event(events: list[dict]) -> dict | None:
    return next((e for e in events if e.get("type") == p.ROUTINE_RESULT), None)


def _progress(events: list[dict]) -> list[str]:
    return [str(e.get("text") or "") for e in events if e.get("type") == p.ROUTINE_PROGRESS]


async def _info(run_id: str) -> dict | None:
    raw = await get_broker().get_value(_info_key(run_id))
    try:
        return json.loads(raw) if raw else None
    except ValueError:
        return None


async def check_run(run_id: str, wait: float = 0.0) -> dict | None:
    """How a run stands: {"state": "running"} or {"state": "done", "result": {...}}; None for a run nobody started.
    A run whose computer went away, or that took too long, ends as failed."""
    broker = get_broker()
    info = await _info(run_id)
    if info is None:
        return None
    events = await broker.read_events(_key(run_id), 0)
    if _result_event(events) is None and wait > 0:
        events += await broker.wait_events(_key(run_id), len(events), timeout=wait)
    if (done := _result_event(events)) is not None:
        return {"state": "done", "result": done.get("result") or {}, "progress": _progress(events)}
    status, computer = await _computer(info["deviceId"])
    # FlowDesk drops a run when it disconnects: give a late result a moment, then say so.
    gone = status is None or (status.get("connectedAt") or 0) > info["sentAt"]
    failure = None
    if gone:
        if not info.get("goneSince"):
            info["goneSince"] = time.time()
            await broker.set_value(_info_key(run_id), json.dumps(info))
        elif time.time() - info["goneSince"] > OFFLINE_GRACE_SECONDS:
            failure = f"FlowDesk on {computer} disconnected during the routine. Try again once it is back."
    elif info.get("goneSince"):
        info.pop("goneSince")
        await broker.set_value(_info_key(run_id), json.dumps(info))
    if failure is None and time.time() - info["sentAt"] > wait_seconds():
        failure = f"FlowDesk on {computer} did not finish the routine within {int(wait_seconds() // 60)} minutes."
    if failure is None:
        return {"state": "running", "progress": _progress(events)}
    result = {"runId": run_id, "outcome": p.ROUTINE_FAILED, "message": failure}
    await broker.append_event(_key(run_id), {"type": p.ROUTINE_RESULT, "result": result, "at": time.time()})
    return {"state": "done", "result": result, "progress": _progress(events)}


async def wait_run(run_id: str, limit: float | None = None) -> dict | None:
    """Waits for a run's result; None when `limit` seconds pass first."""
    deadline = None if limit is None else time.monotonic() + limit
    while True:
        state = await check_run(run_id, wait=POLL_SECONDS)
        if state is None:
            return {"runId": run_id, "outcome": p.ROUTINE_FAILED, "message": "The run was lost on the server."}
        if state["state"] == "done":
            return state["result"]
        if deadline is not None and time.monotonic() >= deadline:
            return None


def _seconds(value) -> float | None:
    """A .NET TimeSpan as FlowDesk sends it ("00:00:12.3456789", or "1.02:03:04"), in seconds."""
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        return round(float(value), 2)
    if not isinstance(value, str):
        return None
    try:
        days, _, clock = value.partition(".") if "." in value.split(":")[0] else ("", "", value)
        hours, minutes, seconds = clock.split(":")
        return round(int(days or 0) * 86400 + int(hours) * 3600 + int(minutes) * 60 + float(seconds), 2)
    except ValueError:
        return None


def public_result(result: dict) -> dict:
    """A run's result as A2A clients and the admin page get it."""
    files = [{k: f.get(k) for k in ("name", "url", "status", "bytes", "title", "error") if f.get(k) is not None}
             for f in result.get("files") or [] if isinstance(f, dict)]
    links = [{k: link.get(k) for k in ("url", "title") if link.get(k) is not None}
             for link in result.get("links") or [] if isinstance(link, dict)]
    data = {"outcome": result.get("outcome") or p.ROUTINE_FAILED, "message": str(result.get("message") or ""),
            "folder": result.get("folder"), "files": files, "links": links,
            "log": [str(line) for line in result.get("log") or []][:200], "failedStep": result.get("failedStep"),
            "modelCalls": result.get("modelCalls") if isinstance(result.get("modelCalls"), int) else None,
            "durationSeconds": _seconds(result.get("duration")), "learnedRoutineId": result.get("learnedRoutineId"),
            "learnedRoutineName": result.get("learnedRoutineName"),
            "learnedRoutineApproved": result.get("learnedRoutineApproved"),
            "usedRoutine": result.get("usedRoutine"), "usedInputs": result.get("usedInputs")}
    return {k: v for k, v in data.items() if v is not None}


async def handle_routine_progress(device, message: dict) -> None:
    """A line of what a run is doing (routine.progress), from the computer the run was sent to."""
    broker = get_broker()
    progress = message.get("routineProgress") or {}
    run_id, text = progress.get("runId"), progress.get("text")
    if not isinstance(run_id, str) or not isinstance(text, str) or not text.strip():
        return
    if await broker.get_task_device(_key(run_id)) != device.id:
        return
    events = await broker.read_events(_key(run_id), 0)
    if len(events) >= MAX_PROGRESS or _result_event(events) is not None:
        return
    await broker.append_event(_key(run_id), {"type": p.ROUTINE_PROGRESS, "text": text.strip()[:1000], "at": time.time()})


def _keep_learned(learned: dict, result: dict, info: dict, device) -> None:
    """Keeps the steps FlowDesk learned: approved at once (FLOWDESK_ROUTINE_AUTO_SAVE), or pending. Steps learned
    again because a saved routine failed become that routine's new version."""
    routine, problem = validate_routine(learned)
    if routine is None:
        logger.warning("FlowDesk on %s learned a routine that cannot be kept: %s", device.name, problem)
        result["outcome"] = p.ROUTINE_FAILED
        result["message"] = f"FlowDesk learned steps that cannot be kept as a routine: {problem}"
        return
    store, save = get_routine_store(), auto_save()
    replaced = store.find(result.get("usedRoutine") or "") if result.get("replaces") else None
    if replaced is not None and save:
        item, problem = store.update(replaced.id, {**routine, "name": replaced.name}, approved=True)
    else:
        item, problem = store.add(routine, approved=save, source="learned", computer=device.name,
                                  instructions=info.get("instructions"), rename=True)
    if item is None:
        result["outcome"] = p.ROUTINE_FAILED
        result["message"] = f"FlowDesk learned the routine, but it could not be kept: {problem}"
        return
    result["learnedRoutineId"], result["learnedRoutineName"] = item.id, item.name
    result["learnedRoutineApproved"] = item.approved
    if item.approved:
        note = (f' The routine "{item.name}" now has these new steps.' if replaced is not None else
                f' The steps are saved as the routine "{item.name}": next time FlowDesk runs them without the model.')
    else:
        note = (f' The steps are saved as the routine "{item.name}". It waits for approval on the FlowDesk server\'s '
                "admin page (Web routines, shown with FLOWDESK_ADMIN_ADVANCED=true) before it is reused.")
    result["message"] = (str(result.get("message") or "") + note).strip()
    logger.info("FlowDesk on %s learned the web routine %r (%s)", device.name, item.name,
                "saved" if item.approved else "waiting for approval")


async def handle_routine_result(device, message: dict) -> None:
    """A run's result from FlowDesk (routine.result). A computer may only answer runs sent to it, once. The steps it
    learned are kept as a routine: approved at once, or pending for a person to approve (FLOWDESK_ROUTINE_AUTO_SAVE)."""
    broker = get_broker()
    result = dict(message.get("routineResult") or {})
    run_id = result.get("runId")
    if not isinstance(run_id, str) or not run_id or await broker.get_task_device(_key(run_id)) != device.id:
        logger.warning("Ignoring the result of web routine %s from %s", run_id, device.name)
        return
    if not await broker.mark_once(f"routine-result:{run_id}"):
        return
    info = await _info(run_id) or {}
    learned = result.pop("learned", None)
    used = result.pop("used", None)
    used_inputs = result.pop("usedInputs", None)
    replaces = result.pop("replaces", False) is True
    if isinstance(used, str) and used:
        result["usedRoutine"] = used
        if isinstance(used_inputs, dict):
            result["usedInputs"] = {str(k): str(v) for k, v in used_inputs.items()}
    if learned is not None:
        result["replaces"] = replaces
        _keep_learned(learned, result, info, device)
        result.pop("replaces", None)
    routine_id = info.get("routineId")
    if not routine_id and result.get("usedRoutine"):
        used_item = get_routine_store().find(result["usedRoutine"])
        routine_id = used_item.id if used_item else None
    if routine_id:
        get_routine_store().record_run(routine_id, {
            "at": _now(), "computer": device.name, "outcome": result.get("outcome"),
            "files": len(result.get("files") or []), "message": str(result.get("message") or "")[:300]})
    await broker.append_event(_key(run_id), {"type": p.ROUTINE_RESULT, "result": result, "at": time.time()})


# ---- what a message asks for ---------------------------------------------------------------

_RUN = re.compile(r"^\s*(?:please\s+)?run\s+(?:the\s+)?(?:(?:web\s+)?routine\s+)?"
                  r"(?:\"([^\"]+)\"|'([^']+)'|“([^”]+)”|(.+?))(?:\s+(?:with|using)\b(.*))?\s*\.?\s*$",
                  re.IGNORECASE | re.DOTALL)
_LEARN = re.compile(r"^\s*(?:please\s+)?learn\b\s*:?\s*(.*)$", re.IGNORECASE | re.DOTALL)


def parse_inputs(text: str, names) -> dict[str, str]:
    """`name = value` (or `name: value`) pairs for the given input names, in any case. A value is quoted, or runs to a
    comma, a semicolon, the end of the line, or ` and <name> =`."""
    names = list(names)
    if not names or not text:
        return {}
    by_lower = {n.lower(): n for n in names}
    alternatives = "|".join(re.escape(n) for n in sorted(names, key=len, reverse=True))
    stop = rf"(?=\s*[,;\n]|\s+and\s+(?:{alternatives})\s*[=:]|\s*$)"
    pattern = re.compile(rf"(?<![A-Za-z0-9_])({alternatives})\s*[=:]\s*(?:\"([^\"]*)\"|'([^']*)'|“([^”]*)”|(.*?){stop})",
                         re.IGNORECASE)
    values = {}
    for m in pattern.finditer(text):
        value = next((g for g in m.groups()[1:] if g is not None), "")
        values[by_lower[m.group(1).lower()]] = value.strip().rstrip(".").strip()
    return values


def parse_request(text: str, data: dict, routines: list[WebRoutine]) -> dict:
    """What a message asks for:
    - {"learn": ..., "name": ...} for `Learn: …` or a data part {"learn": …};
    - {"routine": WebRoutine | None, "asked": name, "inputs": {...}, "folder": ...} for `Run "<name>" with …` or a data
      part {"routine": name, …};
    - {"prompt": text, "folder": ...} for anything else: a request in plain words, which FlowDesk matches to a saved
      routine or does with the model. It may also carry "routine" (a routine the text names, with the inputs written
      `name = value`), for a FlowDesk too old to take a request in plain words.
    - {} for an empty message."""
    folder = data.get("folder") if isinstance(data.get("folder"), str) else None
    if isinstance(data.get("learn"), str):
        return {"learn": data["learn"], "name": data.get("name") if isinstance(data.get("name"), str) else None}
    if isinstance(data.get("prompt"), str) and data["prompt"].strip():
        return {"prompt": data["prompt"].strip(), "folder": folder,
                "name": data.get("name") if isinstance(data.get("name"), str) else None}
    by_name = {r.name.lower(): r for r in routines}
    if isinstance(data.get("routine"), str):
        routine = by_name.get(_clean(data["routine"]).lower())
        inputs = data.get("inputs") if data.get("inputs") is not None else (
            parse_inputs(text, [i["name"] for i in routine.inputs]) if routine else {})
        return {"routine": routine, "asked": data["routine"], "inputs": inputs, "folder": folder}
    if m := _LEARN.match(text):
        return {"learn": m.group(1), "name": data.get("name") if isinstance(data.get("name"), str) else None}
    if not text:
        return {}

    routine, asked, rest, explicit = None, None, text, False
    if m := _RUN.match(text):
        quoted = next((g for g in m.groups()[:3] if g), None)
        asked = _clean(quoted or m.group(4))
        rest = m.group(5) or ""
        routine = by_name.get(asked.lower())
        if routine is None and not quoted:
            # "Run Document library category = Manuals" with no "with": the longest routine name the text starts with.
            for r in sorted(routines, key=lambda r: len(r.name), reverse=True):
                if asked.lower().startswith(r.name.lower()):
                    routine, rest = r, asked[len(r.name):] + " " + rest
                    break
        # A quoted name with no web address asks for that routine and nothing else.
        explicit = routine is not None or (quoted is not None and not _URL.search(text))
    if routine is None:
        # A routine named anywhere in the text, when exactly one is.
        named = [r for r in routines if re.search(rf"(?<![\w]){re.escape(r.name)}(?![\w])", text, re.IGNORECASE)]
        if len(named) == 1:
            routine, rest = named[0], text
    names = [i["name"] for i in routine.inputs] if routine else []
    if folder is None and "folder" not in {n.lower() for n in names}:
        folder = parse_inputs(rest, ["folder"]).get("folder")
    inputs = data.get("inputs") if data.get("inputs") is not None else parse_inputs(rest, names)
    asked_for = {"routine": routine, "asked": asked or (routine.name if routine else None), "inputs": inputs, "folder": folder}
    return asked_for if explicit else {"prompt": text, **asked_for}


def _routine_line(r: WebRoutine) -> str:
    inputs = ", ".join(f'{i["name"]} (default "{i["default"]}")' if i.get("default") else i["name"] for i in r.inputs)
    line = f'- "{r.name}"'
    if r.description:
        line += f": {r.description[:200]}"
    return line + (f" Inputs: {inputs}." if inputs else " No inputs.")


def routines_text(routines: list[WebRoutine]) -> str:
    approved = [r for r in routines if r.approved]
    if not approved:
        return "No web routines are saved yet: the first request for a site teaches FlowDesk one."
    lines = [_routine_line(r) for r in approved[:MAX_CARD_ROUTINES]]
    if len(approved) > MAX_CARD_ROUTINES:
        lines.append(f"…and {len(approved) - MAX_CARD_ROUTINES} more.")
    return "The approved web routines:\n" + "\n".join(lines)


def result_text(result: dict) -> str:
    """The answer's text: FlowDesk's own message, the folder and the files."""
    lines = [result.get("message") or "The routine ended without a message."]
    if result.get("folder"):
        lines.append(f"Folder: {result['folder']}")
    files = result.get("files") or []
    if files:
        lines.append("Files:")
        for f in files[:25]:
            state = {"saved": "saved", "alreadyThere": "already there", "failed": "failed"}.get(f.get("status"), f.get("status"))
            extra = f" ({f['error']})" if f.get("error") else ""
            lines.append(f"- {f.get('name')}: {state}{extra}")
        if len(files) > 25:
            lines.append(f"…and {len(files) - 25} more (all are in the data part).")
    elif result.get("links"):
        lines.append(f"Links found: {len(result['links'])} (in the data part).")
    # Only when the saved routine did the job: when it failed, the message says so and what was done instead.
    if result.get("usedRoutine") and not result.get("learnedRoutineName") and result.get("outcome") == p.ROUTINE_SUCCEEDED:
        inputs = ", ".join(f"{k} = {v}" for k, v in (result.get("usedInputs") or {}).items())
        calls = result.get("modelCalls") or 0
        picked = f"{calls} model call picked it" if calls == 1 else f"{calls} model calls picked it" if calls else "it was named"
        lines.append(f'Ran the saved routine "{result["usedRoutine"]}"' + (f" with {inputs}" if inputs else "") +
                     f": {picked}, and its steps ran without the model.")
    log = result.get("log") or []
    if log:
        lines.append("What FlowDesk did:")
        lines.extend(f"- {line}" for line in log[:40])
        if len(log) > 40:
            lines.append(f"…and {len(log) - 40} more (in the data part).")
    return "\n".join(lines)


# ---- the agent card ------------------------------------------------------------------------


def agent_card(url: str):
    scheme = "flowdeskKey"
    routines = get_routine_store().list()
    return pb.AgentCard(
        name="FlowDesk web routines",
        description=(
            "Does work on websites on one paired computer, in its own browser: open a web address, choose values, "
            "search, collect the links of a list across all its pages and download the files, saved in the download "
            "folder set in FlowDesk there. Say what to do in plain words, with the web address, for example: Open "
            "https://…, choose Reports as the category, click Search and download the PDF files. FlowDesk runs "
            "the saved routine that does it, without the model; when none does, it does the work with its model once "
            "and keeps the steps for next time. The answer says what was saved, where, and what failed. A saved "
            "routine can also be run by name: Run \"<routine name>\" with <input> = <value>.\n\n" + routines_text(routines)
        ),
        version="1.0.0",
        supported_interfaces=[
            pb.AgentInterface(url=url, protocol_binding="JSONRPC", protocol_version="1.0"),
            pb.AgentInterface(url=url, protocol_binding="JSONRPC", protocol_version="0.3"),
        ],
        capabilities=pb.AgentCapabilities(streaming=True, push_notifications=False),
        security_schemes={scheme: pb.SecurityScheme(api_key_security_scheme=pb.APIKeySecurityScheme(
            location="header", name="x-api-key",
            description="The computer's A2A key from the FlowDesk admin page (also accepted as a bearer token)."))},
        security_requirements=[pb.SecurityRequirement(schemes={scheme: pb.StringList()})],
        default_input_modes=["text/plain", "application/json"],
        default_output_modes=["text/plain", "application/json"],
        skills=[pb.AgentSkill(
            id="web-routine",
            name="Run a web routine",
            description="Does a website task said in plain words (or a saved routine by name), and reports the files it "
                        "saved.",
            tags=["web", "routine", "download", "automation"],
            examples=(["Open https://example.org/reports, choose March as the month, click Search and download the PDF "
                       "files"] + [f'Run "{r.name}"' for r in routines if r.approved][:2]),
        )],
    )


async def agent_card_route(request: Request) -> Response:
    base = env("A2A_URL").rstrip("/")
    if base:
        url = base + "/routines"
    else:
        path = request.url.path
        for suffix in CARD_PATHS:
            path = path.removesuffix(suffix)
        url = str(request.url.replace(path=path, query="")).rstrip("/")
    return JSONResponse(agent_card_to_dict(agent_card(url)), headers={"Cache-Control": "no-cache"})


# ---- the request handler -------------------------------------------------------------------


def _answer(message, text: str, data: dict) -> "pb.Message":
    return pb.Message(message_id=uuid.uuid4().hex, role=pb.Role.ROLE_AGENT, context_id=message.context_id,
                      parts=[new_text_part(text), new_data_part(data)])


_TERMINAL = {p.ROUTINE_SUCCEEDED: pb.TaskState.TASK_STATE_COMPLETED, p.ROUTINE_CANCELLED: pb.TaskState.TASK_STATE_CANCELED}


def _agent_message(run_id: str, context_id: str, index, text: str, data: dict | None = None) -> "pb.Message":
    parts = [new_text_part(text)] + ([new_data_part(data)] if data is not None else [])
    return pb.Message(message_id=f"{run_id}-{index}", role=pb.Role.ROLE_AGENT, task_id=run_id, context_id=context_id,
                      parts=parts)


def _final(run_id: str, context_id: str, result: dict) -> tuple["pb.Artifact", "pb.TaskStatus"]:
    """A finished run as A2A has it: the `result` artifact, and the end state with FlowDesk's answer."""
    public = {"runId": run_id, **public_result(result)}
    text = result_text(public)
    artifact = pb.Artifact(artifact_id=f"{run_id}-result", name="result",
                           parts=[new_text_part(text), new_data_part(public)])
    state = _TERMINAL.get(public["outcome"], pb.TaskState.TASK_STATE_FAILED)
    return artifact, pb.TaskStatus(state=state, message=_agent_message(run_id, context_id, "end", text))


class _Started:
    def __init__(self, run_id: str | None = None, reply: "pb.Message | None" = None, context_id: str = ""):
        self.run_id, self.reply, self.context_id = run_id, reply, context_id


class RoutineRequestHandler(RequestHandler):
    """Does web work on the computer whose key the request carries: a request in plain words (the saved routine it
    matches, or with the model), a saved routine by name, or learning one. A blocking send is answered with one
    Message; a stream is a task whose steps are `working` updates, ending `completed`, `failed` or `canceled`."""

    async def _start(self, params, context) -> _Started:
        device_id = context.state["flowdesk_device_id"]
        message = params.message
        data: dict = {}
        for part in get_data_parts(message.parts):
            if isinstance(part, dict):
                data.update(part)
        text = "\n".join(t for t in get_text_parts(message.parts) if t).strip()
        if len(text) > MAX_INSTRUCTIONS:
            raise InvalidParamsError(message=f"Keep the message under {MAX_INSTRUCTIONS} characters.")
        routines = get_routine_store().list()

        def reply(words: str, outcome: str = p.ROUTINE_FAILED, **extra) -> _Started:
            return _Started(reply=_answer(message, words, {"outcome": outcome, "message": words, **extra}))

        if text.lower().rstrip(".!") in STOP_WORDS or data.get("stop") is True:
            current = await get_broker().get_value(_current_key(device_id))
            await get_broker().set_value(_waiting_key(device_id), "")
            if current and await cancel_run(current):
                return reply("Stopping the web routine FlowDesk is running.", p.ROUTINE_CANCELLED, runId=current)
            return reply("FlowDesk is not running a web routine on this computer.", p.ROUTINE_CANCELLED)

        asked = parse_request(text, data, routines)
        if not asked:
            return reply("Say what FlowDesk should do on which web address, for example: Open https://…, choose "
                         "Reports as the category, click Search and download the PDF files.\n\n"
                         + routines_text(routines))
        status = (await get_broker().list_statuses()).get(device_id)
        try:
            if "learn" in asked:
                run_id = await start_run(device_id, learn=asked["learn"], name=asked.get("name"))
            elif "prompt" in asked and (supports_prompts(status) or asked.get("routine") is None):
                # A FlowDesk too old to match a request to the saved routines learns and does it.
                run_id = await start_run(device_id, prompt=asked["prompt"], folder=asked.get("folder"),
                                         name=asked.get("name"))
            else:
                routine = asked.get("routine")
                if routine is None:
                    return reply(f'There is no web routine named "{asked["asked"]}".\n\n' + routines_text(routines))
                if not routine.approved:
                    return reply(f'The routine "{routine.name}" waits for approval on the FlowDesk server\'s admin page '
                                 "(Web routines, shown with FLOWDESK_ADMIN_ADVANCED=true), so it cannot run yet.")
                run_id = await start_run(device_id, routine=routine, inputs=asked.get("inputs"),
                                         folder=asked.get("folder"))
        except RunRefused as refused:
            return reply(str(refused))
        return _Started(run_id, context_id=message.context_id or run_id)

    async def on_message_send(self, params, context) -> "pb.Message":
        broker, device_id = get_broker(), context.state["flowdesk_device_id"]
        # A run a blocking caller was told is still going: the next message is answered with how it goes.
        text = "\n".join(t for t in get_text_parts(params.message.parts) if t).strip()
        waiting = await broker.get_value(_waiting_key(device_id))
        if waiting and text.lower().rstrip(".!") not in STOP_WORDS:
            note = "" if text.lower().rstrip(".!?") in CHECK_WORDS else (
                "This is how the earlier request went; your new message did not start anything: send it again. ")
            return await self._follow(params.message, device_id, waiting, note)
        started = await self._start(params, context)
        if started.reply is not None:
            return started.reply
        return await self._follow(params.message, device_id, started.run_id)

    async def _follow(self, message, device_id: str, run_id: str, note: str = "") -> "pb.Message":
        """The run's result, or (after FLOWDESK_A2A_WAIT_SECONDS, below the caller's own time limit) word that it is
        still going, with the steps so far."""
        broker = get_broker()
        result = await wait_run(run_id, a2a_wait_seconds())
        if result is None:
            await broker.set_value(_waiting_key(device_id), run_id)
            state = await check_run(run_id) or {}
            steps = state.get("progress") or []
            words = ("FlowDesk is still working on it." +
                     (" Its latest steps:\n" + "\n".join(f"- {line}" for line in steps[-8:]) if steps else "") +
                     "\n\nSend another message to check on it, or stop to end it.")
            return _answer(message, note + words, {"runId": run_id, "state": "working", "outcome": "running",
                                                   "message": words})
        await broker.set_value(_waiting_key(device_id), "")
        public = public_result(result)
        return _answer(message, note + result_text(public), {"runId": run_id, **public})

    async def on_message_send_stream(self, params, context) -> AsyncGenerator:
        started = await self._start(params, context)
        if started.reply is not None:
            yield started.reply
            return
        run_id, context_id = started.run_id, started.context_id
        task = pb.Task(id=run_id, context_id=context_id, status=pb.TaskStatus(
            state=pb.TaskState.TASK_STATE_WORKING,
            message=_agent_message(run_id, context_id, "start", "FlowDesk is on it.")))
        task.history.append(params.message)
        yield task
        done, shown = False, 0
        try:
            while True:
                state = await check_run(run_id, wait=POLL_SECONDS)
                if state is None:
                    state = {"state": "done", "result": {"runId": run_id, "outcome": p.ROUTINE_FAILED,
                                                         "message": "The run was lost on the server."}}
                for line in (state.get("progress") or [])[shown:]:
                    shown += 1
                    yield pb.TaskStatusUpdateEvent(task_id=run_id, context_id=context_id, status=pb.TaskStatus(
                        state=pb.TaskState.TASK_STATE_WORKING, message=_agent_message(run_id, context_id, shown, line)))
                if state["state"] == "done":
                    artifact, status = _final(run_id, context_id, state["result"])
                    yield pb.TaskArtifactUpdateEvent(task_id=run_id, context_id=context_id, artifact=artifact,
                                                     last_chunk=True)
                    yield pb.TaskStatusUpdateEvent(task_id=run_id, context_id=context_id, status=status)
                    done = True
                    return
        finally:
            if not done and stop_when_caller_leaves():
                # The caller closed the stream before the run ended: its flow was stopped.
                asyncio.ensure_future(cancel_run(run_id))

    async def _own(self, run_id: str, context) -> dict:
        if not run_id or await get_broker().get_task_device(_key(run_id)) != context.state["flowdesk_device_id"]:
            raise TaskNotFoundError()
        state = await check_run(run_id)
        if state is None:
            raise TaskNotFoundError()
        return state

    def _task(self, run_id: str, state: dict) -> "pb.Task":
        if state["state"] == "done":
            artifact, status = _final(run_id, run_id, state["result"])
            task = pb.Task(id=run_id, context_id=run_id, status=status)
            task.artifacts.append(artifact)
            return task
        lines = state.get("progress") or []
        return pb.Task(id=run_id, context_id=run_id, status=pb.TaskStatus(
            state=pb.TaskState.TASK_STATE_WORKING,
            message=_agent_message(run_id, run_id, len(lines), lines[-1] if lines else "FlowDesk is on it.")))

    async def on_get_task(self, params, context):
        return self._task(params.id, await self._own(params.id, context))

    async def on_cancel_task(self, params, context):
        state = await self._own(params.id, context)
        if state["state"] == "done":
            raise TaskNotCancelableError(message=f"Task {params.id} has already ended.")
        await cancel_run(params.id)
        deadline = time.monotonic() + CANCEL_WAIT_SECONDS
        while state["state"] != "done" and time.monotonic() < deadline:
            state = await check_run(params.id, wait=1.0) or state
        return self._task(params.id, state)

    async def on_subscribe_to_task(self, params, context) -> AsyncGenerator:
        raise UnsupportedOperationError(message="Follow a web routine with a stream when you start it, or read it with GetTask.")
        yield  # pragma: no cover - makes this a generator

    async def on_list_tasks(self, params, context):
        raise UnsupportedOperationError(message="Listing tasks is not supported; read one with GetTask.")

    async def on_create_task_push_notification_config(self, params, context):
        raise PushNotificationNotSupportedError()

    async def on_get_task_push_notification_config(self, params, context):
        raise PushNotificationNotSupportedError()

    async def on_list_task_push_notification_configs(self, params, context):
        raise PushNotificationNotSupportedError()

    async def on_delete_task_push_notification_config(self, params, context):
        raise PushNotificationNotSupportedError()

    async def on_get_extended_agent_card(self, params, context):
        raise ExtendedAgentCardNotConfiguredError()


_dispatcher = None


def _get_dispatcher():
    global _dispatcher
    if _dispatcher is None:
        _dispatcher = JsonRpcDispatcher(request_handler=RoutineRequestHandler(), context_builder=_ContextBuilder(),
                                        enable_v0_3_compat=True)
    return _dispatcher


async def routines_route(request: Request) -> Response:
    from .server import get_device_store

    device = get_device_store().find_by_a2a_key(_api_key(request))
    if device is None:
        return JSONResponse({"jsonrpc": "2.0", "id": None, "error": {
            "code": -32600, "message": "Send this computer's A2A key from the FlowDesk admin page in the x-api-key header "
                                       "(or as a bearer token)."}}, status_code=401, headers={"WWW-Authenticate": "Bearer"})
    request.scope["flowdesk.device_id"] = device.id
    # Read first: watching for the caller hanging up reads the same stream, and the dispatcher reuses the body.
    body = await request.body()
    if not stop_when_caller_leaves() or not _is_blocking_send(body):
        return await _get_dispatcher().handle_requests(request)
    handling = asyncio.ensure_future(_get_dispatcher().handle_requests(request))
    leaving = asyncio.ensure_future(_caller_left(request))
    await asyncio.wait({handling, leaving}, return_when=asyncio.FIRST_COMPLETED)
    if handling.done():
        leaving.cancel()
        return handling.result()
    handling.cancel()
    # The caller has gone (its flow was stopped): so does the run it started.
    if current := await get_broker().get_value(_current_key(device.id)):
        await cancel_run(current)
    return Response(status_code=499)


# ---- the admin API -------------------------------------------------------------------------


async def _admin_body(request: Request) -> tuple[dict | None, Response | None]:
    from .server import _admin, _json_object

    if (denied := _admin(request)) is not None:
        return None, denied
    if request.method in ("GET", "DELETE"):
        return {}, None
    body = await _json_object(request)
    if body is None:
        return None, JSONResponse({"error": "Send a JSON object."}, 400)
    return body, None


async def list_routines(request: Request) -> Response:
    _, denied = await _admin_body(request)
    if denied:
        return denied
    return JSONResponse([r.public() for r in get_routine_store().list()], headers={"Cache-Control": "no-store"})


async def add_routine(request: Request) -> Response:
    body, denied = await _admin_body(request)
    if denied:
        return denied
    routine, error = validate_routine(body)
    if routine is None:
        return JSONResponse({"error": error}, 400)
    item, error = get_routine_store().add(routine, approved=body.get("approved") is not False, source="admin")
    if item is None:
        return JSONResponse({"error": error}, 409)
    return JSONResponse(item.public(), status_code=201)


async def update_routine(request: Request) -> Response:
    body, denied = await _admin_body(request)
    if denied:
        return denied
    routine = None
    if set(body) - {"approved"}:  # the whole routine; {"approved": true} alone only approves it
        routine, error = validate_routine(body)
        if routine is None:
            return JSONResponse({"error": error}, 400)
    item, error = get_routine_store().update(request.path_params["routine_id"], routine, body.get("approved") is True)
    if item is None:
        return JSONResponse({"error": error}, 404 if error == "not found" else 409)
    return JSONResponse(item.public())


async def delete_routine(request: Request) -> Response:
    _, denied = await _admin_body(request)
    if denied:
        return denied
    if not get_routine_store().delete(request.path_params["routine_id"]):
        return JSONResponse({"error": "not found"}, 404)
    return Response(status_code=204)


def _device_id(body: dict) -> tuple[str | None, Response | None]:
    from .server import get_device_store

    device_id = body.get("deviceId")
    if not isinstance(device_id, str) or get_device_store().get(device_id) is None:
        return None, JSONResponse({"error": "Choose a paired computer."}, 400)
    return device_id, None


async def try_routine(request: Request) -> Response:
    body, denied = await _admin_body(request)
    if denied:
        return denied
    routine = get_routine_store().get(request.path_params["routine_id"])
    if routine is None:
        return JSONResponse({"error": "not found"}, 404)
    device_id, problem = _device_id(body)
    if problem:
        return problem
    try:
        run_id = await start_run(device_id, routine=routine, inputs=body.get("inputs"), folder=body.get("folder"))
    except RunRefused as refused:
        return JSONResponse({"error": str(refused)}, 409)
    return JSONResponse({"runId": run_id}, status_code=202)


async def learn_routine(request: Request) -> Response:
    body, denied = await _admin_body(request)
    if denied:
        return denied
    device_id, problem = _device_id(body)
    if problem:
        return problem
    instructions = body.get("instructions")
    if not isinstance(instructions, str):
        return JSONResponse({"error": "Say what FlowDesk should do, and on which site."}, 400)
    try:
        run_id = await start_run(device_id, learn=instructions,
                                 name=body.get("name") if isinstance(body.get("name"), str) else None)
    except RunRefused as refused:
        return JSONResponse({"error": str(refused)}, 409)
    return JSONResponse({"runId": run_id}, status_code=202)


async def get_run(request: Request) -> Response:
    _, denied = await _admin_body(request)
    if denied:
        return denied
    state = await check_run(request.path_params["run_id"])
    if state is None:
        return JSONResponse({"error": "not found"}, 404)
    if state["state"] == "done":
        state = {"state": "done", "result": public_result(state["result"])}
    return JSONResponse(state, headers={"Cache-Control": "no-store"})


routes = [
    Route(ROUTINES_PATH, routines_route, methods=["POST"]),
    *[Route(ROUTINES_PATH + path, agent_card_route, methods=["GET"]) for path in CARD_PATHS],
    Route("/flowdesk/routines", list_routines, methods=["GET"]),
    Route("/flowdesk/routines", add_routine, methods=["POST"]),
    Route("/flowdesk/routines/learn", learn_routine, methods=["POST"]),
    Route("/flowdesk/routines/runs/{run_id:str}", get_run, methods=["GET"]),
    Route("/flowdesk/routines/{routine_id:str}", update_routine, methods=["PUT"]),
    Route("/flowdesk/routines/{routine_id:str}", delete_routine, methods=["DELETE"]),
    Route("/flowdesk/routines/{routine_id:str}/run", try_routine, methods=["POST"]),
]
