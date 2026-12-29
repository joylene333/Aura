"""Web routines: work on websites that a paired computer does in its own browser, such as "open this page, choose a
category, search, and download every PDF in the list". The first time a request is made, FlowDesk does it with its
model and the server keeps the steps that worked; after that, the same request runs those steps without any model.

How agents use it, as they use desktop tasks: a request in plain words ("Open https://…, choose Reports as the
category, click Search and download the PDF files"), sent to the computer's A2A key.
- The first time: FlowDesk does the request with the model in its own hidden Edge or Chrome on the computer (with
  Playwright), saves the files in the download folder set for that computer, and returns the steps that worked. The
  server keeps them, with the request they were learned from. Only runs that did the job return steps: a list that
  gives nothing fails with the reason, and nothing is kept.
- The next times: the server recognises the request by its words, without the model (learned_for). The values that
  change from one request to the next (the category, the month…) are the steps' inputs: they are found in the words
  of the request the steps were learned from, so "choose March" and "choose April" run the same steps with another
  value. FlowDesk replays the steps without the model.
- When the steps no longer work (the site changed), FlowDesk first finds a list that moved again by itself, and
  otherwise does the request with the model again: the new steps replace the old ones.

The learned steps are data, never code: a short list of steps from a fixed set (open, fill, choose, click, waitFor,
collect, download, clickDownload), with named inputs such as {category}. They are kept, encrypted, in the database
(web_routines) and hold no keys. A learned web task belongs to the owner of the computer it was learned on, and is used
for that owner's computers only: a user of the menu has their own, and the computers paired on the admin page share
theirs. (With FLOWDESK_EMBED_SHARED everyone manages every computer, and shares every task.) Tasks learned before tasks
had owners stay everyone's: a user's new steps or words for one are kept as that user's own copy.

Routes (see server.py for the others):
- GET  /flowdesk/a2a/routines/.well-known/agent-card.json  The agent card (also at .../agent.json)
- POST /flowdesk/a2a/routines                              JSON-RPC: SendMessage, SendStreamingMessage, GetTask and
                                                           CancelTask (A2A 1.0), and their 0.3 names
- GET    /flowdesk/routines                                The learned web tasks (admin token)
- DELETE /flowdesk/routines/{id}                           Forget one: the next such request is learned again
- GET    /flowdesk/routines/runs/{runId}                   How a run goes, with its steps so far (admin token)

The same A2A key as the computer's desktop tasks chooses the computer. The request is the message's text (or a data
part {"prompt": ..., "folder": ...}); `stop` stops the running request. A blocking SendMessage is answered with one
Message (text: what happened, the files and the steps; data: outcome, message, folder, files, links, log, failedStep,
modelCalls, durationSeconds, usedRoutine, usedInputs, recognisedAs, learnedRoutineId, learnedRoutineName), or, after
FLOWDESK_A2A_WAIT_SECONDS, with word that FlowDesk is still working (the next message gets the result). A stream is a
task whose id is the run's: each step is a `working` update, and it ends `completed`, `failed` or `canceled` with the
`result` artifact. FlowDesk's model and key never appear in A2A messages.
"""

from __future__ import annotations

import asyncio
import copy
import json
import logging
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

