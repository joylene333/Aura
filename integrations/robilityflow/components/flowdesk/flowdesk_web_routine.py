"""FlowDesk Web Routine: web work on one paired computer, said in plain words, such as "open this page, choose a
category, search, and download every PDF in the list". The first time, FlowDesk does it with its model in its own
hidden browser on the computer and keeps the steps that worked; after that, the same request (with the same or other
values) runs those steps without the model.

It talks to the FlowDesk server's web routine agent at /flowdesk/a2a/routines with the computer's A2A key and follows
the run as a stream: each step shows in the component's logs as it happens. Stopping the flow stops the run.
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

FILE_COLUMNS = ("name", "status", "url", "bytes", "title", "error")
LINK_COLUMNS = ("title", "url")

MINUTE = 60.0
"""Seconds in a minute of Time Limit."""


class FlowDeskWebRoutineComponent(Component):
    display_name = "FlowDesk Web Routine"
    description = (
        "Does web work on a paired computer, said in plain words with the web address: open a page, choose or type "
        "values, search, collect the links of a list, download its files. The first time FlowDesk works it out with "
        "its model; the same request later runs the learned steps without the model. Returns what happened, the "
        "files saved and the links collected."
    )
    documentation = "https://github.com/joylene333/Aura/blob/main/docs/ROBILITYFLOW-COMPONENTS.md"
    icon = "route"
    name = "FlowDeskWebRoutine"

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
            name="request",
            display_name="Request",
            info="What to do, in plain words, with the web address. For example: Open https://example.org/documents, "
               + "choose Reports as the category, click Search and download the PDF files.",
            tool_mode=True,
            required=True,
        ),
        MessageTextInput(
            name="folder",
            display_name="Folder",
            info="Optional: a folder inside the computer's download folder for the files.",
            advanced=True,
        ),
        IntInput(
            name="time_limit",
            display_name="Time Limit (minutes)",
            info="How long to wait for the run. When it runs out, the run is stopped on the computer.",
            value=30,
            advanced=True,
        ),
    ]

    outputs = [
        Output(display_name="Result", name="result", method="flowdesk_web_routine"),
        Output(display_name="Files", name="files", method="routine_files", tool_mode=False),
        Output(display_name="Links", name="links", method="routine_links", tool_mode=False),
        Output(display_name="Steps", name="steps", method="routine_steps", tool_mode=False),
    ]

    async def flowdesk_web_routine(self) -> Message:
        outcome = await self._outcome()
        self.status = outcome["data"].get("outcome") or ""
        return Message(text=outcome["text"])

    async def routine_files(self) -> DataFrame:
        files = (await self._outcome())["data"].get("files") or []
        rows = [{k: f.get(k) for k in FILE_COLUMNS} for f in files if isinstance(f, dict)]
        return DataFrame(rows or [dict.fromkeys(FILE_COLUMNS)])

    async def routine_links(self) -> DataFrame:
        links = (await self._outcome())["data"].get("links") or []
        rows = [{k: link.get(k) for k in LINK_COLUMNS} for link in links if isinstance(link, dict)]
        return DataFrame(rows or [dict.fromkeys(LINK_COLUMNS)])

    async def routine_steps(self) -> DataFrame:
        outcome = await self._outcome()
        lines = outcome["data"].get("log") or outcome["progress"]
        return DataFrame([{"step": i, "text": str(line)} for i, line in enumerate(lines, 1)] or [{"step": None, "text": ""}])

    async def _outcome(self) -> dict:
        """Runs the request once, for whichever outputs are used."""
        if getattr(self, "_flowdesk_outcome", None) is None:
            self._flowdesk_outcome = await self._run()
        return self._flowdesk_outcome

    async def _run(self) -> dict:
        request = (self.request or "").strip()
        if not request:
            raise FlowDeskError("Say what FlowDesk should do, and on which web address, in Request.")
        url = flowdesk_address(self.server_url, "routines")
        minutes = max(1, int(self.time_limit or 30))
        folder = (self.folder or "").strip()
        body = a2a_request("message/stream", request, {"folder": folder} if folder else None)
        progress: list[str] = []
        found: dict = {"text": "", "data": {}, "state": ""}
        task_id = None

        async def follow() -> None:
            nonlocal task_id
            async with http_client(minutes * MINUTE) as client:
                async for event in a2a_stream(client, url, self.a2a_key, body):
                    task_id = (event.get("id") if event.get("kind") == "task" else event.get("taskId")) or task_id
                    kind, parts = event_parts(event)
                    words = text_of(parts)
                    if kind == "artifact":
                        found.update(text=words, data=data_of(parts))
                    elif kind == "message":  # refused, or a stop: one message and no run
                        found.update(text=words, data=data_of(parts), state="message")
                        return
                    elif kind in FINAL_STATES:
                        found["state"] = kind
                        found["text"] = found["text"] or words
                        return
                    elif words and event.get("kind") == "status-update":
                        progress.append(words)
                        self.log(words, name=f"Step {len(progress)}")

        try:
            await asyncio.wait_for(follow(), timeout=minutes * MINUTE)
        except asyncio.TimeoutError:
            if task_id:
                await asyncio.shield(cancel_task(url, self.a2a_key, task_id))
            text = f"FlowDesk did not finish within {minutes} minutes, so the run was stopped."
            return {"text": text, "data": {"outcome": "failed", "message": text}, "progress": progress}
        except asyncio.CancelledError:
            if task_id:  # the flow was stopped: stop the run on the computer too
                await asyncio.shield(cancel_task(url, self.a2a_key, task_id))
            raise
        if not found["state"]:
            text = "The FlowDesk server ended the run's stream early."
            return {"text": text, "data": {"outcome": "failed", "message": text}, "progress": progress}
        data = found["data"]
        text = found["text"] or str(data.get("message") or f"FlowDesk ended the run: {found['state']}.")
        return {"text": text, "data": data, "progress": progress}
