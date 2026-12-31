"""Practice tasks: a fixed set of small jobs with made-up data, to see how well FlowDesk works with your model, and whether a
change made it better or worse. The flowdesk-practice command runs them (see practice_cli.py).

A run has a page of its own, at an address nobody can guess, which exists only while the run does. FlowDesk works on it like on
any other page. The server then judges the run itself, by what the page received and what FlowDesk reported, however the
task was sent: by the command, through a flow in RobilityFlow, or typed in its Playground.

Runs are kept in memory, so the command must talk to the server process that sends the tasks.

Routes (see server.py for the others):
- GET    /flowdesk/practice               The tasks there are (admin token)
- POST   /flowdesk/practice               Starts a run: {"task": "mail", "spreadsheet": "Excel", "editor": "Notepad",
                                          "minutes": 15} -> its code and the request to send to FlowDesk (admin token)
- GET    /flowdesk/practice/{code}        How the run goes, and whether its result is right (admin token)
- DELETE /flowdesk/practice/{code}        Ends the run, and stops FlowDesk if it is still working on it (admin token)
- GET    /flowdesk/try/{code}/            The run's page
- POST   /flowdesk/try/{code}/saved       What was saved on the page
- GET    /flowdesk/try/practice.js        The pages' script
"""

from __future__ import annotations

import asyncio
import random
import re
import secrets
import time
from dataclasses import dataclass, field
from pathlib import Path

from starlette.requests import Request
from starlette.responses import JSONResponse, RedirectResponse, Response
from starlette.routing import Route

from . import protocol as p
from .a2a import mark_delivered
from .broker import get_broker
from .config import get_config
from .limits import SMALL_BODY, read_json
from .practice_pages import TASKS, Practice, whole_page
from .screenshots import signed_query
from .watchdog import is_waiting

LASTS_SECONDS = 3 * 3600
STOPS_SECONDS = 15.0
MOST_RUNS = 20
MOST_MINUTES = 120
MOST_SAVED = 20
_STATIC = Path(__file__).parent / "static"
_HEADERS = {
    "Cache-Control": "no-store",
    "Content-Security-Policy": "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; "
                               "base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
    "X-Content-Type-Options": "nosniff",
    "X-Robots-Tag": "noindex",
    "Referrer-Policy": "no-referrer",
}


@dataclass
class _Run:
    practice: Practice
    minutes: float | None = None
    """The most time FlowDesk may take; None leaves it to FlowDesk."""
    started: float = field(default_factory=time.monotonic)
    saved: list[dict] = field(default_factory=list)
    tasks: list[str] = field(default_factory=list)


_runs: dict[str, _Run] = {}


def reset() -> None:
    _runs.clear()


def _live(code: str) -> _Run | None:
    run = _runs.get(code)
    if run is not None and time.monotonic() - run.started > LASTS_SECONDS:
        del _runs[code]
        return None
    return run


def sent(instructions: str, task_id: str) -> dict:
    """A task goes to a computer: notes it when it is a practice run's. Returns what the run changes in the request: how long it may
    take, and that nobody has to approve what is saved on a practice page, where everything is made up."""
    changes: dict = {}
    for code in list(_runs):
        if (run := _live(code)) and all(mark in instructions for mark in run.practice.marks):
            run.tasks.append(task_id)
            if run.practice.page:
                changes["requireApproval"] = False
            if run.minutes:
                changes["timeoutSeconds"] = max(1, round(run.minutes * 60))
    return changes


def _denied(request: Request) -> Response | None:
    from .server import _admin

    return _admin(request)


async def list_tasks(request: Request) -> Response:
    if (denied := _denied(request)) is not None:
        return denied
    return JSONResponse({"tasks": [{"name": name, "about": about} for name, (about, _) in TASKS.items()]})


async def start_run(request: Request) -> Response:
    if (denied := _denied(request)) is not None:
        return denied
    asked = await read_json(request, SMALL_BODY)
    asked = asked if isinstance(asked, dict) else {}
    name = asked.get("task")
    if not isinstance(name, str) or name not in TASKS:
        return JSONResponse({"error": f"Choose a practice task: {', '.join(TASKS)}."}, 400)
    apps = {}
    for key, usual in (("spreadsheet", "Excel"), ("editor", "Notepad")):
        value = asked.get(key) or usual
        if not isinstance(value, str) or not re.fullmatch(r"[\w .+&-]{1,60}", value):
            return JSONResponse({"error": f"\"{key}\" must be an application's name."}, 400)
        apps[key] = value
    minutes = asked.get("minutes")
    if minutes is not None and not (type(minutes) in (int, float) and 0 < minutes <= MOST_MINUTES):
        return JSONResponse({"error": f"\"minutes\" must be a number, at most {MOST_MINUTES}."}, 400)
    for code in list(_runs):
        _live(code)
    while len(_runs) >= MOST_RUNS:
        del _runs[next(iter(_runs))]
    code = secrets.token_hex(6)
    # The address the computer itself connects to: another one might not be open to it.
    address = f"{get_config().socket_url().replace('ws', 'http', 1)}/flowdesk/try/{code}/"
    practice = TASKS[name][1](random.Random(secrets.randbits(64)), address, apps)
    _runs[code] = _Run(practice, minutes)
    return JSONResponse({"code": code, "task": name, "request": practice.request}, 201)