from . import agents, database, embed
from . import protocol as p
from .a2a import (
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
from .database import DatabaseError, Table
from .desktop_task import model_problem
from .gateway import WEB_ROUTINE, GatewayRefused, hide_tokens_in_logs, model_for, take_token
from .limits import read_body
from .settings import current_llm_settings

logger = logging.getLogger("flowdesk_server")

ROUTINES_PATH = agents.WEB_ROUTINE.path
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
MAX_PROGRESS = 2000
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
        if raw.get("mainLink") is not None:
            if not isinstance(raw["mainLink"], bool):
                return None, f"{at}: mainLink is true or false."
            if raw["mainLink"]:
                step["mainLink"] = True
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
        which = "the main link of each row" if step.get("mainLink") else f"the {types} links"
        return f"Collect {which} in the list{where}, {pages}"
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
    approved: bool = True  # kept for files written by earlier versions; every kept routine is used
    source: str = "learned"  # "learned", or "admin" for one added by hand in earlier versions
    computer: str | None = None
    instructions: str | None = None  # the request the steps were learned from
    # Other ways of asking for it: {"request": text, "values": {input: value said}}, the oldest first. The model
    # recognised them as this job, or it was learned from them before.
    wordings: list = field(default_factory=list)
    created_at: str = field(default_factory=_now)
    updated_at: str = field(default_factory=_now)
    last_run: dict | None = None
    owner: str = ""  # the owner of the computer it was learned on ("" for the ones paired on the admin page)
    shared: bool = False  # everyone's: learned before tasks had owners

    def routine(self) -> dict:
        """What FlowDesk gets."""
        return {"name": self.name, "description": self.description, "inputs": self.inputs, "steps": self.steps}

    def public(self) -> dict:
        return {"id": self.id, **self.routine(), "request": self.instructions,
                "wordings": [w["request"] for w in _wordings(self)],
                "source": self.source,
                "owner": self.owner or None, "shared": self.shared,
                "computer": self.computer, "createdAt": self.created_at, "updatedAt": self.updated_at,
                "lastRun": self.last_run, "stepsInWords": [describe_step(s) for s in self.steps]}


CONTENT = ("name", "description", "inputs", "steps", "instructions", "wordings", "last_run")
"""What may say something about the work: encrypted together."""


class RoutineStore(Table):
    """The learned web tasks, in the database's `web_routines` table."""

    sql = database.web_routines

    @classmethod
    def to_row(cls, db: database.Database, item: WebRoutine) -> dict:
        row = {k: v for k, v in asdict(item).items() if k not in CONTENT}
        row["content"] = db.vault.encrypt({k: getattr(item, k) for k in CONTENT}, f"web_routines.content:{item.id}")
        return row

    @classmethod
    def from_row(cls, db: database.Database, row) -> WebRoutine:
        content = db.vault.decrypt(row["content"], f"web_routines.content:{row['id']}")
        known = WebRoutine.__dataclass_fields__
        return WebRoutine(**{k: row[k] for k in known if k not in CONTENT}, **{k: v for k, v in content.items() if k in known})

    def list(self) -> list[WebRoutine]:
        """Every learned task, for the admin page. For a request, see visible_to."""
        return list(self.items)

    def visible_to(self, owner: str | None) -> list[WebRoutine]:
        """The tasks a request from this owner's computer may use: their own, and everyone's unless they have their own
        for the same request."""
        return _visible(self.items, owner)

    def get(self, routine_id: str) -> WebRoutine | None:
        return next((r for r in self.items if r.id == routine_id), None)

    def find(self, name: str) -> WebRoutine | None:
        return next((r for r in self.items if r.name.lower() == _clean(name).lower()), None)

    def add(self, routine: dict, *, source: str = "learned", computer: str | None = None,
            instructions: str | None = None, rename: bool = False, owner: str | None = None) -> tuple[WebRoutine | None, str | None]:
        """Adds a routine. A name already in use is an error, or (rename) gets a number: "Name (2)". When its owner has
        too many, the one used least recently makes room."""
        with self.change() as change:
            name = routine["name"]
            taken = {r.name.lower() for r in _visible(change.items, owner)}
            if name.lower() in taken:
                if not rename:
                    return None, f'There is already a routine named "{name}".'
                number = 2
                while f"{name[:MAX_NAME - 6]} ({number})".lower() in taken:
                    number += 1
                name = f"{name[:MAX_NAME - 6]} ({number})"
            own = [r for r in change.items if not r.shared and r.owner == (owner or "")]
            for old in sorted(own, key=_last_used)[:max(0, len(own) - MAX_ROUTINES + 1)]:
                change.items.remove(old)
            item = WebRoutine(id=uuid.uuid4().hex[:12], name=name, description=routine["description"],
                              inputs=routine["inputs"], steps=routine["steps"], source=source,
                              computer=computer, instructions=instructions, owner=owner or "")
            change.items.append(item)
        return item, None

    def _for(self, items: list[WebRoutine], routine_id: str, owner: str | None) -> WebRoutine | None:
        """The routine to change: for one that is everyone's, a copy that belongs to `owner`, so that what one user asks
        for never reaches the others."""
        item = next((r for r in items if r.id == routine_id), None)
        if item is not None and item.shared:
            item = copy.deepcopy(item)
            item.id, item.shared, item.owner = uuid.uuid4().hex[:12], False, owner or ""
            items.append(item)
        return item

    def replace(self, routine_id: str, routine: dict, *, computer: str | None = None,
                instructions: str | None = None, owner: str | None = None) -> WebRoutine | None:
        """Gives a routine new steps (and inputs), keeping its name; with `instructions`, the request they were
        learned from. None when it is gone."""
        with self.change() as change:
            item = self._for(change.items, routine_id, owner)
            if item is not None:
                if instructions is not None and item.instructions and _word_list(item.instructions) != _word_list(instructions):
                    # The request the steps were learned from before is still a way of asking for them.
                    before = {i["name"]: i.get("default") or "" for i in item.inputs}
                    item.wordings = _with_wording(item.wordings, item.instructions, before, instructions)
                item.description, item.inputs, item.steps = routine["description"], routine["inputs"], routine["steps"]
                if instructions is not None:
                    item.instructions = instructions
                if computer is not None:
                    item.computer = computer
                item.approved, item.source, item.updated_at = True, "learned", _now()
        return item

    def add_wording(self, routine_id: str, wording: str, values: dict | None = None, owner: str | None = None) -> str | None:
        """Remembers another way of asking for a routine (one the model recognised), with the values it said, so that
        it is known again by its words, without the model. The routine's id (a copy's, for one that is everyone's), or
        None when the routine is gone or knows these words."""
        kept = self.get(routine_id)
        words = _word_list(wording)
        if kept is None or not _clean(wording) or words == _word_list(kept.instructions or "") \
                or any(_word_list(w["request"]) == words for w in _wordings(kept)):
            return None
        with self.change() as change:
            item = self._for(change.items, routine_id, owner)
            if item is not None:
                item.wordings = _with_wording(item.wordings, wording, values or {}, item.instructions)
        return item.id if item is not None else None

    def record_run(self, routine_id: str, run: dict) -> None:
        with self.change() as change:
            for item in change.items:
                if item.id == routine_id:
                    item.last_run = run

    def delete(self, routine_id: str, by: str = "") -> bool:
        with self.change() as change:
            item = next((r for r in change.items if r.id == routine_id), None)
            if item is not None:
                change.items.remove(item)
                change.audit("web-task.forgotten", by)
        return item is not None


def _visible(items: list[WebRoutine], owner: str | None) -> list[WebRoutine]:
    """The owner's own, then the others they may use, without the ones that have the name or the request of their own."""
    own = [r for r in items if not r.shared and r.owner == (owner or "")]
    names = {r.name.lower() for r in own}
    requests = {tuple(_word_list(r.instructions)) for r in own if r.instructions}
    everyones = embed.shared()
    for r in items:
        if not r.shared and (not everyones or r.owner == (owner or "")):
            continue
        request = tuple(_word_list(r.instructions or ""))
        if r.name.lower() not in names and (not request or request not in requests):
            names.add(r.name.lower())
            requests.add(request)
            own.append(r)
    return own


MAX_WORDINGS = 20


def _word_list(text: str) -> list[str]:
    return [w for w, _, _ in _words(text or "")]


def _wordings(r: WebRoutine) -> list[dict]:
    """A routine's other ways of asking, as kept (anything else in the file is left out)."""
    return [w for w in (r.wordings or []) if isinstance(w, dict) and isinstance(w.get("request"), str) and w["request"]]


def _with_wording(wordings, wording: str, values: dict, other_than: str | None) -> list[dict]:
    """`wordings` with `wording` (and the values it said) last, once; without `other_than`; at most MAX_WORDINGS (the
    oldest go first). Only values the wording says are kept: they are the parts of it that may change."""
    words, other = _word_list(wording), _word_list(other_than or "")
    text = _clean(wording)[:MAX_INSTRUCTIONS]
    said = {str(k): str(v) for k, v in (values or {}).items()
            if str(v).strip() and _word_list(str(v)) and _find(words, _word_list(str(v)), 0) >= 0}
    kept = [w for w in (wordings or []) if isinstance(w, dict) and isinstance(w.get("request"), str)
            and _word_list(w["request"]) not in (words, other)]
    return (kept + [{"request": text, "values": said}])[-MAX_WORDINGS:]


def _last_used(r: WebRoutine) -> str:
    return (r.last_run or {}).get("at") or r.updated_at


_store: RoutineStore | None = None
_store_lock = threading.Lock()


def get_routine_store() -> RoutineStore:
    """The routines, in the same database as the paired computers."""
    from .server import get_device_store

    global _store
    with _store_lock:
        if _store is None:
            _store = RoutineStore(get_device_store().database)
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


# ---- knowing a request again ---------------------------------------------------------------
#
# A request is known again by its words: the request the steps were learned from, with the values of the routine's
# inputs (their defaults: what that request asked for) as the parts that may change. Words are compared without case,
# spacing or the punctuation around them. No model and no regular expression: the words are compared one by one.

_EDGE = "\"'“”‘’«»()[]{}<>,.;:!?*`"
MAX_VALUE_WORDS = 8


def _words(text: str) -> list[tuple[str, int, int]]:
    """The words of a text, without the punctuation around them: (word in lower case, start, end) in the text."""
    text = str(text or "")[:MAX_INSTRUCTIONS * 2]
    words, at = [], 0
    for raw in text.split():
        start = text.index(raw, at)
        at = start + len(raw)
        left, right = 0, len(raw)
        while left < right and raw[left] in _EDGE:
            left += 1
        while right > left and raw[right - 1] in _EDGE:
            right -= 1
        if left < right:
            words.append((raw[left:right].casefold(), start + left, start + right))
    return words


def request_template(instructions: str, inputs: list) -> list[tuple[str, object]]:
    """The learned request as ("words", [word, ...]) and ("input", name) parts: where an input's value was said, that
    input. Values said twice are the same input both times. Two inputs side by side would be ambiguous: then the
    request is only known again word for word."""
    words = [w for w, _, _ in _words(instructions)]
    values = []
    for i in inputs or []:
        value = [w for w, _, _ in _words(i.get("default") or "")]
        if value:
            values.append((value, i["name"]))
    values.sort(key=lambda v: len(v[0]), reverse=True)  # the longest value first, where two overlap
    marks: list[tuple[int, int, str]] = []
    for value, name in values:
        n = len(value)
        for at in range(len(words) - n + 1):
            if words[at:at + n] == value and all(at + n <= s or at >= e for s, e, _ in marks):
                marks.append((at, at + n, name))
    marks.sort()
    parts: list[tuple[str, object]] = []
    at = 0
    for start, end, name in marks:
        if start > at:
            parts.append(("words", words[at:start]))
        elif parts and parts[-1][0] == "input":
            return [("words", words)] if words else []
        parts.append(("input", name))
        at = end
    if at < len(words):
        parts.append(("words", words[at:]))
    return parts


def _find(words: list[str], wanted: list[str], start: int) -> int:
    n = len(wanted)
    for at in range(start, len(words) - n + 1):
        if words[at:at + n] == wanted:
            return at
    return -1


def match_request(text: str, template: list[tuple[str, object]], longest: dict[str, int] | None = None) -> dict[str, str] | None:
    """The input values of a request said in the template's words, or None when it is another request. A value is a
    few words on one line, as the request writes it: at most MAX_VALUE_WORDS, or `longest[name]`."""
    found = _words(text)
    words = [w for w, _, _ in found]
    if not template or not words:
        return None
    values: dict[str, str] = {}
    at = 0
    for index, (kind, part) in enumerate(template):
        if kind == "words":
            if index == 0 and words[:len(part)] != part:
                return None
            if index == 0:
                at = len(part)
            continue  # after an input, the words were found with it
        following = template[index + 1][1] if index + 1 < len(template) else None
        if following is None:
            end, after = len(words), len(words)
        elif index + 2 == len(template):  # the request's last words: they end it
            end = len(words) - len(following)
            if end <= at or words[end:] != following:
                return None
            after = len(words)
        else:
            end = _find(words, following, at + 1)
            if end < 0:
                return None
            after = end + len(following)
        if end <= at or end - at > (longest or {}).get(str(part), MAX_VALUE_WORDS):
            return None
        value = text[found[at][1]:found[end - 1][2]]
        if "\n" in value or "\r" in value or len(value) > MAX_INPUT_VALUE:
            return None
        if part in values and values[part].casefold() != value.casefold():
            return None
        values[str(part)] = value
        at = after
    return values if at == len(words) else None


def learned_for(prompt: str, routines: list[WebRoutine]) -> tuple[WebRoutine | None, dict[str, str]]:
    """The learned routine a request is, and the input values it says; (None, {}) for a request not seen before. The
    one whose words match most closely wins (the same values first), then the one used most recently."""
    best, best_rank, best_values = None, None, {}
    for r in routines:
        longest = {i["name"]: max(MAX_VALUE_WORDS, 2 * len(_words(i.get("default") or ""))) for i in r.inputs}
        defaults = {i["name"]: (i.get("default") or "").casefold() for i in r.inputs}
        # The request it was learned from, and the other ways of asking for it that the model recognised (each with
        # the values it said, which are the parts that may change).
        for wording, said in [(r.instructions, {}), *((w["request"], w.get("values") or {}) for w in _wordings(r))]:
            if not wording:
                continue
            inputs = [{**i, "default": said.get(i["name"]) or i.get("default")} for i in r.inputs]
            template = request_template(wording, inputs)
            values = match_request(prompt, template, longest)
            if values is None:
                continue
            same = all(defaults.get(k) == v.casefold() for k, v in values.items())
            literal = sum(len(part) for kind, part in template if kind == "words")
            rank = (same, literal, _last_used(r))
            if best_rank is None or rank > best_rank:
                best, best_rank, best_values = r, rank, values
    return best, best_values


# ---- the same job in other words -------------------------------------------------------------
#
# A request in other words than any learned one is not known by its words. When FlowDesk has learned steps on the same
# website, the computer asks the model once whether the request is one of those jobs (and with which values); the
# words the model recognised are then remembered, so the next time they are known without the model.

MAX_CANDIDATES = 5


def _host(url: str) -> str:
    try:
        host = (urlsplit(url).hostname or "").casefold()
    except ValueError:
        return ""
    return host[4:] if host.startswith("www.") else host


def request_site(prompt: str) -> str:
    """The website of the first web address in a request ("" when it has none)."""
    for word in str(prompt or "")[:MAX_INSTRUCTIONS].split():
        word = word.strip(_EDGE)
        if word.casefold().startswith(("https://", "http://")):
            return _host(word)
    return ""


def routine_site(r: WebRoutine) -> str:
    """The website a routine opens first."""
    for step in r.steps or []:
        if step.get("action") == "open" and step.get("url"):
            return _host(step["url"])
    return ""


def same_site_candidates(prompt: str, routines: list[WebRoutine], limit: int = MAX_CANDIDATES) -> list[WebRoutine]:
    """The learned routines on the website the request names, the closest in words first (then the most recently
    used): the ones the model may recognise the request as. None when the request names no website."""
    site = request_site(prompt)
    if not site:
        return []
    words = set(_word_list(prompt))

    def closeness(r: WebRoutine) -> tuple:
        shared = max((len(words & set(_word_list(w))) for w in [r.instructions, *(x["request"] for x in _wordings(r))] if w),
                     default=0)
        return shared, _last_used(r)

    same = [r for r in routines if routine_site(r) == site]
    return sorted(same, key=closeness, reverse=True)[:limit]


def supports_prompts(status: dict | None) -> bool:
    return p.FEATURE_WEB_ROUTINE_PROMPTS in ((status or {}).get("features") or [])


def _current_key(device_id: str) -> str:
    return f"routine-current:{device_id}"


def _waiting_key(device_id: str) -> str:
    """The run a blocking caller was last told is still going, on this computer."""
    return f"routine-waiting:{device_id}"


CHECK_WORDS = {"", "status", "check", "update", "any update", "progress", "how is it going", "is it done", "done",
               "continue", "go on", "wait", "check again", "and now", "still working"}


async def start_run(device_id: str, prompt: str, *, folder: str | None = None, name: str | None = None,
                    llm: dict | None = None) -> str:
    """Sends a request in plain words to the computer and returns the run's id; raises RunRefused. A request done
    before goes with the steps learned then and the values it says, to run without the model; a new one is done
    with the model, and its steps come back to be kept. `llm` is the caller's gateway for this run (else FlowDesk's
    own model)."""
    from .server import get_device_store

    broker = get_broker()
    status, computer = await _computer(device_id)
    if status is None:
        raise RunRefused(f"FlowDesk on {computer} is not connected, so it cannot do web work right now. Start "
                         "FlowDesk on that computer (it runs in the system tray), then try again.")
    if p.FEATURE_WEB_ROUTINES not in (status.get("features") or []):
        raise RunRefused(f"FlowDesk on {computer} is a version that cannot do web work. Update FlowDesk on that "
                         "computer, then try again.")
    if folder is not None and (not isinstance(folder, str) or len(folder) > MAX_FOLDER or "\n" in folder):
        raise RunRefused(f"folder is the name of a folder (at most {MAX_FOLDER} characters) inside the download folder "
                         "set in FlowDesk on the computer.")
    prompt = (prompt or "").strip()
    if not prompt or len(prompt) > MAX_INSTRUCTIONS:
        raise RunRefused(f"Say what FlowDesk should do, and on which web address, in at most {MAX_INSTRUCTIONS} "
                         "characters.")

    run_id = uuid.uuid4().hex
    request: dict = {"runId": run_id}
    if folder and folder.strip():
        request["folder"] = folder.strip()
    if name and _clean(name):
        request["name"] = _clean(name)[:MAX_NAME]
    llm = llm or current_llm_settings(get_config())
    no_model = model_problem(llm)
    device = get_device_store().get(device_id)
    learned = get_routine_store().visible_to(device.owner if device else None)
    routine, said = learned_for(prompt, learned) if supports_prompts(status) else (None, {})
    if routine is not None:
        values, problem = run_values(routine.routine(), said)
        if values is None:  # a value it says cannot be used: done with the model instead
            logger.info("Not reusing %r for this request: %s", routine.name, problem)
            routine = None
    if routine is not None:
        # The learned steps and the values the request says (the others keep the learned ones). The routine is also
        # the one candidate, for a FlowDesk that picks among candidates with one model call.
        request.update({"prompt": prompt, "routine": routine.routine(), "inputs": said,
                        "candidates": [routine.routine()]})
        if not no_model:
            request["llm"] = llm  # to do it again with the model if the steps no longer work
    candidates: list[WebRoutine] = []
    if routine is None:
        if no_model:
            raise RunRefused(f"Doing this the first time needs FlowDesk's model: {no_model}")
        # Not known by its words. When steps were learned on the same website, the computer asks the model once whether
        # this is one of those jobs in other words; if not (or with none), the request is done with the model and
        # learned. A FlowDesk older than requests in plain words learns (and does) the request.
        if supports_prompts(status):
            candidates = same_site_candidates(prompt, learned)
            request.update({"prompt": prompt, "llm": llm, "candidates": [r.routine() for r in candidates]})
        else:
            request.update({"learn": prompt, "llm": llm})

    info = {"deviceId": device_id, "computer": computer, "sentAt": time.time(),
            "routineId": routine.id if routine else None, "name": routine.name if routine else request.get("name"),
            "instructions": prompt, "candidates": {r.name: r.id for r in candidates}}
    await broker.set_value(_info_key(run_id), json.dumps(info))
    await broker.set_task_device(_key(run_id), device_id)
    if not await broker.send_to_device(device_id, {"type": p.ROUTINE_START, "routine": request}):
        raise RunRefused(f"FlowDesk on {computer} went offline before the work could start. Try again once it is back.")
    await broker.set_value(_current_key(device_id), run_id)
    logger.info("Web request %s sent to %s (%s)", run_id, computer,
                f"replaying {routine.name!r}" if routine
                else f"the model checks it against {len(candidates)} learned on the same website" if candidates
                else "learning it with the model")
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
            "usedRoutine": result.get("usedRoutine"), "usedInputs": result.get("usedInputs"),
            "recognisedAs": result.get("recognisedAs")}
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


