"""Signed, expiring links to screenshots, so FlowDesk's answers can point at them instead of carrying images."""

from __future__ import annotations

import hashlib
import hmac
import time

from .config import FlowDeskConfig


def _signature(config: FlowDeskConfig, blob_id: str, expires: int) -> str:
    return hmac.new(config.signing_key, f"{blob_id}.{expires}".encode(), hashlib.sha256).hexdigest()[:32]


def screenshot_url(config: FlowDeskConfig, blob_id: str) -> str:
    expires = int(time.time()) + config.screenshot_ttl_seconds
    return f"{config.public_url}/flowdesk/screenshots/{blob_id}?exp={expires}&sig={_signature(config, blob_id, expires)}"


def verify(config: FlowDeskConfig, blob_id: str, expires: str | None, signature: str | None) -> bool:
    try:
        exp = int(expires or "")
    except ValueError:
        return False
    if exp < time.time() or not signature:
        return False
    return hmac.compare_digest(_signature(config, blob_id, exp), signature)
