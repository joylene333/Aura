"""A model for one run, through the caller's model gateway.

An application that sends FlowDesk work over A2A (such as RobilityFlow) can give FlowDesk its own model for that run: it
puts a short-lived token in the A2A message's metadata (`flowdesk.modelToken`), and FlowDesk calls the model through
the gateway set in this server's environment (FLOWDESK_MODEL_GATEWAY_URL) with that token, instead of the model in the
`.env`. The gateway checks the token, calls the real model and can record each call under the caller's run.

The rules:

* The gateway's address comes only from this server's environment, never from a message: a message cannot send
  FlowDesk's screenshots anywhere else.
* The token is taken out of the message as soon as it arrives. It is never stored or logged: it goes to the computer
  with that one run's request, in memory, and the computer drops it when the run ends.
* A token when no gateway is set is refused with a clear error. A message without a token works as before.
* The gateway's failures are the run's failures: FlowDesk never falls back to the `.env` model for a run that came with
  a token.
"""

from __future__ import annotations

import logging
import re
from urllib.parse import urlsplit

from .config import FlowDeskConfig, env
from .settings import OPENAI_COMPATIBLE, current_llm_settings, is_local_host, looks_like_url

logger = logging.getLogger(__name__)

TOKEN_KEY = "flowdesk.modelToken"
"""The A2A message metadata key that carries the token."""
MODEL_KEY = "flowdesk.model"
"""The metadata key that may name the gateway's model for the run (else FLOWDESK_MODEL_GATEWAY_MODEL, else default)."""
DEFAULT_MODEL = "default"
MAX_TOKEN = 4096
MAX_MODEL = 200
_TOKEN_CHARACTERS = re.compile(r"^[\x21-\x7e]+$")  # printable, no spaces: it goes into an HTTP header

DESKTOP_TASK, WEB_SEARCH, WEB_ROUTINE = "desktopTask", "webSearch", "webRoutine"
"""What FlowDesk tells the gateway each call is for (with the step, in the X-FlowDesk-Agent header)."""


class GatewayRefused(ValueError):
    """A message's token cannot be used: the error is for the caller."""


def take_token(message) -> tuple[str, str]:
    """Takes the token (and the model, if named) out of an A2A message's metadata, so that nothing after this sees
    them. Returns ("", "") for a message without a token."""
    metadata = getattr(message, "metadata", None)
    if metadata is None:
        return "", ""
    token = model = None
    for key in list(metadata.keys()) if hasattr(metadata, "keys") else []:
        if key == TOKEN_KEY:
            token = metadata[key]
            del metadata[key]
        elif key == MODEL_KEY:
            model = metadata[key]
            del metadata[key]
    return (_text(token), _text(model))


def _text(value) -> str:
    return value.strip() if isinstance(value, str) else ("" if value is None else str(value).strip())


def gateway_url() -> tuple[str, str | None]:
    """FLOWDESK_MODEL_GATEWAY_URL, cleaned: (url, None), ("", None) when not set, or ("", problem)."""
    raw = env("MODEL_GATEWAY_URL").strip()
    if not raw:
        return "", None
    try:
        parts = urlsplit(raw)
        port = parts.port  # raises on a bad port
    except ValueError:
        parts, port = None, None
    if not parts or parts.scheme not in ("http", "https") or not parts.hostname or len(raw) > 500:
        return "", "FLOWDESK_MODEL_GATEWAY_URL is not a web address. Set it to the gateway's base URL, for example " \
                   "https://robilityflow.example.org/api/v1/flowdesk/gateway/v1."
    if parts.username or parts.password or parts.query or parts.fragment:
        return "", "FLOWDESK_MODEL_GATEWAY_URL cannot carry a user name, a password, ? or #."
    # Every screenshot of the run goes to this address: plain http only on this computer or the local network.
    if parts.scheme == "http" and not is_local_host(parts.hostname):
        return "", "FLOWDESK_MODEL_GATEWAY_URL must use https for a gateway on the internet. Plain http is allowed " \
                   "only on this computer or the local network."
    netloc = parts.hostname if ":" not in parts.hostname else f"[{parts.hostname}]"
    if port:
        netloc += f":{port}"
    return f"{parts.scheme}://{netloc}{parts.path}".rstrip("/"), None


def run_model(token: str, model: str, agent: str, config: FlowDeskConfig) -> dict:
    """The `llm` of a run that came with a token: the gateway, with the token as its key. Raises GatewayRefused."""
    url, problem = gateway_url()
    if problem:
        raise GatewayRefused(f"This message carries a model token, but the FlowDesk server's gateway setting is "
                             f"wrong: {problem}")
    if not url:
        raise GatewayRefused("This message carries a model token, but the FlowDesk server has no model gateway set "
                             "(FLOWDESK_MODEL_GATEWAY_URL), so it cannot use it. Set the gateway's address in the "
                             "server's .env and restart it, or send the work without a token to use FlowDesk's own "
                             "model.")
    if len(token) > MAX_TOKEN or not _TOKEN_CHARACTERS.match(token):
        raise GatewayRefused("The model token in this message is not a valid token.")
    model = model or env("MODEL_GATEWAY_MODEL").strip() or DEFAULT_MODEL
    if len(model) > MAX_MODEL or looks_like_url(model) or not _TOKEN_CHARACTERS.match(model.replace(" ", "-")):
        raise GatewayRefused(f"{MODEL_KEY} is not a model name.")
    own = current_llm_settings(config)  # how FlowDesk draws on screenshots and works on pages stays the server's
    llm = {"provider": OPENAI_COMPATIBLE, "endpoint": url, "model": model, "apiKey": token,
           "modelGateway": True, "agentKind": agent}
    for key in ("screenMarks", "webPages"):
        if own.get(key):
            llm[key] = own[key]
    return llm


def model_for(message, agent: str, config: FlowDeskConfig) -> dict | None:
    """The run's `llm` when the message carries a token (taken out of it), else None (FlowDesk's own model).
    Raises GatewayRefused."""
    token, model = take_token(message)
    if not token:
        return None
    return run_model(token, model, agent, config)


def uses_gateway(llm: dict | None) -> bool:
    return bool(llm and llm.get("modelGateway"))


# ---- keep tokens out of the A2A library's debug log --------------------------------------------------------------

_IN_BODY = re.compile(r"""(["']flowdesk\.modelToken["']\s*:\s*)(["'])(?:(?!\2)[^\\]|\\.)*\2""")  # JSON, or a dict's repr


class _RedactTokens(logging.Filter):
    """The A2A library logs each request's body at debug level: the token's value is blanked there."""

    def filter(self, record: logging.LogRecord) -> bool:
        try:
            text = record.getMessage()
        except Exception:  # noqa: BLE001 - a record that cannot be formatted is left to the handler
            return True
        if "modelToken" in text:
            record.msg, record.args = _IN_BODY.sub(r"\1\2[hidden]\2", text), ()
        return True


def hide_tokens_in_logs() -> None:
    for name in ("a2a.server.routes.jsonrpc_dispatcher", "a2a.server.request_handlers", "a2a"):
        log = logging.getLogger(name)
        if not any(isinstance(f, _RedactTokens) for f in log.filters):
            log.addFilter(_RedactTokens())