def _same_actions(a: list, b: list) -> bool:
    return [s.get("action") for s in a] == [s.get("action") for s in b]


def _keep_learned(learned: dict, result: dict, info: dict, device) -> None:
    """Keeps the steps FlowDesk learned, so that the same request runs them next time without the model.
    - New steps for the routine that was replayed (it failed, or a list it reads had moved) replace its steps, when
      they are for the same request: the same values, or the same kind of steps. Otherwise they are kept apart.
    - Steps for a request already kept word for word replace those, rather than being kept twice."""
    routine, problem = validate_routine(learned)
    if routine is None:
        logger.warning("FlowDesk on %s learned steps that cannot be kept: %s", device.name, problem)
        result["outcome"] = p.ROUTINE_FAILED
        result["message"] = f"FlowDesk learned steps that cannot be kept: {problem}"
        return
    store = get_routine_store()
    prompt = info.get("instructions") or ""
    relearned = (result.get("modelCalls") or 0) > 0  # else the replay found a moved list again: same request words
    used = store.get(info.get("routineId") or "") if result.get("replaces") else None
    if used is not None:
        defaults = {i["name"]: (i.get("default") or "").casefold() for i in used.inputs}
        same_values = all(defaults.get(k) == str(v).casefold() for k, v in (result.get("usedInputs") or {}).items())
        if not (same_values or _same_actions(used.steps, routine["steps"]) or not relearned):
            used = None
    if used is None and relearned:
        words = [w for w, _, _ in _words(prompt)]
        used = next((r for r in store.visible_to(device.owner) if r.instructions and [w for w, _, _ in _words(r.instructions)] == words), None)
    if used is not None:
        item = store.replace(used.id, routine, computer=device.name, instructions=prompt if relearned else None, owner=device.owner)
        if item is not None:
            if info.get("routineId") == used.id:
                info["routineId"] = item.id
            result["learnedRoutineId"], result["learnedRoutineName"] = item.id, item.name
            result["message"] = (str(result.get("message") or "") + " FlowDesk keeps the new steps for this request: "
                                 "next time they run without the model.").strip()
            logger.info("FlowDesk on %s gave %r new steps", device.name, item.name)
            return
    item, problem = store.add(routine, computer=device.name, instructions=prompt, rename=True, owner=device.owner)
    if item is None:
        result["outcome"] = p.ROUTINE_FAILED
        result["message"] = f"FlowDesk did the work, but its steps could not be kept: {problem}"
        return
    result["learnedRoutineId"], result["learnedRoutineName"] = item.id, item.name
    result["message"] = (str(result.get("message") or "") + " FlowDesk keeps the steps: the next request like this "
                         "runs them without the model.").strip()
    logger.info("FlowDesk on %s learned the steps of %r", device.name, item.name)


