"""FlowDesk's model gateway: lets FlowDesk use a model chosen in this application, without ever holding its key.

Copy this file to src/backend/base/langflow/api/v1/flowdesk_gateway.py and add its router to api/router.py; the steps are
in FlowDesk's docs/ROBILITYFLOW-GATEWAY.md. It is on when FLOWDESK_MODEL_GATEWAY_URL is set.

How a run goes:

1. The FlowDesk component asks for a token (open_run). The token stands for one run, one user and one model.
2. FlowDesk on the computer calls POST /api/v1/flowdesk/gateway/v1/chat/completions with it, as it calls any
   OpenAI-compatible server. This file opens the user's own provider, calls the model and answers.
3. When the run ends, the component cancels the token (close_run). It also ends by itself, at the run's time limit plus
   5 minutes.

What is kept: a hash of the token, never the token. The two tables here are made on first use, in this application's own
database, and hold nothing once a run is over. Screenshots pass through; they are never stored, logged or traced.
"""

from __future__ import annotations

import asyncio
import hashlib
import inspect
import json
import os
import re
import secrets
import time
import uuid
from contextlib import contextmanager

import sqlalchemy as sa
from fastapi import APIRouter, Request
from fastapi.responses import JSONResponse
from langchain_core.language_models import BaseChatModel
from langchain_core.messages import AIMessage, convert_to_messages
from lfx.base.models.unified_models import get_llm
from lfx.log.logger import logger
from lfx.services.deps import session_scope

from langflow.services.auth.utils import decrypt_api_key, encrypt_api_key
from langflow.services.deps import get_variable_service

router = APIRouter(prefix="/flowdesk/gateway", tags=["FlowDesk"])

MARGIN_MINUTES = 5
"""How long a token outlives the run's time limit."""
QUESTION_MINUTES = 35
"""How long a task may wait for a person's answer (FlowDesk itself gives up after 30 minutes)."""
MAX_CALLS = 1000
"""The most model calls of one run, unless FLOWDESK_MODEL_MAX_CALLS says otherwise."""
CALL_SECONDS = 600.0
MAX_BODY = 64 * 1024 * 1024
MAX_TRACE_TEXT = 100_000
REFUSED_SECONDS = 1.0
"""A refused token is answered after this wait, so that guessing is slow."""
DEFAULT_MODEL = "default"
NO_KEY = "EMPTY"
"""What Langflow sends when a provider may go without a key (such as vLLM) and none is set."""

_TOKEN = re.compile(r"fdm_[A-Za-z0-9_-]{43}")
_MODEL_NAME = re.compile(r"[\x21-\x7e][\x20-\x7e]{0,198}")
_KEY_PART = re.compile(r"\S*(?:\*{2,}|\.{3})\S*|[A-Za-z0-9_-]{20,}")
_CONNECTION = re.compile(r"key|url|base|endpoint|host|header|query|organi[sz]ation|project|region|version|auth|deployment|"
                         r"model_kwargs|extra_body", re.IGNORECASE)
"""The settings of a chat model that say where its calls go, and as whom."""
_WORDS = re.compile(r"[^\W_]+")
_WEB_ADDRESS = re.compile(r"https?://[^\s/?#@]+(?:/[^\s?#@]*)?")
_NOT_SETTINGS = {"name", "metadata", "tags", "profile", "callbacks", "cache", "verbose", "custom_get_token_ids"}
_AGENTS = {"desktopTask": "desktop task", "webSearch": "web search", "webRoutine": "web routine"}

