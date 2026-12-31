"""The FlowDesk server's HTTP and WebSocket routes. `flowdesk-server` runs `app`; to serve them from an app of your
own instead, add them with `include_flowdesk_routes(app)`.

Routes
- GET  /flowdesk/                          The admin page: pair computers and get their keys (FlowDesk's model is
                                            set in the environment, FLOWDESK_LLM_*).
- GET  /flowdesk/demo/                     A demo page: give FlowDesk tasks with a computer's A2A key: see demo.py
- WS   /flowdesk/ws                        FlowDesk connects here with its device token.
- GET  /flowdesk/screenshots/{id}          Signed screenshot links in FlowDesk's answers
- GET  /flowdesk/tasks/{id}                A task's live page (signed link in FlowDesk's answers): see taskpage.py
- GET  /flowdesk/computers/{id}/watch      A computer's live page (signed link behind the admin page's Watch)
- GET  /flowdesk/computers/{id}/preview    Langflow beside that live page (the admin page's "Langflow + preview")
- GET  /flowdesk/devices                   Paired computers and who is online (admin token, or a menu session)
- POST /flowdesk/devices {name}            Pair a computer, returns its key (admin token, or a menu session)
- DELETE /flowdesk/devices/{id}            Unpair a computer (admin token, or a menu session for its own)
- POST/DELETE /flowdesk/devices/{id}/a2a-key  Create (or replace) / delete the key A2A clients use for it (same)
- POST /flowdesk/embed/links {user, name}  A one-time link to the FlowDesk menu for a user of another application
                                           such as RobilityFlow (admin token, from that application's backend)
- POST /flowdesk/embed/session {code}      Swaps that link's code for a menu session: see embed.py
- GET  /flowdesk/embed/                    The FlowDesk menu page: computers, pairing and A2A keys only
- GET  /flowdesk/agents                    What the agents below are, where they are and which settings they take
                                           (a computer's A2A key): see agents.py
- GET  /flowdesk/a2a/.well-known/agent-card.json  The A2A agent card
- POST /flowdesk/a2a                       A2A (JSON-RPC), with a computer's A2A key: see a2a.py
- GET  /flowdesk/a2a/search/.well-known/agent-card.json  The web search agent's card
- POST /flowdesk/a2a/search                A web search on that computer (A2A, same key): see search.py
- GET  /flowdesk/a2a/routines/.well-known/agent-card.json  The web routines agent's card
- POST /flowdesk/a2a/routines              Web work on that computer in plain words: learned the first time, then
                                           repeated without the model (A2A, same key): see routines.py
- PUT /flowdesk/devices/{id}/applications  Names people use for its applications, or program paths (same)
- GET /flowdesk/settings, PUT /flowdesk/settings  The settings for all computers (read: admin token or a menu session;
                                           change: admin token): see computer_settings.py
- GET/PUT /flowdesk/devices/{id}/settings  A computer's own settings, section by section (admin token, or a menu
                                           session for its own)
- PUT /flowdesk/devices/{id}/download-folder  Where web routines save files on that computer (same)
- GET/PUT/DELETE /flowdesk/llm             The model FlowDesk uses, never the key (admin token)
- GET/PUT/DELETE /flowdesk/llm/vision      The optional vision model, for hard looks, never the key (admin token)
- GET/POST /flowdesk/notes, PUT/DELETE /flowdesk/notes/{id}  Tips about using applications (admin token): see notes.py
- GET /flowdesk/routines, DELETE /flowdesk/routines/{id}, GET /flowdesk/routines/runs/{id}  The learned web tasks,
                                           forgetting one, and a run (admin token): see routines.py
- WS /aura/ws, GET /aura/                  The addresses from before the rename to FlowDesk, still served
"""

from __future__ import annotations

import asyncio
import base64
import binascii
import json
import logging
import threading
import time
import uuid
from pathlib import Path

from starlette.applications import Starlette
from starlette.requests import Request
from starlette.responses import JSONResponse, RedirectResponse, Response
from starlette.routing import Route, WebSocketRoute
from starlette.websockets import WebSocket, WebSocketDisconnect