def _remember_wording(routine_id: str, info: dict, result: dict, device) -> None:
    """After the model recognised a request in other words as a learned job, and its steps did the job, those words
    are kept as another way of asking for it: the next request worded like this is known without the model. (When the
    steps failed and were learned again, the new steps are kept with these words instead: see _keep_learned.)"""
    store = get_routine_store()
    routine = store.get(routine_id)
    if routine is None:
        return
    result["recognisedAs"] = routine.name
    if kept := store.add_wording(routine_id, info.get("instructions") or "", result.get("usedInputs") or {}, device.owner):
        info["routineId"] = kept
        result["message"] = (str(result.get("message") or "") + f' FlowDesk recognised this request as "{routine.name}", '
                             "done before in other words, and knows these words from now on: the next time they run "
                             "without the model.").strip()
        logger.info("FlowDesk on %s recognised a request as %r; its words are kept", device.name, routine.name)


async def handle_routine_result(device, message: dict) -> None:
    """A run's result from FlowDesk (routine.result). A computer may only answer runs sent to it, once. The steps it
    learned are kept for the next time the same request is made."""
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
    # The model recognised the request as one of the jobs learned on the same website (it was not known by its words).
    recognised = (info.get("candidates") or {}).get(used) if isinstance(used, str) and not info.get("routineId") else None
    if recognised:
        info["routineId"] = recognised
    # What is kept for next time is written beside the main loop. The work is done either way: a database that does not
    # answer is said in the result, which still reaches the caller.
    try:
        if recognised and learned is None and result.get("outcome") == p.ROUTINE_SUCCEEDED:
            await asyncio.to_thread(_remember_wording, recognised, info, result, device)
        if learned is not None:
            result["replaces"] = replaces
            await asyncio.to_thread(_keep_learned, learned, result, info, device)
        routine_id = info.get("routineId") or result.get("learnedRoutineId")
        if routine_id:
            await asyncio.to_thread(get_routine_store().record_run, routine_id, {
                "at": _now(), "computer": device.name, "outcome": result.get("outcome"),
                "files": len(result.get("files") or []), "message": str(result.get("message") or "")[:300]})
    except DatabaseError as error:
        logger.error("What web request %s taught could not be saved: %s", run_id, error)
        if learned is not None and not result.get("learnedRoutineId"):
            result["message"] = (str(result.get("message") or "") + " FlowDesk could not save the steps, because its database "
                                 "did not answer: the next request like this is learned again.").strip()
    result.pop("replaces", None)
    await broker.append_event(_key(run_id), {"type": p.ROUTINE_RESULT, "result": result, "at": time.time()})


