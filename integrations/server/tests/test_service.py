"""`flowdesk-service`: what it writes for each system (folders with spaces, % and $), the person's own crontab lines stay,
what it refuses, its log, and that the server it starts comes back after a crash and stops when told."""

import os
import plistlib
import shlex
import socket
import subprocess
import sys
import time
import types
from pathlib import Path

import pytest

from flowdesk_server import service
from flowdesk_server.this_computer import EVERYWHERE, ITSELF, ITSELF_V6

posix = pytest.mark.skipif(os.name == "nt", reason="crontab, systemd and launchd")


@pytest.fixture
def folder(tmp_path):
    with socket.socket() as s:
        s.bind((ITSELF, 0))
        port = s.getsockname()[1]
    made = tmp_path / 'Flow Desk 100% $HOME'
    made.mkdir()
    (made / ".env").write_text(f"FLOWDESK_PORT={port}\nFLOWDESK_ADMIN_TOKEN=x\nFLOWDESK_SIGNING_KEY=scratch\n")
    (made / ".env").chmod(0o600)
    return made


@pytest.fixture
def commands(monkeypatch, tmp_path):
    """The system's own programs: what they were asked, and what they answer."""
    monkeypatch.setenv("HOME", str(tmp_path / "home"))
    monkeypatch.delenv("XDG_CONFIG_HOME", raising=False)
    monkeypatch.setenv("XDG_RUNTIME_DIR", str(tmp_path))
    asked, answers, tab = [], {}, []

    def call(*command, text=None):
        asked.append(command)
        if command == ("crontab", "-"):
            tab[:] = text.splitlines()
        elif command == ("crontab", "-l"):
            return subprocess.CompletedProcess(command, 0 if tab else 1, "\n".join(tab), "" if tab else "no crontab for me")
        code, out = next((a for start, a in answers.items() if command[:len(start)] == start), (0, ""))
        return subprocess.CompletedProcess(command, code, out, "refused" if code else "")

    monkeypatch.setattr(service, "call", call)
    return types.SimpleNamespace(asked=asked, answers=answers, tab=tab)


@posix
def test_systemd_gets_a_unit_that_starts_this_python_in_this_folder(commands, folder):
    way = service.Systemd()
    way.install(folder)
    unit = way.file.read_text()
    assert "Restart=always" in unit and "WantedBy=default.target" in unit
    line = next(x for x in unit.splitlines() if x.startswith("ExecStart="))
    assert "100%% $$HOME" in line and f'"{sys.executable}"' in line
    assert way.folder() == folder and ("systemctl", "--user", "enable", "flowdesk-server") in commands.asked
    way.remove()
    assert not way.there()


@posix
def test_systemd_is_not_chosen_when_the_accounts_services_end_with_its_sessions(commands):
    commands.answers[("loginctl", "show-user")] = (0, "yes\n")
    assert service.Systemd().why_not() == ""
    commands.answers[("loginctl", "show-user")] = (0, "no\n")
    assert "sudo loginctl enable-linger" in service.Systemd().why_not()
    commands.answers[("systemctl",)] = (1, "")
    assert "no systemd of its own" in service.Systemd().why_not()


@posix
def test_cron_keeps_the_persons_own_lines(commands, folder):
    way = service.Cron()
    assert not way.there()
    commands.tab[:] = ["0 3 * * * backup # mine"]
    way.install(folder)
    way.install(folder)
    assert len(commands.tab) == 2 and commands.tab[1].startswith("@reboot ") and r"100\% $HOME" in commands.tab[1]
    assert way.there() and way.folder() == folder
    assert shlex.split(commands.tab[1].replace(r"\%", "%"))[1:4] == [sys.executable, "-m", "flowdesk_server.service"]
    way.remove()
    assert commands.tab == ["0 3 * * * backup # mine"]


@posix
def test_a_crontab_that_cannot_be_read_is_never_overwritten(monkeypatch, folder):
    asked = []

    def call(*command, text=None):
        asked.append(command)
        return subprocess.CompletedProcess(command, 1, "", "you are not allowed to use this program")

    monkeypatch.setattr(service, "call", call)
    with pytest.raises(service.ServiceError, match="not allowed"):
        service.Cron().install(folder)
    assert ("crontab", "-") not in asked


@posix
def test_a_mac_gets_a_launch_agent(commands, folder):
    way = service.Launchd()
    way.install(folder)
    agent = plistlib.loads(way.file.read_bytes())
    assert agent["RunAtLoad"] and agent["KeepAlive"] and agent["ProgramArguments"][-2:] == ["--folder", str(folder)]
    way.start(folder)
    assert commands.asked[-1] == ("launchctl", "bootstrap", f"gui/{os.getuid()}", str(way.file))
    assert way.folder() == folder
    way.remove()
    assert not way.there()


