"""HTTP and WebSocket routes for the LangGraph server. Point langgraph.json at them:

    "http": {"app": "flowdesk_langgraph.server:app"}

or, if you already have a custom app, add them to it with `include_flowdesk_routes(app)`.

Routes
- GET  /flowdesk/                          The admin page: pair computers, set FlowDesk's model.
- WS   /flowdesk/ws                        FlowDesk connects here with its device token.
- GET  /flowdesk/screenshots/{id}          Signed screenshot links used in the chat.
- GET  /flowdesk/devices                   Paired computers and who is online (admin token)
- POST /flowdesk/devices {name, owner}     Pair a computer, returns its key (admin token)
- DELETE /flowdesk/devices/{id}            Unpair a computer (admin token)
- POST/DELETE /flowdesk/devices/{id}/a2a-key  Create (or replace) / delete the key A2A clients use for it (admin token)
- GET  /flowdesk/a2a/.well-known/agent-card.json  The A2A agent card
- POST /flowdesk/a2a                       A2A (JSON-RPC), with a computer's A2A key: see a2a.py
- PUT /flowdesk/devices/{id}/applications  Names people use for its applications, or program paths (admin token)
- GET/PUT/DELETE /flowdesk/llm             The model FlowDesk uses, never the key (admin token)
- WS /aura/ws, GET /aura/                  The addresses from before the rename to FlowDesk, still served
"""

from __future__ import annotations

import asyncio
import base64
import binascii
import hmac
import json
import logging
import time
import uuid
from pathlib import Path

from starlette.applications import Starlette
from starlette.middleware import Middleware
from starlette.requests import Request
from starlette.responses import JSONResponse, RedirectResponse, Response
from starlette.routing import Route, WebSocketRoute
from starlette.websockets import WebSocket, WebSocketDisconnect

from . import protocol as p
from .a2a import routes as a2a_routes
from .broker import get_broker
from .config import get_config
from .devices import Device, DeviceStore, pairing_key, validate_app_names
from . import settings as llm_settings
from .watchdog import watch_device

logger = logging.getLogger("flowdesk_langgraph")

MAX_SCREENSHOT_BYTES = 5 * 1024 * 1024
_store: DeviceStore | None = None


def get_device_store() -> DeviceStore:
    global _store
    if _store is None:
        _store = DeviceStore(get_config().device_store_path)
    return _store


def set_device_store(store: DeviceStore | None) -> None:
    global _store
    _store = store


def _bearer(headers) -> str | None:
    auth = headers.get("authorization", "")
    return auth[7:].strip() if auth.lower().startswith("bearer ") else None


# ---- the computer's connection -------------------------------------------------------------


async def device_socket(websocket: WebSocket) -> None:
    device = get_device_store().find_by_token(_bearer(websocket.headers))
    if device is None:
        # Closing before accepting answers the handshake with HTTP 403; FlowDesk then stops retrying.
        await websocket.close(code=1008)
        return

    await websocket.accept()
    broker = get_broker()
    machine = websocket.query_params.get("machine", "")

    async def deliver(message: dict) -> None:
        if message.get("type") == p.SERVER_CLOSE:
            await websocket.close(code=int(message.get("code", 4401)))
            return
        await websocket.send_text(json.dumps(message))

    await broker.attach_device(device.id, deliver)
    logger.info("FlowDesk connected: %s (%s)", device.name, machine)
    # Stops FlowDesk's task when the chat that asked for it has stopped or moved on.
    watcher = asyncio.create_task(watch_device(broker, device.id))
    try:
        while True:
            text = await websocket.receive_text()
            try:
                message = json.loads(text)
            except json.JSONDecodeError:
                continue
            await handle_device_message(device, machine, message)
    except WebSocketDisconnect:
        pass
    finally:
        watcher.cancel()
        await broker.detach_device(device.id, deliver)
        logger.info("FlowDesk disconnected: %s", device.name)


