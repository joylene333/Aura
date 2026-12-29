"""`flowdesk-service`: the FlowDesk server runs in the background and starts by itself after a restart. No admin rights.

    flowdesk-service install    set it up for the folder you are in (the one with .env) and start it
    flowdesk-service status | restart | stop | remove

* Linux: a systemd service of your own account. Where the account may not have one that outlives its sessions, a
  crontab line (@reboot) instead.
* Mac: a launch agent, and Windows: an entry in your account's Run list. Both start it when you sign in.

It runs `flowdesk-server` in that folder with the settings of its .env, starts it again if it ends by itself, and writes
to flowdesk.log there."""

import argparse
import getpass
import os
import plistlib
import shlex
import signal
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

NAME = "flowdesk-server"
LABEL = "com.flowdesk.server"  # the Mac's name for it
RUN_KEY = r"Software\Microsoft\Windows\CurrentVersion\Run"
CRON_MARK = "# flowdesk-server: added by flowdesk-service"
LOG = "flowdesk.log"
LOG_BYTES = 10_000_000  # then it becomes flowdesk.log.1, and the one before that goes
AGAIN_SECONDS = 5
START_SECONDS = 30
STOP_SECONDS = 15


class ServiceError(Exception):
    """Why it could not be done, in words for the person who ran the command."""


def call(*command: str, text: str | None = None) -> subprocess.CompletedProcess:
    """One of the system's own programs, named in this file. No shell reads the words."""
    try:
        # nosemgrep: dangerous-subprocess-use-audit
        return subprocess.run(command, input=text, capture_output=True, text=True, timeout=60, check=False)
    except (OSError, subprocess.TimeoutExpired) as e:
        return subprocess.CompletedProcess(command, 127, "", str(e))


def must(*command: str, text: str | None = None) -> str:
    done = call(*command, text=text)
    if done.returncode:
        raise ServiceError(f"`{' '.join(command)}` failed: {(done.stderr or done.stdout).strip() or done.returncode}")
    return done.stdout


# ---- the server itself, as the system starts it ------------------------------------------------


class Log:
    """flowdesk.log in place of a window: closed to other accounts, and kept from filling the disk."""

    encoding = "utf-8"

    def __init__(self, path: Path) -> None:
        self.path = path
        self._open()

    def _open(self) -> None:
        self.file = os.fdopen(os.open(self.path, os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o600), "a", encoding="utf-8")

    def write(self, text: str) -> int:
        self.file.write(text)
        self.file.flush()
        if self.file.tell() > LOG_BYTES:
            self.file.close()
            try:
                os.replace(self.path, f"{self.path}.1")
            except OSError:
                pass  # Windows, while someone has it open: it goes on in the same file
            self._open()
        return len(text)

    def flush(self) -> None:
        self.file.flush()

    def isatty(self) -> bool:
        return False


def command_line(folder: Path, watch: bool, windowless: bool = False) -> list[str]:
    python = sys.executable  # as it is: a virtual environment's python, not the one it links to
    if windowless and Path(python).with_name("pythonw.exe").exists():
        python = str(Path(python).with_name("pythonw.exe"))
    return [python, "-m", "flowdesk_server.service", "run", "--folder", str(folder), *(["--watch"] if watch else [])]


