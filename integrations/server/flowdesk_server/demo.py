"""The demo page (/flowdesk/demo/): a page of its own to show FlowDesk without Langflow, Robility Flow or any other
application in front of it. Type a task, a question or pick a web routine, and see FlowDesk do it on the paired
computer, live: its steps and screenshots, its questions (answered on the page), and its result.

It is an A2A client like any other: it calls this server's own A2A agents (/flowdesk/a2a, /flowdesk/a2a/search,
/flowdesk/a2a/routines) with the computer's A2A key, which the person types on the page. The key stays in that browser
tab (sessionStorage) and goes only to this server. The page needs no admin token and holds no other secret.

Routes (see server.py for the others):
- GET /flowdesk/demo/            The page (FLOWDESK_DEMO_PAGE=false turns it off)
- GET /flowdesk/demo/demo.js     Its script
- GET /flowdesk/demo/computer    The computer the A2A key belongs to: its name, whether FlowDesk is connected, what it
                                 can do, its approved web routines, and the link to watch it live (x-api-key header)
"""

from __future__ import annotations

from pathlib import Path

from starlette.requests import Request
from starlette.responses import JSONResponse, RedirectResponse, Response
from starlette.routing import Route

from .a2a import _api_key
from .broker import get_broker
from .config import env, get_config
from .screenshots import signed_query

_STATIC = Path(__file__).parent / "static"
_HEADERS = {
    "Cache-Control": "no-store",
    "Content-Security-Policy": "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; "
                               "img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
    "X-Content-Type-Options": "nosniff",
    "Referrer-Policy": "no-referrer",
}


def enabled() -> bool:
    return (env("DEMO_PAGE") or "true").strip().lower() not in ("0", "false", "no", "off")


def _off() -> Response:
    return JSONResponse({"error": "The demo page is turned off on this server (FLOWDESK_DEMO_PAGE)."}, 404)


async def demo_page(request: Request) -> Response:
    if not enabled():
        return _off()
    if not request.url.path.endswith("/"):
        return RedirectResponse("demo/", status_code=307)  # relative, so it also works behind a path prefix
    return Response((_STATIC / "demo.html").read_bytes(), media_type="text/html; charset=utf-8", headers=_HEADERS)


async def demo_script(request: Request) -> Response:
    if not enabled():
        return _off()
    return Response((_STATIC / "demo.js").read_bytes(), media_type="text/javascript; charset=utf-8", headers=_HEADERS)


async def demo_computer(request: Request) -> Response:
    if not enabled():
        return _off()
    from .routines import get_routine_store
    from .server import get_device_store

    device = get_device_store().find_by_a2a_key(_api_key(request))
    if device is None:
        return JSONResponse({"error": "That A2A key is not right. Copy the computer's A2A key from the FlowDesk admin "
                                      "page (Computers, A2A key)."}, 401, headers={"Cache-Control": "no-store"})
    status = (await get_broker().list_statuses()).get(device.id) or {}
    routines = [{"name": r.name, "description": r.description, "inputs": r.inputs}
                for r in get_routine_store().list() if r.approved]
    return JSONResponse({
        "name": device.name,
        "online": bool(status),
        "machineName": status.get("machineName"),
        "state": status.get("state"),
        "features": status.get("features") or [],
        "routines": routines,
        # Relative to /flowdesk/, as the page is served by this server whatever FLOWDESK_PUBLIC_URL says.
        "watch": f"computers/{device.id}/watch?{signed_query(get_config(), 'watch:' + device.id)}",
    }, headers={"Cache-Control": "no-store"})


routes = [
    Route("/flowdesk/demo", demo_page, methods=["GET"]),
    Route("/flowdesk/demo/", demo_page, methods=["GET"]),
    Route("/flowdesk/demo/demo.js", demo_script, methods=["GET"]),
    Route("/flowdesk/demo/computer", demo_computer, methods=["GET"]),
]