# The tables have their own metadata: they are not part of this application's migrations, which leave them alone.
_metadata = sa.MetaData()
_runs = sa.Table(
    "flowdesk_model_run", _metadata,
    sa.Column("token_hash", sa.String(64), primary_key=True),
    sa.Column("user_id", sa.String(64), nullable=False),
    sa.Column("flow_id", sa.String(64), nullable=False),
    sa.Column("task_id", sa.String(100), nullable=False, index=True),
    sa.Column("provider", sa.String(200), nullable=False),
    sa.Column("model", sa.String(300), nullable=False),
    sa.Column("selection", sa.Text, nullable=False),  # encrypted: the model as picked, and the Agent's own settings for it
    sa.Column("minutes", sa.Integer, nullable=False),
    sa.Column("expires_at", sa.Float, nullable=False, index=True),
    sa.Column("calls", sa.Integer, nullable=False),
    sa.Column("max_calls", sa.Integer, nullable=False),
)
_calls = sa.Table(
    "flowdesk_model_call", _metadata,
    sa.Column("id", sa.String(32), primary_key=True),
    sa.Column("token_hash", sa.String(64), nullable=False, index=True),
    sa.Column("agent", sa.String(40), nullable=False),
    sa.Column("step", sa.String(80), nullable=False),
    sa.Column("model", sa.String(300), nullable=False),
    sa.Column("images", sa.Integer, nullable=False),
    sa.Column("started_at", sa.Float, nullable=False),
    sa.Column("finished_at", sa.Float),
    sa.Column("input_tokens", sa.Integer),
    sa.Column("output_tokens", sa.Integer),
    sa.Column("error", sa.String(500)),
    sa.Column("texts", sa.Text),  # encrypted, and only with FLOWDESK_TRACE_TEXT=true
)
_tables_made = False


class GatewayError(ValueError):
    """Why a run cannot get a model, in words for the person."""


# ---- for the FlowDesk component ----


async def open_run(*, user_id, flow_id, model: dict, options: dict | None = None, minutes: int, agent_llm=...,
                   spare: bool = False) -> tuple[str, str]:
    """A token for one run of `model` (as Langflow's model list gives it: name, provider, metadata), and the model name to
    send with it. `options` are the Agent's own settings for it: {name: {"value": …, "variable": is it a global
    variable's name}}. `agent_llm` is the chat model the running Agent answers with: FlowDesk's calls then go to the same
    address with the same key, wherever the Agent has them from (with `spare`, another model of the same provider was picked:
    then only when no address is found without the Agent). Raises GatewayError when the model cannot be opened."""
    provider, name = str(model.get("provider") or "").strip(), str(model.get("name") or "").strip()
    if not provider or not name:
        raise GatewayError("Choose a model.")
    selection = {"model": model, "options": options or {}}
    if agent_llm is ...:
        selection["older"] = True  # a component from before this argument
    elif agent_llm is not None:
        selection["agent"] = {"class": _class_of(agent_llm), "settings": _settings(agent_llm), "spare": spare}
    await _open_model(user_id, selection)  # a missing key is said now, not halfway through the work
    token, now = f"fdm_{secrets.token_urlsafe(32)}", time.time()
    await _make_tables()
    async with session_scope() as session:
        db = await session.connection()
        await db.execute(sa.delete(_runs).where(_runs.c.expires_at < now))
        await db.execute(sa.delete(_calls).where(_calls.c.started_at < now - 86_400))
        await db.execute(sa.insert(_runs).values(
            token_hash=_hash(token), user_id=str(user_id or ""), flow_id=str(flow_id or ""), task_id="",
            provider=provider[:200], model=name[:300], selection=encrypt_api_key(json.dumps(selection, default=str)),
            minutes=minutes, expires_at=now + (minutes + MARGIN_MINUTES) * 60, calls=0, max_calls=_max_calls()))
    return token, name if _MODEL_NAME.fullmatch(name) and "://" not in name else DEFAULT_MODEL


async def link_run(token: str, task_id: str) -> None:
    """Notes which FlowDesk task the token is for: a question can be answered by a later run of the flow."""
    async with session_scope() as session:
        await (await session.connection()).execute(
            sa.update(_runs).where(_runs.c.token_hash == _hash(token)).values(task_id=str(task_id)[:100]))


