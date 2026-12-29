"""`flowdesk-server` reads .env, listens on this computer only, port 2024, by default, and serves the FlowDesk app."""

import os

import pytest
import uvicorn

from flowdesk_server import config as config_module
from flowdesk_server import serve
from flowdesk_server.server import app
from flowdesk_server.this_computer import EVERYWHERE, ITSELF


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
    assert args == (app,) and (kwargs["host"], kwargs["port"]) == (ITSELF, 2024)
    assert os.environ["FLOWDESK_A2A_WAIT_SECONDS"] == "42"
    assert os.environ["FLOWDESK_ADMIN_TOKEN"] == "admin-secret"   # the real environment wins over the file
    out = capsys.readouterr().out
    assert f"Admin page:  http://{ITSELF}:2024/flowdesk/" in out and f"A2A agent:   http://{ITSELF}:2024/flowdesk/a2a" in out


def test_host_and_port_come_from_the_command_line_or_the_environment(monkeypatch):
    calls = []
    monkeypatch.setattr(uvicorn, "run", lambda *args, **kwargs: calls.append(kwargs))
    monkeypatch.setenv("FLOWDESK_PORT", "2030")
    serve.main(["--env-file", "", "--host", EVERYWHERE[0]])
    assert (calls[0]["host"], calls[0]["port"]) == (EVERYWHERE[0], 2030)


OTHERS = "rf-" + "value"  # stands for the other program's passwords and keys
SHARED = """
# RobilityFlow
ROBILITYFLOW_DATABASE_URL={0}
ROBILITYFLOW_SECRET_KEY={0}
export VALKEY_PASSWORD="{0}"
OPENAI_API_KEY={0}
DATABASE_URL={0}
MY_FLOWDESK_THING={0}
flowdesk_lower={0}
PATH=/{0}
# FlowDesk
FLOWDESK_PORT=2040
FLOWDESK_LLM_PROVIDER=openai
FLOWDESK_LLM_ENDPOINT=${{ROBILITYFLOW_SECRET_KEY}}
AURA_MAX_STEPS=7
""".format(OTHERS)


@pytest.fixture
def clean_environment(monkeypatch):
    """The environment without FlowDesk's settings; what a test loads is gone afterwards."""
    for name in list(os.environ):
        if name.startswith(("FLOWDESK_", "AURA_")) or name.endswith("_API_KEY"):
            monkeypatch.delenv(name)
    monkeypatch.setattr(os, "environ", os.environ.copy())
    monkeypatch.setattr(os, "getenv", lambda name, default=None: os.environ.get(name, default))


def test_only_flowdesks_own_names_are_read_from_a_shared_file(tmp_path, clean_environment):
    shared = tmp_path / ".env"
    shared.write_text(SHARED)
    shared.chmod(0o600)
    before = dict(os.environ)
    notes = config_module.load_env_file(str(shared))
    added = {k: v for k, v in os.environ.items() if before.get(k) != v}
    assert added == {"FLOWDESK_PORT": "2040", "FLOWDESK_LLM_PROVIDER": "openai", "AURA_MAX_STEPS": "7",
                     "FLOWDESK_LLM_ENDPOINT": "${ROBILITYFLOW_SECRET_KEY}"}  # not filled in with the other's secret
    assert OTHERS not in str(notes) + str(added)
    assert len(notes) == 2 and "Write its value out" in notes[0] and "put it in FLOWDESK_LLM_API_KEY" in notes[1]
    assert config_module.load_env_file(str(tmp_path / "none.env")) == [] == config_module.load_env_file("")


def test_a_started_server_holds_none_of_the_other_programs_secrets(tmp_path, clean_environment, monkeypatch, capsys):
    (tmp_path / "shared.env").write_text(SHARED)
    calls = []
    monkeypatch.chdir(tmp_path)
    monkeypatch.setattr(uvicorn, "run", lambda *args, **kwargs: calls.append(kwargs["port"]))
    config_module.get_config.cache_clear()
    assert serve.main(["--env-file", str(tmp_path / "shared.env")]) == 0
    assert calls == [2040]
    assert not [name for name, value in os.environ.items() if OTHERS in value]
    out = capsys.readouterr()
    assert OTHERS not in out.out + out.err and "chmod 600" in out.err


@pytest.mark.skipif(os.name != "posix", reason="file modes are for Mac and Linux")
def test_a_file_others_can_open_is_pointed_out(tmp_path, clean_environment):
    shared = tmp_path / ".env"
    shared.write_text("FLOWDESK_LLM_API_KEY=k\n")
    shared.chmod(0o644)
    assert "chmod 600" in config_module.load_env_file(str(shared))[0]
    shared.chmod(0o600)
    assert config_module.load_env_file(str(shared)) == []


def test_flowdesk_devices_reads_the_same_file(tmp_path, clean_environment, capsys):
    from flowdesk_server import cli

    (tmp_path / "shared.env").write_text(f"FLOWDESK_DEVICE_STORE={tmp_path / 'here' / 'devices.json'}\nFLOWDESK_LLM_API_KEY=k\n")
    assert cli.main(["--env-file", str(tmp_path / "shared.env"), "pair", "Front desk"]) == 0
    assert (tmp_path / "here" / "flowdesk.db").exists()