from . import protocol as p
from .a2a import routes as a2a_routes
from .agents import routes as agents_routes
from .search import handle_search_result, routes as search_routes
from .routines import handle_routine_progress, handle_routine_result, reset_routine_store, routes as routine_routes
from .demo import routes as demo_routes
from .practice import routes as practice_routes
from .taskpage import routes as task_page_routes
from .broker import get_broker
from .config import get_config, mark_page
from .database import Database, DatabaseError
from .devices import Device, DeviceStore, pairing_key, validate_app_names
from . import computer_settings
from . import embed
from .limits import MAX_COMPUTER_NAME, admin_token_problem, one_line, parse_json, read_json
from .notes import AppNoteStore, validate_note
from . import settings as llm_settings
from .screenshots import preview_page_url, watch_page_url
from .watchdog import watch_device

logger = logging.getLogger("flowdesk_server")

MAX_SCREENSHOT_BYTES = 5 * 1024 * 1024
_store: DeviceStore | None = None


_store_lock = threading.Lock()


def get_device_store() -> DeviceStore:
    """The paired computers. The first call opens the database (flowdesk-server makes it before it starts serving)."""
    global _store
    with _store_lock:
        if _store is None:
            store = DeviceStore(Database.from_settings(get_config().device_store_path))
            store.database.watch()
            _store = store
        return _store


def set_device_store(store: DeviceStore | None) -> None:
    global _store, _notes, _defaults
    _store = store
    _notes = None
    _defaults = None
    reset_routine_store()


_defaults: computer_settings.SettingsDefaults | None = None
_defaults_lock = threading.Lock()


def get_settings_defaults() -> computer_settings.SettingsDefaults:
    """The settings for all computers, in the same database as the paired computers."""
    global _defaults
    with _defaults_lock:
        if _defaults is None:
            _defaults = computer_settings.SettingsDefaults(get_device_store().database)
        return _defaults


async def send_settings(device_id: str) -> bool:
    """Sends a computer the settings it should use now, if it is connected and takes them."""
    device = get_device_store().get(device_id)
    if device is None:
        return False
    status = (await get_broker().list_statuses()).get(device_id) or {}
    if p.FEATURE_MANAGED_SETTINGS not in (status.get("features") or []):
        return False
    return await get_broker().send_to_device(device_id, {
        "type": p.SETTINGS_APPLY, "settings": computer_settings.message_for(get_settings_defaults().get(), device)})


_notes: AppNoteStore | None = None
_notes_lock = threading.Lock()


def get_note_store() -> AppNoteStore:
    """The tips about applications, in the same database as the paired computers."""
    global _notes
    with _notes_lock:
        if _notes is None:
            _notes = AppNoteStore(get_device_store().database)
        return _notes


def _bearer(headers) -> str | None:
    auth = headers.get("authorization", "")
    return auth[7:].strip() if auth.lower().startswith("bearer ") else None


# ---- the computer's connection -------------------------------------------------------------