# ---- what a message asks for ---------------------------------------------------------------

_FOLDER = re.compile(r"(?<![A-Za-z0-9_])folder\s*[=:]\s*(?:\"([^\"\n]{1,200})\"|'([^'\n]{1,200})'|([^,;\n]{1,200}))",
                     re.IGNORECASE)


def parse_folder(text: str) -> str | None:
    """`folder = <name>` in a request (quoted, or up to a comma, a semicolon or the end of the line)."""
    m = _FOLDER.search(text or "")
    if m is None:
        return None
    value = next(g for g in m.groups() if g is not None)
    return value.strip().rstrip(".").strip() or None


def parse_request(text: str, data: dict) -> dict:
    """What a message asks for: {"prompt": text, "folder": ..., "name": ...}, or {} for an empty message. The request
    is the text, or a data part {"prompt": ...}; a data part may also give "folder" and "name". (Earlier versions'
    data parts {"learn": ...} are requests too.)"""
    folder = data.get("folder") if isinstance(data.get("folder"), str) else None
    name = data.get("name") if isinstance(data.get("name"), str) else None
    for key in ("prompt", "learn"):
        if isinstance(data.get(key), str) and data[key].strip():
            return {"prompt": data[key].strip(), "folder": folder, "name": name}
    if not text:
        return {}
    return {"prompt": text, "folder": folder if folder is not None else parse_folder(text), "name": name}


