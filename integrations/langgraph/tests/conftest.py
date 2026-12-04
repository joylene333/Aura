import asyncio
import os
import shutil
import socket
import subprocess
import time

import pytest

from aura_langgraph import config as config_module
from aura_langgraph import server
from aura_langgraph.broker import MemoryBroker, set_broker
from aura_langgraph.devices import DeviceStore


@pytest.fixture(autouse=True)
def aura_env(tmp_path, monkeypatch):
    monkeypatch.setenv("AURA_SIGNING_KEY", "test-signing-key")
    monkeypatch.setenv("AURA_PUBLIC_URL", "http://lg.test")
    monkeypatch.setenv("AURA_LLM_API_KEY", "sk-test")
    monkeypatch.setenv("AURA_ADMIN_TOKEN", "admin-secret")
    monkeypatch.delenv("REDIS_URI", raising=False)
    config_module.get_config.cache_clear()
    store = DeviceStore(tmp_path / "devices.json")
    server.set_device_store(store)
    broker = MemoryBroker()
    set_broker(broker)
    yield store, broker
    set_broker(None)
    server.set_device_store(None)
    config_module.get_config.cache_clear()


@pytest.fixture
def store(aura_env):
    return aura_env[0]


@pytest.fixture
def broker(aura_env):
    return aura_env[1]


@pytest.fixture
def redis_url():
    binary = shutil.which("redis-server")
    if not binary:
        pytest.skip("redis-server is not installed")
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    proc = subprocess.Popen([binary, "--port", str(port), "--save", "", "--appendonly", "no"],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    deadline = time.time() + 5
    while time.time() < deadline:
        try:
            socket.create_connection(("127.0.0.1", port), timeout=0.2).close()
            break
        except OSError:
            time.sleep(0.05)
    yield f"redis://127.0.0.1:{port}/0"
    proc.terminate()
    proc.wait()