async def device_socket(websocket: WebSocket) -> None:
    try:
        device = await asyncio.to_thread(get_device_store().find_by_token, _bearer(websocket.headers))
    except DatabaseError as error:
        # Not refused, or FlowDesk would stop trying: it may have been paired a moment ago by another program.
        logger.error("A computer that is not known yet cannot be looked up: %s", error)
        await websocket.send_denial_response(Response(status_code=503))
        return
    if device is None:
        # Closing before accepting answers the handshake with HTTP 403; FlowDesk then stops retrying.
        await websocket.close(code=1008)
        return

    await websocket.accept()
    broker = get_broker()
    machine = one_line(websocket.query_params.get("machine", ""), 200)

    async def deliver(message: dict) -> None:
        if message.get("type") == p.SERVER_CLOSE:
            await websocket.close(code=int(message.get("code", 4401)))
            return
        await websocket.send_text(json.dumps(message))

    await broker.attach_device(device.id, deliver)
    logger.info("FlowDesk connected: %s (%s)", device.name, machine)
    # Stops FlowDesk's task if this server no longer knows it (after a restart, for example).
    watcher = asyncio.create_task(watch_device(broker, device.id))
    try:
        while True:
            text = await websocket.receive_text()
            message = parse_json(text)
            if not isinstance(message, dict):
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
        status.update({"deviceId": device.id, "name": device.name})
        status.setdefault("machineName", machine)
        # When this connection began, by the server's clock: FlowDesk says hello on every (re)connect. A task sent
        # before then that FlowDesk no longer reports as current was lost (FlowDesk restarted, or never got it).
        previous = None if kind == p.HELLO else (await broker.list_statuses()).get(device.id)
        status["connectedAt"] = (previous or {}).get("connectedAt") or time.time()
        await broker.set_status(device.id, status)
        if kind == p.HELLO and p.FEATURE_MANAGED_SETTINGS in (status.get("features") or []):
            await _settings_on_connect(device.id, message.get("settings"))
        return

    if kind == p.SEARCH_RESULT:
        await handle_search_result(device, message)
        return

    if kind == p.ROUTINE_RESULT:
        await handle_routine_result(device, message)
        return
    if kind == p.ROUTINE_PROGRESS:
        await handle_routine_progress(device, message)
        return

    payload_key = {p.PROGRESS: "progress", p.INPUT_REQUEST: "request", p.RESULT: "result"}.get(kind)
    if payload_key is None:
        return
    payload = dict(message.get(payload_key) or {})
    task_id = payload.get("taskId")

    # A computer may only report on tasks that were sent to it.
    if not task_id or await broker.get_task_device(task_id) != device.id:
        logger.warning("Ignoring %s for task %r from %s", kind, task_id, device.name)
        return

    if kind == p.INPUT_REQUEST and not await broker.mark_once(f"request:{task_id}:{payload.get('requestId')}"):
        return  # sent again after a reconnect
    if kind == p.RESULT and not await broker.mark_once(f"result:{task_id}"):
        return
    if kind == p.RESULT and payload.get("learnedNotes"):
        # Tips FlowDesk learned wait for a person to approve them on the admin page before any task gets them.
        try:
            added = await asyncio.to_thread(get_note_store().add_learned, device.name, payload.get("learnedNotes"))
        except DatabaseError as error:
            added = 0
            logger.error("Tips from %s could not be saved: %s", device.name, error)
        if added:
            logger.info("FlowDesk on %s saved %d tip(s) about applications; they wait for approval on the admin page", device.name, added)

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

    await broker.append_event(task_id, {"type": kind, payload_key: payload, "at": time.time()})


async def _settings_on_connect(device_id: str, local) -> None:
    """FlowDesk takes its settings from this server. The first time a computer that had settings of its own on the PC
    connects, those settings become its own values here, so nothing it did before changes."""
    store = get_device_store()
    device = store.get(device_id)
    if device is None:
        return
    if device.settings is None:
        own = computer_settings.adopt(local)
        changes: dict = {"settings": own}
        folder, error = computer_settings.validate_download_folder((local or {}).get("routineFolder") if isinstance(local, dict) else "")
        if folder and not error and not device.download_folder:
            changes["download_folder"] = folder
        try:
            await asyncio.to_thread(store.update, device_id, by="the computer, on connecting", **changes)
        except DatabaseError as error:  # taken over the next time it connects
            logger.error("The settings of %s could not be saved: %s", device.name, error)
            return
        if own or len(changes) > 1:
            logger.info("Kept the settings %s had on the computer as its own: %s", device.name,
                        ", ".join(sorted(own)) + (", download folder" if len(changes) > 1 else ""))
    await send_settings(device_id)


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
    status = admin_token_problem(_bearer(request.headers) or "", token, request.client.host if request.client else "")
    if status == 429:
        return JSONResponse({"error": "Too many wrong admin tokens from this address. Wait a minute and try again."}, 429)
    if status:
        return JSONResponse({"error": "unauthorized"}, status)
    return None


