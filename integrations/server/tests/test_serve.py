"""`flowdesk-server` reads .env, listens on 127.0.0.1:2024 by default, and serves the FlowDesk app."""

import os

import uvicorn

from flowdesk_server import config as config_module
from flowdesk_server import serve
from flowdesk_server.server import app


def test_flowdesk_server_reads_the_env_file_and_runs_the_app(tmp_path, monkeypatch, capsys):
    calls = []
    monkeypatch.setattr(uvicorn, "run", lambda *args, **kwargs: calls.append((args, kwargs)))
    monkeypatch.delenv("FLOWDESK_PORT", raising=False)
    monkeypatch.delenv("FLOWDESK_HOST", raising=False)
    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "")   # so the value the file sets is undone afterwards
    monkeypatch.delenv("FLOWDESK_A2A_WAIT_SECONDS")
    env_file = tmp_path / "server.env"
    env_file.write_text("FLOWDESK_A2A_WAIT_SECONDS=42\nFLOWDESK_ADMIN_TOKEN=from-file\n")
    config_module.get_config.cache_clear()

    assert serve.main(["--env-file", str(env_file)]) == 0

    [(args, kwargs)] = calls
    assert args == (app,) and (kwargs["host"], kwargs["port"]) == ("127.0.0.1", 2024)
    assert os.environ["FLOWDESK_A2A_WAIT_SECONDS"] == "42"
    assert os.environ["FLOWDESK_ADMIN_TOKEN"] == "admin-secret"   # the real environment wins over the file
    out = capsys.readouterr().out
    assert "Admin page:  http://localhost:2024/flowdesk/" in out and "A2A agent:   http://localhost:2024/flowdesk/a2a" in out


def test_host_and_port_come_from_the_command_line_or_the_environment(monkeypatch):
    calls = []
    monkeypatch.setattr(uvicorn, "run", lambda *args, **kwargs: calls.append(kwargs))
    monkeypatch.setenv("FLOWDESK_PORT", "2030")
    serve.main(["--env-file", "", "--host", "0.0.0.0"])
    assert (calls[0]["host"], calls[0]["port"]) == ("0.0.0.0", 2030)
