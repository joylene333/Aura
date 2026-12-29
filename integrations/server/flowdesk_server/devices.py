"""Paired computers. Only a SHA-256 hash of each device token, and of each computer's A2A key, is stored."""

from __future__ import annotations

import base64
import hashlib
import hmac
import os
import re
import secrets
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone

from . import database
from .database import Table
from .limits import one_line

TOKEN_PREFIX = "flowdesk_dt_"  # nosec B105: the public prefix of every pairing token, not a secret
A2A_KEY_PREFIX = "flowdesk_a2a_"
PAIRING_PREFIX = "flowdesk1."


@dataclass
class Device:
    id: str
    name: str
    token_hash: str
    owner: str | None = None
    created_at: str = ""
    app_names: dict[str, str] = field(default_factory=dict)
    """The names people use for applications on this computer -> the application's name as FlowDesk found it
    installed, or the full path of a program on that computer (for applications the Start menu does not
    have), set on the admin page."""
    a2a_key_hash: str = ""
    """The hash of the key A2A clients use to send this computer tasks (empty: none). It is a different secret from
    the device token: FlowDesk connects with the token, A2A clients send tasks with the key, and neither works as
    the other."""
    a2a_key_created_at: str = ""
    settings: dict | None = None
    """The settings this computer has its own values for (the rest follow the settings for all computers): see
    computer_settings.py. None until the admin page or FlowDesk first set them."""
    download_folder: str = ""
    """Where web routines save files on this computer (empty: its Downloads/FlowDesk)."""


MAX_APP_NAMES = 200
MAX_PROGRAM_PATH = 260

# C:\..\app.exe or %ProgramFiles%\..\app.exe: a local program, without arguments. FlowDesk checks it again before it
# opens it, and refuses command shells and system tools.
_PROGRAM_PATH = re.compile(r'^(?:[A-Za-z]:\\|%[A-Za-z_][A-Za-z0-9_()]*%\\)[^"<>|?*\n]+\.exe$', re.IGNORECASE)
# /Applications/App.app: an application bundle on a Mac, likewise checked again on that Mac.
_MAC_BUNDLE_PATH = re.compile(r'^/[^"<>|?*\n\\]+\.app/?$', re.IGNORECASE)
# /opt/app/app or /usr/share/applications/app.desktop: a program or an app-menu entry on Linux, likewise checked again
# on that computer. No spaces, so arguments cannot ride along.
_LINUX_PROGRAM_PATH = re.compile(r'^(?:/[A-Za-z0-9._+@~-]+)+$')
# Shells and script runners, which FlowDesk refuses on the computer anyway; refused here so the admin page says so.
_LINUX_REFUSED = re.compile(
    r'^(?:(?:ba|da|z|fi|k|c|tc)?sh|python[0-9.]*|perl|ruby|node|sudo|su|pkexec|ssh|telnet|x?term|xterm|.*-terminal|konsole|kitty|alacritty)$')


def looks_like_path(app: str) -> bool:
    """A value with a backslash, a slash or an .exe ending is a program path, not an installed application's name."""
    app = app.strip().strip('"')
    return "\\" in app or "/" in app or app.lower().endswith(".exe")


def is_program_path(app: str) -> bool:
    if _MAC_BUNDLE_PATH.match(app):
        return "/.." not in app and not app.startswith("//")
    if _LINUX_PROGRAM_PATH.match(app):
        name = app.rsplit("/", 1)[-1]
        return "/.." not in app and "/./" not in app and not _LINUX_REFUSED.match(name.removesuffix(".desktop"))
    return bool(_PROGRAM_PATH.match(app)) and "\\.." not in app and not app.startswith("\\\\")


def validate_app_names(value) -> tuple[dict[str, str] | None, str | None]:
    """Checks the names sent from the admin page. Returns the clean mapping, or an error for the user."""
    if not isinstance(value, dict):
        return None, "Send the names as an object of name -> installed application or program path."
    if len(value) > MAX_APP_NAMES:
        return None, f"At most {MAX_APP_NAMES} names."
    clean: dict[str, str] = {}
    seen: set[str] = set()
    for alias, app in value.items():
        alias, app = str(alias or "").strip(), str(app or "").strip()
        if not alias or not app:
            return None, "Each line needs a name and an application: Name = Installed application, or Name = C:\\path\\to\\program.exe."
        if any(ord(c) < 32 for c in alias + app):
            return None, "Names cannot contain control characters."
        if looks_like_path(app):
            app = app.strip('"').strip()
            if not is_program_path(app):
                return None, (f"'{alias[:40]}': a program must be given as the full path of an .exe on that computer, "
                              "such as C:\\Program Files\\App\\app.exe or %ProgramFiles%\\App\\app.exe "
                              "(on a Mac, an application such as /Applications/App.app; on Linux, a program such as "
                              "/opt/billing/billing or an app's .desktop file; no network paths, quotes, shells or arguments).")
        if len(alias) > 80 or len(app) > (MAX_PROGRAM_PATH if looks_like_path(app) else 200):
            return None, f"'{alias[:40]}' is too long."
        if alias.lower() in seen:
            return None, f"'{alias}' is there twice."
        seen.add(alias.lower())
        clean[alias] = app
    return clean, None