@pytest.mark.parametrize("name", ["server", "Flow Desk 100%"])
def test_windows_gets_an_entry_in_the_run_list(monkeypatch, tmp_path, name):
    values = {}

    class Key:
        __enter__ = lambda self: self  # noqa: E731
        __exit__ = lambda self, *_: None  # noqa: E731

    def query(key, value):
        if value not in values:
            raise FileNotFoundError(value)
        return values[value], 1

    monkeypatch.setitem(sys.modules, "winreg", types.SimpleNamespace(
        HKEY_CURRENT_USER=1, KEY_ALL_ACCESS=2, KEY_READ=3, REG_SZ=1, OpenKey=lambda *_: Key(), QueryValueEx=query,
        SetValueEx=lambda key, value, _, kind, data: values.update({value: data}), DeleteValue=lambda key, value: values.pop(value)))
    (tmp_path / "pythonw.exe").touch()
    monkeypatch.setattr(sys, "executable", str(tmp_path / "python.exe"))
    way = service.RunList()
    assert not way.there()
    way.install(tmp_path / name)
    assert "pythonw.exe" in values["flowdesk-server"] and values["flowdesk-server"].endswith("--watch")
    assert way.there() and way.folder() == tmp_path / name
    way.remove()
    assert not values


def test_it_needs_the_folder_with_the_env_file(tmp_path, capsys):
    assert service.main(["install", "--folder", str(tmp_path)]) == 1
    assert "There is no .env" in capsys.readouterr().err


@posix
def test_a_server_started_by_hand_is_not_doubled(commands, folder, monkeypatch, capsys):
    monkeypatch.setattr(service, "answers", lambda url: True)
    monkeypatch.setattr(service.time, "sleep", lambda _: None)
    assert service.main(["install", "--folder", str(folder)]) == 1
    assert "pkill" in capsys.readouterr().err and not commands.tab
    assert service.main(["status"]) == 1
    assert "not set up" in capsys.readouterr().err


@pytest.mark.parametrize("lines, address", [
    ("", f"http://{ITSELF}:2024/flowdesk/"), (f"FLOWDESK_HOST={EVERYWHERE[0]}\nAURA_PORT=2033", f"http://{ITSELF}:2033/flowdesk/"),
    ("FLOWDESK_HOST=10.0.0.5\nFLOWDESK_PORT=80", "http://10.0.0.5:80/flowdesk/"), (f"FLOWDESK_HOST={EVERYWHERE[1]}", f"http://[{ITSELF_V6}]:2024/flowdesk/")])
def test_where_the_server_answers_comes_from_its_env_file(tmp_path, lines, address):
    (tmp_path / ".env").write_text(lines)
    assert service.address(tmp_path) == address


def test_the_log_is_closed_to_others_and_does_not_fill_the_disk(tmp_path, monkeypatch):
    monkeypatch.setattr(service, "LOG_BYTES", 100)
    tmp_path = tmp_path / "server"
    tmp_path.mkdir()
    log = service.Log(tmp_path / "flowdesk.log")
    for number in range(30):
        log.write(f"line {number:04}\n")
    log.file.close()
    assert sorted(p.name for p in tmp_path.iterdir()) == ["flowdesk.log", "flowdesk.log.1"]
    assert sum(p.stat().st_size for p in tmp_path.iterdir()) < 250
    if os.name == "posix":
        assert (tmp_path / "flowdesk.log").stat().st_mode & 0o077 == 0


def until(true, seconds=20):
    end = time.monotonic() + seconds
    while not true() and time.monotonic() < end:
        time.sleep(0.1)
    return true()


def test_the_server_comes_back_after_a_crash_and_stops_when_told(folder, monkeypatch):
    monkeypatch.setenv("PYTHONPATH", str(Path(service.__file__).parents[1]))
    monkeypatch.setenv("FLOWDESK_PORT", "1")  # set in the window only: it does not count
    monkeypatch.delenv("FLOWDESK_DATABASE_URL", raising=False)
    url = service.address(folder)
    service.start_watched(folder)
    try:
        assert service.wait_for(folder) == url
        watcher, server = map(int, service.pid_file(folder).read_text().split())
        os.kill(server, 9)
        assert until(lambda: not service.answers(url)) and until(lambda: service.answers(url))
        assert service.pid_file(folder).read_text().split() != [str(watcher), str(server)]
    finally:
        service.stop_watched(folder)
    assert not service.answers(url) and not service.is_ours(watcher) and not service.pid_file(folder).exists()
    assert "Uvicorn running" in (folder / service.LOG).read_text()