EXAMPLE = "Open https://…, choose Reports as the category, click Search and download the PDF files."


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
        # A list of results: the links themselves, so that they can be read where the answer is shown.
        links = result["links"]
        lines.append(f"Links found: {len(links)}")
        for link in links[:50]:
            url = str(link.get("url") or "")
            title = " ".join(str(link.get("title") or "").split())
            lines.append(f"- {title}: {url}" if title and title != url else f"- {url}")
        if len(links) > 50:
            lines.append(f"…and {len(links) - 50} more (all are in the data part).")
    # Only when the learned steps did the job: when they failed, the message says so and what was done instead.
    if result.get("usedRoutine") and not (result.get("modelCalls") or 0) and result.get("outcome") == p.ROUTINE_SUCCEEDED:
        inputs = ", ".join(f"{k} = {v}" for k, v in (result.get("usedInputs") or {}).items())
        lines.append("Ran the steps FlowDesk learned the first time this was asked" + (f" (with {inputs})" if inputs else "") +
                     ", without the model.")
    elif result.get("recognisedAs") and result.get("outcome") == p.ROUTINE_SUCCEEDED:
        inputs = ", ".join(f"{k} = {v}" for k, v in (result.get("usedInputs") or {}).items())
        lines.append(f'Recognised as "{result["recognisedAs"]}", asked before in other words (one short model call), and '
                     "ran the steps learned then" + (f" (with {inputs})" if inputs else "") + ".")
    log = result.get("log") or []
    if log:
        lines.append("What FlowDesk did:")
        lines.extend(f"- {line}" for line in log[:40])
        if len(log) > 40:
            lines.append(f"…and {len(log) - 40} more (in the data part).")
    return "\n".join(lines)


