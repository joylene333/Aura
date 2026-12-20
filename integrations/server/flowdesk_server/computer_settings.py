"""How FlowDesk behaves on each computer, set on the admin page and sent to FlowDesk when it connects and whenever
someone saves. FlowDesk keeps the last settings it got, so it works the same while the server is away.

The settings for all computers are the defaults. A computer follows them, section by section, unless the admin page
gave it its own values for that section. Its folder for web routine downloads is not one of these settings: it is
set per computer, where computers are added (see `validate_download_folder`)."""

from __future__ import annotations

import copy
import json
import os
import re
import tempfile
import threading
from pathlib import Path

from .devices import Device, validate_app_names

# What a computer does when nobody has set anything: FlowDesk's own defaults.
BUILT_IN: dict = {
    "applications": [],
    "onlyListedApplications": False,
    "appNames": {},
    "showOverlay": True,
    "overlayColor": "green",
    "recordSessions": False,
    "detailedLogging": False,
    "startAtSignIn": True,
}

# The admin page's sections. A computer follows the defaults, or has its own values, for a whole section at a time.
SECTIONS: dict[str, tuple[str, ...]] = {
    "applications": ("applications", "onlyListedApplications"),
    "appNames": ("appNames",),
    "screenFrame": ("showOverlay", "overlayColor"),
    "recording": ("recordSessions", "detailedLogging"),
    "startAtSignIn": ("startAtSignIn",),
}

MAX_APPLICATIONS = 100
MAX_PATH = 260
MAX_ARGUMENTS = 300

# A full path: C:\..., %ProgramFiles%\... on Windows, or /... on a Mac or Linux.
_ABSOLUTE = re.compile(r'^(?:[A-Za-z]:\\|%[A-Za-z_][A-Za-z0-9_()]*%\\|/(?!/))')
# A program on a network share, \\server\share\..., which FlowDesk has always opened from its listed applications.
_SHARE = re.compile(r'^\\\\[^\\/]+\\[^\\/]+\\')
# Shells and system tools, by program name. FlowDesk refuses these on the computer as well; refused here too, so the
# admin page can say so at once.
_REFUSED_PROGRAMS = re.compile(
    r'^(?:cmd|powershell(?:_ise)?|pwsh|wt|windowsterminal|conhost|wsl|wslhost|wscript|cscript|mshta|rundll32|regsvr32|'
    r'regedit|regedt32|mmc|taskmgr|msconfig|control|gpedit|secpol|msiexec|dism|bcdedit|netsh|sc|schtasks|reg|'
    r'(?:ba|da|z|fi|k|c|tc)?sh|python[0-9.]*|perl|ruby|node|sudo|su|pkexec|ssh|telnet|ftp|x?term|.*-terminal|'
    r'terminal|konsole|kitty|alacritty|osascript)$', re.IGNORECASE)


def _program_name(path: str) -> str:
    name = re.split(r'[\\/]', path.rstrip("\\/"))[-1]
    return re.sub(r'\.(exe|app|desktop|bat|cmd|com|lnk)$', "", name, flags=re.IGNORECASE)


def _bad_text(value: str) -> bool:
    return any(ord(c) < 32 for c in value)


