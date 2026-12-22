"""FlowDesk's web search as an A2A agent of its own, so an agent (a Langflow or Robility Flow agent) can look things up
on the web through a paired computer, with no search API and no key for one.

Routes (see server.py for the others):
- GET  /flowdesk/a2a/search/.well-known/agent-card.json  The agent card (also at .../agent.json)
- POST /flowdesk/a2a/search                               JSON-RPC: SendMessage and SendStreamingMessage (A2A 1.0),
                                                          message/send and message/stream (0.3)

The same A2A key as the computer's desktop tasks (x-api-key header or bearer token) chooses the computer. The search
runs there, in FlowDesk's own hidden Edge or Chrome: it searches Bing (then DuckDuckGo, then Wikipedia, when one turns
it away), reads the top pages, and the model set on the admin page writes an answer that cites them. Where a search
engine asks to prove it is a person, FlowDesk tries once more and then uses the next engine: nobody is asked.

A search is not a task: it runs beside a computer's desktop task without disturbing it, and its answer comes back as
one Message (text: the answer in Markdown with its sources; data: the query, outcome, answer, sources, engine,
durationSeconds, fromCache and timingSeconds: browser, searching, reading, writing). The message's text is the question; a data part may give `query` instead and
`maxPages` (1 to 5, the pages read). Nothing is stored after the answer is given. FlowDesk's model and key never
appear in A2A messages.
"""

from __future__ import annotations

import logging
import time
import uuid
from collections.abc import AsyncGenerator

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
    TaskNotFoundError,
    UnsupportedOperationError,
)

from . import protocol as p
from .a2a import A2A_PATH, CARD_PATHS, _api_key, _ContextBuilder
from .broker import get_broker
from .config import env, get_config
from .desktop_task import model_problem
from .gateway import WEB_SEARCH, GatewayRefused, hide_tokens_in_logs, model_for
from .settings import current_llm_settings

logger = logging.getLogger("flowdesk_server")

SEARCH_PATH = A2A_PATH + "/search"
MAX_QUERY_LENGTH = 1000
POLL_SECONDS = 2.0
OFFLINE_GRACE_SECONDS = 10.0
"""How long an answer may take to arrive after FlowDesk disconnected or reconnected during the search."""


def wait_seconds() -> float:
    """The longest a search may take (FLOWDESK_SEARCH_WAIT_SECONDS, default 100). FlowDesk itself stops after 75."""
    try:
        return max(5.0, float(env("SEARCH_WAIT_SECONDS") or 100))
    except ValueError:
        return 100.0


def _key(search_id: str) -> str:
    return f"search:{search_id}"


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


# ---- what FlowDesk sends back ------------------------------------------------------------


async def handle_search_result(device, message: dict) -> None:
    """A search's answer from FlowDesk (search.result). A computer may only answer searches sent to it, once."""
    broker = get_broker()
    result = dict(message.get("searchResult") or {})
    search_id = result.get("searchId")
    if not isinstance(search_id, str) or not search_id or await broker.get_task_device(_key(search_id)) != device.id:
        logger.warning("Ignoring the answer to search %s from %s", search_id, device.name)
        return
    if await broker.mark_once(f"search-result:{search_id}"):
        await broker.append_event(_key(search_id), {"type": p.SEARCH_RESULT, "result": result, "at": time.time()})


# ---- the agent card ------------------------------------------------------------------------


def agent_card(url: str):
    scheme = "flowdeskKey"
    return pb.AgentCard(
        name="FlowDesk web search",
        description=(
            "Searches the web from one paired computer and answers with sources. Send the question as text, the way "
            "you would ask a person (for example: who designed the Eiffel Tower, and when was it built?). FlowDesk "
            "searches, reads the top pages, and answers with citations like [1] and a numbered list of sources. Use "
            "it for every question whose answer can change over time (winners, results, news, prices, versions, "
            "schedules, who holds a role), even when you think you know: your own knowledge may be out of date. Quote "
            "its sources when you answer. Searches run "
            "beside the computer's desktop tasks and do not disturb them."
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
            id="web-search",
            name="Search the web",
            description="Answers a question from the web's top results, citing the pages it read.",
            tags=["search", "web", "research"],
            examples=["What is the latest stable version of Python?", "Opening hours of the city library this weekend"],
        )],
    )


async def agent_card_route(request: Request) -> Response:
    base = env("A2A_URL").rstrip("/")
    if base:
        url = base + "/search"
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


