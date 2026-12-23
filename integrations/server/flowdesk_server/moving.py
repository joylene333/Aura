"""Moves what an earlier version kept in JSON files (devices.json, web-routines.json, computer-settings.json and
app-notes.json) into the database, once: when the server starts, the files are there and the tables are empty. All of it
is saved in one step, or none; the files are then renamed to end in .imported. The data of a SQLite file (FlowDesk was
tried without FLOWDESK_DATABASE_URL first) moves to PostgreSQL the same way.
"""

from __future__ import annotations

import json
import logging
from pathlib import Path

import sqlalchemy as sa

from . import database as db

logger = logging.getLogger("flowdesk_server")

DONE = "moved_files"
ROUTINES, SETTINGS, NOTES = "web-routines.json", "computer-settings.json", "app-notes.json"


def _stores() -> dict:
    from .computer_settings import SettingsDefaults
    from .devices import DeviceStore
    from .notes import AppNoteStore
    from .routines import RoutineStore

    return {s.sql.name: s for s in (DeviceStore, RoutineStore, SettingsDefaults, AppNoteStore)}


def _empty(connection: sa.Connection) -> bool:
    return not any(connection.scalar(sa.select(sa.func.count()).select_from(store.sql)) for store in _stores().values())


def _names(devices_json: Path) -> list[Path]:
    return [devices_json, *(devices_json.with_name(n) for n in (ROUTINES, SETTINGS, NOTES))]


def _load(path: Path, kind: type):
    try:
        value = json.loads(path.read_text(encoding="utf-8") or ("[]" if kind is list else "{}"))
    except (OSError, ValueError):
        value = None
    if not isinstance(value, kind):
        raise db.DatabaseError(f"{path} cannot be read, so nothing was moved to the database. Put a good copy back, or move the "
                               "file away to start without what it held.")
    return value


def read(database: db.Database, connection: sa.Connection, devices_json: Path) -> db.Moved | None:
    """What there is to move into this database, or None."""
    done = database.info(connection, DONE)
    if done is not None or not _empty(connection):
        return None
    sqlite = devices_json.with_name(db.SQLITE_NAME)
    if not database.on_sqlite and sqlite.is_file():
        earlier = db.Database.beside(devices_json)
        try:
            rows = {name: [store.to_row(database, item) for item in store(earlier).items] for name, store in _stores().items()}
        finally:
            earlier.close()
        return db.Moved(rows, [sqlite], str(earlier))
    files = [f for f in _names(devices_json) if f.is_file()]
    return db.Moved(_from_json(database, devices_json), files, "its JSON files") if files else None


def _from_json(database: db.Database, devices_json: Path) -> dict[str, list[dict]]:
    from .computer_settings import SavedDefaults, stored_defaults
    from .devices import Device
    from .notes import AppNote
    from .routines import WebRoutine

    _, routines, settings, notes = _names(devices_json)
    stores = _stores()

    def items(path: Path, cls, **extra) -> list:
        known = cls.__dataclass_fields__
        return [cls(**{**{k: v for k, v in raw.items() if k in known}, **extra})
                for raw in (_load(path, list) if path.is_file() else []) if isinstance(raw, dict)]

    try:
        found = {
            "computers": items(devices_json, Device),
            # They were everyone's until now, and stay so.
            "web_routines": items(routines, WebRoutine, shared=True, owner=""),
            "default_settings": [SavedDefaults(values=stored_defaults(_load(settings, dict)))] if settings.is_file() else [],
            "app_notes": items(notes, AppNote),
        }
    except TypeError as error:
        raise db.DatabaseError(f"FlowDesk's JSON files in {devices_json.parent} are not complete, so nothing was moved to the "
                               f"database: {error}") from None
    return {name: [stores[name].to_row(database, i) for i in rows] for name, rows in found.items()}


def write(database: db.Database, connection: sa.Connection, moved: db.Moved) -> None:
    for name, store in _stores().items():
        rows = moved.rows.get(name) or []
        if rows:
            connection.execute(store.sql.insert(), [{**row, "position": n} for n, row in enumerate(rows, 1)])
        saved = connection.scalar(sa.select(sa.func.count()).select_from(store.sql))
        if saved != len(rows):
            raise db.DatabaseError(f"Moving FlowDesk's data stopped: {saved} of {len(rows)} {name} arrived. Nothing was changed.")
        connection.execute(db.revisions.update().where(db.revisions.c.name == name).values(number=db.revisions.c.number + 1))
    database.set_info(connection, DONE, json.dumps({f.name: db.token_digest(f.read_bytes()) for f in moved.files}))


def put_aside(database: db.Database, devices_json: Path) -> None:
    """Renames the files that were moved. Runs at every start, for a move that stopped before the renaming."""
    if database.on_sqlite:
        there = [f for f in _names(devices_json) if f.is_file()]
    else:
        there = [f for f in (*_names(devices_json), devices_json.with_name(db.SQLITE_NAME)) if f.is_file()]
    if not there:
        return
    with database.begin(reads=True) as connection:
        done = json.loads(database.info(connection, DONE) or "{}")
    for file in there:
        if done.get(file.name) != db.token_digest(file.read_bytes()):
            logger.warning("%s was not moved to the database, which already has FlowDesk's data. It is not used.", file)
            continue
        target, number = file.with_name(file.name + ".imported"), 2
        while target.exists():
            target, number = file.with_name(f"{file.name}.imported-{number}"), number + 1
        try:
            file.rename(target)
        except OSError as error:
            logger.warning("%s is in the database now but could not be renamed (%s). Move it away.", file, error.strerror)
