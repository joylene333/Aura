"""FlowDesk's database: PostgreSQL (FLOWDESK_DATABASE_URL), or without one a SQLite file beside the earlier JSON files
(.flowdesk/flowdesk.db), for trying FlowDesk on one computer. Both have the same tables and the same encryption.

Tables: computers, web_routines (learned web tasks), default_settings, app_notes and audit_log (who paired or removed a
computer, made a key or changed settings). Alembic numbers each change to them (migrations/).

- Pairing tokens and A2A keys are stored as SHA-256 hashes only (devices.py). Settings and learned web tasks are encrypted
  here, before they reach the database, with FLOWDESK_DATA_KEY, which is never in the database.
- Never stored: provider keys, run tokens, screenshots, the progress of running tasks.
- Each store (see Table) keeps what it holds in memory as well. Reading never waits for the database, so a slow one
  cannot freeze connected computers, and work goes on while it is down. A change is written first and shows only once it
  is saved; call changes beside the main loop (asyncio.to_thread). Changes other programs make, such as
  flowdesk-devices, are noticed within a few seconds (watch).
"""

from __future__ import annotations

import base64
import copy
import hashlib
import ipaddress
import json
import logging
import os
import re
import secrets
import threading
import time
from collections.abc import Iterator
from contextlib import contextmanager
from dataclasses import dataclass, field
from datetime import datetime, timedelta, timezone
from pathlib import Path

import sqlalchemy as sa
from cryptography.fernet import Fernet, InvalidToken
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.kdf.hkdf import HKDF
from sqlalchemy.engine import URL, make_url

from .config import env

logger = logging.getLogger("flowdesk_server")

AUDIT_DAYS = 180
WATCH_SECONDS = 2.0
CONNECT_SECONDS = 5
STATEMENT_SECONDS = 5
MIN_KEY_LENGTH = 32
SQLITE_NAME = "flowdesk.db"
KEY_FILE = "data.key"
VERSION_TABLE = "flowdesk_schema_version"
_START_LOCK = 0x464C4F57  # one server at a time sets up a PostgreSQL database
_CHECK_TEXT = "flowdesk"

metadata = sa.MetaData()
computers = sa.Table(
    "computers", metadata,
    sa.Column("id", sa.Text, primary_key=True), sa.Column("position", sa.BigInteger, nullable=False),
    sa.Column("name", sa.Text, nullable=False), sa.Column("owner", sa.Text), sa.Column("created_at", sa.Text, nullable=False),
    sa.Column("token_hash", sa.Text, nullable=False), sa.Column("a2a_key_hash", sa.Text, nullable=False),
    sa.Column("a2a_key_created_at", sa.Text, nullable=False), sa.Column("download_folder", sa.Text, nullable=False),
    sa.Column("settings", sa.Text), sa.Column("app_names", sa.Text))
web_routines = sa.Table(
    "web_routines", metadata,
    sa.Column("id", sa.Text, primary_key=True), sa.Column("position", sa.BigInteger, nullable=False),
    sa.Column("owner", sa.Text, nullable=False), sa.Column("shared", sa.Boolean, nullable=False),
    sa.Column("computer", sa.Text), sa.Column("source", sa.Text, nullable=False), sa.Column("approved", sa.Boolean, nullable=False),
    sa.Column("created_at", sa.Text, nullable=False), sa.Column("updated_at", sa.Text, nullable=False),
    sa.Column("content", sa.Text, nullable=False))
default_settings = sa.Table(
    "default_settings", metadata,
    sa.Column("id", sa.Text, primary_key=True), sa.Column("position", sa.BigInteger, nullable=False),
    sa.Column("content", sa.Text, nullable=False))
app_notes = sa.Table(
    "app_notes", metadata,
    sa.Column("id", sa.Text, primary_key=True), sa.Column("position", sa.BigInteger, nullable=False),
    sa.Column("application", sa.Text, nullable=False), sa.Column("note", sa.Text, nullable=False),
    sa.Column("approved", sa.Boolean, nullable=False), sa.Column("source", sa.Text, nullable=False), sa.Column("computer", sa.Text),
    sa.Column("created_at", sa.Text, nullable=False), sa.Column("updated_at", sa.Text, nullable=False))