# ---- the agent card ------------------------------------------------------------------------


def agent_card(url: str):
    return agents.WEB_ROUTINE.card(url)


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


_STATUSES = {p.ROUTINE_SUCCEEDED: agents.SUCCEEDED, p.ROUTINE_CANCELLED: agents.CANCELLED, "running": agents.WORKING}


def _with_common(text: str, data: dict) -> dict:
    """The data part with the fields every agent's answers have (the files and links already are)."""
    return agents.common(agents.WEB_ROUTINE, _STATUSES.get(data.get("outcome"), agents.FAILED), text, data,
                         steps=agents.steps_of(data.get("log") or []))


def _answer(message, text: str, data: dict) -> "pb.Message":
    return pb.Message(message_id=uuid.uuid4().hex, role=pb.Role.ROLE_AGENT, context_id=message.context_id,
                      parts=[new_text_part(text), new_data_part(_with_common(text, data))])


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
                           parts=[new_text_part(text), new_data_part(_with_common(text, public))])
    state = _TERMINAL.get(public["outcome"], pb.TaskState.TASK_STATE_FAILED)
    return artifact, pb.TaskStatus(state=state, message=_agent_message(run_id, context_id, "end", text))


class _Started:
    def __init__(self, run_id: str | None = None, reply: "pb.Message | None" = None, context_id: str = ""):
        self.run_id, self.reply, self.context_id = run_id, reply, context_id


