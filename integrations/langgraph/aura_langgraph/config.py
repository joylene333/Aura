"""Settings, read from environment variables so they work the same in `langgraph dev` and in a
self-hosted deployment."""

from __future__ import annotations

import logging
import os
import secrets
from dataclasses import dataclass, field
from functools import lru_cache

logger = logging.getLogger("aura_langgraph")

_API_KEY_FALLBACKS = {
    "anthropic": "ANTHROPIC_API_KEY",
    "openai": "OPENAI_API_KEY",
    "azure-openai": "AZURE_OPENAI_API_KEY",
}


@dataclass(frozen=True)
class AuraConfig:
    # Where the browser reaches this LangGraph server: the same base URL Agent Chat UI uses as its
    # apiUrl (with the Next.js API passthrough that is e.g. https://chat.example.com/api).
    # Screenshot links and the live card's script are served from it.
    public_url: str = "http://localhost:2024"
    # Where Aura connects (ws:// or wss://). Defaults to public_url; set it when the browser goes
    # through a proxy that cannot carry WebSockets, such as the Next.js API passthrough.
    device_url: str = ""
    # Signs screenshot links. Set it when the server runs more than one process or replica.
    signing_key: bytes = field(default_factory=lambda: secrets.token_bytes(32), repr=False)
    device_store_path: str = ".aura/devices.json"
    # Protects the /aura/devices pairing endpoints. Empty disables them (use the CLI instead).
    admin_token: str = field(default="", repr=False)
    # Shared state between processes. LangGraph's self-hosted deployments already provide REDIS_URI.
    redis_url: str = ""
    screenshot_ttl_seconds: int = 24 * 3600
    session_ttl_seconds: int = 24 * 3600
    # The model Aura drives the computer with. The key goes to Aura over the authenticated
    # WebSocket only; it is never put in graph state.
    llm_provider: str = "anthropic"
    llm_model: str = "claude-opus-5-5"
    llm_api_key: str = field(default="", repr=False)
    llm_endpoint: str = ""

    @staticmethod
    def from_env() -> "AuraConfig":
        provider = (os.getenv("AURA_LLM_PROVIDER") or "anthropic").strip().lower()
        signing = os.getenv("AURA_SIGNING_KEY", "")
        if not signing:
            logger.warning(
                "AURA_SIGNING_KEY is not set: using a random key, so screenshot links only work in this process."
            )
        return AuraConfig(
            public_url=(os.getenv("AURA_PUBLIC_URL") or "http://localhost:2024").rstrip("/"),
            device_url=os.getenv("AURA_DEVICE_URL", "").rstrip("/"),
            signing_key=signing.encode() if signing else secrets.token_bytes(32),
            device_store_path=os.getenv("AURA_DEVICE_STORE") or ".aura/devices.json",
            admin_token=os.getenv("AURA_ADMIN_TOKEN", ""),
            redis_url=_redis_url(),
            llm_provider=provider,
            llm_model=(os.getenv("AURA_LLM_MODEL") or "claude-opus-5-5").strip(),
            llm_api_key=os.getenv("AURA_LLM_API_KEY", "") or os.getenv(_API_KEY_FALLBACKS.get(provider, ""), ""),
            llm_endpoint=os.getenv("AURA_LLM_ENDPOINT", ""),
        )

    def socket_url(self) -> str:
        """The address Aura connects to, as it goes into pairing keys."""
        base = self.device_url or self.public_url
        return base.replace("https://", "wss://", 1).replace("http://", "ws://", 1)

    def llm_settings(self) -> dict:
        """The `llm` part of a task request, in Aura's wire format."""
        settings = {"provider": self.llm_provider, "model": self.llm_model, "apiKey": self.llm_api_key}
        if self.llm_endpoint:
            settings["endpoint"] = self.llm_endpoint
        return settings


def _redis_url() -> str:
    """AURA_REDIS_URL, else the REDIS_URI LangGraph deployments set. `langgraph dev` sets REDIS_URI
    to a placeholder, so only real Redis URLs count."""
    for name in ("AURA_REDIS_URL", "REDIS_URI"):
        value = os.getenv(name, "").strip()
        if value.startswith(("redis://", "rediss://", "unix://")):
            return value
    return ""


@lru_cache(maxsize=1)
def get_config() -> AuraConfig:
    return AuraConfig.from_env()
