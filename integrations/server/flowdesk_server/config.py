"""Settings, read from environment variables (`flowdesk-server` and `flowdesk-devices` also read them from a .env file)."""

from __future__ import annotations

import logging
import os
import secrets
from dataclasses import dataclass, field
from functools import lru_cache
from urllib.parse import urlsplit

from .limits import MIN_ADMIN_TOKEN, MIN_SIGNING_KEY
from .this_computer import ITSELF

logger = logging.getLogger("flowdesk_server")

DEFAULT_URL = f"http://{ITSELF}:2024"

LEGACY_ENV_PREFIX = "AURA_"
"""Settings were named AURA_* before the product was renamed FlowDesk; they are still read."""
LEGACY_DEVICE_STORE = ".aura/devices.json"
DEFAULT_DEVICE_STORE = ".flowdesk/devices.json"

_warned_legacy: set[str] = set()


def env(name: str) -> str:
    """FLOWDESK_<name>, else AURA_<name> as set before the rename, else ""."""
    value = os.getenv(f"FLOWDESK_{name}", "")
    if value:
        return value
    legacy = os.getenv(LEGACY_ENV_PREFIX + name, "")
    if legacy and name not in _warned_legacy:
        _warned_legacy.add(name)
        logger.warning("%s%s is the old name of FLOWDESK_%s; rename it, it will stop being read later.",
                       LEGACY_ENV_PREFIX, name, name)
    return legacy


def load_env_file(path: str) -> list[str]:
    """Reads this server's settings from a .env file into the environment, which wins where both have one. The file may
    be another program's too, such as RobilityFlow's: only names that start with FLOWDESK_ (or AURA_, their old names)
    are taken, so the other program's passwords and keys never enter this process's environment. Returns what to tell
    the person who starts the server; it names settings, never their values."""
    if not path or not os.path.isfile(path):
        return []
    from dotenv import dotenv_values

    # Nothing is filled in from other lines (${NAME}): that could bring another program's secret in under our name.
    values = dotenv_values(path, interpolate=False)
    names = [n for n, value in values.items() if value is not None and n.startswith(("FLOWDESK_", LEGACY_ENV_PREFIX))]
    for name in names:
        os.environ.setdefault(name, values[name])

    notes = [f"{name} in {path} uses ${{...}}, which is not filled in. Write its value out."
             for name in names if "${" in values[name]]
    if not env("LLM_API_KEY"):
        provider = (env("LLM_PROVIDER") or "anthropic").strip().lower()
        other = _API_KEY_FALLBACKS.get(provider, "")
        if values.get(other) and not os.getenv(other):
            notes.append(f"{other} in {path} is not read: only names that start with FLOWDESK_ are. "
                         "If FlowDesk should use that key, put it in FLOWDESK_LLM_API_KEY.")
    if os.name == "posix" and os.stat(path).st_mode & 0o077:
        notes.append(f"Other accounts on this computer can open {path}, which holds secrets. "
                     f"Close it to them with: chmod 600 {path}")
    return notes


def _has_store(path: str) -> bool:
    """Computers were paired in this folder: devices.json, or the database it moved to."""
    return os.path.exists(path) or os.path.exists(os.path.join(os.path.dirname(path), "flowdesk.db"))


def default_device_store() -> str:
    """Where paired computers were kept before the database, and where the SQLite database is when no
    FLOWDESK_DATABASE_URL is set: FLOWDESK_DEVICE_STORE, else .flowdesk/devices.json; the store from before the rename is kept
    while there is no new one, so paired computers stay paired."""
    configured = env("DEVICE_STORE")
    if configured:
        return configured
    if not _has_store(DEFAULT_DEVICE_STORE) and _has_store(LEGACY_DEVICE_STORE):
        return LEGACY_DEVICE_STORE
    return DEFAULT_DEVICE_STORE


_API_KEY_FALLBACKS = {
    "anthropic": "ANTHROPIC_API_KEY",
    "openai": "OPENAI_API_KEY",
    "azure-openai": "AZURE_OPENAI_API_KEY",
}