async def keep_run(token: str, task_id: str) -> None:
    """The task waits for a person's answer: its token stays, for as long as the question may wait and the work may take."""
    async with session_scope() as session:
        await (await session.connection()).execute(
            sa.update(_runs).where(await _same_task(session, token, task_id)).values(
                expires_at=time.time() + (_runs.c.minutes + QUESTION_MINUTES + MARGIN_MINUTES) * 60))


async def close_run(token: str, task_id: str = "") -> None:
    """Cancels the token, and with `task_id` (the task is over) every token of that task."""
    async with session_scope() as session:
        db = await session.connection()
        ended = await _hashes(session, token, task_id)
        await db.execute(sa.delete(_runs).where(_runs.c.token_hash.in_(ended)))
        await db.execute(sa.delete(_calls).where(_calls.c.token_hash.in_(ended)))


async def take_calls(token: str, task_id: str = "") -> list[dict]:
    """The run's model calls, for its trace. A finished one is given once and then removed."""
    async with session_scope() as session:
        db = await session.connection()
        rows = (await db.execute(sa.select(_calls).where(_calls.c.token_hash.in_(await _hashes(session, token, task_id)))
                                 .order_by(_calls.c.started_at))).mappings().all()
        done = [r["id"] for r in rows if r["finished_at"] is not None]
        if done:
            await db.execute(sa.delete(_calls).where(_calls.c.id.in_(done)))
    calls = []
    for row in rows:
        call = {k: row[k] for k in ("id", "agent", "step", "model", "images", "finished_at", "input_tokens", "output_tokens",
                                    "error")}
        call["seconds"] = round((row["finished_at"] or time.time()) - row["started_at"], 1)
        call.update(json.loads(decrypt_api_key(row["texts"])) if row["texts"] else {})
        calls.append(call)
    return calls


# ---- the endpoint ----


@router.post("/v1/chat/completions")
async def chat_completions(request: Request) -> JSONResponse:
    """One model call of a FlowDesk run, in the form of OpenAI-compatible servers."""
    scheme, _, token = request.headers.get("authorization", "").partition(" ")
    run = await _run_of(token.strip()) if scheme.lower() == "bearer" else None
    if run is None:
        await asyncio.sleep(REFUSED_SECONDS)
        return _error(401, "Model access for this run has ended.", "invalid_token")
    try:
        body = json.loads(await _body(request))
        messages, tools = _checked(body, run)
    except _Refused as refused:
        return _error(refused.status, str(refused), "invalid_request")
    except (ValueError, KeyError, TypeError, AttributeError, NotImplementedError):  # not JSON, or not messages
        return _error(400, "The request is not a chat completion.", "invalid_request")
    if not await _count(run):
        return _error(403, "This run has used all its model calls.", "call_limit")

    call = await _started(request, run, body["messages"])
    llm, selection = None, {}
    try:
        selection = json.loads(decrypt_api_key(run["selection"]))
        llm = await _open_model(run["user_id"], selection,
                                max_tokens=body.get("max_completion_tokens") or body.get("max_tokens"),
                                temperature=body.get("temperature"))
        answer = await _ask(request, llm, messages, tools, body)
    except asyncio.CancelledError:
        await asyncio.shield(_finished(call, error="Stopped."))
        raise
    except GatewayError as error:
        await _finished(call, error=str(error))
        return _error(400, str(error), "model_not_available")
    except _Gone:
        await _finished(call, error="Stopped.")
        return _error(499, "The caller left.", "stopped")
    except Exception as error:  # noqa: BLE001 - whatever the provider's library raises becomes one plain answer
        status, words = _why(error, llm, run, selection)
        logger.warning(f"FlowDesk model gateway: {run['provider']} / {run['model']}: HTTP {status} ({type(error).__name__})")
        await _finished(call, error=words)
        return _error(status, words, "provider_error")
    await _finished(call, answer=answer)
    return JSONResponse(_completion(answer, run["model"]))