def validate_applications(value) -> tuple[list[dict] | None, str | None]:
    """The applications FlowDesk may open besides (or, with `onlyListedApplications`, instead of) the installed ones:
    a name, the full path of the program on that computer, and optional arguments."""
    if not isinstance(value, list):
        return None, "Send the applications as a list."
    if len(value) > MAX_APPLICATIONS:
        return None, f"At most {MAX_APPLICATIONS} applications."
    clean: list[dict] = []
    seen: set[str] = set()
    for item in value:
        if not isinstance(item, dict):
            return None, "Each application needs a name and a path."
        name = str(item.get("name") or "").strip()
        path = str(item.get("path") or "").strip().strip('"').strip()
        arguments = str(item.get("arguments") or "").strip()
        if not name or not path:
            return None, "Each line needs a name and a path: Name = full path of the program | optional arguments."
        if _bad_text(name + path + arguments):
            return None, "Applications cannot contain control characters."
        if len(name) > 80 or len(path) > MAX_PATH or len(arguments) > MAX_ARGUMENTS:
            return None, f"'{name[:40]}' is too long."
        if not (_ABSOLUTE.match(path) or _SHARE.match(path)) or re.search(r'(^|[\\/])\.\.([\\/]|$)', path):
            return None, (f"'{name[:40]}': give the full path of the program, such as C:\\Program Files\\App\\app.exe, "
                          "\\\\server\\apps\\app.exe, /Applications/App.app or /opt/app/app.")
        if _REFUSED_PROGRAMS.match(_program_name(path)):
            return None, f"'{name[:40]}': FlowDesk never opens command shells or system tools."
        if name.lower() in seen:
            return None, f"'{name}' is there twice."
        seen.add(name.lower())
        clean.append({"name": name, "path": path, "arguments": arguments or None})
    return clean, None


def validate(values, *, partial: bool) -> tuple[dict | None, str | None]:
    """Checks settings sent from the admin page. `partial`: only the sections given (a computer's own values), each
    complete; otherwise every setting (the defaults), with FlowDesk's own defaults for anything left out."""
    if not isinstance(values, dict):
        return None, "Send the settings as an object."
    unknown = [k for k in values if k not in BUILT_IN]
    if unknown:
        return None, f"Unknown setting: {unknown[0][:40]}."
    clean: dict = {} if partial else copy.deepcopy(BUILT_IN)
    if partial:
        for section, keys in SECTIONS.items():
            given = [k for k in keys if k in values]
            if given and len(given) != len(keys):
                return None, f"Send every setting of the {section} section together."
    for key, value in values.items():
        if key == "applications":
            apps, error = validate_applications(value)
            if error:
                return None, error
            clean[key] = apps
        elif key == "appNames":
            names, error = validate_app_names(value)
            if error:
                return None, error
            clean[key] = names
        elif key == "overlayColor":
            if value not in ("green", "blue"):
                return None, "The screen frame is green or blue."
            clean[key] = value
        elif not isinstance(value, bool):
            return None, f"{key} is on or off (true or false)."
        else:
            clean[key] = value
    return clean, None


def own_values(device: Device) -> dict:
    """The settings a computer has its own values for. Names set before this page had sections count as its own."""
    values = dict(device.settings or {})
    if "appNames" not in values and device.app_names:
        values["appNames"] = dict(device.app_names)
    return values


def effective(defaults: dict, device: Device) -> dict:
    """What the computer uses: its own values where it has them, the defaults for the rest."""
    result = copy.deepcopy(BUILT_IN)
    result.update(copy.deepcopy(defaults))
    result.update(copy.deepcopy(own_values(device)))
    return result


def message_for(defaults: dict, device: Device) -> dict:
    """The settings FlowDesk applies (names stay on the server: they are sent with each task)."""
    values = effective(defaults, device)
    values.pop("appNames", None)
    values["routineFolder"] = device.download_folder or ""
    return values


def adopt(local) -> dict:
    """A computer's settings from before the admin page had them, as its own values for the sections where they were
    changed from FlowDesk's own defaults on the computer."""
    if not isinstance(local, dict):
        return {}
    known = {k: v for k, v in local.items() if k in BUILT_IN and k != "appNames"}
    current = copy.deepcopy(BUILT_IN)
    current.update(known)
    # Compared with FlowDesk's own defaults, not the ones set here: a computer nobody changed follows the defaults set
    # here, and one whose settings were changed on it keeps them.
    own: dict = {}
    for section, keys in SECTIONS.items():
        if section == "appNames":
            continue
        # Each section on its own: one the server would refuse is left to the defaults, the others are kept.
        clean, error = validate({k: current[k] for k in keys}, partial=True)
        if error or clean is None:
            continue
        if any(clean[k] != BUILT_IN[k] for k in keys):
            own.update({k: clean[k] for k in keys})
    return own


# ---- the folder for web routine downloads ---------------------------------------------------------------------------