def _principal(request: Request) -> tuple[embed.Principal | None, Response | None]:
    """Who may use the computer APIs: the admin token (every computer), or a session from the FlowDesk menu in
    another application such as RobilityFlow (the computers its user paired there): see embed.py."""
    bearer = _bearer(request.headers) or ""
    if embed.is_session_token(bearer):
        principal = embed.session_principal(bearer)
        if principal is None:
            return None, JSONResponse({"error": embed.SESSION_ENDED}, 401)
        return principal, None
    if (denied := _admin(request)) is not None:
        return None, denied
    return embed.Principal(), None


def _owned(principal: embed.Principal, device_id: str) -> bool:
    device = get_device_store().get(device_id)
    return device is not None and principal.may_manage(device.owner)


async def list_devices(request: Request) -> Response:
    principal, denied = _principal(request)
    if denied is not None:
        return denied
    statuses = await get_broker().list_statuses()
    config = get_config()
    devices = []
    for d in get_device_store().list(principal.owner_filter):
        item = {"id": d.id, "name": d.name, "createdAt": d.created_at,
                "online": d.id in statuses, "status": statuses.get(d.id),
                "appNames": computer_settings.own_values(d).get("appNames") or {},
                "downloadFolder": d.download_folder,
                "ownSettings": sorted(sec for sec, keys in computer_settings.SECTIONS.items()
                                      if all(k in computer_settings.own_values(d) for k in keys)),
                "hasA2aKey": bool(d.a2a_key_hash), "a2aKeyCreatedAt": d.a2a_key_created_at or None,
                "watchUrl": watch_page_url(config, d.id)}
        if principal.is_admin:
            item["previewUrl"] = preview_page_url(config, d.id)
            item["owner"] = d.owner
        devices.append(item)
    return JSONResponse(devices)


async def pair_device(request: Request) -> Response:
    principal, denied = _principal(request)
    if denied is not None:
        return denied
    body = await _json_object(request) or {}
    name = one_line(str(body.get("name") or ""), MAX_COMPUTER_NAME + 1)
    if not name:
        return JSONResponse({"error": "name is required"}, 400)
    if len(name) > MAX_COMPUTER_NAME:
        return JSONResponse({"error": f"The name can have at most {MAX_COMPUTER_NAME} characters."}, 400)
    folder, error = computer_settings.validate_download_folder(body.get("downloadFolder"))
    if error:
        return JSONResponse({"error": error}, 400)
    device, token = await asyncio.to_thread(
        get_device_store().pair, name, owner=principal.owner_for_new(), download_folder=folder or "", by=principal.actor)
    return JSONResponse({"id": device.id, "name": device.name,
                         "pairingKey": pairing_key(get_config().socket_url(), token)}, 201)


async def put_app_names(request: Request) -> Response:
    """Sets the names people use for applications on a computer. Each leads to an installed application's name
    or to the full path of a program on that computer. FlowDesk checks a path again before opening it (it must
    exist there, and command shells and system tools are refused), and ignores paths when it may open only
    its listed applications."""
    principal, denied = _principal(request)
    if denied is not None:
        return denied
    if not principal.is_admin and not _owned(principal, request.path_params["device_id"]):
        return JSONResponse({"error": "not found"}, 404)
    body = await read_json(request)
    names, error = validate_app_names((body or {}).get("names") if isinstance(body, dict) else None)
    if error:
        return JSONResponse({"error": error}, 400)
    store = get_device_store()
    device = store.get(request.path_params["device_id"])
    if device is None:
        return JSONResponse({"error": "not found"}, 404)
    own = computer_settings.own_values(device)
    own["appNames"] = names
    device = await asyncio.to_thread(store.update, device.id, by=principal.actor, settings=own, app_names=names)
    logger.info("Application names for %s: %d", device.name, len(names))
    return JSONResponse({"id": device.id, "appNames": names})


def _section_view(defaults: dict, device: Device | None = None) -> dict:
    own = computer_settings.own_values(device) if device is not None else {}
    return {
        "sections": {name: list(keys) for name, keys in computer_settings.SECTIONS.items()},
        "defaults": defaults,
        **({"own": own, "effective": computer_settings.effective(defaults, device),
            "downloadFolder": device.download_folder} if device is not None else {}),
    }


