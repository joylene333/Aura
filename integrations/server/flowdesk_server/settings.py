"""The model FlowDesk drives the computer with, as entered on the admin page (/flowdesk/).

It replaces the FLOWDESK_LLM_* environment variables for every task this server sends, until it is
removed or the server restarts. It is held in this process's memory only: never written to disk or
logs, never put in A2A messages, and never sent back to the browser, which only learns whether a key
is set. With several server processes or replicas, each keeps its own, so set the model in the
environment there instead.
"""

from __future__ import annotations

import ipaddress
import threading
from dataclasses import dataclass, field
from datetime import datetime, timezone
from urllib.parse import urlsplit

from .config import SCREEN_MARKS, WEB_PAGES, FlowDeskConfig

OPENAI_COMPATIBLE = "openai-compatible"
PROVIDERS = (OPENAI_COMPATIBLE,)
"""The providers the page offers. For now only OpenAI-compatible servers."""


@dataclass(frozen=True)
class LlmSettings:
    provider: str
    endpoint: str
    model: str
    api_key: str = field(default="", repr=False)
    screen_marks: str = SCREEN_MARKS[0]
    web_pages: str = WEB_PAGES[0]
    updated_at: str = field(default_factory=lambda: datetime.now(timezone.utc).isoformat(timespec="seconds"))

    def to_wire(self) -> dict:
        """The `llm` part of a task request, in FlowDesk's wire format."""
        return {"provider": self.provider, "model": self.model, "apiKey": self.api_key, "endpoint": self.endpoint,
                "screenMarks": self.screen_marks, "webPages": self.web_pages}

    def public(self) -> dict:
        """What the page may see: everything but the key."""
        return {"provider": self.provider, "endpoint": self.endpoint, "model": self.model,
                "hasKey": bool(self.api_key), "screenMarks": self.screen_marks, "webPages": self.web_pages,
                "updatedAt": self.updated_at}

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


_vision: LlmSettings | None = None


def get_vision_settings() -> LlmSettings | None:
    """The optional second model that sees pictures better, used only for hard looks (reading a board, finding
    where to click when nothing is listed, checking a result). Held in memory like the main model."""
    return _vision


def set_vision_settings(settings: LlmSettings | None) -> None:
    global _vision
    with _lock:
        _vision = settings


def current_vision_settings() -> dict | None:
    """The vision model for the next task in FlowDesk's wire format, or None when none is entered."""
    entered = _vision
    if not entered:
        return None
    wire = entered.to_wire()
    wire.pop("screenMarks", None)
    wire.pop("webPages", None)
    return wire


def looks_like_url(value: str | None) -> bool:
    """A model name never contains a scheme: a value like http://host:port/v1 is a server address."""
    return "://" in (value or "")


def _shown_address(value: str) -> str:
    """The address without any user name, password, query or fragment, for messages."""
    try:
        parts = urlsplit(value.strip())
        host = parts.hostname or ""
        port = f":{parts.port}" if parts.port else ""
        return f"{parts.scheme}://{host}{port}{parts.path}" if host else "a web address"
    except ValueError:
        return "a web address"


def llm_settings_problem(llm: dict) -> str | None:
    """What is wrong with FlowDesk's model settings before a task is sent, in words for the user; None if nothing."""
    model = str(llm.get("model") or "")
    endpoint = str(llm.get("endpoint") or "")
    provider = str(llm.get("provider") or "")
    if looks_like_url(model):
        where = ("the Model box on the admin page (/flowdesk/), or FLOWDESK_LLM_MODEL in the server's environment")
        if not endpoint:
            return (f"FlowDesk's model name is set to a web address ({_shown_address(model)}) and its base URL is empty. "
                    "Put the address in Base URL on the admin page (/flowdesk/), or in FLOWDESK_LLM_ENDPOINT, and the "
                    f"model's name (for example qwen2.5-vl:7b, as the server's /v1/models lists it) in {where}.")
        return (f"FlowDesk's model name is set to a web address ({_shown_address(model)}). Enter the model's name instead "
                f"(for example qwen2.5-vl:7b, as the server's /v1/models lists it) in {where}.")
    if provider == OPENAI_COMPATIBLE and not endpoint:
        return ("FlowDesk's model is on an OpenAI-compatible server, but its base URL is empty. Enter it as Base URL on "
                "the admin page (/flowdesk/), or set FLOWDESK_LLM_ENDPOINT, for example http://localhost:11434/v1.")
    return None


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
    if looks_like_url(model):
        return None, ("The model name looks like a web address. Put the address in Base URL, and the model's name "
                      "(for example qwen2.5-vl:7b, as the server's /v1/models lists it) in Model.")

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

    marks = str(body.get("screenMarks") or SCREEN_MARKS[0]).strip().lower()
    if marks not in SCREEN_MARKS:
        return None, f"Choose what FlowDesk draws on the model's screenshots: {', '.join(SCREEN_MARKS)}."

    web_pages = str(body.get("webPages") or WEB_PAGES[0]).strip().lower()
    if web_pages not in WEB_PAGES:
        return None, f"Choose how FlowDesk works on web pages: {', '.join(WEB_PAGES)}."

    key = str(body.get("apiKey") or "").strip()
    if len(key) > 1000:
        return None, "The API key is too long."
    if not key and body.get("keepKey", True) is not False and current is not None:
        key = current.api_key

    netloc = parts.hostname if ":" not in parts.hostname else f"[{parts.hostname}]"
    if port:
        netloc += f":{port}"
    clean = f"{parts.scheme}://{netloc}{parts.path}".rstrip("/")
    return LlmSettings(provider=provider, endpoint=clean, model=model, api_key=key, screen_marks=marks,
                       web_pages=web_pages), None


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
