"""FlowDesk Desktop Task: runs a task on one paired Windows, Mac or Linux computer with FlowDesk, which sees the screen
and uses the mouse and keyboard in the computer's applications.

It talks to the FlowDesk server's A2A agent at /flowdesk/a2a with the computer's A2A key, as Langflow's A2A component
does, and follows the task as a stream: each step shows in the component's logs as it happens. Stopping the flow stops
the task on the computer. When FlowDesk asks a question or for an approval, the question is the result: show it to the
person and run the component again with their answer (yes, no, the value asked for, or stop).
"""

from __future__ import annotations

import asyncio
import json
import re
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

STEP_LINE = re.compile(r"^Step (\d+): (.*)$", re.DOTALL)

MINUTE = 60.0
"""Seconds in a minute of Time Limit."""


class FlowDeskDesktopTaskComponent(Component):
    display_name = "FlowDesk Desktop Task"
    description = (
        "Runs a task on a paired Windows, Mac or Linux computer with FlowDesk, which sees the screen and uses the mouse "
        "and keyboard in any installed application (a spreadsheet, an ERP with no API). Give step-by-step "
        "instructions. FlowDesk asks before it saves or submits, and asks when a value is missing: show its question "
        "to the person and run this again with their answer (yes, the value, or stop). One task at a time per computer."
    )
    documentation = "https://github.com/joylene333/Aura/blob/main/docs/ROBILITYFLOW-COMPONENTS.md"
    icon = "monitor"
    name = "FlowDeskDesktopTask"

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
            name="task",
            display_name="Task",
            info="What FlowDesk should do, step by step. To answer a question FlowDesk asked, send the answer (yes, "
               + "the value, or stop). Start with \"new task:\" to replace a task FlowDesk is still on.",
            tool_mode=True,
            required=True,
        ),
        MessageTextInput(
            name="application",
            display_name="Application",
            info="Optional: the application to use, as named on the computer (for example Excel).",
            advanced=True,
        ),
        IntInput(
            name="max_steps",
            display_name="Most Steps",
            info="The most steps the task may take (1 to 500). 0 uses the FlowDesk server's setting.",
            value=0,
            advanced=True,
        ),
        IntInput(
            name="time_limit",
            display_name="Time Limit (minutes)",
            info="How long to wait for the task. When it runs out, the task is stopped on the computer.",
            value=30,
            advanced=True,
        ),
    ]

    outputs = [
        Output(display_name="Result", name="result", method="flowdesk_desktop_task"),
        Output(display_name="Steps", name="steps", method="task_steps", tool_mode=False),
    ]

    async def flowdesk_desktop_task(self) -> Message:
        outcome = await self._outcome()
        self.status = outcome["state"]
        return Message(text=outcome["text"])

    async def task_steps(self) -> DataFrame:
        outcome = await self._outcome()
        return DataFrame(outcome["steps"] or [{"step": None, "text": outcome["text"], "link": ""}])

    async def _outcome(self) -> dict:
        """Runs the task once, for whichever outputs are used."""
        if getattr(self, "_flowdesk_outcome", None) is None:
            self._flowdesk_outcome = await self._run()
        return self._flowdesk_outcome

    def _message_data(self) -> dict:
        data: dict = {}
        if (self.application or "").strip():
            data["application"] = self.application.strip()
        if self.max_steps:
            data["maxSteps"] = int(self.max_steps)
        return data

    async def _run(self) -> dict:
        task = (self.task or "").strip()
        if not task:
            raise FlowDeskError("Say what FlowDesk should do in Task.")
        url = flowdesk_address(self.server_url, "desktop")
        minutes = max(1, int(self.time_limit or 30))
        body = a2a_request("message/stream", task, self._message_data())
        steps: list[dict] = []
        state, text, task_id, extra = "", "", None, ""
        snapshot: tuple | None = None
        notes: list[str] = []

        async def follow() -> None:
            nonlocal state, text, task_id, extra, snapshot
            async with http_client(minutes * MINUTE) as client:
                async for event in a2a_stream(client, url, self.a2a_key, body):
                    task_id = (event.get("id") if event.get("kind") == "task" else event.get("taskId")) or task_id
                    kind, parts = event_parts(event)
                    words = text_of(parts)
                    if kind == "artifact":
                        text, found = words, data_of(parts)
                        if found.get("taskPage"):
                            extra = f"\n\nEvery step, live: {found['taskPage']}"
                        continue
                    if kind == "message":
                        state, text = data_of(parts).get("state") or "message", words
                        return
                    if data_of(parts).get("note"):  # how the server took the message, such as an answer
                        notes.append(words)
                        self.log(words, name="FlowDesk")
                        continue
                    if event.get("kind") == "task" and kind == "input-required":
                        # Where the task stood when this message came: the question it answers, not a new one.
                        snapshot = (kind, words, data_of(parts))
                        continue
                    if kind in FINAL_STATES:
                        state, text = kind, text or words
                        if kind == "input-required" and data_of(parts).get("taskPage"):
                            extra = f"\n\nEvery step, live: {data_of(parts)['taskPage']}"
                        return
                    self._step(steps, words, parts)

        try:
            await asyncio.wait_for(follow(), timeout=minutes * MINUTE)
        except asyncio.TimeoutError:
            if task_id:
                await asyncio.shield(cancel_task(url, self.a2a_key, task_id))
            return {"state": "failed", "steps": steps,
                    "text": f"FlowDesk did not finish within {minutes} minutes, so the task was stopped."}
        except asyncio.CancelledError:
            if task_id:  # the flow was stopped: stop the task on the computer too
                await asyncio.shield(cancel_task(url, self.a2a_key, task_id))
            raise
        if not state and snapshot is not None:  # the stream gave where the task stands, and nothing after
            state, text = snapshot[0], snapshot[1]
            if snapshot[2].get("taskPage"):
                extra = f"\n\nEvery step, live: {snapshot[2]['taskPage']}"
        if not state:
            return {"state": "failed", "steps": steps, "text": "The FlowDesk server ended the task's stream early."}
        text = text or f"FlowDesk ended the task: {state}."
        return {"state": state, "steps": steps, "text": "\n\n".join([*notes, text]) + extra}

    def _step(self, steps: list[dict], words: str, parts: list[dict]) -> None:
        """A step FlowDesk reported: kept for the Steps output and shown in the component's logs as it happens."""
        if not words:
            return
        link = next((str(p.get("file", {}).get("uri") or p.get("url") or "") for p in parts if p.get("kind") == "file"), "")
        if words.startswith("Screenshot: "):
            link = link or words.removeprefix("Screenshot: ").strip()
            row = {"step": steps[-1]["step"] if steps else None, "text": "Screenshot", "link": link}
        else:
            match = STEP_LINE.match(words)
            row = {"step": int(match.group(1)) if match else (steps[-1]["step"] if steps else None),
                   "text": match.group(2) if match else words, "link": link}
            self.log(words, name=f"Step {row['step']}" if row["step"] is not None else "FlowDesk")
        steps.append(row)