audit_log = sa.Table(
    "audit_log", metadata,
    sa.Column("id", sa.BigInteger().with_variant(sa.Integer, "sqlite"), primary_key=True, autoincrement=True),
    sa.Column("at", sa.Text, nullable=False, index=True), sa.Column("actor", sa.Text, nullable=False),
    sa.Column("action", sa.Text, nullable=False), sa.Column("computer_id", sa.Text), sa.Column("computer", sa.Text),
    sa.Column("detail", sa.Text, nullable=False))
revisions = sa.Table("revisions", metadata, sa.Column("name", sa.Text, primary_key=True), sa.Column("number", sa.BigInteger, nullable=False))
server_info = sa.Table("server_info", metadata, sa.Column("name", sa.Text, primary_key=True), sa.Column("value", sa.Text, nullable=False))


class DatabaseError(RuntimeError):
    """What is wrong with the database or its settings, in words for the person who runs the server."""


class DatabaseUnavailable(DatabaseError):
    """The database did not answer, or not in time."""


class WrongDataKey(DatabaseError):
    pass


def now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


# ---- encryption --------------------------------------------------------------------------------


class Vault:
    """Encrypts and decrypts stored text with FLOWDESK_DATA_KEY: the first key encrypts, any of them decrypts."""

    def __init__(self, keys: list[str]):
        if not keys:
            raise DatabaseError("Set FLOWDESK_DATA_KEY: the key that encrypts stored settings and learned web tasks. Make one "
                                'with: python -c "import secrets; print(secrets.token_urlsafe(32))"')
        if any(len(k) < MIN_KEY_LENGTH for k in keys):
            raise DatabaseError(f"FLOWDESK_DATA_KEY must be a random string of at least {MIN_KEY_LENGTH} characters. Make one "
                                'with: python -c "import secrets; print(secrets.token_urlsafe(32))"')
        self._keys = [Fernet(base64.urlsafe_b64encode(
            HKDF(algorithm=hashes.SHA256(), length=32, salt=None, info=b"flowdesk data key").derive(k.encode()))) for k in keys]

    def encrypt(self, value, place: str) -> str:
        """`place` (table, column and row) is sealed in with the value, so text moved to another row does not open."""
        return self._keys[0].encrypt(json.dumps([place, value]).encode()).decode()

    def decrypt(self, text: str, place: str):
        value, _ = self.open(text, place)
        return value

    def open(self, text: str, place: str) -> tuple[object, int]:
        """The value, and which key opened it."""
        for number, key in enumerate(self._keys):
            try:
                sealed, value = json.loads(key.decrypt(text.encode()))
            except InvalidToken:
                continue
            if sealed != place:
                break
            return value, number
        raise WrongDataKey(f"The stored text of {place.split(':')[0]} cannot be opened with FLOWDESK_DATA_KEY.")


def data_keys() -> list[str]:
    """FLOWDESK_DATA_KEY: one key, or while changing it the new one and the old one, with a comma between them."""
    return [k for k in re.split(r"[\s,]+", env("DATA_KEY")) if k]