class _Refused(ValueError):
    def __init__(self, status: int, words: str):
        super().__init__(words)
        self.status = status


class _Gone(Exception):
    """FlowDesk ended the call: its run was stopped."""


async def _body(request: Request) -> bytes:
    body = bytearray()
    async for chunk in request.stream():
        body += chunk
        if len(body) > MAX_BODY:
            raise _Refused(413, "The request is too large.")
    return bytes(body)


def _checked(body, run: dict) -> tuple[list, list]:
    if not isinstance(body, dict) or not isinstance(body.get("messages"), list) or not body["messages"]:
        raise _Refused(400, "The request is not a chat completion.")
    if body.get("model") not in (run["model"], DEFAULT_MODEL):
        raise _Refused(400, "This run may only use the model it was started with.")
    if body.get("stream"):
        raise _Refused(400, "This gateway does not stream: send the request without stream.")
    tools = body.get("tools") or []
    if not isinstance(tools, list):
        raise _Refused(400, "The request is not a chat completion.")
    # A turn that is only tool calls may leave its content out, which LangChain does not accept.
    return convert_to_messages([{**m, "content": m.get("content") or ""} for m in body["messages"]]), tools


async def _ask(request: Request, llm, messages: list, tools: list, body: dict) -> AIMessage:
    """Calls the model. When FlowDesk ends the call (its run was stopped), the model's work is ended too."""
    model = llm
    if tools:
        takes = inspect.signature(llm.bind_tools).parameters
        extra = {name: body[name] for name in ("tool_choice", "parallel_tool_calls")
                 if name in takes and body.get(name) is not None and body[name] != "auto"}
        model = llm.bind_tools(tools, **extra)
    with _untraced():
        work = asyncio.create_task(model.ainvoke(messages, stop=body.get("stop") or None))
    try:
        async with asyncio.timeout(CALL_SECONDS):
            while not (await asyncio.wait({work}, timeout=1.0))[0]:
                if await request.is_disconnected():
                    raise _Gone
    finally:
        work.cancel()  # nothing, once it is done
    return work.result()


@contextmanager
def _untraced():
    """Keeps this call out of tracing that watches every model call of the process: it would record the screenshots. The
    run's trace gets its calls from the component, without them."""
    from langsmith import tracing_context
    from opentelemetry import context

    quiet = context.set_value("suppress_language_model_instrumentation", True)
    for key in ("suppress_instrumentation", getattr(context, "_SUPPRESS_INSTRUMENTATION_KEY", "suppress_instrumentation")):
        quiet = context.set_value(key, True, quiet)
    before = context.attach(quiet)
    try:
        with tracing_context(enabled=False):
            yield
    finally:
        context.detach(before)


async def _open_model(user_id, selection: dict, max_tokens=None, temperature=None):
    """The chat model, opened with the user's provider settings, as the Agent opens it."""
    options = {}
    for name, option in (selection.get("options") or {}).items():
        value = option.get("value")
        options[name] = await _variable(user_id, str(value)) if option.get("variable") else value
    try:
        asked = {"model": [selection["model"]], "user_id": user_id or None, "max_tokens": max_tokens,
                 "temperature": temperature, **options}
        llm = await asyncio.to_thread(get_llm, **asked)
        agent, provider = selection.get("agent"), str(selection["model"].get("provider"))
        lost = "openai" not in provider.lower() and _goes_to_openai(llm)
        if agent and (lost or not agent["spare"]):
            llm, lost = await asyncio.to_thread(_as_the_agent, llm, agent, asked), False
        if lost:
            settings = await _provider_settings(user_id, provider)
            address = next((value for value in settings.values() if _WEB_ADDRESS.fullmatch(value)), None)
            if address:
                known = {"class": _class_of(llm), "settings": {**_settings(llm), "base_url": address}, "spare": False}
                key = next((value for name, value in settings.items() if name.upper().endswith("KEY")), None)
                if key and not options.get("api_key"):
                    known["settings"]["api_key"] = key  # the one saved with that address
                llm, lost = await asyncio.to_thread(_as_the_agent, llm, known, asked), False
    except (ValueError, ImportError) as error:  # Langflow's own words: a missing key, a provider that is not allowed
        raise GatewayError(str(error)) from error
    if lost:
        raise GatewayError(f"no server address was found for {provider}, so nothing was sent: it would have gone to OpenAI. " + (
            "The FlowDesk component in this flow is an older one, which does not pass on the address the Agent uses: press "
            "Update on it, or delete it and add it again." if selection.get("older") else
            "Set the address in Settings, Model Providers, or connect the component to the Tools of an Agent that uses "
            f"{provider}. " + (f"Its settings here are {', '.join(settings)}: none is a web address." if settings else
                               f"It has no settings here. {await _saved_addresses(user_id)}")))
    llm.cache = False  # a screen that looks the same is a new question, and screenshots stay out of the cache
    return llm