def run(folder: Path, watch: bool) -> int:
    os.chdir(folder)
    if not watch:
        from . import serve

        sys.stdout = sys.stderr = Log(folder / LOG)
        return serve.main(["--env-file", ".env"])

    # Where the system does not start a program again itself, this one does, for example when the database is not up
    # yet after a restart.
    me, child = pid_file(folder), None
    me.parent.mkdir(mode=0o700, exist_ok=True)
    try:
        while True:
            # This same Python and this same file, with no shell in between.
            # nosemgrep: dangerous-subprocess-use-audit
            child = subprocess.Popen(command_line(folder, watch=False), stdin=subprocess.DEVNULL,
                                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            me.write_text(f"{os.getpid()} {child.pid}", encoding="ascii")
            child.wait()
            time.sleep(AGAIN_SECONDS)
    finally:
        if child and child.poll() is None:
            child.terminate()


def pid_file(folder: Path) -> Path:
    return folder / ".flowdesk" / "server.pid"


def is_ours(pid: int) -> bool:
    """The process is still the server's: its number may belong to another program since a restart."""
    if os.name == "nt":
        return "python" in call("tasklist", "/NH", "/FI", f"PID eq {pid}").stdout.lower()
    return "flowdesk_server.service run" in call("ps", "-ww", "-p", str(pid), "-o", "args=").stdout


def start_watched(folder: Path) -> None:
    """Starts it now, on its own, so that it stays when this window closes."""
    own = ({"creationflags": subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == "nt"
           else {"start_new_session": True})
    # Only .env counts, as after a restart, not what happens to be set in this window.
    env = {name: value for name, value in os.environ.items() if not name.startswith(("FLOWDESK_", "AURA_"))}
    # nosemgrep: dangerous-subprocess-use-audit
    subprocess.Popen(command_line(folder, watch=True, windowless=os.name == "nt"), cwd=folder, close_fds=True, env=env,
                     stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, **own)


def stop_watched(folder: Path) -> None:
    try:
        pids = [int(p) for p in pid_file(folder).read_text(encoding="ascii").split()]
    except (OSError, ValueError):
        return
    for pid in pids:  # the one that starts it again comes first
        if is_ours(pid):
            try:
                os.kill(pid, signal.SIGTERM)
            except OSError:
                pass
    for _ in range(STOP_SECONDS * 4):
        pids = [pid for pid in pids if is_ours(pid)]
        if not pids:
            break
        time.sleep(0.25)
    for pid in pids:  # it does not end by itself
        try:
            os.kill(pid, getattr(signal, "SIGKILL", signal.SIGTERM))
        except OSError:
            pass
    pid_file(folder).unlink(missing_ok=True)


# ---- the ways a system starts it ---------------------------------------------------------------


class Systemd:
    says = "a systemd service of your account: it starts with this computer"

    @property
    def file(self) -> Path:
        config = os.getenv("XDG_CONFIG_HOME") or Path.home() / ".config"
        return Path(config) / "systemd" / "user" / f"{NAME}.service"

    @staticmethod
    def unit(folder: Path) -> str:
        def quoted(word: str) -> str:
            for a, b in (("\\", "\\\\"), ('"', '\\"'), ("%", "%%"), ("$", "$$")):
                word = word.replace(a, b)
            return f'"{word}"'

        return "\n".join(["[Unit]", "Description=FlowDesk server", "StartLimitIntervalSec=0", "", "[Service]",
                          "ExecStart=" + " ".join(quoted(w) for w in command_line(folder, watch=False)),
                          "Restart=always", f"RestartSec={AGAIN_SECONDS}",
                          f"TimeoutStopSec={STOP_SECONDS}", "", "[Install]", "WantedBy=default.target", ""])

    def why_not(self) -> str:
        """Empty when this account can have a service that runs while nobody is signed in."""
        if call("systemctl", "--user", "show-environment").returncode:
            return "this account has no systemd of its own here"
        user = getpass.getuser()
        lingers = lambda: call("loginctl", "show-user", user, "-p", "Linger", "--value").stdout.strip() == "yes"  # noqa: E731
        if not lingers():
            call("loginctl", "--no-ask-password", "enable-linger")
            if not lingers():
                return ("this account's services stop when it signs out. To use systemd instead, an administrator runs "
                        f"`sudo loginctl enable-linger {user}` once, and you run `flowdesk-service install` again")
        return ""

    def there(self) -> bool:
        return self.file.exists()

    def install(self, folder: Path) -> None:
        self.file.parent.mkdir(parents=True, exist_ok=True)
        self.file.write_text(self.unit(folder), encoding="utf-8")
        must("systemctl", "--user", "daemon-reload")
        must("systemctl", "--user", "enable", NAME)

    def folder(self) -> Path | None:
        for line in self.file.read_text(encoding="utf-8").splitlines():
            if line.startswith("ExecStart="):
                words = shlex.split(line[len("ExecStart="):].replace("%%", "%").replace("$$", "$"))
                return Path(words[words.index("--folder") + 1])
        return None

    def start(self, folder: Path) -> None:
        must("systemctl", "--user", "restart", NAME)

    def stop(self, folder: Path) -> None:
        must("systemctl", "--user", "stop", NAME)

    def remove(self) -> None:
        call("systemctl", "--user", "disable", NAME)
        self.file.unlink()
        call("systemctl", "--user", "daemon-reload")


class Watched:
    """Started once by the system. `run --watch` keeps it going."""

    def start(self, folder: Path) -> None:
        stop_watched(folder)
        start_watched(folder)

    def stop(self, folder: Path) -> None:
        stop_watched(folder)


class Cron(Watched):
    says = "a line in your crontab: it starts with this computer"

    @staticmethod
    def _lines() -> list[str]:
        done = call("crontab", "-l")
        if done.returncode and "no crontab" not in done.stderr.lower():
            raise ServiceError(f"Your crontab cannot be read: {done.stderr.strip()}")
        return done.stdout.splitlines() if not done.returncode else []

    def _write(self, lines: list[str]) -> None:
        must("crontab", "-", text="".join(f"{line}\n" for line in lines))

    def _ours(self) -> list[str]:
        try:
            return [line for line in self._lines() if line.endswith(CRON_MARK)]
        except ServiceError:
            return []

    def there(self) -> bool:
        return bool(self._ours())

    def install(self, folder: Path) -> None:
        words = shlex.join(command_line(folder, watch=True)).replace("%", r"\%")  # a bare % ends a cron command
        self._write([*(line for line in self._lines() if not line.endswith(CRON_MARK)),
                     f"@reboot {words} >/dev/null 2>&1 {CRON_MARK}"])

    def folder(self) -> Path | None:
        words = shlex.split(self._ours()[0].replace(r"\%", "%"), comments=True)
        return Path(words[words.index("--folder") + 1])

    def remove(self) -> None:
        self._write([line for line in self._lines() if not line.endswith(CRON_MARK)])


class Launchd:
    says = "a launch agent: it starts when you sign in to this Mac"

    @property
    def file(self) -> Path:
        return Path.home() / "Library" / "LaunchAgents" / f"{LABEL}.plist"

    @property
    def domain(self) -> str:
        return f"gui/{os.getuid()}"

    def there(self) -> bool:
        return self.file.exists()

    def install(self, folder: Path) -> None:
        self.file.parent.mkdir(parents=True, exist_ok=True)
        self.file.write_bytes(plistlib.dumps({
            "Label": LABEL, "ProgramArguments": command_line(folder, watch=False), "RunAtLoad": True, "KeepAlive": True,
            "ThrottleInterval": AGAIN_SECONDS}))

    def folder(self) -> Path | None:
        words = plistlib.loads(self.file.read_bytes())["ProgramArguments"]
        return Path(words[words.index("--folder") + 1])

    def start(self, folder: Path) -> None:
        self.stop(folder)
        for _ in range(20):  # the one just stopped may still be on its way out
            done = call("launchctl", "bootstrap", self.domain, str(self.file))
            if not done.returncode:
                return
            time.sleep(0.5)
        raise ServiceError(f"The Mac could not start it: {done.stderr.strip()}")

    def stop(self, folder: Path) -> None:
        call("launchctl", "bootout", f"{self.domain}/{LABEL}")

    def remove(self) -> None:
        self.file.unlink()


class RunList(Watched):
    says = "an entry in your account's Run list: it starts when you sign in to Windows"

    @staticmethod
    def _key(write: bool = False):
        import winreg

        return winreg.OpenKey(winreg.HKEY_CURRENT_USER, RUN_KEY, 0, winreg.KEY_ALL_ACCESS if write else winreg.KEY_READ)

    def _value(self) -> str:
        import winreg

        try:
            with self._key() as key:
                return winreg.QueryValueEx(key, NAME)[0]
        except OSError:
            return ""

    def there(self) -> bool:
        return bool(self._value())

    def install(self, folder: Path) -> None:
        import winreg

        with self._key(write=True) as key:
            winreg.SetValueEx(key, NAME, 0, winreg.REG_SZ,
                              subprocess.list2cmdline(command_line(folder, watch=True, windowless=True)))

    def folder(self) -> Path | None:
        after = self._value().split("--folder ", 1)[1].removesuffix(" --watch")
        return Path(after.strip('"'))

    def remove(self) -> None:
        import winreg

        with self._key(write=True) as key:
            winreg.DeleteValue(key, NAME)


def ways() -> list:
    if sys.platform == "win32":
        return [RunList()]
    if sys.platform == "darwin":
        return [Launchd()]
    os.environ.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")  # where systemd of this account is reached
    return [Systemd(), Cron()]


# ---- the commands ------------------------------------------------------------------------------


def address(folder: Path) -> str:
    """Where the server of this folder answers on this computer."""
    from dotenv import dotenv_values

    from .this_computer import EVERYWHERE, ITSELF, ITSELF_V6

    values = dotenv_values(folder / ".env", interpolate=False)
    value = lambda name, default: values.get(f"FLOWDESK_{name}") or values.get(f"AURA_{name}") or default  # noqa: E731
    host = value("HOST", ITSELF)
    host = {EVERYWHERE[0]: ITSELF, EVERYWHERE[1]: f"[{ITSELF_V6}]"}.get(host, f"[{host}]" if ":" in host else host)
    return f"http://{host}:{value('PORT', '2024')}/flowdesk/"


def answers(url: str) -> bool:
    try:
        urllib.request.build_opener(urllib.request.ProxyHandler({})).open(url, timeout=3).close()
    except urllib.error.HTTPError:
        return True
    except OSError:
        return False
    return True


def wait_for(folder: Path) -> str:
    url, until = address(folder), time.monotonic() + START_SECONDS
    while not answers(url):
        if time.monotonic() > until:
            try:
                last = "\n".join((folder / LOG).read_text(encoding="utf-8", errors="replace").splitlines()[-15:])
            except OSError:
                last = "(no log yet)"
            raise ServiceError(f"The FlowDesk server does not answer at {url} yet. The end of {folder / LOG}:\n\n{last}")
        time.sleep(0.5)
    return url


def installed():
    return next(((way, way.folder()) for way in ways() if way.there()), (None, None))


def install(folder: Path) -> None:
    if not (folder / ".env").is_file():
        raise ServiceError(f"There is no .env in {folder}. Go to the FlowDesk server's folder first, the one with its .env.")
    way, before = installed()
    if way:
        way.stop(before)
    url = address(folder)
    for _ in range(20):
        if not answers(url):
            break
        time.sleep(0.25)
    else:
        how = ("Close its window" if os.name == "nt" else f'If it is the FlowDesk server you started by hand, stop it with: '
               f'pkill -u "$USER" -f {NAME}')
        raise ServiceError(f"A program already answers at {url}. {how}. Then run `flowdesk-service install` again.")
    if way:
        way.remove()

    from .config import load_env_file

    only_here = [n for n in os.environ if n.startswith("FLOWDESK_")]
    for note in load_env_file(str(folder / ".env")):
        print(f"  Note: {note}")
    from dotenv import dotenv_values

    for name in sorted(set(only_here) - set(dotenv_values(folder / ".env", interpolate=False))):
        print(f"  Note: {name} is set in this window but not in .env. The service reads only .env.")

    chosen, note = ways()[0], ""
    if isinstance(chosen, Systemd):
        note = chosen.why_not()
        if note:
            chosen = Cron()
    try:
        chosen.install(folder)
    except ServiceError as e:
        raise ServiceError(f"{e}\n{note[:1].upper()}{note[1:]}.") if note else e
    chosen.start(folder)
    print(f"Set up with {chosen.says}.")
    if note:
        print(f"  Why not systemd: {note}.")
    print(f"The FlowDesk server runs: {wait_for(folder)}\nLog: {folder / LOG}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        prog="flowdesk-service", description="Runs the FlowDesk server in the background and starts it after a restart.")
    parser.add_argument("command", choices=["install", "status", "restart", "stop", "remove", "run"],
                        help="run is what the system starts; you do not need it")
    parser.add_argument("--folder", default=".", help="the server's folder, with its .env (default: this folder)")
    parser.add_argument("--watch", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args(argv)
    here = Path(args.folder).resolve()
    if args.command == "run":
        return run(here, args.watch)
    try:
        if args.command == "install":
            install(here)
            return 0
        way, folder = installed()
        if not way:
            raise ServiceError("It is not set up. In the FlowDesk server's folder, run: flowdesk-service install")
        if args.command == "status":
            up = answers(address(folder))
            print(f"Set up with {way.says}.\nFolder: {folder}\nLog: {folder / LOG}")
            print(f"The FlowDesk server {'runs' if up else 'does not answer'}: {address(folder)}")
            return 0 if up else 1
        if args.command == "restart":
            way.start(folder)
            print(f"The FlowDesk server runs: {wait_for(folder)}")
            return 0
        way.stop(folder)
        if args.command == "remove":
            way.remove()
            print("Stopped, and it no longer starts by itself. Its data and .env are still there.")
        else:
            print("Stopped. It starts again with the computer, or with: flowdesk-service restart")
        return 0
    except ServiceError as e:
        print(e, file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
