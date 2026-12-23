"""The FlowDesk menu inside another web application, such as RobilityFlow (a Langflow fork): its signed-in users pair
their computers and get A2A keys there, without the admin token.

The admin token never reaches a browser. The host application's backend, which already knows who is signed in, holds
it and asks this server for a link for that user:

1. ``POST /flowdesk/embed/links`` (admin token, server to server) with ``{"user": "<id>", "name": "<display name>"}``
   returns a link, good once for two minutes. Its code is in the URL's fragment, so it never appears in server or
   proxy logs, nor in a Referer.
2. The host shows the link in a frame. The page swaps the code for a session (``POST /flowdesk/embed/session``) and
   removes it from the address; the session is a signed token, kept in that tab only, that lasts eight hours.
3. With the session the page reaches the computer APIs, for that user's computers only (those paired from their
   menu): pair (with the computer's A2A key at once), new A2A key, Watch and remove; application names too with
   FLOWDESK_ADMIN_ADVANCED. FlowDesk's model is set in the server's environment.

``FLOWDESK_EMBED_ORIGINS`` lists the host application's origins that may frame the page (for example
``http://192.168.1.20:8080``); ``FLOWDESK_EMBED_SHARED=true`` lets every user of the host see and manage every
computer, those paired on the admin page included, for a team that shares its computers.
"""

from __future__ import annotations

import base64
import hashlib
import hmac
import json
import logging
import re
import secrets
import time
from dataclasses import dataclass

from starlette.requests import Request
from starlette.responses import JSONResponse, RedirectResponse, Response

from .broker import get_broker
from .config import env, get_config

logger = logging.getLogger("flowdesk_server.embed")

LINK_SECONDS = 120
SESSION_SECONDS = 8 * 3600
CODE_KIND = "fdc1"
SESSION_KIND = "fde1"
MAX_USER = 128
MAX_NAME = 80
_ORIGIN = re.compile(r"^https?://[A-Za-z0-9.-]+(?::\d{1,5})?$")
_PRINTABLE = re.compile(r"^[^\x00-\x1f\x7f]+$")

SESSION_ENDED = "Your FlowDesk session has ended. Open the FlowDesk menu again."