async def _provider_settings(user_id, provider: str) -> dict[str, str]:
    """The provider's settings by name, as saved in Settings, Model Providers. Langflow gives them for the providers on its
    list. For another one they are the user's global variables with the provider's name in theirs, such as VLLM_API_BASE."""
    try:
        from lfx.base.models.unified_models import get_all_variables_for_provider

        settings = dict(await asyncio.to_thread(get_all_variables_for_provider, user_id or None, provider))
    except (ImportError, ValueError, KeyError, TypeError):
        settings = {}
    if _WORDS.findall(provider):
        name = re.sub(r"\W+", "_", provider).strip("_").upper()
        usual = [f"{name}_{each}" for each in ("API_BASE", "BASE_URL", "API_BASE_URL", "ENDPOINT", "API_URL", "URL", "API_KEY")]
        saved = sorted((n for n in await _variable_names(user_id) if _is_about(n, provider)), key=lambda n: ("EMBED" in n.upper(), n))
        # The usual names too: a variable that someone shares with the user is found by its name only.
        for each, value in (await _saved(user_id, [*saved, *usual])).items():
            settings.setdefault(each, value)
    return {key: str(value).strip() for key, value in settings.items()}


def _is_about(name: str, provider: str) -> bool:
    """Whole words only: META_API_BASE is Meta's, METADATA_URL is not."""
    words, mark = [w.upper() for w in _WORDS.findall(name)], "".join(_WORDS.findall(provider)).upper()
    return any("".join(words[i:j]) == mark for i in range(len(words)) for j in range(i + 1, len(words) + 1))


async def _variable_names(user_id) -> list[str]:
    """The names of the user's global variables; none when they cannot be told."""
    try:
        async with session_scope() as session:
            names = await get_variable_service().list_variables(user_id=uuid.UUID(str(user_id)), session=session)
    except Exception as error:  # noqa: BLE001 - an application's own service may refuse in its own way
        logger.warning(f"FlowDesk model gateway: the global variables could not be listed ({type(error).__name__})")
        return []
    return [name for name in names if name]


async def _saved(user_id, names: list[str]) -> dict[str, str]:
    """The user's global variables of these names, those that exist."""
    found = {}
    for name in dict.fromkeys(names):
        try:
            value = str(await _variable(user_id, name) or "").strip()
        except Exception:  # noqa: BLE001, S112 - it is not there, or not for this user
            continue
        if value:
            found[name] = value
    return found


async def _saved_addresses(user_id) -> str:
    """For the message when no address is found: the names, never the values, of the user's variables that hold one."""
    names = await _variable_names(user_id)
    if not names:
        return "This user has no saved global variables."
    places = [name for name, value in (await _saved(user_id, names)).items() if _WEB_ADDRESS.fullmatch(value)]
    return f"Of this user's {len(names)} global variables, " + (
        f"these hold a web address: {', '.join(places[:20])}." if places else "none holds a web address.")