@dataclass(frozen=True)
class FlowDeskConfig:
    # Where people reach this server from their browser. Screenshot links in FlowDesk's answers point here.
    public_url: str = DEFAULT_URL
    # Where FlowDesk connects (ws:// or wss://). Defaults to public_url; set it when FlowDesk reaches the
    # server by another address, or through a proxy that cannot carry WebSockets.
    device_url: str = ""
    # Signs screenshot links. Set it when the server runs more than one process or replica.
    signing_key: bytes = field(default_factory=lambda: secrets.token_bytes(32), repr=False)
    device_store_path: str = DEFAULT_DEVICE_STORE
    # Protects the /flowdesk/devices pairing endpoints. Empty disables them (use the CLI instead).
    admin_token: str = field(default="", repr=False)
    # Shared state between processes (FLOWDESK_REDIS_URL). Empty keeps everything in this process.
    redis_url: str = ""
    # Where people open Langflow, for the page that shows Langflow beside a live preview of the computer
    # (FLOWDESK_LANGFLOW_URL). It may include a path, e.g. the flow's own page. Empty: Langflow's usual port, on the
    # host name this server was opened with.
    langflow_url: str = ""
    screenshot_ttl_seconds: int = 24 * 3600
    session_ttl_seconds: int = 24 * 3600
    # The model FlowDesk drives the computer with. The key goes to FlowDesk over the authenticated
    # WebSocket only; it never goes into A2A messages.
    llm_provider: str = "anthropic"
    llm_model: str = "claude-opus-5-5"
    llm_api_key: str = field(default="", repr=False)
    llm_endpoint: str = ""
    # What FlowDesk draws on the screenshots it sends to the model (FLOWDESK_SCREEN_MARKS): off, controls or grid.
    # Empty leaves it to FlowDesk (controls).
    screen_marks: str = ""
    # How FlowDesk works on web pages (FLOWDESK_WEB_PAGES): controls (their control list) or pixels (the screenshot and
    # the page's text only). Empty leaves it to FlowDesk (controls).
    web_pages: str = ""
    # The most steps a task may take (FLOWDESK_MAX_STEPS, 1 to 500). None leaves it to FlowDesk (60).
    max_steps: int | None = None

    @staticmethod
    def from_env() -> "FlowDeskConfig":
        provider = (env("LLM_PROVIDER") or "anthropic").strip().lower()
        signing = env("SIGNING_KEY")
        if not signing:
            logger.warning(
                "FLOWDESK_SIGNING_KEY is not set: using a random key, so screenshot links only work in this process."
            )
        elif len(signing) < MIN_SIGNING_KEY:
            logger.warning("FLOWDESK_SIGNING_KEY is short: use a random one of at least %d characters.", MIN_SIGNING_KEY)
        if 0 < len(env("ADMIN_TOKEN")) < MIN_ADMIN_TOKEN:
            logger.warning("FLOWDESK_ADMIN_TOKEN is short: use a random one of at least %d characters, so that nobody can guess "
                           "it.", MIN_ADMIN_TOKEN)
        model, endpoint = (env("LLM_MODEL") or "claude-opus-5-5").strip(), env("LLM_ENDPOINT")
        if "://" in model:
            logger.warning(
                "FLOWDESK_LLM_MODEL is set to a web address%s. Put the server's address in FLOWDESK_LLM_ENDPOINT and the "
                "model's name (as the server's /v1/models lists it) in FLOWDESK_LLM_MODEL; tasks will fail until then.",
                "" if endpoint else " and FLOWDESK_LLM_ENDPOINT is empty")
        elif provider == "openai-compatible" and not endpoint:
            logger.warning("FLOWDESK_LLM_PROVIDER is openai-compatible but FLOWDESK_LLM_ENDPOINT is empty: set the server's "
                           "base URL there.")
        return FlowDeskConfig(
            public_url=(env("PUBLIC_URL") or DEFAULT_URL).rstrip("/"),
            device_url=env("DEVICE_URL").rstrip("/"),
            signing_key=signing.encode() if signing else secrets.token_bytes(32),
            device_store_path=default_device_store(),
            admin_token=env("ADMIN_TOKEN"),
            redis_url=_redis_url(),
            langflow_url=_langflow_url(),
            llm_provider=provider,
            llm_model=model,
            llm_api_key=env("LLM_API_KEY") or os.getenv(_API_KEY_FALLBACKS.get(provider, ""), ""),
            llm_endpoint=endpoint,
            screen_marks=_screen_marks(),
            web_pages=_web_pages(),
            max_steps=_max_steps(),
        )

    def socket_url(self) -> str:
        """The address FlowDesk connects to, as it goes into pairing keys."""
        base = self.device_url or self.public_url
        return base.replace("https://", "wss://", 1).replace("http://", "ws://", 1)

    def llm_settings(self) -> dict:
        """The `llm` part of a task request, in FlowDesk's wire format."""
        settings = {"provider": self.llm_provider, "model": self.llm_model, "apiKey": self.llm_api_key}
        if self.llm_endpoint:
            settings["endpoint"] = self.llm_endpoint
        if self.screen_marks:
            settings["screenMarks"] = self.screen_marks
        if self.web_pages:
            settings["webPages"] = self.web_pages
        return settings


