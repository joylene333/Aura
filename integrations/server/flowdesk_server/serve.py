"""Runs the FlowDesk server:

    flowdesk-server                       # this computer only, port 2024, settings from .env and the environment
    flowdesk-server --host <address>      # reachable from other computers on the network
    flowdesk-server --port 2025 --env-file prod.env
    flowdesk-server --env-file /path/to/RobilityFlow/.env     # one file for both: only FLOWDESK_ names are read

FlowDesk computers connect to /flowdesk/ws, the admin page is at /flowdesk/, and A2A clients (Langflow's A2A Agent
component) send tasks to /flowdesk/a2a.
"""

from __future__ import annotations

import argparse
import logging
import os
import sys

from .this_computer import EVERYWHERE, ITSELF


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="flowdesk-server", description="Run the FlowDesk server.")
    parser.add_argument("--host", default=None, help="Address to listen on (FLOWDESK_HOST). Default: this computer only. "
                                                     f"Use {EVERYWHERE[0]} to accept other computers.")
    parser.add_argument("--port", type=int, default=None, help="Port (FLOWDESK_PORT, default 2024).")
    parser.add_argument("--env-file", default=".env", help="Settings file read before starting, if it exists (default .env). It may be "
                                                          "another program's: only names that start with FLOWDESK_ are read.")
    parser.add_argument("--log-level", default="info", choices=["debug", "info", "warning", "error"])
    args = parser.parse_args(argv)

    from .config import get_config, load_env_file

    for note in load_env_file(args.env_file):  # the real environment wins
        print(f"Note: {note}", file=sys.stderr)
    if args.env_file not in ("", ".env") and not os.path.isfile(args.env_file):
        print(f"Note: there is no settings file at {args.env_file}.", file=sys.stderr)

    host = args.host or os.getenv("FLOWDESK_HOST") or ITSELF
    port = args.port or int(os.getenv("FLOWDESK_PORT") or 2024)

    logging.basicConfig(level=args.log_level.upper(), format="%(asctime)s %(levelname)-7s %(name)s: %(message)s")
    import uvicorn

    from .database import DatabaseError
    from .routines import get_routine_store
    from .server import app, get_device_store, get_note_store, get_settings_defaults

    config = get_config()
    try:
        database = get_device_store().database
        get_settings_defaults(), get_note_store(), get_routine_store()  # read now, so nothing waits for them later
    except DatabaseError as error:
        print(f"FlowDesk server did not start. {error}", file=sys.stderr)
        return 1
    shown = ITSELF if host in EVERYWHERE else host
    print(f"FlowDesk server on http://{shown}:{port}\n"
          f"  Admin page:  http://{shown}:{port}/flowdesk/\n"
          f"  A2A agent:   http://{shown}:{port}/flowdesk/a2a\n"
          f"  Pairing keys point FlowDesk at {config.socket_url()}\n"
          f"  Data is kept in {'' if database.on_sqlite else 'the '}{database}"
          + ("" if config.admin_token else "\n  FLOWDESK_ADMIN_TOKEN is not set: the admin page is off (use flowdesk-devices)."),
          flush=True)
    uvicorn.run(app, host=host, port=port, log_level=args.log_level, ws_ping_interval=20, ws_ping_timeout=20)
    return 0


if __name__ == "__main__":
    sys.exit(main())