def _class_of(llm) -> str:
    return f"{type(llm).__module__}:{type(llm).__qualname__}"


def _settings(llm) -> dict:
    """What a chat model was made with, by the names its class takes, as far as it can be stored: no clients, no callbacks."""
    settings = {}
    for name in sorted(llm.model_fields_set & set(type(llm).model_fields) - _NOT_SETTINGS):
        value = getattr(llm, name, None)
        value = value.get_secret_value() if hasattr(value, "get_secret_value") else value
        if value is None or value in ("", {}, [], ()):
            continue
        try:
            settings[type(llm).model_fields[name].alias or name] = json.loads(json.dumps(value))
        except (TypeError, ValueError):
            continue
    return settings


def _connection(settings: dict) -> dict:
    return {name: value for name, value in settings.items() if _CONNECTION.search(name)}


def _as_the_agent(llm, agent: dict, asked: dict):
    """`llm`, or when the Agent reaches its model at another address, with another key or other headers: one that does too.
    An application built on Langflow may give its Agent these in a way of its own."""
    wanted = _connection(agent["settings"])
    if _class_of(llm) == agent["class"]:
        found = _connection(_settings(llm))
        if found == wanted:
            return llm
        if "overrides" in inspect.signature(get_llm).parameters:
            try:
                again = get_llm(**asked, overrides={n: v for n, v in wanted.items() if found.get(n) != v})
            except (ValueError, TypeError):
                again = None
            if again is not None and _connection(_settings(again)) == wanted:
                return again
    kind = next((k for k in _chat_models(BaseChatModel) if f"{k.__module__}:{k.__qualname__}" == agent["class"]), None)
    if kind is None:  # in another worker that has not used it yet
        raise GatewayError(f"the Agent's model ({agent['class'].partition(':')[2]}) could not be opened again.")
    settings = {n: v for n, v in agent["settings"].items() if n not in ("streaming", "stream_usage", "disable_streaming")}
    if asked["max_tokens"] and "max_tokens" in kind.model_fields:
        settings[kind.model_fields["max_tokens"].alias or "max_tokens"] = asked["max_tokens"]
    if agent["spare"]:
        settings.update({n: asked["model"][0]["name"] for n in ("model", "model_name", "model_id") if n in settings})
    return kind(**settings)


def _chat_models(kind: type):
    """Every chat model class that is loaded, the newest first."""
    for each in reversed(kind.__subclasses__()):
        yield each
        yield from _chat_models(each)


def _goes_to_openai(llm) -> bool:
    return "://api.openai.com" in str(getattr(getattr(llm, "root_client", None), "base_url", ""))


async def _variable(user_id, name: str) -> str:
    try:
        async with session_scope() as session:
            value = await get_variable_service().get_variable(user_id=uuid.UUID(str(user_id)), name=name, field="",
                                                              session=session)
    except ValueError as error:
        raise GatewayError(f"The global variable {name}, which the Agent uses, was not found.") from error
    return value.get_secret_value() if hasattr(value, "get_secret_value") else value


def _completion(answer: AIMessage, model: str) -> dict:
    calls = [{"id": c.get("id") or f"call_{uuid.uuid4().hex}", "type": "function",
              "function": {"name": c["name"], "arguments": json.dumps(c["args"], ensure_ascii=False)}}
             for c in answer.tool_calls]
    # Arguments that are not JSON go on as they are: FlowDesk tells the model what was wrong with them.
    calls += [{"id": c.get("id") or f"call_{uuid.uuid4().hex}", "type": "function",
               "function": {"name": c.get("name") or "", "arguments": c.get("args") or ""}}
              for c in answer.invalid_tool_calls]
    message = {"role": "assistant", "content": _words(answer.content) or None}
    if calls:
        message["tool_calls"] = calls
    said = answer.response_metadata or {}
    reason = str(said.get("finish_reason") or said.get("stop_reason") or said.get("done_reason") or "").lower()
    finish = ("length" if reason in ("length", "max_tokens") else "tool_calls" if calls
              else "content_filter" if reason in ("content_filter", "safety", "refusal") else "stop")
    usage = answer.usage_metadata or {}
    counts = {"prompt_tokens": usage.get("input_tokens", 0), "completion_tokens": usage.get("output_tokens", 0),
              "total_tokens": usage.get("total_tokens", 0)}
    return {"id": f"chatcmpl-{uuid.uuid4().hex}", "object": "chat.completion", "created": int(time.time()), "model": model,
            "choices": [{"index": 0, "message": message, "finish_reason": finish}], "usage": counts}


