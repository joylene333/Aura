"""The model FlowDesk drives the computer with, as entered on the admin page (/flowdesk/).

It replaces the FLOWDESK_LLM_* environment variables for every task this server sends, until it is
removed or the server restarts. It is held in this process's memory only: never written to disk or
logs, never put in graph state, and never sent back to the browser, which only learns whether a key
is set. With several server processes or replicas, each keeps its own, so set the model in the
environment there instead.
"""

from __future__ import annotations

import ipaddress
import threading
from dataclasses import dataclass, field
from datetime import datetime, timezone
from urllib.parse import urlsplit

from .config import FlowDeskConfig

OPENAI_COMPATIBLE = "openai-compatible"
PROVIDERS = (OPENAI_COMPATIBLE,)
"""The providers the page offers. For now only OpenAI-compatible servers."""


@dataclass(frozen=True)
class LlmSettings:
    provider: str
    endpoint: str
    model: str
    api_key: str = field(default="", repr=False)
    updated_at: str = field(default_factory=lambda: datetime.now(timezone.utc).isoformat(timespec="seconds"))

    def to_wire(self) -> dict:
        """The `llm` part of a task request, in FlowDesk's wire format."""
        return {"provider": self.provider, "model": self.model, "apiKey": self.api_key, "endpoint": self.endpoint}

    def public(self) -> dict:
        """What the page may see: everything but the key."""
        return {"provider": self.provider, "endpoint": self.endpoint, "model": self.model,
                "hasKey": bool(self.api_key), "updatedAt": self.updated_at}

    def __str__(self) -> str:
        return f"{self.provider} {self.model} at {self.endpoint}"


_lock = threading.Lock()
_current: LlmSettings | None = None


def get_llm_settings() -> LlmSettings | None:
    return _current


def set_llm_settings(settings: LlmSettings | None) -> None:
    global _current
    with _lock:
        _current = settings


def current_llm_settings(config: FlowDeskConfig) -> dict:
    """The model for the next task: the one entered on the page, otherwise the environment's."""
    entered = _current
    return entered.to_wire() if entered else config.llm_settings()


def validate(body: dict, current: LlmSettings | None) -> tuple[LlmSettings | None, str | None]:
    """Checks what the page sent. Returns the settings to save, or an error for the user. A blank key
    keeps the saved key (so the model can be changed without typing it again) unless keepKey is false."""
    provider = str(body.get("provider") or OPENAI_COMPATIBLE).strip().lower()
    if provider not in PROVIDERS:
        return None, f"Choose one of: {', '.join(PROVIDERS)}."

    model = str(body.get("model") or "").strip()
    if not model or len(model) > 200:
        return None, "Enter the model name, for example gpt-4.1 or qwen2.5-vl:7b."

    endpoint = str(body.get("endpoint") or "").strip()
    try:
        parts = urlsplit(endpoint)
        port = parts.port  # raises on a bad port
    except ValueError:
        parts, port = None, None
    if not parts or len(endpoint) > 500 or parts.scheme not in ("http", "https") or not parts.hostname:
        return None, "Enter the server's base URL, for example https://openrouter.ai/api/v1 or http://localhost:11434/v1."
    if parts.username or parts.password:
        return None, "Put the key in the API key box, not in the URL."
    if parts.query or parts.fragment or "?" in endpoint or "#" in endpoint:
        return None, "The base URL cannot contain ? or #."
    # The key and every screenshot travel to this address: only a server on the same PC or the local
    # network may use plain http.
    if parts.scheme == "http" and not is_local_host(parts.hostname):
        return None, "Use https for a server on the internet. Plain http is allowed only for localhost or the local network."

    key = str(body.get("apiKey") or "").strip()
    if len(key) > 1000:
        return None, "The API key is too long."
    if not key and body.get("keepKey", True) is not False and current is not None:
        key = current.api_key

    netloc = parts.hostname if ":" not in parts.hostname else f"[{parts.hostname}]"
    if port:
        netloc += f":{port}"
    clean = f"{parts.scheme}://{netloc}{parts.path}".rstrip("/")
    return LlmSettings(provider=provider, endpoint=clean, model=model, api_key=key), None


def is_local_host(host: str) -> bool:
    """localhost, a loopback or private address, or a single-label, .local, .lan or .internal name."""
    host = host.strip("[]").lower()
    if host == "localhost" or host.endswith(".localhost"):
        return True
    try:
        ip = ipaddress.ip_address(host)
    except ValueError:
        return "." not in host or host.endswith((".local", ".lan", ".internal"))
    return ip.is_loopback or ip.is_private or ip.is_link_local