def _seconds(duration) -> float | None:
    """A .NET time span ("00:01:29.5") in seconds."""
    if found := re.fullmatch(r"(?:(\d+)\.)?(\d+):(\d+):(\d+(?:\.\d+)?)", str(duration or "")):
        days, hours, minutes, seconds = found.groups()
        return int(days or 0) * 86400 + int(hours) * 3600 + int(minutes) * 60 + float(seconds)
    return None


async def _state(run: _Run) -> dict:
    """{"state": "waiting" (no task came yet) | "working" | "asking" | "finished", ...}"""
    if not run.tasks:
        return {"state": "waiting"}
    broker = get_broker()
    events = [await broker.read_events(task, 0) for task in run.tasks]
    results = [next((e.get("result") or {} for e in each if e.get("type") == p.RESULT), None) for each in events]
    lost = next((e.get("message") or "" for e in events[-1] if e.get("type") == "error"), None)
    done = [r for r in results if r is not None]
    seconds = [s for r in done if (s := _seconds(r.get("duration"))) is not None]
    tokens = [r.get("inputTokens") for r in done if r.get("inputTokens") is not None]
    state = {
        "steps": sum(r.get("stepsTaken") or 0 for r in done),
        "seconds": round(sum(seconds), 1) if seconds else None,
        "inputTokens": sum(tokens) if tokens else None,
        "tries": len(run.tasks),  # an Agent may have sent it more than once
        "link": f"/flowdesk/tasks/{run.tasks[-1]}?{signed_query(get_config(), 'task:' + run.tasks[-1])}",
    }
    if results[-1] is None and lost is None:
        if is_waiting(events[-1]):
            return {**state, "state": "asking", "question": (events[-1][-1].get("request") or {}).get("prompt") or ""}
        return {**state, "state": "working"}
    report = "\n".join(r.get("summary") or "" for r in done)
    outcome = (results[-1] or {}).get("outcome") or "failed"
    problem = run.practice.judge(run.saved, report)
    if problem and outcome != "succeeded":
        problem = f"FlowDesk did not finish ({outcome}): {lost or (results[-1] or {}).get('summary') or 'no reason given'}"
    return {**state, "state": "finished", "right": not problem, "problem": problem, "saidDone": outcome == "succeeded", "report": report}


async def run_state(request: Request) -> Response:
    if (denied := _denied(request)) is not None:
        return denied
    if (run := _live(request.path_params["code"])) is None:
        return JSONResponse({"error": "There is no such practice run, or it is over."}, 404)
    return JSONResponse(await _state(run), headers={"Cache-Control": "no-store"})


async def end_run(request: Request) -> Response:
    if (denied := _denied(request)) is not None:
        return denied
    run = _runs.pop(request.path_params["code"], None)
    if run is None:
        return JSONResponse({"error": "There is no such practice run, or it is over."}, 404)
    broker = get_broker()
    for task in run.tasks:
        await mark_delivered(broker, task)
    if run.tasks and (await _state(run))["state"] != "finished":
        if device := await broker.get_task_device(run.tasks[-1]):
            await broker.send_to_device(device, {"type": p.CANCEL, "taskId": run.tasks[-1]})
            deadline = time.monotonic() + STOPS_SECONDS  # so that the next task finds the computer free
            while time.monotonic() < deadline:
                if ((await broker.list_statuses()).get(device) or {}).get("currentTaskId") != run.tasks[-1]:
                    break
                await asyncio.sleep(0.2)
    return Response(status_code=204)


# ---- the pages: open to anyone who has the run's address, while the run lasts --------------


async def page(request: Request) -> Response:
    if not request.url.path.endswith("/"):
        return RedirectResponse(request.path_params["code"] + "/", status_code=307)  # relative: right behind a path prefix too
    run = _live(request.path_params["code"])
    if run is None or not run.practice.page:
        return Response("This practice page is no longer in use.", 404, media_type="text/plain", headers=_HEADERS)
    return Response(whole_page(run.practice), media_type="text/html; charset=utf-8", headers=_HEADERS)


async def save(request: Request) -> Response:
    run = _live(request.path_params["code"])
    if run is None:
        return JSONResponse({"error": "This practice page is no longer in use."}, 404)
    values = await read_json(request, SMALL_BODY)
    if not isinstance(values, dict):
        return JSONResponse({"error": "Not understood."}, 400)
    if len(run.saved) < MOST_SAVED:
        run.saved.append(values)
    return JSONResponse({"saved": True})


async def script(request: Request) -> Response:
    return Response((_STATIC / "practice.js").read_bytes(), media_type="text/javascript; charset=utf-8", headers=_HEADERS)


routes = [
    Route("/flowdesk/practice", list_tasks, methods=["GET"]),
    Route("/flowdesk/practice", start_run, methods=["POST"]),
    Route("/flowdesk/practice/{code:str}", run_state, methods=["GET"]),
    Route("/flowdesk/practice/{code:str}", end_run, methods=["DELETE"]),
    Route("/flowdesk/try/practice.js", script, methods=["GET"]),
    Route("/flowdesk/try/{code:str}", page, methods=["GET"]),
    Route("/flowdesk/try/{code:str}/", page, methods=["GET"]),
    Route("/flowdesk/try/{code:str}/saved", save, methods=["POST"]),
]