def _key_file(folder: Path, create: bool) -> list[str]:
    """The key for a SQLite database when FLOWDESK_DATA_KEY is not set, in a file only this account can read."""
    path = folder / KEY_FILE
    if create and not path.exists():
        try:
            with os.fdopen(os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w") as f:
                f.write(secrets.token_urlsafe(32))
        except FileExistsError:
            pass
    try:
        return [k for k in [path.read_text(encoding="utf-8").strip()] if k]
    except FileNotFoundError:
        return []


# ---- the address -------------------------------------------------------------------------------


def _is_local(host: str) -> bool:
    if not host or host.startswith("/") or host.lower() == "localhost":
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def checked_url(text: str) -> URL:
    """The database's address, ready for SQLAlchemy. On another machine the connection must be encrypted and the
    server's certificate checked. Messages never show the address as given: it holds a password."""
    try:
        url = make_url(text.strip().replace("postgres://", "postgresql://", 1))
    except (sa.exc.ArgumentError, ValueError):
        raise DatabaseError("FLOWDESK_DATABASE_URL is not a database address. Write it as "
                            "postgresql://<user>:<password>@host:5432/flowdesk (in the password, write @ as %40, / as %2F, "
                            ": as %3A, # as %23 and % as %25).") from None
    kind = url.drivername.split("+")[0]
    if kind == "sqlite":
        return url.set(drivername="sqlite")
    if kind != "postgresql":
        raise DatabaseError("FLOWDESK_DATABASE_URL must start with postgresql:// (or sqlite:///).")
    if not url.database:
        raise DatabaseError("FLOWDESK_DATABASE_URL has no database name. It goes after the host: postgresql://<user>:<password>@host:5432/flowdesk")
    query = dict(url.query)
    hosts = [h for value in (url.host, query.get("host")) if value for part in ([value] if isinstance(value, str) else value)
             for h in part.split(",")]
    if not all(_is_local(h.rsplit(":", 1)[0] if h.count(":") == 1 else h) for h in hosts):
        mode = str(query.setdefault("sslmode", "verify-full"))
        if mode in ("verify-full", "verify-ca"):
            query.setdefault("sslrootcert", "system")
        elif env("DATABASE_ALLOW_UNVERIFIED").strip().lower() in ("1", "true", "yes", "on"):
            logger.warning("The connection to the database on another machine is not checked (sslmode=%s): for a test network only.", mode)
        else:
            raise DatabaseError(
                f"The database is on another machine and FLOWDESK_DATABASE_URL has sslmode={mode}, so its certificate would not be "
                "checked. Use sslmode=verify-full, with sslrootcert=<the file with your certificate authority's certificate>. On a "
                "test network without certificates, set FLOWDESK_DATABASE_ALLOW_UNVERIFIED=true.")
    return url.set(drivername="postgresql+psycopg", query=query)


def shown(url: URL) -> str:
    """The address for logs: no password, no options."""
    if url.drivername == "sqlite":
        return f"the SQLite file {url.database}"
    return f"PostgreSQL database {url.database} on {url.host or 'this computer'}" + (f":{url.port}" if url.port else "")


# ---- the database ------------------------------------------------------------------------------


def _sqlite_connected(connection, _record) -> None:
    """SQLite's own transactions: Python's sqlite3 otherwise starts them late, and never for changes to tables."""
    connection.isolation_level = None
    connection.execute("PRAGMA secure_delete=ON")  # removed text does not stay in the file


def _sqlite_begun(connection: sa.Connection) -> None:
    connection.exec_driver_sql("BEGIN" if connection.get_execution_options().get("flowdesk_reads") else "BEGIN IMMEDIATE")


def _postgres_connected(connection, _record) -> None:
    with connection.cursor() as cursor:
        for name in ("statement_timeout", "lock_timeout"):
            cursor.execute("SELECT set_config(%s, %s, false)", (name, str(STATEMENT_SECONDS * 1000)))
    connection.commit()


@dataclass
class Moved:
    """What an import read: the rows of each table, and the files to put aside once they are saved."""

    rows: dict[str, list[dict]]
    files: list[Path]
    source: str


class Database:
    """An open database: its tables are up to date, and FLOWDESK_DATA_KEY opens it."""

    def __init__(self, url: str | URL, keys: list[str], *, folder: Path | None = None, forget_encrypted: bool = False):
        """`folder`: where an earlier version kept its files, moved in if the tables are empty (see moving.py)."""
        self.url = checked_url(url) if isinstance(url, str) else url
        self.vault = Vault(keys)
        self.tables: dict[str, Table] = {}
        self._watching: threading.Event | None = None
        self.engine = self._make_engine()
        try:
            self._set_up(folder, forget_encrypted)
        except BaseException:
            self.engine.dispose()
            raise

    @classmethod
    def beside(cls, devices_json: str | os.PathLike, **options) -> "Database":
        """The SQLite database in the folder where devices.json is or was, with the data of the JSON files there."""
        path = Path(devices_json)
        folder = path.parent
        try:
            folder.mkdir(parents=True, exist_ok=True)
            given = data_keys()
            keys = [*given, *_key_file(folder, create=not given)]
        except OSError as error:
            raise DatabaseError(f"FlowDesk cannot use its folder {folder}: {error.strerror}.") from None
        return cls(URL.create("sqlite", database=str(folder / SQLITE_NAME)), keys, folder=path, **options)

    @classmethod
    def from_settings(cls, devices_json: str, **options) -> "Database":
        """The database of FLOWDESK_DATABASE_URL, or without one the SQLite file."""
        address = env("DATABASE_URL").strip()
        if not address:
            return cls.beside(devices_json, **options)
        return cls(address, data_keys(), folder=Path(devices_json), **options)

    @property
    def on_sqlite(self) -> bool:
        return self.url.drivername == "sqlite"

    def __str__(self) -> str:
        return shown(self.url)

    def _make_engine(self) -> sa.Engine:
        if self.on_sqlite:
            path = self.url.database
            if path and path != ":memory:" and not os.path.exists(path):
                os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
                os.close(os.open(path, os.O_CREAT, 0o600))  # only this account can read it
            engine = sa.create_engine(self.url, connect_args={"timeout": STATEMENT_SECONDS, "check_same_thread": False}, hide_parameters=True)
            sa.event.listen(engine, "connect", _sqlite_connected)
            sa.event.listen(engine, "begin", _sqlite_begun)
            return engine
        try:
            engine = sa.create_engine(
                self.url, hide_parameters=True, pool_pre_ping=True, pool_size=5, max_overflow=5, pool_timeout=CONNECT_SECONDS,
                pool_recycle=1800, connect_args={"connect_timeout": CONNECT_SECONDS, "application_name": "flowdesk-server",
                                                 "prepare_threshold": None, "keepalives_idle": 30, "tcp_user_timeout": 10000})
        except ImportError:
            raise DatabaseError('PostgreSQL needs one more package: pip install "psycopg[binary]" (or install this server as '
                                "flowdesk-server[postgres]).") from None
        sa.event.listen(engine, "connect", _postgres_connected)
        return engine

    @contextmanager
    def begin(self, reads: bool = False) -> Iterator[sa.Connection]:
        """A transaction: all of it is saved, or none. Raises DatabaseUnavailable when the database does not answer."""
        try:
            with self.engine.connect() as connection:
                if reads:
                    connection = connection.execution_options(flowdesk_reads=True)
                with connection.begin():
                    yield connection
        except sa.exc.SQLAlchemyError as error:
            # Only the first line, without the statement: details can hold stored values.
            words = str(getattr(error, "orig", None) or type(error).__name__).strip().splitlines()[0][:300]
            raise DatabaseUnavailable(f"FlowDesk's database did not answer ({self}): {words}") from None

    # ---- starting ----

    def _set_up(self, folder: Path | None, forget_encrypted: bool) -> None:
        from . import moving

        moved: Moved | None = None
        with self.begin() as connection:
            if not self.on_sqlite:
                connection.exec_driver_sql("SET LOCAL statement_timeout = 120000")
                connection.exec_driver_sql("SET LOCAL lock_timeout = 60000")
                connection.execute(sa.select(sa.func.pg_advisory_xact_lock(_START_LOCK)))
            if sa.inspect(connection).has_table("alembic_version"):
                raise DatabaseError(f"The {self} belongs to another program. Give FlowDesk a database of its own.")
            self._migrate(connection)
            self._check_key(connection, forget_encrypted)
            if folder is not None:
                moved = moving.read(self, connection, folder)
                if moved is not None:
                    moving.write(self, connection, moved)
            self.forget_old_audit(connection)
        if moved is not None:
            counts = ", ".join(f"{len(rows)} {name.replace('_', ' ')}" for name, rows in moved.rows.items())
            logger.info("Moved FlowDesk's data from %s to %s: %s", moved.source, self, counts)
        if folder is not None:
            moving.put_aside(self, folder)

    @staticmethod
    def _migrate(connection: sa.Connection) -> None:
        logging.getLogger("alembic").setLevel(logging.WARNING)  # before it is imported: it logs its own start
        from alembic import command
        from alembic.config import Config

        config = Config()
        config.set_main_option("script_location", str(Path(__file__).parent / "migrations").replace("%", "%%"))
        config.attributes["connection"] = connection
        try:
            command.upgrade(config, "head")
        except Exception as error:
            if type(error).__name__ == "CommandError":  # a revision this version does not know
                raise DatabaseError("FlowDesk's database was set up by a newer FlowDesk server. Update this one.") from None
            raise

    def _check_key(self, connection: sa.Connection, forget_encrypted: bool) -> None:
        sealed = self.info(connection, "key_check")
        if sealed is None:
            self.set_info(connection, "key_check", self.vault.encrypt(_CHECK_TEXT, "key_check"))
            return
        try:
            _, number = self.vault.open(sealed, "key_check")
        except WrongDataKey:
            if not forget_encrypted:
                raise WrongDataKey(
                    f"FLOWDESK_DATA_KEY is not the key the {self} was written with. Put the earlier key back. To change the key, "
                    "set both: the new one, a comma, and the earlier one. If the earlier key is lost, `flowdesk-devices "
                    "forget-encrypted` keeps the paired computers and removes the stored settings and learned web tasks.") from None
            connection.execute(web_routines.delete())
            connection.execute(default_settings.delete())
            connection.execute(computers.update().values(settings=None, app_names=None))
            self.audit(connection, "encrypted-data.forgotten", "command line")
        else:
            if number == 0:
                return
            for table, columns in ((computers, ("settings", "app_names")), (web_routines, ("content",)), (default_settings, ("content",))):
                for row in connection.execute(sa.select(table)).mappings().all():
                    values = {}
                    for column in columns:
                        if row[column] is not None:
                            place = f"{table.name}.{column}:{row['id']}"
                            values[column] = self.vault.encrypt(self.vault.decrypt(row[column], place), place)
                    if values:  # a computer without settings of its own has nothing to encrypt
                        connection.execute(table.update().where(table.c.id == row["id"]).values(**values))
            logger.info("Stored text is now encrypted with the new FLOWDESK_DATA_KEY; the earlier key can be removed")
        self.set_info(connection, "key_check", self.vault.encrypt(_CHECK_TEXT, "key_check"))

    # ---- small things kept ----

    @staticmethod
    def info(connection: sa.Connection, name: str) -> str | None:
        return connection.scalar(sa.select(server_info.c.value).where(server_info.c.name == name))

    @staticmethod
    def set_info(connection: sa.Connection, name: str, value: str) -> None:
        if connection.execute(server_info.update().where(server_info.c.name == name).values(value=value)).rowcount == 0:
            connection.execute(server_info.insert().values(name=name, value=value))

    # ---- the audit log ----

    @staticmethod
    def audit(connection: sa.Connection, action: str, actor: str, computer=None, detail: str = "") -> None:
        """Who did what, and when. Never a key or a request."""
        connection.execute(audit_log.insert().values(
            at=now(), action=action, actor=actor or "server", detail=detail,
            computer_id=getattr(computer, "id", None), computer=getattr(computer, "name", None)))

    @staticmethod
    def forget_old_audit(connection: sa.Connection) -> None:
        oldest = (datetime.now(timezone.utc) - timedelta(days=AUDIT_DAYS)).isoformat(timespec="seconds")
        connection.execute(audit_log.delete().where(audit_log.c.at < oldest))

    def audit_entries(self, days: int = AUDIT_DAYS, limit: int = 1000) -> list[dict]:
        """The latest entries, the newest first."""
        since = (datetime.now(timezone.utc) - timedelta(days=days)).isoformat(timespec="seconds")
        with self.begin(reads=True) as connection:
            rows = connection.execute(sa.select(audit_log).where(audit_log.c.at >= since).order_by(audit_log.c.id.desc()).limit(limit))
            return [dict(r) for r in rows.mappings()]

    # ---- changes made elsewhere ----

    def watch(self, seconds: float = WATCH_SECONDS) -> None:
        """Notices changes other programs make to the tables, in a thread of its own."""
        if self._watching is not None:
            return
        stopped = self._watching = threading.Event()

        def look() -> None:
            answering, cleaned = True, time.monotonic()
            while not stopped.wait(seconds):
                try:
                    with self.begin(reads=True) as connection:
                        numbers = dict(connection.execute(sa.select(revisions.c.name, revisions.c.number)).tuples().all())
                    for name, table in list(self.tables.items()):
                        if numbers.get(name) != table.revision:
                            table.refresh()
                    if time.monotonic() - cleaned > 24 * 3600:
                        cleaned = time.monotonic()
                        with self.begin() as connection:
                            self.forget_old_audit(connection)
                    if not answering:
                        logger.info("FlowDesk's database answers again")
                    answering = True
                except DatabaseError as error:
                    if answering:
                        logger.error("%s. Connected computers stay connected and known requests go on; changes cannot be saved "
                                     "until it answers.", error)
                    answering = False
                except Exception:
                    logger.exception("Looking for changes in FlowDesk's database failed")

        threading.Thread(target=look, name="flowdesk-database", daemon=True).start()

    def close(self) -> None:
        if self._watching is not None:
            self._watching.set()
        self.engine.dispose()


# ---- a store -----------------------------------------------------------------------------------


@dataclass
class _State:
    revision: int
    items: list
    positions: dict[str, int]


@dataclass
class Change:
    """A change being made: edit `items` in place. What is written is what differs at the end."""

    items: list
    entries: list[tuple] = field(default_factory=list)

    def audit(self, action: str, actor: str, computer=None, detail: str = "") -> None:
        self.entries.append((action, actor, computer, detail))


class _Unchanged(Exception):
    pass


class Table:
    """What a store keeps: a list of items with an `id`, in the database and in memory. Items handed out are not
    edited by callers."""

    sql: sa.Table

    def __init__(self, where: Database | str | os.PathLike):
        self.database = where if isinstance(where, Database) else Database.beside(Path(where).with_name("devices.json"))
        self._writing = threading.Lock()
        self._asked = 0.0
        with self.database.begin(reads=True) as connection:
            self._state = self._read(connection)
        self.database.tables[self.sql.name] = self

    # How an item is stored; the subclasses say.
    @classmethod
    def to_row(cls, database: Database, item) -> dict:
        raise NotImplementedError

    @classmethod
    def from_row(cls, database: Database, row) -> object:
        raise NotImplementedError

    @property
    def items(self) -> list:
        return self._state.items

    @property
    def revision(self) -> int:
        return self._state.revision

    def _read(self, connection: sa.Connection) -> _State:
        # The number first: a change saved in between is then read again, rather than missed.
        number = connection.scalar(sa.select(revisions.c.number).where(revisions.c.name == self.sql.name)) or 0
        rows = connection.execute(sa.select(self.sql).order_by(self.sql.c.position, self.sql.c.id)).mappings().all()
        return _State(number, [self.from_row(self.database, r) for r in rows], {r["id"]: r["position"] for r in rows})

    def refresh(self) -> None:
        """Reads the table again if another program changed it."""
        with self._writing, self.database.begin(reads=True) as connection:
            number = connection.scalar(sa.select(revisions.c.number).where(revisions.c.name == self.sql.name))
            if number != self._state.revision:
                self._state = self._read(connection)

    def missed(self) -> None:
        """Something asked for is not in memory: another program may have just added it. (Not looked up again and
        again when wrong keys come in quickly.)"""
        if time.monotonic() - self._asked > 0.25:
            self._asked = time.monotonic()
            self.refresh()

    @contextmanager
    def change(self) -> Iterator[Change]:
        """A change, seen by others only once it is saved. Two programs' changes wait for each other, and the second
        starts from what the first saved."""
        try:
            with self._writing:
                with self.database.begin() as connection:
                    connection.execute(revisions.update().where(revisions.c.name == self.sql.name).values(number=revisions.c.number + 1))
                    number = connection.scalar(sa.select(revisions.c.number).where(revisions.c.name == self.sql.name))
                    state = self._state if number == self._state.revision + 1 else self._read(connection)
                    change = Change(copy.deepcopy(state.items))
                    yield change
                    positions = self._write(connection, state, change.items)
                    for entry in change.entries:
                        self.database.audit(connection, *entry)
                self._state = _State(number, change.items, positions)
        except _Unchanged:
            pass

    def _write(self, connection: sa.Connection, state: _State, items: list) -> dict[str, int]:
        table = self.sql
        before = {i.id: i for i in state.items}
        after = {i.id for i in items}
        gone = [i for i in before if i not in after]
        edited = [i for i in items if i.id in before and i != before[i.id]]
        new = [i for i in items if i.id not in before]
        if not (gone or edited or new):
            raise _Unchanged
        positions = {k: v for k, v in state.positions.items() if k in after}
        for item_id in gone:
            connection.execute(table.delete().where(table.c.id == item_id))
        for item in edited:
            connection.execute(table.update().where(table.c.id == item.id).values(**self.to_row(self.database, item)))
        last = max(state.positions.values(), default=0)
        for number, item in enumerate(new, last + 1):
            positions[item.id] = number
            connection.execute(table.insert().values(**self.to_row(self.database, item), position=number))
        return positions


def token_digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()
