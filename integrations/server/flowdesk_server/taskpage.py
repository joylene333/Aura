"""Live pages for watching FlowDesk work, opened with signed links (see screenshots.py), so they need no sign-in:

- GET /flowdesk/tasks/{task_id}?exp=..&sig=..                One task: what was asked, every step with its screenshot,
                                                             the questions and answers, and the end. Every reply to an
                                                             A2A caller links to it.
- GET /flowdesk/computers/{device_id}/watch?exp=..&sig=..    Whatever task a computer is on, following it to the next.
                                                             The admin page's Watch button opens it.
- GET /flowdesk/computers/{device_id}/preview?exp=..&sig=..  Langflow (FLOWDESK_LANGFLOW_URL) on the left and the watch
                                                             page, as a compact live preview, on the right, with a bar
                                                             between them to drag. Same signature as the watch page.

Each page is the same static page (static/task.html, task.js), which reads `.../data` with the same signature every
two seconds while something can still change. A link opens only the task or computer it was made for, for as long as
screenshots are kept (24 hours).
"""

from __future__ import annotations

import html
from pathlib import Path

from starlette.requests import Request
from starlette.responses import JSONResponse, Response
from starlette.routing import Route

from .broker import get_broker
from .config import get_config, langflow_origin
from .report import TaskReport, in_order, step_title, timeline
from .screenshots import screenshot_path, verify
from .watchdog import dispatched_event

_STATIC = Path(__file__).parent / "static"
_HEADERS = {
    "Cache-Control": "no-store",
    "Content-Security-Policy": "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; "
                               "img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
    "X-Content-Type-Options": "nosniff",
    "Referrer-Policy": "no-referrer",  # the link's signature stays out of other sites' logs
}
_DENIED = ("This link has expired or is not valid. Links to FlowDesk's tasks work for 24 hours; ask the agent for "
           "the task again, or use Watch on the admin page.")


def _allowed(request: Request, scope: str) -> bool:
    return verify(get_config(), scope, request.query_params.get("exp"), request.query_params.get("sig"))


def _page(script: str, *, framed: bool = False) -> Response:
    page = (_STATIC / "task.html").read_text(encoding="utf-8").replace("{{script}}", script)
    headers = dict(_HEADERS)
    if framed:  # the watch page is also the preview inside this server's own Langflow page
        headers["Content-Security-Policy"] = headers["Content-Security-Policy"].replace(
            "frame-ancestors 'none'", "frame-ancestors 'self'")
    return Response(page, media_type="text/html; charset=utf-8", headers=headers)


def _denied() -> Response:
    return Response(_DENIED, status_code=403, media_type="text/plain; charset=utf-8", headers=_HEADERS)


async def task_view(task_id: str) -> dict | None:
    """A task as the page shows it, or None if the server no longer has it."""
    events = await get_broker().read_events(task_id, 0)
    if not events:
        return None
    sent = dispatched_event(events)
    config = get_config()
    report = TaskReport(task_id=task_id, computer=sent.get("computer") or "the computer",
                        instructions=sent.get("message") or "", config=config)
    for _, event in in_order(events):
        report.apply(event)
    items = []
    for item in timeline(events):
        item = {k: v for k, v in item.items() if k not in ("index", "last")}
        if item.get("kind") == "step":
            item["title"] = step_title(item["step"])
        if shot := item.pop("screenshotId", None):
            item["screenshot"] = screenshot_path(config, shot, item.get("at"))
        items.append(item)
    status = report.status
    if report.outcome == "rejected":
        status = "rejected"
    return {"taskId": task_id, "computer": report.computer, "status": status,
            "finished": status in ("succeeded", "failed", "cancelled", "rejected"), "items": items}


async def task_page(request: Request) -> Response:
    task_id = request.path_params["task_id"]
    return _page("../task.js") if _allowed(request, "task:" + task_id) else _denied()


async def task_data(request: Request) -> Response:
    task_id = request.path_params["task_id"]
    if not _allowed(request, "task:" + task_id):
        return _denied()
    task = await task_view(task_id)
    if task is None:
        return JSONResponse({"error": "This task is no longer kept on the server (tasks are kept for 24 hours)."},
                            404, headers=_HEADERS)
    return JSONResponse({"task": task}, headers=_HEADERS)


async def watch_page(request: Request) -> Response:
    device_id = request.path_params["device_id"]
    return _page("../../task.js", framed=True) if _allowed(request, "watch:" + device_id) else _denied()


async def watch_data(request: Request) -> Response:
    device_id = request.path_params["device_id"]
    if not _allowed(request, "watch:" + device_id):
        return _denied()
    from .a2a import _current_key
    from .server import get_device_store

    broker = get_broker()
    status = (await broker.list_statuses()).get(device_id)
    device = get_device_store().get(device_id)
    if device is None:
        return JSONResponse({"error": "This computer is no longer paired."}, 404, headers=_HEADERS)
    task_id = (status or {}).get("currentTaskId") or await broker.get_value(_current_key(device_id))
    task = None
    if task_id and await broker.get_task_device(task_id) == device_id:
        task = await task_view(task_id)
    return JSONResponse({"computer": device.name, "online": status is not None, "watching": True, "task": task},
                        headers=_HEADERS)


async def preview_page(request: Request) -> Response:
    device_id = request.path_params["device_id"]
    if not _allowed(request, "watch:" + device_id):
        return _denied()
    # Langflow keeps people signed in inside the frame only under the host name this page was opened with.
    host = request.url.hostname or ""
    langflow = get_config().langflow_url or f"{request.url.scheme}://{f'[{host}]' if ':' in host else host}:7860"
    origin = langflow_origin(langflow)
    page = ((_STATIC / "preview.html").read_text(encoding="utf-8")
            .replace("{{langflow}}", html.escape(langflow, quote=True)))
    headers = dict(_HEADERS)
    headers["Content-Security-Policy"] = (
        "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; img-src 'self'; "
        f"frame-src 'self' {origin}; base-uri 'none'; form-action 'none'; frame-ancestors 'none'")
    # Langflow keeps its own sign-in cookies and copy buttons inside the frame; nothing else is shared.
    return Response(page, media_type="text/html; charset=utf-8", headers=headers)


def _script(name: str):
    async def serve(request: Request) -> Response:
        return Response((_STATIC / name).read_bytes(), media_type="text/javascript; charset=utf-8", headers=_HEADERS)
    return serve


routes = [
    Route("/flowdesk/task.js", _script("task.js"), methods=["GET"]),
    Route("/flowdesk/preview.js", _script("preview.js"), methods=["GET"]),
    Route("/flowdesk/tasks/{task_id:str}", task_page, methods=["GET"]),
    Route("/flowdesk/tasks/{task_id:str}/data", task_data, methods=["GET"]),
    Route("/flowdesk/computers/{device_id:str}/watch", watch_page, methods=["GET"]),
    Route("/flowdesk/computers/{device_id:str}/watch/data", watch_data, methods=["GET"]),
    Route("/flowdesk/computers/{device_id:str}/preview", preview_page, methods=["GET"]),
]