async def get_defaults(request: Request) -> Response:
    """The settings for all computers. A menu session may read them (its computers follow them) but not change them."""
    principal, denied = _principal(request)
    if denied is not None:
        return denied
    return JSONResponse({**_section_view(get_settings_defaults().get()), "canChange": principal.is_admin})


async def put_defaults(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    body = await read_json(request)
    values, error = computer_settings.validate((body or {}).get("settings") if isinstance(body, dict) else None, partial=False)
    if error:
        return JSONResponse({"error": error}, 400)
    saved = await asyncio.to_thread(get_settings_defaults().set, values, by="admin")
    logger.info("Settings for all computers saved")
    sent = 0
    for device in get_device_store().list():
        sent += await send_settings(device.id)
    return JSONResponse({**_section_view(saved), "canChange": True, "sentTo": sent})


def _device_for(request: Request) -> tuple[Device | None, Response | None]:
    """The computer a request is about, if its caller may manage it."""
    principal, denied = _principal(request)
    if denied is not None:
        return None, denied
    request.state.actor = principal.actor
    device = get_device_store().get(request.path_params["device_id"])
    if device is None or not principal.may_manage(device.owner):
        return None, JSONResponse({"error": "not found"}, 404)
    return device, None


async def get_device_settings(request: Request) -> Response:
    device, denied = _device_for(request)
    if denied is not None:
        return denied
    return JSONResponse(_section_view(get_settings_defaults().get(), device))


async def put_device_settings(request: Request) -> Response:
    """Sets a computer's own values for some sections; it follows the settings for all computers in the others."""
    device, denied = _device_for(request)
    if denied is not None:
        return denied
    body = await read_json(request)
    own, error = computer_settings.validate((body or {}).get("own") if isinstance(body, dict) else None, partial=True)
    if error:
        return JSONResponse({"error": error}, 400)
    # The names are kept where versions before these settings read them, too.
    device = await asyncio.to_thread(
        get_device_store().update, device.id, by=request.state.actor, settings=own, app_names=dict(own.get("appNames") or {}))
    logger.info("Settings for %s saved (own values: %s)", device.name, ", ".join(sorted(own)) or "none")
    sent = await send_settings(device.id)
    return JSONResponse({**_section_view(get_settings_defaults().get(), device), "sent": sent})


async def put_download_folder(request: Request) -> Response:
    device, denied = _device_for(request)
    if denied is not None:
        return denied
    body = await read_json(request)
    folder, error = computer_settings.validate_download_folder((body or {}).get("folder") if isinstance(body, dict) else None)
    if error:
        return JSONResponse({"error": error}, 400)
    device = await asyncio.to_thread(get_device_store().update, device.id, by=request.state.actor, download_folder=folder or "")
    logger.info("Download folder for %s: %s", device.name, device.download_folder or "(the computer's Downloads/FlowDesk)")
    sent = await send_settings(device.id)
    return JSONResponse({"id": device.id, "downloadFolder": device.download_folder, "sent": sent})


async def revoke_device(request: Request) -> Response:
    principal, denied = _principal(request)
    if denied is not None:
        return denied
    if not principal.is_admin and not _owned(principal, request.path_params["device_id"]):
        return JSONResponse({"error": "not found"}, 404)
    device_id = request.path_params["device_id"]
    if not await asyncio.to_thread(get_device_store().revoke, device_id, by=principal.actor):
        return JSONResponse({"error": "not found"}, 404)
    # Disconnect it now, wherever it is connected; it then stops retrying.
    await get_broker().send_to_device(device_id, {"type": p.SERVER_CLOSE, "code": 4401})
    return Response(status_code=204)


async def create_a2a_key(request: Request) -> Response:
    """Creates (or replaces) the key A2A clients use to send this computer tasks. Shown once."""
    principal, denied = _principal(request)
    if denied is not None:
        return denied
    if not principal.is_admin and not _owned(principal, request.path_params["device_id"]):
        return JSONResponse({"error": "not found"}, 404)
    created = await asyncio.to_thread(get_device_store().create_a2a_key, request.path_params["device_id"], by=principal.actor)
    if created is None:
        return JSONResponse({"error": "not found"}, 404)
    device, key = created
    logger.info("New A2A key for %s", device.name)
    return JSONResponse({"id": device.id, "a2aKey": key, "a2aKeyCreatedAt": device.a2a_key_created_at},
                        status_code=201, headers={"Cache-Control": "no-store"})


async def delete_a2a_key(request: Request) -> Response:
    principal, denied = _principal(request)
    if denied is not None:
        return denied
    if not principal.is_admin and not _owned(principal, request.path_params["device_id"]):
        return JSONResponse({"error": "not found"}, 404)
    if not await asyncio.to_thread(get_device_store().revoke_a2a_key, request.path_params["device_id"], by=principal.actor):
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
                        "endpoint": config.llm_endpoint or None, "hasKey": bool(config.llm_api_key),
                        "screenMarks": config.screen_marks or "controls", "webPages": config.web_pages or "controls"},
        # With Redis, several processes share the work, but an entry here lives in one process only.
        "sharedAcrossProcesses": not config.redis_url,
    }, headers={"Cache-Control": "no-store"})


