"""FlowDesk Web Search: searches the web from one paired computer, in FlowDesk's own hidden browser there, and answers
with sources. No search API and no key for one: the computer reads the top pages, and FlowDesk's model writes the
answer with citations.

It asks the FlowDesk server's web search agent at /flowdesk/a2a/search with the computer's A2A key. A search runs
beside the computer's desktop tasks without disturbing them.
"""

from __future__ import annotations

import asyncio
import json
import uuid

import httpx

from lfx.custom.custom_component.component import Component
from lfx.io import IntInput, MessageTextInput, MultilineInput, Output, SecretStrInput
from lfx.schema.dataframe import DataFrame
from lfx.schema.message import Message

# --- FlowDesk A2A client: the same in each FlowDesk component (a component's file must stand alone) ---------------

A2A_PATHS = {"desktop": "/flowdesk/a2a", "search": "/flowdesk/a2a/search", "routines": "/flowdesk/a2a/routines"}
FINAL_STATES = {"completed", "canceled", "failed", "rejected", "input-required", "auth-required"}
CONNECT_SECONDS = 15.0


class FlowDeskError(ValueError):
    """A problem the person can fix, in words for them."""


def flowdesk_address(server: str, agent: str) -> str:
    """The address of one of the FlowDesk server's agents. The server's own address is enough; a pasted agent or agent
    card address (…/flowdesk/a2a/…) works too."""
    server = (server or "").strip()
    if not server:
        raise FlowDeskError("Set FlowDesk Server to the FlowDesk server's address, for example http://localhost:2033.")
    try:
        url = httpx.URL(server)
    except (httpx.InvalidURL, TypeError, ValueError):
        url = None
    if url is None or url.scheme not in ("http", "https") or not url.host:
        raise FlowDeskError("FlowDesk Server must be a web address starting with http:// or https://, for example "
                            "http://localhost:2033.")
    if url.userinfo:
        raise FlowDeskError("Put the computer's A2A key in the A2A Key box, not in the FlowDesk Server address.")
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
        return FlowDeskError(f"There is no FlowDesk agent at {url}. Check FlowDesk Server: it is the FlowDesk server's "
                             "address, for example http://localhost:2033.")
    return FlowDeskError(f"The FlowDesk server answered HTTP {response.status_code}.")


def _unreachable(url: str, error: Exception) -> FlowDeskError:
    if isinstance(error, httpx.TimeoutException):
        return FlowDeskError(f"The FlowDesk server at {url} did not answer in time.")
    return FlowDeskError(f"The FlowDesk server at {url} cannot be reached. Check FlowDesk Server, and that the server "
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

SOURCE_COLUMNS = ("number", "title", "url", "snippet", "read")


class FlowDeskWebSearchComponent(Component):
    display_name = "FlowDesk Web Search"
    description = (
        "Searches the web with FlowDesk on a paired computer and answers with sources. Ask the question as you would ask a person. "
        "Use it for anything that can change over time (results, news, prices, versions, schedules, who holds a "
        "role), even when you think you know: your own knowledge may be out of date. Quote its sources."
    )
    documentation = "https://github.com/joylene333/Aura/blob/main/docs/ROBILITYFLOW-COMPONENTS.md"
    icon = "globe"
    name = "FlowDeskWebSearch"

    inputs = [
        MessageTextInput(
            name="server_url",
            display_name="FlowDesk Server",
            info="The FlowDesk server's address, for example http://localhost:2033. A global variable or environment "
               + "variable named FLOWDESK_SERVER_URL is used by default.",
            value="FLOWDESK_SERVER_URL",
            load_from_db=True,
            required=True,
        ),
        SecretStrInput(
            name="a2a_key",
            display_name="A2A Key",
            info="The computer's A2A key from the FlowDesk admin page. It chooses the computer. Keep it in a global "
               + "variable.",
            required=True,
        ),
        MultilineInput(
            name="question",
            display_name="Question",
            info="What to find out, in plain words.",
            tool_mode=True,
            required=True,
        ),
        IntInput(
            name="max_pages",
            display_name="Pages to Read",
            info="How many of the top pages to read (1 to 5). 0 uses FlowDesk's own choice.",
            value=0,
            advanced=True,
        ),
        IntInput(
            name="time_limit",
            display_name="Time Limit (seconds)",
            info="How long to wait for the answer.",
            value=120,
            advanced=True,
        ),
    ]

    outputs = [
        Output(display_name="Answer", name="answer", method="flowdesk_web_search"),
        Output(display_name="Sources", name="sources", method="search_sources", tool_mode=False),
    ]

    async def flowdesk_web_search(self) -> Message:
        found = await self._found()
        self.status = found.get("outcome") or ""
        return Message(text=found["text"])

    async def search_sources(self) -> DataFrame:
        found = await self._found()
        rows = [{k: s.get(k) for k in SOURCE_COLUMNS} for s in found.get("sources") or [] if isinstance(s, dict)]
        return DataFrame(rows or [dict.fromkeys(SOURCE_COLUMNS)])

    async def _found(self) -> dict:
        """Searches once, for whichever outputs are used."""
        if getattr(self, "_flowdesk_found", None) is None:
            self._flowdesk_found = await self._search()
        return self._flowdesk_found

    async def _search(self) -> dict:
        question = (self.question or "").strip()
        if not question:
            raise FlowDeskError("Say what to search for in Question.")
        url = flowdesk_address(self.server_url, "search")
        seconds = max(10, int(self.time_limit or 120))
        data = {"maxPages": int(self.max_pages)} if self.max_pages else None
        try:
            async with http_client(seconds + 15.0) as client:
                result = await asyncio.wait_for(
                    a2a_call(client, url, self.a2a_key, a2a_request("message/send", question, data)), timeout=seconds)
        except asyncio.TimeoutError:
            return {"outcome": "failed", "text": f"FlowDesk did not answer the search within {seconds} seconds.",
                    "sources": []}
        _, parts = event_parts(result)
        found = data_of(parts)
        text = text_of(parts) or str(found.get("answer") or "The search did not give an answer.")
        self.log(f"{found.get('outcome') or 'answered'}: {len(found.get('sources') or [])} sources", name="FlowDesk")
        return {"outcome": found.get("outcome"), "text": text, "sources": found.get("sources") or []}