def _why(error: Exception, llm, run: dict, selection: dict) -> tuple[int, str]:
    """The status and the words for a failed call. FlowDesk tries again on 429 and 5xx, and not on others."""
    if isinstance(error, TimeoutError):
        return 504, f"The model {run['model']} did not answer in time."
    status = getattr(error, "status_code", None) or getattr(getattr(error, "response", None), "status_code", None)
    body = getattr(error, "body", None)
    words = str((body.get("message") if isinstance(body, dict) else None) or error or type(error).__name__)
    for value in vars(llm).values() if llm is not None else ():
        if hasattr(value, "get_secret_value") and value.get_secret_value():
            words = words.replace(value.get_secret_value(), "[hidden]")
    if status in (401, 403):  # not FlowDesk's token: the provider refused the key kept here
        if any(hasattr(v, "get_secret_value") and v.get_secret_value() == NO_KEY for v in (vars(llm).values() if llm else ())):
            return 400, (f"{run['provider']} asks for a key, and none is set for the user who runs the flow. Set it in "
                         "Settings, Model Providers.")
        key = ("the address and key the Agent itself uses" if selection.get("agent") else
               "the API Key set on the Agent block" if (selection.get("options") or {}).get("api_key") else
               "the key in Settings, Model Providers")
        # Providers like to repeat a part of the key, or its hash: whatever looks like one is left out.
        said = " ".join(_KEY_PART.sub("[hidden]", re.sub(r"<[^>]*>", " ", words)).split())[:200]
        return 400, f"{run['provider']} refused the request (HTTP {status}), which was sent with {key}. It said: {said}"
    return status if isinstance(status, int) and 400 <= status < 600 else 502, words[:500]


def _error(status: int, words: str, code: str) -> JSONResponse:
    return JSONResponse({"error": {"message": words, "type": "flowdesk_gateway", "code": code}}, status_code=status)


# ---- the tables ----


def _hash(token: str) -> str:
    return hashlib.sha256(token.encode()).hexdigest()


def _max_calls() -> int:
    value = os.getenv("FLOWDESK_MODEL_MAX_CALLS", "").strip()
    return int(value) if value.isdigit() and int(value) > 0 else MAX_CALLS


async def _make_tables() -> None:
    global _tables_made  # noqa: PLW0603
    for attempt in (1, 2):
        if _tables_made:
            return
        try:
            async with session_scope() as session:
                await (await session.connection()).run_sync(_metadata.create_all)
            _tables_made = True
        except sa.exc.DBAPIError:  # another worker was making them at the same moment
            if attempt == 2:
                raise


async def _run_of(token: str) -> dict | None:
    if not _TOKEN.fullmatch(token):
        return None
    await _make_tables()
    async with session_scope() as session:
        row = (await (await session.connection()).execute(sa.select(_runs).where(
            _runs.c.token_hash == _hash(token), _runs.c.expires_at > time.time()))).mappings().first()
    return dict(row) if row else None


async def _count(run: dict) -> bool:
    """Counts a call, unless the run has had them all or was closed meanwhile."""
    async with session_scope() as session:
        done = await (await session.connection()).execute(
            sa.update(_runs).where(_runs.c.token_hash == run["token_hash"], _runs.c.calls < _runs.c.max_calls)
            .values(calls=_runs.c.calls + 1))
    return done.rowcount == 1