class RoutineRequestHandler(RequestHandler):
    """Does web work said in plain words on the computer whose key the request carries: with the steps learned the
    first time the same request was made, or with the model. A blocking send is answered with one Message; a stream is
    a task whose steps are `working` updates, ending `completed`, `failed` or `canceled`."""

    async def _start(self, params, context) -> _Started:
        device_id = context.state["flowdesk_device_id"]
        message = params.message
        try:  # first, so that nothing below sees the token
            llm, refusal = model_for(message, WEB_ROUTINE, get_config()), ""
        except GatewayRefused as refused:  # turned away if the message would start a run; stop still goes
            llm, refusal = None, str(refused)
        data: dict = {}
        for part in get_data_parts(message.parts):
            if isinstance(part, dict):
                data.update(part)
        text = "\n".join(t for t in get_text_parts(message.parts) if t).strip()
        if len(text) > MAX_INSTRUCTIONS:
            raise InvalidParamsError(message=f"Keep the message under {MAX_INSTRUCTIONS} characters.")
        def reply(words: str, outcome: str = p.ROUTINE_FAILED, **extra) -> _Started:
            return _Started(reply=_answer(message, words, {"outcome": outcome, "message": words, **extra}))

        if text.lower().rstrip(".!") in STOP_WORDS or data.get("stop") is True:
            current = await get_broker().get_value(_current_key(device_id))
            await get_broker().set_value(_waiting_key(device_id), "")
            if current and await cancel_run(current):
                return reply("Stopping the web routine FlowDesk is running.", p.ROUTINE_CANCELLED, runId=current)
            return reply("FlowDesk is not running a web routine on this computer.", p.ROUTINE_CANCELLED)

        if refusal:
            return reply(refusal)
        asked = parse_request(text, data)
        if not asked:
            return reply("Say what FlowDesk should do on which web address, for example: " + EXAMPLE)
        try:
            run_id = await start_run(device_id, asked["prompt"], folder=asked.get("folder"), name=asked.get("name"),
                                     llm=llm)
        except RunRefused as refused:
            return reply(str(refused))
        return _Started(run_id, context_id=message.context_id or run_id)

    async def on_message_send(self, params, context) -> "pb.Message":
        broker, device_id = get_broker(), context.state["flowdesk_device_id"]
        # A run a blocking caller was told is still going: the next message is answered with how it goes.
        text = "\n".join(t for t in get_text_parts(params.message.parts) if t).strip()
        waiting = await broker.get_value(_waiting_key(device_id))
        if waiting and text.lower().rstrip(".!") not in STOP_WORDS:
            take_token(params.message)  # nothing starts, so a token is not used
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
                                                   "message": words, "steps": agents.steps_of(steps)})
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
        hide_tokens_in_logs()
        _dispatcher = JsonRpcDispatcher(request_handler=RoutineRequestHandler(), context_builder=_ContextBuilder(),
                                        enable_v0_3_compat=True)
    return _dispatcher


async def routines_route(request: Request) -> Response:
    from .server import get_device_store

    device = await asyncio.to_thread(get_device_store().find_by_a2a_key, _api_key(request))
    if device is None:
        return JSONResponse({"jsonrpc": "2.0", "id": None, "error": {
            "code": -32600, "message": "Send this computer's A2A key from the FlowDesk admin page in the x-api-key header "
                                       "(or as a bearer token)."}}, status_code=401, headers={"WWW-Authenticate": "Bearer"})
    request.scope["flowdesk.device_id"] = device.id
    # Read first: watching for the caller hanging up reads the same stream, and the dispatcher reuses the body.
    body = await read_body(request)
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
    from .server import _admin

    if (denied := _admin(request)) is not None:
        return None, denied
    return {}, None


async def list_routines(request: Request) -> Response:
    """The learned web tasks, the most recently used first."""
    _, denied = await _admin_body(request)
    if denied:
        return denied
    items = sorted(get_routine_store().list(), key=_last_used, reverse=True)
    return JSONResponse([r.public() for r in items], headers={"Cache-Control": "no-store"})


async def delete_routine(request: Request) -> Response:
    _, denied = await _admin_body(request)
    if denied:
        return denied
    if not await asyncio.to_thread(get_routine_store().delete, request.path_params["routine_id"], "admin"):
        return JSONResponse({"error": "not found"}, 404)
    return Response(status_code=204)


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
    Route("/flowdesk/routines/runs/{run_id:str}", get_run, methods=["GET"]),
    Route("/flowdesk/routines/{routine_id:str}", delete_routine, methods=["DELETE"]),
]