def _b64(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def _unb64(text: str) -> bytes:
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def _sign(kind: str, payload: dict) -> str:
    body = _b64(json.dumps(payload, separators=(",", ":")).encode())
    mac = hmac.new(get_config().signing_key, f"{kind}.{body}".encode(), hashlib.sha256).digest()
    return f"{kind}.{body}.{_b64(mac)}"


def _read(kind: str, token: str) -> dict | None:
    """The payload of a token of this kind with a good signature that has not expired, else None."""
    parts = token.split(".") if isinstance(token, str) else []
    if len(parts) != 3 or parts[0] != kind:
        return None
    expected = hmac.new(get_config().signing_key, f"{kind}.{parts[1]}".encode(), hashlib.sha256).digest()
    try:
        if not hmac.compare_digest(_unb64(parts[2]), expected):
            return None
        payload = json.loads(_unb64(parts[1]))
    except (ValueError, TypeError):
        return None
    if not isinstance(payload, dict) or not isinstance(payload.get("exp"), (int, float)) or payload["exp"] < time.time():
        return None
    return payload


def shared() -> bool:
    return (env("EMBED_SHARED") or "").strip().lower() in ("1", "true", "yes", "on")


def frame_origins() -> list[str]:
    """The host application's origins allowed to frame the menu (FLOWDESK_EMBED_ORIGINS, spaces or commas)."""
    origins = []
    for origin in re.split(r"[\s,]+", env("EMBED_ORIGINS") or ""):
        origin = origin.strip().rstrip("/")
        if not origin:
            continue
        if _ORIGIN.match(origin):
            origins.append(origin)
        else:
            logger.warning("Ignoring %r in FLOWDESK_EMBED_ORIGINS: write it as http(s)://host[:port]", origin)
    return origins


@dataclass(frozen=True)
class Principal:
    """Who calls a computer API: the admin (every computer) or a user of the host application (their own)."""

    user: str | None = None
    name: str = ""

    @property
    def is_admin(self) -> bool:
        return self.user is None

    @property
    def actor(self) -> str:
        """Who it is, for the audit log."""
        return self.user or "admin"

    @property
    def owner_filter(self) -> str | None:
        """The owner to list computers for; None lists them all (the admin, and everyone when shared)."""
        return None if self.is_admin or shared() else self.user

    def owner_for_new(self) -> str | None:
        return self.user

    def may_manage(self, owner: str | None) -> bool:
        return self.is_admin or shared() or (owner is not None and owner == self.user)


def session_principal(token: str) -> Principal | None:
    payload = _read(SESSION_KIND, token)
    if payload is None or not isinstance(payload.get("u"), str):
        return None
    return Principal(user="embed:" + payload["u"], name=str(payload.get("n") or ""))


def is_session_token(token: str) -> bool:
    return token.startswith(SESSION_KIND + ".")


# ---- routes -------------------------------------------------------------------------------------


async def create_link(request: Request) -> Response:
    """For the host application's backend, with the admin token: a link to the menu for one of its users."""
    from .server import _admin

    if (denied := _admin(request)) is not None:
        return denied
    try:
        body = await request.json()
    except ValueError:
        body = None
    if not isinstance(body, dict):
        return JSONResponse({"error": "Send a JSON object with the user's id."}, 400)
    user = str(body.get("user") or "").strip()
    name = str(body.get("name") or "").strip()[:MAX_NAME]
    if not user or len(user) > MAX_USER or not _PRINTABLE.match(user):
        return JSONResponse({"error": f"user is required: the host application's id for the user (at most {MAX_USER} characters)."}, 400)
    if name and not _PRINTABLE.match(name):
        return JSONResponse({"error": "name must be plain text."}, 400)
    code = _sign(CODE_KIND, {"u": user, "n": name, "exp": int(time.time()) + LINK_SECONDS, "j": secrets.token_hex(12)})
    path = f"flowdesk/embed/#code={code}"
    logger.info("Menu link made for a user of the host application")
    return JSONResponse({"url": f"{get_config().public_url}/{path}", "path": path, "expiresIn": LINK_SECONDS},
                        status_code=201, headers={"Cache-Control": "no-store"})


async def open_session(request: Request) -> Response:
    """From the menu page: swaps a link's code, once, for a session."""
    try:
        body = await request.json()
    except ValueError:
        body = None
    code = body.get("code") if isinstance(body, dict) else None
    payload = _read(CODE_KIND, code) if isinstance(code, str) else None
    if payload is None:
        return JSONResponse({"error": "This FlowDesk link has expired. Open the FlowDesk menu again."}, 401)
    if not await get_broker().mark_once(f"embed-code:{payload.get('j')}"):
        return JSONResponse({"error": "This FlowDesk link was already used. Open the FlowDesk menu again."}, 401)
    token = _sign(SESSION_KIND, {"u": payload["u"], "n": payload.get("n") or "", "exp": int(time.time()) + SESSION_SECONDS})
    return JSONResponse({"token": token, "name": payload.get("n") or "", "expiresIn": SESSION_SECONDS, "shared": shared()},
                        headers={"Cache-Control": "no-store"})


async def menu_page(request: Request) -> Response:
    if not request.url.path.endswith("/"):
        return RedirectResponse("embed/", status_code=307)
    from .server import _PAGE_HEADERS, _STATIC

    from .config import mark_page

    page = mark_page((_STATIC / "admin.html").read_text(encoding="utf-8"))
    page = page.replace("<body", '<body data-mode="embed"', 1).replace('<script src="admin.js">', '<script src="../admin.js">', 1)
    ancestors = " ".join(["'self'", *frame_origins()])
    headers = dict(_PAGE_HEADERS)
    headers["Content-Security-Policy"] = headers["Content-Security-Policy"].replace("frame-ancestors 'none'",
                                                                                    f"frame-ancestors {ancestors}")
    return Response(page, media_type="text/html; charset=utf-8", headers=headers)