class SearchRequestHandler(RequestHandler):
    """Runs each message as a web search on the computer whose key the request carries, and answers with one Message."""

    async def _search(self, params, context) -> "pb.Message":
        broker = get_broker()
        device_id = context.state["flowdesk_device_id"]
        message = params.message
        try:  # first, so that nothing below sees the token
            gateway_llm = model_for(message, WEB_SEARCH, get_config())
        except GatewayRefused as refused:
            gateway_llm, refusal = None, str(refused)
        else:
            refusal = ""
        data: dict = {}
        for part in get_data_parts(message.parts):
            if isinstance(part, dict):
                data.update(part)
        query = "\n".join(t for t in get_text_parts(message.parts) if t).strip()
        if not query and isinstance(data.get("query"), str):
            query = data["query"].strip()
        if not query:
            raise InvalidParamsError(message="Send what to search for as text.")
        if len(query) > MAX_QUERY_LENGTH:
            raise InvalidParamsError(message=f"Keep the search under {MAX_QUERY_LENGTH} characters.")
        pages = data.get("maxPages")
        if pages is not None and (isinstance(pages, bool) or not isinstance(pages, (int, float))
                                  or pages != int(pages) or not 1 <= pages <= 5):
            raise InvalidParamsError(message="maxPages must be a whole number from 1 to 5.")

        def failed(text: str) -> "pb.Message":
            return _answer(message, text, {"query": query, "outcome": p.SEARCH_FAILED, "answer": text, "sources": []})

        if refusal:
            return failed(refusal)

        from .server import get_device_store

        status = (await broker.list_statuses()).get(device_id)
        device = get_device_store().get(device_id)
        name = (status or {}).get("name") or (device.name if device else device_id)
        if status is None:
            return failed(f"FlowDesk on {name} is not connected, so it cannot search the web right now. Start FlowDesk "
                          "on that computer (it runs in the system tray), then try again.")
        if p.FEATURE_WEB_SEARCH not in (status.get("features") or []):
            return failed(f"FlowDesk on {name} is a version that cannot search the web. Update FlowDesk on that "
                          "computer, then try again.")

        search_id = uuid.uuid4().hex
        request = {"searchId": search_id, "query": query}
        if gateway_llm is not None:
            request["llm"] = gateway_llm  # the caller's model for this search, and no other
        elif model_problem(llm := current_llm_settings(get_config())) is None:
            request["llm"] = llm  # without one, FlowDesk lists what it found instead of writing an answer
        if pages is not None:
            request["maxPages"] = int(pages)
        await broker.set_task_device(_key(search_id), device_id)
        sent_at = time.time()
        if not await broker.send_to_device(device_id, {"type": p.SEARCH_START, "search": request}):
            return failed(f"FlowDesk on {name} went offline before the search could start. Try again once it is back.")
        logger.info("Web search %s sent to %s", search_id, name)

        deadline = time.monotonic() + wait_seconds()
        gone_since: float | None = None
        while True:
            events = await broker.wait_events(_key(search_id), 0, timeout=POLL_SECONDS)
            if events:
                return self._result(message, query, events[0].get("result") or {})
            now = (await broker.list_statuses()).get(device_id)
            # FlowDesk drops a search when it disconnects: give a late answer a moment, then say so.
            gone = now is None or (now.get("connectedAt") or 0) > sent_at
            gone_since = (gone_since or time.monotonic()) if gone else None
            if gone_since and time.monotonic() - gone_since > OFFLINE_GRACE_SECONDS:
                return failed(f"FlowDesk on {name} disconnected during the search. Try again once it is back.")
            if time.monotonic() > deadline:
                return failed(f"FlowDesk on {name} did not answer the search within {int(wait_seconds())} seconds.")

    @staticmethod
    def _result(message, query: str, result: dict) -> "pb.Message":
        outcome = result.get("outcome") or p.SEARCH_FAILED
        answer = str(result.get("answer") or "The search did not give an answer.")
        sources = [{k: s.get(k) for k in ("number", "title", "url", "snippet", "read") if s.get(k) is not None}
                   for s in result.get("sources") or [] if isinstance(s, dict)]
        timing = result.get("timing") if isinstance(result.get("timing"), dict) else {}
        timing = {k: _seconds(timing.get(k)) for k in ("browser", "searching", "reading", "writing")
                  if _seconds(timing.get(k)) is not None}
        data = {"query": query, "outcome": outcome, "answer": answer, "sources": sources,
                "engine": result.get("engine"), "durationSeconds": _seconds(result.get("duration")),
                "fromCache": bool(result.get("fromCache")), "timingSeconds": timing or None}
        return _answer(message, answer, {k: v for k, v in data.items() if v is not None})

    async def on_message_send(self, params, context):
        return await self._search(params, context)

    async def on_message_send_stream(self, params, context) -> AsyncGenerator:
        yield await self._search(params, context)

    async def on_subscribe_to_task(self, params, context) -> AsyncGenerator:
        raise TaskNotFoundError(message="A search is answered in one message and is not a task.")
        yield  # pragma: no cover - makes this a generator

    async def on_get_task(self, params, context):
        raise TaskNotFoundError(message="A search is answered in one message and is not a task.")

    async def on_cancel_task(self, params, context):
        raise TaskNotFoundError(message="A search is answered in one message and is not a task.")

    async def on_list_tasks(self, params, context):
        raise UnsupportedOperationError(message="Searches are not tasks.")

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
        _dispatcher = JsonRpcDispatcher(request_handler=SearchRequestHandler(), context_builder=_ContextBuilder(),
                                        enable_v0_3_compat=True)
    return _dispatcher


async def search_route(request: Request) -> Response:
    from .server import get_device_store

    device = get_device_store().find_by_a2a_key(_api_key(request))
    if device is None:
        return JSONResponse({"jsonrpc": "2.0", "id": None, "error": {
            "code": -32600, "message": "Send this computer's A2A key from the FlowDesk admin page in the x-api-key header "
                                       "(or as a bearer token)."}}, status_code=401, headers={"WWW-Authenticate": "Bearer"})
    request.scope["flowdesk.device_id"] = device.id
    return await _get_dispatcher().handle_requests(request)


routes = [
    Route(SEARCH_PATH, search_route, methods=["POST"]),
    *[Route(SEARCH_PATH + path, agent_card_route, methods=["GET"]) for path in CARD_PATHS],
]