def admin_advanced() -> bool:
    """FLOWDESK_ADMIN_ADVANCED (default off): the admin page also shows the tips about applications, the web routines
    and each computer's application names. Off, it shows only the computers: pair one, get its keys, watch, remove."""
    return (env("ADMIN_ADVANCED") or "").strip().lower() in ("1", "true", "yes", "on")


def mark_page(page: str) -> str:
    """The admin page as served: marked for the advanced sections when FLOWDESK_ADMIN_ADVANCED is on."""
    return page.replace("<body>", '<body data-advanced="true">', 1) if admin_advanced() else page


SCREEN_MARKS = ("controls", "grid", "off")
"""What FlowDesk may draw on the model's screenshots; the first is FlowDesk's default."""


def _screen_marks() -> str:
    value = env("SCREEN_MARKS").strip().lower()
    if value and value not in SCREEN_MARKS:
        logger.warning("FLOWDESK_SCREEN_MARKS must be one of %s; leaving it to FlowDesk (controls).", ", ".join(SCREEN_MARKS))
        return ""
    return value


WEB_PAGES = ("controls", "pixels")
"""How FlowDesk may work on web pages; the first is FlowDesk's default."""


def _web_pages() -> str:
    value = env("WEB_PAGES").strip().lower()
    if value and value not in WEB_PAGES:
        logger.warning("FLOWDESK_WEB_PAGES must be one of %s; leaving it to FlowDesk (controls).", ", ".join(WEB_PAGES))
        return ""
    return value


def _max_steps() -> int | None:
    value = env("MAX_STEPS").strip()
    if not value:
        return None
    if not value.isdigit() or not 1 <= int(value) <= 500:
        logger.warning("FLOWDESK_MAX_STEPS must be a whole number from 1 to 500; leaving it to FlowDesk (60).")
        return None
    return int(value)


def _langflow_url() -> str:
    """FLOWDESK_LANGFLOW_URL if it is an http(s) address, else empty."""
    value = env("LANGFLOW_URL").strip().rstrip("/")
    if value and not langflow_origin(value):
        logger.warning("FLOWDESK_LANGFLOW_URL must start with http:// or https://; leaving it out.")
        value = ""
    return value


def langflow_origin(url: str) -> str:
    """The scheme, host and port of a Langflow address ("" if it isn't an http(s) address)."""
    parts = urlsplit(url)
    if parts.scheme not in ("http", "https") or not parts.hostname or any(c in url for c in "\"'<>@ \t\n;"):
        return ""
    return f"{parts.scheme}://{parts.netloc}"


def _redis_url() -> str:
    """FLOWDESK_REDIS_URL, if it is a Redis URL."""
    value = env("REDIS_URL").strip()
    return value if value.startswith(("redis://", "rediss://", "unix://")) else ""


@lru_cache(maxsize=1)
def get_config() -> FlowDeskConfig:
    return FlowDeskConfig.from_env()
