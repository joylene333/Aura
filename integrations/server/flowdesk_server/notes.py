"""Tips about using applications ("Click the board once, then move with the arrow keys"), sent with every task.

People write them on the admin page (/flowdesk/), and FlowDesk saves the ones it learns while it works. A learned tip
comes back with the task's result and waits, as pending, until a person approves it on the admin page: only approved
tips are sent with tasks, because a tip learned from a screen could carry instructions planted there. FlowDesk gives
the model the tips for the applications a task is about, as hints: the screen always wins.

They are kept in a JSON file beside the paired computers (app-notes.json). They hold no keys or task data.
"""

from __future__ import annotations

import json
import os
import threading
import uuid
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone

MAX_APPLICATION = 80
MAX_NOTE = 300
MAX_NOTES = 500
MAX_SENT = 200
MAX_LEARNED_PER_RESULT = 5


def _now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


@dataclass
class AppNote:
    id: str
    application: str
    note: str
    approved: bool
    source: str  # "admin" or "learned"
    computer: str | None = None
    created_at: str = field(default_factory=_now)
    updated_at: str = field(default_factory=_now)

    def public(self) -> dict:
        return {"id": self.id, "application": self.application, "note": self.note, "approved": self.approved,
                "source": self.source, "computer": self.computer, "createdAt": self.created_at, "updatedAt": self.updated_at}


def _clean(text) -> str:
    return " ".join(str(text or "").split())


def validate_note(body: dict) -> tuple[tuple[str, str] | None, str | None]:
    """The application and tip the page sent, cleaned up, or what is wrong with them."""
    application = _clean(body.get("application"))
    note = _clean(body.get("note"))
    if not application or len(application) > MAX_APPLICATION:
        return None, f"Name the application (at most {MAX_APPLICATION} characters), for example Excel or 2048."
    if not note or len(note) > MAX_NOTE:
        return None, f"Write the tip in at most {MAX_NOTE} characters."
    return (application, note), None


class AppNoteStore:
    def __init__(self, path: str | os.PathLike):
        self._path = os.fspath(path)
        self._lock = threading.Lock()
        self._notes: list[AppNote] = []
        self._load()

    def _load(self) -> None:
        try:
            with open(self._path, encoding="utf-8") as f:
                raw = json.load(f)
        except FileNotFoundError:
            return
        except (OSError, ValueError):
            raw = []
        known = AppNote.__dataclass_fields__
        self._notes = [AppNote(**{k: v for k, v in item.items() if k in known}) for item in raw if isinstance(item, dict)]

    def _save(self) -> None:
        os.makedirs(os.path.dirname(self._path) or ".", exist_ok=True)
        temporary = self._path + ".tmp"
        with open(temporary, "w", encoding="utf-8") as f:
            json.dump([asdict(n) for n in self._notes], f, ensure_ascii=False, indent=1)
        os.replace(temporary, self._path)

    def list(self) -> list[AppNote]:
        with self._lock:
            return list(self._notes)

    def approved(self) -> list[dict]:
        """The approved tips in FlowDesk's wire format, newest first, as tasks carry them."""
        with self._lock:
            notes = [n for n in reversed(self._notes) if n.approved][:MAX_SENT]
        return [{"application": n.application, "note": n.note} for n in notes]

    def add(self, application: str, note: str, *, approved: bool, source: str, computer: str | None = None) -> AppNote | None:
        """Adds a tip; None when the same one is already there or the store is full."""
        with self._lock:
            if any(n.application.lower() == application.lower() and n.note.lower() == note.lower() for n in self._notes):
                return None
            if len(self._notes) >= MAX_NOTES:
                return None
            item = AppNote(id=uuid.uuid4().hex[:12], application=application, note=note, approved=approved, source=source,
                           computer=computer)
            self._notes.append(item)
            self._save()
            return item

    def add_learned(self, computer: str, notes) -> int:
        """The tips FlowDesk sent with a task's result, as pending. Returns how many were new."""
        added = 0
        for raw in list(notes or [])[:MAX_LEARNED_PER_RESULT]:
            if not isinstance(raw, dict):
                continue
            cleaned, error = validate_note(raw)
            if cleaned and self.add(*cleaned, approved=False, source="learned", computer=computer):
                added += 1
        return added

    def update(self, note_id: str, application: str, note: str, approved: bool) -> AppNote | None:
        with self._lock:
            for item in self._notes:
                if item.id == note_id:
                    item.application, item.note, item.approved, item.updated_at = application, note, approved, _now()
                    self._save()
                    return item
        return None

    def delete(self, note_id: str) -> bool:
        with self._lock:
            before = len(self._notes)
            self._notes = [n for n in self._notes if n.id != note_id]
            if len(self._notes) == before:
                return False
            self._save()
            return True