# Places downloads must never go: system and program folders, and folders whose files run at sign-in. FlowDesk checks
# again on the computer, where it knows the real folders; these catch the common cases on the admin page.
_REFUSED_FOLDERS = [
    re.compile(p, re.IGNORECASE) for p in (
        r'^[A-Za-z]:\\?$',                                            # a whole drive
        r'^[A-Za-z]:\\(?:windows|program files|program files \(x86\)|programdata)(?:\\|$)',
        r'^%(?:windir|systemroot|programfiles|programfiles\(x86\)|programw6432|programdata|appdata|localappdata|'
        + r'allusersprofile)%(?:\\|$)',
        r'\\appdata(?:\\|$)',                                         # program data, and folders on the PATH
        r'\\start menu(?:\\|$)',
        r'\\startup(?:\\|$)',
        r'^/(?:bin|boot|dev|etc|lib|lib32|lib64|libx32|proc|run|sbin|sys|usr|var|opt|srv|snap|System|Library|'
        + r'Applications|private|cores|Volumes/[^/]+/(?:System|Library))(?:/|$)',
        r'^/$',
        r'/Library/(?:LaunchAgents|LaunchDaemons|StartupItems)(?:/|$)',
        r'/\.[^/]+(?:/|$)',                                          # hidden folders such as ~/.config/autostart, ~/.ssh
    )
]


def validate_download_folder(value) -> tuple[str | None, str | None]:
    """The folder web routines save files in on that computer (each run in a folder of its own inside it). Empty: the
    computer's Downloads/FlowDesk."""
    folder = str(value or "").strip().strip('"').strip()
    if not folder:
        return "", None
    if _bad_text(folder) or len(folder) > MAX_PATH:
        return None, "That folder is not a valid path."
    if not _ABSOLUTE.match(folder) and not folder.startswith("~/"):
        return None, "Give the full path of a folder on that computer, such as D:\\FlowDesk downloads or /home/user/FlowDesk."
    if folder.startswith("\\\\") or folder.startswith("//"):
        return None, "Network folders are not allowed: give a folder on that computer."
    if re.search(r'(^|[\\/])\.\.([\\/]|$)', folder):
        return None, "The folder cannot contain '..'."
    for pattern in _REFUSED_FOLDERS:
        if pattern.search(folder):
            return None, "That is a system, program or start-up folder: choose a folder of your own, such as one in Documents."
    return folder, None


# ---- the defaults ------------------------------------------------------------------------------------------------


class SettingsDefaults:
    """The settings for all computers, in a small JSON file beside the paired computers, re-read when it changes."""

    def __init__(self, path: str | os.PathLike):
        self._path = Path(path)
        self._lock = threading.Lock()
        self._mtime: float | None = None
        self._values: dict = copy.deepcopy(BUILT_IN)

    def get(self) -> dict:
        with self._lock:
            self._load()
            return copy.deepcopy(self._values)

    def set(self, values: dict) -> dict:
        with self._lock:
            merged = copy.deepcopy(BUILT_IN)
            merged.update(values)
            self._path.parent.mkdir(parents=True, exist_ok=True)
            fd, tmp = tempfile.mkstemp(dir=self._path.parent, prefix=".computer-settings-")
            with os.fdopen(fd, "w", encoding="utf-8") as f:
                json.dump(merged, f, indent=2)
            os.replace(tmp, self._path)
            self._mtime = self._path.stat().st_mtime
            self._values = merged
            return copy.deepcopy(merged)

    def _load(self) -> None:
        try:
            mtime = self._path.stat().st_mtime
        except FileNotFoundError:
            self._values, self._mtime = copy.deepcopy(BUILT_IN), None
            return
        if mtime == self._mtime:
            return
        stored = json.loads(self._path.read_text(encoding="utf-8") or "{}")
        values = copy.deepcopy(BUILT_IN)
        clean, error = validate({k: v for k, v in stored.items() if k in BUILT_IN}, partial=False) if isinstance(stored, dict) else (None, "bad")
        if clean is not None and not error:
            values = clean
        self._values, self._mtime = values, mtime