async def handle_device_message(device: Device, machine: str, message: dict) -> None:
    broker = get_broker()
    kind = message.get("type")

    if kind in (p.HELLO, p.STATUS):
        status = dict(message.get("status") or {})
        status.update({"deviceId": device.id, "name": device.name, "owner": device.owner})
        status.setdefault("machineName", machine)
        # When this connection began, by the server's clock: FlowDesk says hello on every (re)connect. A task sent
        # before then that FlowDesk no longer reports as current was lost (FlowDesk restarted, or never got it).
        previous = None if kind == p.HELLO else (await broker.list_statuses()).get(device.id)
        status["connectedAt"] = (previous or {}).get("connectedAt") or time.time()
        await broker.set_status(device.id, status)
        return

    payload_key = {p.PROGRESS: "progress", p.INPUT_REQUEST: "request", p.RESULT: "result"}.get(kind)
    if payload_key is None:
        return
    payload = dict(message.get(payload_key) or {})
    task_id = payload.get("taskId")

    # A computer may only report on tasks that were sent to it.
    if not task_id or await broker.get_task_device(task_id) != device.id:
        logger.warning("Ignoring %s for task %s from %s", kind, task_id, device.name)
        return

    if kind == p.INPUT_REQUEST and not await broker.mark_once(f"request:{task_id}:{payload.get('requestId')}"):
        return  # sent again after a reconnect
    if kind == p.RESULT and not await broker.mark_once(f"result:{task_id}"):
        return

    screenshot = payload.pop("screenshot", None)
    media_type = payload.pop("screenshotMediaType", None) or "image/jpeg"
    if screenshot:
        try:
            data = base64.b64decode(screenshot, validate=True)
        except (binascii.Error, ValueError):
            data = b""
        if data and len(data) <= MAX_SCREENSHOT_BYTES and media_type in ("image/jpeg", "image/png"):
            blob_id = uuid.uuid4().hex
            await broker.put_blob(blob_id, data, media_type)
            payload["screenshotId"] = blob_id

    await broker.append_event(task_id, {"type": kind, payload_key: payload})


# ---- screenshots ---------------------------------------------------------------------------


async def screenshot(request: Request) -> Response:
    from .screenshots import verify

    blob_id = request.path_params["blob_id"]
    if not verify(get_config(), blob_id, request.query_params.get("exp"), request.query_params.get("sig")):
        return Response(status_code=403)
    blob = await get_broker().get_blob(blob_id)
    if blob is None:
        return Response(status_code=404)
    data, media_type = blob
    return Response(data, media_type=media_type, headers={"Cache-Control": "private, max-age=86400"})


# ---- pairing (admin) -----------------------------------------------------------------------


def _admin(request: Request) -> Response | None:
    token = get_config().admin_token
    if not token:
        return JSONResponse({"error": "Set FLOWDESK_ADMIN_TOKEN to use the pairing API, or pair with the flowdesk-devices CLI."}, 404)
    if not hmac.compare_digest(_bearer(request.headers) or "", token):
        return JSONResponse({"error": "unauthorized"}, 401)
    return None


