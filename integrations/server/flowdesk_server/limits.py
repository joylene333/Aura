"""What the server takes from whoever calls it: how large a request may be, how often a wrong admin token may be tried,
and what a computer's name may look like."""

from __future__ import annotations

import hmac
import json
import time
from collections import deque

from starlette.exceptions import HTTPException
from starlette.requests import Request

MAX_BODY = 10 * 1024 * 1024
"""For callers with a key."""
SMALL_BODY = 16 * 1024
"""For requests anyone may send."""
MAX_COMPUTER_NAME = 80
MIN_ADMIN_TOKEN = 20
MIN_SIGNING_KEY = 32

WRONG_TRIES = 20
WRONG_SECONDS = 60.0
_MAX_CALLERS = 10_000
_wrong: dict[str, deque[float]] = {}


async def read_body(request: Request, most: int = MAX_BODY) -> bytes:
    """The request's body, which `request.body()` then gives too. One that is too large is refused before it is held."""
    body = bytearray()
    async for chunk in request.stream():
        body += chunk
        if len(body) > most:
            raise HTTPException(413, "The request is too large.")
    request._body = bytes(body)  # where Starlette keeps it: a stream can be read once
    return request._body


async def read_json(request: Request, most: int = MAX_BODY):
    """The request's JSON, or None when it is not JSON."""
    return parse_json(await read_body(request, most))


def parse_json(text: str | bytes):
    try:
        return json.loads(text)
    except (ValueError, RecursionError):  # RecursionError: thousands of lists in each other
        return None


def same(given: str, expected: str) -> bool:
    """Compares a secret in constant time, whatever characters were sent."""
    return hmac.compare_digest(given.encode("utf-8", "replace"), expected.encode("utf-8", "replace"))


def admin_token_problem(given: str, expected: str, caller: str) -> int:
    """0 when the token is right, else the HTTP status: 401, or 429 when this caller tried too many wrong ones. A long
    token cannot be found by trying, so the right one always works then; a short one has to wait like the others."""
    now = time.monotonic()
    tries = _wrong.get(caller)
    while tries and now - tries[0] > WRONG_SECONDS:
        tries.popleft()
    blocked = tries is not None and len(tries) >= WRONG_TRIES
    if blocked and len(expected) < MIN_ADMIN_TOKEN:
        return 429
    if same(given, expected):
        return 0
    if blocked:
        return 429
    if given:  # without a token nothing was tried
        if tries is None:
            if len(_wrong) >= _MAX_CALLERS:
                _wrong.pop(next(iter(_wrong)))
            tries = _wrong[caller] = deque()
        tries.append(now)
    return 401


def reset() -> None:
    _wrong.clear()


def one_line(text: str, most: int = MAX_COMPUTER_NAME) -> str:
    """Text from outside as one line, for a name or the log: nothing in it starts a new line there."""
    return " ".join("".join(c if c.isprintable() else " " for c in text).split())[:most]