async def put_llm(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    body = await _json_object(request)
    if body is None:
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


# ---- the vision model (admin) --------------------------------------------------------------------


async def get_vision(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    entered = llm_settings.get_vision_settings()
    return JSONResponse({"providers": list(llm_settings.PROVIDERS), "entered": entered.public() if entered else None},
                        headers={"Cache-Control": "no-store"})


async def put_vision(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    body = await _json_object(request)
    if body is None:
        return JSONResponse({"error": "Send a JSON object."}, 400)
    saved, error = llm_settings.validate(body, llm_settings.get_vision_settings())
    if saved is None:
        return JSONResponse({"error": error}, 400)
    llm_settings.set_vision_settings(saved)
    logger.info("FlowDesk's vision model set on the admin page: %s (key %s)", saved, "set" if saved.api_key else "none")
    return JSONResponse(saved.public(), headers={"Cache-Control": "no-store"})


async def delete_vision(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    llm_settings.set_vision_settings(None)
    logger.info("FlowDesk's vision model was removed")
    return Response(status_code=204)


# ---- tips about applications (admin) --------------------------------------------------------------


async def _json_object(request: Request) -> dict | None:
    body = await read_json(request)
    return body if isinstance(body, dict) else None


async def list_notes(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    return JSONResponse([n.public() for n in get_note_store().list()], headers={"Cache-Control": "no-store"})


async def add_note(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    body = await _json_object(request)
    if body is None:
        return JSONResponse({"error": "Send a JSON object."}, 400)
    cleaned, error = validate_note(body)
    if cleaned is None:
        return JSONResponse({"error": error}, 400)
    note = await asyncio.to_thread(get_note_store().add, *cleaned, approved=True, source="admin")
    if note is None:
        return JSONResponse({"error": "That tip is already there, or there are too many tips."}, 409)
    return JSONResponse(note.public(), status_code=201)


async def update_note(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    body = await _json_object(request)
    if body is None:
        return JSONResponse({"error": "Send a JSON object."}, 400)
    cleaned, error = validate_note(body)
    if cleaned is None:
        return JSONResponse({"error": error}, 400)
    note = await asyncio.to_thread(get_note_store().update, request.path_params["note_id"], *cleaned,
                                   approved=body.get("approved") is True)
    if note is None:
        return JSONResponse({"error": "not found"}, 404)
    return JSONResponse(note.public())


async def delete_note(request: Request) -> Response:
    if (denied := _admin(request)) is not None:
        return denied
    if not await asyncio.to_thread(get_note_store().delete, request.path_params["note_id"]):
        return JSONResponse({"error": "not found"}, 404)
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
    page = mark_page((_STATIC / "admin.html").read_text(encoding="utf-8"))
    return Response(page, media_type="text/html; charset=utf-8", headers=_PAGE_HEADERS)


async def legacy_admin_page(request: Request) -> Response:
    """The admin page's address before the rename (/aura/) moves to /flowdesk/."""
    return RedirectResponse("../flowdesk/" if request.url.path.endswith("/") else "flowdesk/", status_code=308)


async def admin_script(request: Request) -> Response:
    return Response((_STATIC / "admin.js").read_bytes(), media_type="text/javascript; charset=utf-8", headers=_PAGE_HEADERS)


routes = [
    Route("/flowdesk", admin_page, methods=["GET"]),
    Route("/flowdesk/", admin_page, methods=["GET"]),
    Route("/flowdesk/admin.js", admin_script, methods=["GET"]),
    Route("/flowdesk/embed", embed.menu_page, methods=["GET"]),
    Route("/flowdesk/embed/", embed.menu_page, methods=["GET"]),
    Route("/flowdesk/embed/links", embed.create_link, methods=["POST"]),
    Route("/flowdesk/embed/session", embed.open_session, methods=["POST"]),
    Route("/flowdesk/llm", get_llm, methods=["GET"]),
    Route("/flowdesk/llm", put_llm, methods=["PUT"]),
    Route("/flowdesk/llm", delete_llm, methods=["DELETE"]),
    Route("/flowdesk/llm/vision", get_vision, methods=["GET"]),
    Route("/flowdesk/llm/vision", put_vision, methods=["PUT"]),
    Route("/flowdesk/llm/vision", delete_vision, methods=["DELETE"]),
    Route("/flowdesk/notes", list_notes, methods=["GET"]),
    Route("/flowdesk/notes", add_note, methods=["POST"]),
    Route("/flowdesk/notes/{note_id:str}", update_note, methods=["PUT"]),
    Route("/flowdesk/notes/{note_id:str}", delete_note, methods=["DELETE"]),
    WebSocketRoute("/flowdesk/ws", device_socket),
    Route("/flowdesk/screenshots/{blob_id:str}", screenshot, methods=["GET"]),
    Route("/flowdesk/devices", list_devices, methods=["GET"]),
    Route("/flowdesk/devices", pair_device, methods=["POST"]),
    Route("/flowdesk/devices/{device_id:str}", revoke_device, methods=["DELETE"]),
    Route("/flowdesk/devices/{device_id:str}/applications", put_app_names, methods=["PUT"]),
    Route("/flowdesk/devices/{device_id:str}/settings", get_device_settings, methods=["GET"]),
    Route("/flowdesk/devices/{device_id:str}/settings", put_device_settings, methods=["PUT"]),
    Route("/flowdesk/devices/{device_id:str}/download-folder", put_download_folder, methods=["PUT"]),
    Route("/flowdesk/settings", get_defaults, methods=["GET"]),
    Route("/flowdesk/settings", put_defaults, methods=["PUT"]),
    Route("/flowdesk/devices/{device_id:str}/a2a-key", create_a2a_key, methods=["POST"]),
    Route("/flowdesk/devices/{device_id:str}/a2a-key", delete_a2a_key, methods=["DELETE"]),
    *agents_routes,
    *a2a_routes,
    *search_routes,
    *routine_routes,
    *demo_routes,
    *practice_routes,
    *task_page_routes,
    # The addresses from before the product was renamed FlowDesk: computers not yet updated still
    # connect to /aura/ws, and old bookmarks of the admin page are sent on.
    WebSocketRoute("/aura/ws", device_socket),
    Route("/aura", legacy_admin_page, methods=["GET"]),
    Route("/aura/", legacy_admin_page, methods=["GET"]),
]


async def database_problem(request: Request, error: DatabaseError) -> Response:
    logger.error("%s %s could not be done: %s", request.method, request.url.path, error)
    return JSONResponse({"error": "FlowDesk's database does not answer, so nothing was changed. Try again in a moment. Connected "
                                  "computers stay connected."}, 503)


def include_flowdesk_routes(app) -> None:
    """Add FlowDesk's routes to an existing Starlette or FastAPI app."""
    app.router.routes.extend(routes)
    app.add_exception_handler(DatabaseError, database_problem)


app = Starlette(routes=routes, exception_handlers={DatabaseError: database_problem})