async def list_devices(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    statuses = await get_broker().list_statuses()
    return JSONResponse([
        {"id": d.id, "name": d.name, "owner": d.owner, "createdAt": d.created_at,
         "online": d.id in statuses, "status": statuses.get(d.id), "appNames": d.app_names,
         "hasA2aKey": bool(d.a2a_key_hash), "a2aKeyCreatedAt": d.a2a_key_created_at or None}
        for d in get_device_store().list()
    ])


async def pair_device(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    try:
        body = await request.json()
    except json.JSONDecodeError:
        body = {}
    name = str(body.get("name") or "").strip()
    if not name:
        return JSONResponse({"error": "name is required"}, 400)
    device, token = get_device_store().pair(name, body.get("owner"))
    return JSONResponse({"id": device.id, "name": device.name, "owner": device.owner,
                         "pairingKey": pairing_key(get_config().socket_url(), token)}, 201)


async def put_app_names(request: Request) -> Response:
    """Sets the names people use for applications on a computer. Each leads to an installed application's name
    or to the full path of a program on that computer. FlowDesk checks a path again before opening it (it must
    exist there, and command shells and system tools are refused), and ignores paths when it may open only
    its listed applications."""
    if (denied := _admin(request)) is not None:
        return denied
    try:
        body = await request.json()
    except json.JSONDecodeError:
        body = None
    names, error = validate_app_names((body or {}).get("names") if isinstance(body, dict) else None)
    if error:
        return JSONResponse({"error": error}, 400)
    device = get_device_store().set_app_names(request.path_params["device_id"], names)
    if device is None:
        return JSONResponse({"error": "not found"}, 404)
    logger.info("Application names for %s: %d", device.name, len(names))
    return JSONResponse({"id": device.id, "appNames": device.app_names})


async def revoke_device(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    device_id = request.path_params["device_id"]
    if not get_device_store().revoke(device_id):
        return JSONResponse({"error": "not found"}, 404)
    # Disconnect it now, wherever it is connected; it then stops retrying.
    await get_broker().send_to_device(device_id, {"type": p.SERVER_CLOSE, "code": 4401})
    return Response(status_code=204)


async def create_a2a_key(request: Request) -> Response:
    """Creates (or replaces) the key A2A clients use to send this computer tasks. Shown once."""
    if (denied := _admin(request)) is not None:
        return denied
    created = get_device_store().create_a2a_key(request.path_params["device_id"])
    if created is None:
        return JSONResponse({"error": "not found"}, 404)
    device, key = created
    logger.info("New A2A key for %s", device.name)
    return JSONResponse({"id": device.id, "a2aKey": key, "a2aKeyCreatedAt": device.a2a_key_created_at},
                        status_code=201, headers={"Cache-Control": "no-store"})


async def delete_a2a_key(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    if not get_device_store().revoke_a2a_key(request.path_params["device_id"]):
        return JSONResponse({"error": "not found"}, 404)
    return Response(status_code=204)


# ---- FlowDesk's model (admin) -------------------------------------------------------------------


async def get_llm(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    config = get_config()
    entered = llm_settings.get_llm_settings()
    return JSONResponse({
        "providers": list(llm_settings.PROVIDERS),
        "entered": entered.public() if entered else None,
        # What tasks use when nothing is entered on the page. Never the key itself.
        "environment": {"provider": config.llm_provider, "model": config.llm_model,
                        "endpoint": config.llm_endpoint or None, "hasKey": bool(config.llm_api_key)},
        # With Redis, several processes share the work, but an entry here lives in one process only.
        "sharedAcrossProcesses": not config.redis_url,
    }, headers={"Cache-Control": "no-store"})


async def put_llm(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    try:
        body = await request.json()
    except json.JSONDecodeError:
        body = None
    if not isinstance(body, dict):
        return JSONResponse({"error": "Send a JSON object."}, 400)
    saved, error = llm_settings.validate(body, llm_settings.get_llm_settings())
    if saved is None:
        return JSONResponse({"error": error}, 400)
    llm_settings.set_llm_settings(saved)
    logger.info("FlowDesk's model set on the admin page: %s (key %s)", saved, "set" if saved.api_key else "none")
    return JSONResponse(saved.public(), headers={"Cache-Control": "no-store"})


async def delete_llm(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    llm_settings.set_llm_settings(None)
    logger.info("FlowDesk's model entered on the admin page was removed; using the environment's")
    return Response(status_code=204)


# ---- the admin page ------------------------------------------------------------------------

_STATIC = Path(__file__).parent / "static"
_PAGE_HEADERS = {
    "Cache-Control": "no-store",
    "Content-Security-Policy": "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; "
                               "img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
    "X-Content-Type-Options": "nosniff",
    "Referrer-Policy": "no-referrer",
}


async def admin_page(request: Request) -> Response:
    if not request.url.path.endswith("/"):
        # Relative, so it also works behind a proxy that adds a path prefix (…/api/flowdesk → …/api/flowdesk/).
        return RedirectResponse("flowdesk/", status_code=307)
    return Response((_STATIC / "admin.html").read_bytes(), media_type="text/html; charset=utf-8", headers=_PAGE_HEADERS)


async def legacy_admin_page(request: Request) -> Response:
    """The admin page's address before the rename (/aura/) moves to /flowdesk/."""
    return RedirectResponse("../flowdesk/" if request.url.path.endswith("/") else "flowdesk/", status_code=308)


async def admin_script(request: Request) -> Response:
    return Response((_STATIC / "admin.js").read_bytes(), media_type="text/javascript; charset=utf-8", headers=_PAGE_HEADERS)


routes = [
    Route("/flowdesk", admin_page, methods=["GET"]),
    Route("/flowdesk/", admin_page, methods=["GET"]),
    Route("/flowdesk/admin.js", admin_script, methods=["GET"]),
    Route("/flowdesk/llm", get_llm, methods=["GET"]),
    Route("/flowdesk/llm", put_llm, methods=["PUT"]),
    Route("/flowdesk/llm", delete_llm, methods=["DELETE"]),
    WebSocketRoute("/flowdesk/ws", device_socket),
    Route("/flowdesk/screenshots/{blob_id:str}", screenshot, methods=["GET"]),
    Route("/flowdesk/devices", list_devices, methods=["GET"]),
    Route("/flowdesk/devices", pair_device, methods=["POST"]),
    Route("/flowdesk/devices/{device_id:str}", revoke_device, methods=["DELETE"]),
    Route("/flowdesk/devices/{device_id:str}/applications", put_app_names, methods=["PUT"]),
    Route("/flowdesk/devices/{device_id:str}/a2a-key", create_a2a_key, methods=["POST"]),
    Route("/flowdesk/devices/{device_id:str}/a2a-key", delete_a2a_key, methods=["DELETE"]),
    *a2a_routes,
    # The addresses from before the product was renamed FlowDesk: computers not yet updated still
    # connect to /aura/ws, and old bookmarks of the admin page are sent on.
    WebSocketRoute("/aura/ws", device_socket),
    Route("/aura", legacy_admin_page, methods=["GET"]),
    Route("/aura/", legacy_admin_page, methods=["GET"]),
]


class AbsoluteUiAssetsMiddleware:
    """LangGraph links generative UI scripts with root-relative paths (/ui/<graph>/entrypoint.js),
    which only load when the chat is served from the same origin as the LangGraph server. This
    makes those links absolute, using FLOWDESK_PUBLIC_URL, so the live card also loads in an Agent Chat
    UI hosted elsewhere (or behind its API passthrough)."""

    def __init__(self, app):
        self.app = app

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http" or scope.get("method") != "POST" or not scope.get("path", "").startswith("/ui/"):
            await self.app(scope, receive, send)
            return

        start: dict | None = None
        body = bytearray()

        async def capture(message):
            nonlocal start
            if message["type"] == "http.response.start":
                start = message
                return
            if message["type"] != "http.response.body":
                await send(message)
                return
            body.extend(message.get("body", b""))
            if message.get("more_body"):
                return
            headers = [(k, v) for k, v in start["headers"] if k.lower() != b"content-length"]
            content_type = dict(start["headers"]).get(b"content-type", b"")
            data = bytes(body)
            if content_type.startswith(b"text/html"):
                base = get_config().public_url.encode()
                data = data.replace(b'src="/ui/', b'src="' + base + b"/ui/").replace(b'href="/ui/', b'href="' + base + b"/ui/")
            await send({**start, "headers": headers + [(b"content-length", str(len(data)).encode())]})
            await send({"type": "http.response.body", "body": data})

        await self.app(scope, receive, capture)


def include_flowdesk_routes(app) -> None:
    """Add FlowDesk's routes (and the UI link fix) to an existing Starlette or FastAPI app."""
    app.router.routes.extend(routes)
    app.add_middleware(AbsoluteUiAssetsMiddleware)


app = Starlette(routes=routes, middleware=[Middleware(AbsoluteUiAssetsMiddleware)])
