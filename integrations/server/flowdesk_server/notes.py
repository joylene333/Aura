"""Tips about using applications ("Click the board once, then move with the arrow keys"), sent with every task.

People write them on the admin page (/flowdesk/), and FlowDesk saves the ones it learns while it works. A learned tip
comes back with the task's result and waits, as pending, until a person approves it on the admin page: only approved
tips are sent with tasks, because a tip learned from a screen could carry instructions planted there. FlowDesk gives
the model the tips for the applications a task is about, as hints: the screen always wins.

They are kept in the database (app_notes). They hold no keys or task data, and are not encrypted.
"""

from __future__ import annotations

import uuid
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone

from . import database
from .database import Table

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


class AppNoteStore(Table):
    """The tips, in the database's `app_notes` table."""

    sql = database.app_notes

    @classmethod
    def to_row(cls, db: database.Database, note: AppNote) -> dict:
        return asdict(note)

    @classmethod
    def from_row(cls, db: database.Database, row) -> AppNote:
        return AppNote(**{k: row[k] for k in AppNote.__dataclass_fields__})

    def list(self) -> list[AppNote]:
        return list(self.items)

    def approved(self) -> list[dict]:
        """The approved tips in FlowDesk's wire format, newest first, as tasks carry them."""
        notes = [n for n in reversed(self.items) if n.approved][:MAX_SENT]
        return [{"application": n.application, "note": n.note} for n in notes]

    def add(self, application: str, note: str, *, approved: bool, source: str, computer: str | None = None) -> AppNote | None:
        """Adds a tip; None when the same one is already there or the store is full."""
        item = None
        with self.change() as change:
            same = any(n.application.lower() == application.lower() and n.note.lower() == note.lower() for n in change.items)
            if not same and len(change.items) < MAX_NOTES:
                item = AppNote(id=uuid.uuid4().hex[:12], application=application, note=note, approved=approved, source=source,
                               computer=computer)
                change.items.append(item)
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
        with self.change() as change:
            item = next((n for n in change.items if n.id == note_id), None)
            if item is not None:
                item.application, item.note, item.approved, item.updated_at = application, note, approved, _now()
        return item

    def delete(self, note_id: str) -> bool:
        with self.change() as change:
            item = next((n for n in change.items if n.id == note_id), None)
            if item is not None:
                change.items.remove(item)
        return item is not None