def hash_token(token: str) -> str:
    return hashlib.sha256(token.encode()).hexdigest()


def pairing_key(server_url: str, token: str) -> str:
    """The one string the user pastes into FlowDesk: flowdesk1.<base64url(server url)>.<token>."""
    encoded = base64.urlsafe_b64encode(server_url.strip().rstrip("/").encode()).decode().rstrip("=")
    return f"{PAIRING_PREFIX}{encoded}.{token}"


class DeviceStore(Table):
    """The paired computers, in the database's `computers` table. `where` may also be the path of an earlier version's
    devices.json: the SQLite database beside it is used."""

    sql = database.computers

    def __init__(self, where: database.Database | str | os.PathLike):
        super().__init__(where if isinstance(where, database.Database) else database.Database.beside(where))

    @classmethod
    def to_row(cls, db: database.Database, d: Device) -> dict:
        row = asdict(d)
        # None says that the computer's own settings from before were not taken over yet.
        row["settings"] = None if d.settings is None else db.vault.encrypt(d.settings, f"computers.settings:{d.id}")
        row["app_names"] = db.vault.encrypt(d.app_names, f"computers.app_names:{d.id}") if d.app_names else None
        return row

    @classmethod
    def from_row(cls, db: database.Database, row) -> Device:
        values = {k: row[k] for k in Device.__dataclass_fields__}
        for name, empty in (("settings", None), ("app_names", {})):
            values[name] = empty if row[name] is None else db.vault.decrypt(row[name], f"computers.{name}:{row['id']}")
        return Device(**values)

    def pair(self, name: str, owner: str | None = None, download_folder: str = "", by: str = "") -> tuple[Device, str]:
        """Adds a device and returns it with its token. The token is shown once and never stored. `by`: who did it,
        for the audit log (here and below)."""
        name = one_line(name)
        if not name:
            raise ValueError("A device name is required.")
        token = TOKEN_PREFIX + secrets.token_urlsafe(32).replace(".", "_")
        device = Device(
            id=secrets.token_hex(8),
            name=name,
            owner=(owner or None),
            token_hash=hash_token(token),
            created_at=datetime.now(timezone.utc).isoformat(timespec="seconds"),
            download_folder=download_folder,
        )
        with self.change() as change:
            change.items.append(device)
            change.audit("computer.paired", by, device)
        return device, token

    def find_by_token(self, token: str | None) -> Device | None:
        """The computer with this pairing token. (For one not known yet it asks the database: call it, and
        find_by_a2a_key, beside the main loop.)"""
        return self._find("token_hash", token) if token else None

    def find_by_a2a_key(self, key: str | None) -> Device | None:
        return self._find("a2a_key_hash", key) if key and key.startswith(A2A_KEY_PREFIX) else None

    def _find(self, column: str, secret: str) -> Device | None:
        wanted = hash_token(secret)

        def found() -> Device | None:
            return next((d for d in self.items if getattr(d, column) and hmac.compare_digest(getattr(d, column), wanted)), None)

        device = found()
        if device is None:
            self.missed()
            device = found()
        return device

    def get(self, device_id: str) -> Device | None:
        return next((d for d in self.items if d.id == device_id), None)

    def list(self, owner: str | None = None) -> list[Device]:
        return [d for d in self.items if owner is None or d.owner == owner]

    def set_app_names(self, device_id: str, names: dict[str, str], by: str = "") -> Device | None:
        return self.update(device_id, by=by, app_names=dict(names))

    def update(self, device_id: str, by: str = "", **changes) -> Device | None:
        """Changes fields of a computer (its settings, its download folder) and saves."""
        with self.change() as change:
            device = next((d for d in change.items if d.id == device_id), None)
            for key, value in changes.items() if device is not None else ():
                if not hasattr(device, key):
                    raise AttributeError(key)
                setattr(device, key, value)
            if device is not None:
                change.audit("computer.settings-changed", by, device, ", ".join(sorted(changes)))
        return self.get(device_id)

    def create_a2a_key(self, device_id: str, by: str = "") -> tuple[Device, str] | None:
        """Gives the computer a new A2A key, replacing any earlier one, and returns it. The key is shown once and
        never stored."""
        key = A2A_KEY_PREFIX + secrets.token_urlsafe(32)
        with self.change() as change:
            device = next((d for d in change.items if d.id == device_id), None)
            if device is not None:
                change.audit("a2a-key.made", by, device, "replaces an earlier key" if device.a2a_key_hash else "")
                device.a2a_key_hash = hash_token(key)
                device.a2a_key_created_at = datetime.now(timezone.utc).isoformat(timespec="seconds")
        return (device, key) if device is not None else None

    def revoke_a2a_key(self, device_id: str, by: str = "") -> bool:
        with self.change() as change:
            device = next((d for d in change.items if d.id == device_id and d.a2a_key_hash), None)
            if device is not None:
                device.a2a_key_hash, device.a2a_key_created_at = "", ""
                change.audit("a2a-key.removed", by, device)
        return device is not None

    def revoke(self, device_id: str, by: str = "") -> bool:
        with self.change() as change:
            device = next((d for d in change.items if d.id == device_id), None)
            if device is not None:
                change.items.remove(device)
                change.audit("computer.removed", by, device)
        return device is not None
