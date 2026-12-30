import asyncio
import os
import shutil
import socket
import subprocess
import time

import pytest

from flowdesk_server import config as config_module
from flowdesk_server import limits, server
from flowdesk_server.broker import MemoryBroker, set_broker
from flowdesk_server.devices import DeviceStore
from flowdesk_server.this_computer import ITSELF


TEST_KEY = "test-data-key-" * 3
"""Encrypts what the tests store."""


@pytest.fixture(scope="session")
def postgres():
    """The address of an empty PostgreSQL database for this run, or None. FLOWDESK_TEST_DATABASE_URL is a PostgreSQL
    server's address with a login that may create databases: every test then runs on it, instead of on SQLite."""
    address = os.environ.get("FLOWDESK_TEST_DATABASE_URL")
    if not address:
        yield None
        return
    import sqlalchemy as sa

    url = sa.make_url(address).set(drivername="postgresql+psycopg")
    name = f"flowdesk_test_{os.getpid()}"
    server_ = sa.create_engine(url, isolation_level="AUTOCOMMIT")
    with server_.connect() as connection:
        connection.exec_driver_sql(f"CREATE DATABASE {name}")
    yield url.set(database=name).render_as_string(hide_password=False).replace("+psycopg", "")
    with server_.connect() as connection:
        connection.exec_driver_sql(f"DROP DATABASE {name} WITH (FORCE)")
    server_.dispose()


def empty(address: str) -> None:
    import sqlalchemy as sa

    engine = sa.create_engine(address.replace("postgresql:", "postgresql+psycopg:"), poolclass=sa.NullPool)
    with engine.begin() as connection:
        connection.exec_driver_sql("DROP SCHEMA public CASCADE")
        connection.exec_driver_sql("CREATE SCHEMA public")


@pytest.fixture
def open_database(tmp_path, postgres):
    """Opens the test's database as a (re)started server would, on SQLite or PostgreSQL."""
    from flowdesk_server.database import Database

    if postgres:
        empty(postgres)
    opened = []

    def open_(keys=(TEST_KEY,), **options):
        address = postgres or f"sqlite:///{tmp_path / 'flowdesk.db'}"
        opened.append(Database(address, list(keys), folder=tmp_path / "devices.json", **options))
        return opened[-1]

    yield open_
    for database in opened:
        database.close()


@pytest.fixture(autouse=True)
def flowdesk_env(tmp_path, monkeypatch, open_database):
    limits.reset()
    monkeypatch.setenv("FLOWDESK_SIGNING_KEY", "test-signing-key")
    monkeypatch.setenv("FLOWDESK_PUBLIC_URL", "http://lg.test")
    monkeypatch.setenv("FLOWDESK_SERVER_URL", "")  # for the RobilityFlow component; a test sets the address of its server
    monkeypatch.setenv("FLOWDESK_LLM_API_KEY", "test-api-key")
    monkeypatch.setenv("FLOWDESK_ADMIN_TOKEN", "admin-secret")
    monkeypatch.delenv("REDIS_URI", raising=False)
    config_module.get_config.cache_clear()
    monkeypatch.delenv("FLOWDESK_DATABASE_URL", raising=False)
    monkeypatch.delenv("FLOWDESK_DATA_KEY", raising=False)
    store = DeviceStore(open_database())
    server.set_device_store(store)
    broker = MemoryBroker()
    set_broker(broker)
    yield store, broker
    set_broker(None)
    server.set_device_store(None)
    config_module.get_config.cache_clear()


@pytest.fixture
def store(flowdesk_env):
    return flowdesk_env[0]


@pytest.fixture
def broker(flowdesk_env):
    return flowdesk_env[1]


@pytest.fixture
def redis_url():
    binary = shutil.which("redis-server")
    if not binary:
        pytest.skip("redis-server is not installed")
    with socket.socket() as s:
        s.bind((ITSELF, 0))
        port = s.getsockname()[1]
    proc = subprocess.Popen([binary, "--port", str(port), "--save", "", "--appendonly", "no"],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    deadline = time.time() + 5
    while time.time() < deadline:
        try:
            socket.create_connection((ITSELF, port), timeout=0.2).close()
            break
        except OSError:
            time.sleep(0.05)
    yield f"redis://{ITSELF}:{port}/0"
    proc.terminate()
    proc.wait()


def everything_stored(database) -> str:
    """All the text in the database, as someone with a copy of it would see it."""
    import sqlalchemy as sa

    from flowdesk_server.database import metadata

    with database.begin(reads=True) as connection:
        text = "\n".join(str(dict(row)) for table in metadata.sorted_tables for row in connection.execute(sa.select(table)).mappings())
    if database.on_sqlite:
        with open(database.url.database, "rb") as f:
            text += f.read().decode("latin-1")
    return text