async def _hashes(session, token: str, task_id: str) -> list[str]:
    """The token's hash and, with `task_id`, those of the same user's tokens for that task."""
    rows = (await (await session.connection()).execute(
        sa.select(_runs.c.token_hash).where(await _same_task(session, token, task_id)))).scalars().all()
    return list({_hash(token), *rows})


async def _same_task(session, token: str, task_id: str):
    mine = _runs.c.token_hash == _hash(token)
    if not task_id:
        return mine
    user = (await (await session.connection()).execute(sa.select(_runs.c.user_id).where(mine))).scalar()
    return sa.or_(mine, sa.and_(_runs.c.task_id == str(task_id)[:100], _runs.c.user_id == user))


async def _started(request: Request, run: dict, messages: list) -> dict:
    call = {"id": uuid.uuid4().hex, "prompt": _readable(messages) if _trace_text() else None}
    agent = _AGENTS.get(request.headers.get("x-flowdesk-agent", ""), "")
    step = re.sub(r"[^\w .,:-]", "", request.headers.get("x-flowdesk-step", ""))[:80]
    images = sum(_is_image(part) for m in messages if isinstance(m, dict) for part in _parts(m.get("content")))
    async with session_scope() as session:
        await (await session.connection()).execute(sa.insert(_calls).values(
            id=call["id"], token_hash=run["token_hash"], agent=agent, step=step, model=run["model"], images=images,
            started_at=time.time(), texts=_kept(call["prompt"])))  # now: the trace writes the prompt before the answer is there
    return call


async def _finished(call: dict, answer: AIMessage | None = None, error: str | None = None) -> None:
    usage = (answer.usage_metadata if answer is not None else None) or {}
    texts = None
    if call["prompt"] is not None:
        reply = _words(answer.content) if answer is not None else ""
        for c in answer.tool_calls if answer is not None else []:
            reply += f"\n{c['name']}({json.dumps(c['args'], ensure_ascii=False)})"
        texts = _kept(call["prompt"], reply.strip()[:MAX_TRACE_TEXT])
    async with session_scope() as session:
        await (await session.connection()).execute(sa.update(_calls).where(_calls.c.id == call["id"]).values(
            finished_at=time.time(), input_tokens=usage.get("input_tokens"), output_tokens=usage.get("output_tokens"),
            error=error[:500] if error else None, texts=texts))


# ---- text for the trace ----


def _trace_text() -> bool:
    return os.getenv("FLOWDESK_TRACE_TEXT", "").strip().lower() == "true"


def _kept(prompt: str | None, reply: str = "") -> str | None:
    """A call's text as it is stored: encrypted, or not at all."""
    return None if prompt is None else encrypt_api_key(json.dumps({"prompt": prompt, "reply": reply}))


def _parts(content) -> list:
    return content if isinstance(content, list) else []


def _is_image(part) -> bool:
    return isinstance(part, dict) and part.get("type") != "text"


def _words(content) -> str:
    if isinstance(content, str):
        return content
    return "".join(p if isinstance(p, str) else str(p.get("text") or "") for p in _parts(content)
                   if isinstance(p, str) or (isinstance(p, dict) and p.get("type") == "text"))


def _readable(messages: list) -> str:
    """The prompt in words, newest last. Every image is left out."""
    lines = []
    for message in messages:
        if not isinstance(message, dict):
            continue
        content = message.get("content")
        words = content if isinstance(content, str) else " ".join(
            "[image omitted]" if _is_image(part) else _words([part]) for part in _parts(content))
        for c in message.get("tool_calls") or []:
            words += f" {(c.get('function') or {}).get('name')}({(c.get('function') or {}).get('arguments')})"
        lines.append(f"{message.get('role')}: {words.strip()}")
    return "\n".join(lines)[-MAX_TRACE_TEXT:]
