"""Signed, expiring links: to screenshots, so FlowDesk's answers can point at them instead of carrying images, and to
the task and watch pages (see taskpage.py). A link is signed for one thing (a screenshot, a task, a computer) and
opens nothing else."""

from __future__ import annotations

import hashlib
import hmac
import time

from .config import FlowDeskConfig
from .limits import same


def _signature(config: FlowDeskConfig, scope: str, expires: int) -> str:
    return hmac.new(config.signing_key, f"{scope}.{expires}".encode(), hashlib.sha256).hexdigest()[:32]


def signed_query(config: FlowDeskConfig, scope: str, since: float | None = None) -> str:
    """`exp=...&sig=...` for a link to `scope`, valid as long as screenshots are kept: from now, or from `since` (so
    a page that asks again gets the same link, and the browser keeps the image)."""
    expires = int(since or time.time()) + config.screenshot_ttl_seconds
    return f"exp={expires}&sig={_signature(config, scope, expires)}"


def screenshot_path(config: FlowDeskConfig, blob_id: str, since: float | None = None) -> str:
    """The screenshot's link below /flowdesk/, e.g. `screenshots/<id>?exp=...&sig=...`."""
    return f"screenshots/{blob_id}?{signed_query(config, blob_id, since)}"


def screenshot_url(config: FlowDeskConfig, blob_id: str) -> str:
    return f"{config.public_url}/flowdesk/{screenshot_path(config, blob_id)}"


def task_page_url(config: FlowDeskConfig, task_id: str) -> str:
    """The live page of one task: every step with its screenshot, the questions and answers, the result."""
    return f"{config.public_url}/flowdesk/tasks/{task_id}?{signed_query(config, 'task:' + task_id)}"


def watch_page_url(config: FlowDeskConfig, device_id: str) -> str:
    """The live page of whatever task a computer is working on, following it from task to task."""
    return f"{config.public_url}/flowdesk/computers/{device_id}/watch?{signed_query(config, 'watch:' + device_id)}"


def preview_page_url(config: FlowDeskConfig, device_id: str) -> str:
    """Langflow beside a live preview of the computer's screen. It shows what the watch page shows, so it uses the
    same signature."""
    return f"{config.public_url}/flowdesk/computers/{device_id}/preview?{signed_query(config, 'watch:' + device_id)}"


def verify(config: FlowDeskConfig, blob_id: str, expires: str | None, signature: str | None) -> bool:
    try:
        exp = int(expires or "")
    except ValueError:
        return False
    if exp < time.time() or not signature:
        return False
    return same(signature, _signature(config, blob_id, exp))
