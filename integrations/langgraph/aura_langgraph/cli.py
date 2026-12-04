"""Pair, list and unpair computers:

    aura-devices pair "Front desk PC" --server wss://agents.example.com [--owner alice]
    aura-devices list
    aura-devices revoke <id>

Uses the same store as the server (AURA_DEVICE_STORE, default .aura/devices.json).
"""

from __future__ import annotations

import argparse
import os
import sys

from .devices import DeviceStore, pairing_key


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="aura-devices", description="Manage computers paired with this LangGraph server.")
    parser.add_argument("--store", default=os.getenv("AURA_DEVICE_STORE", ".aura/devices.json"))
    sub = parser.add_subparsers(dest="command", required=True)

    pair = sub.add_parser("pair", help="Pair a computer and print the key to paste into Aura.")
    pair.add_argument("name")
    pair.add_argument("--owner", help="LangGraph auth user id allowed to use it (default: anyone).")
    pair.add_argument("--server", default=os.getenv("AURA_DEVICE_URL") or os.getenv("AURA_PUBLIC_URL", "http://localhost:2024"),
                      help="Address Aura connects to; http(s) is turned into ws(s).")

    sub.add_parser("list", help="List paired computers.")
    revoke = sub.add_parser("revoke", help="Unpair a computer.")
    revoke.add_argument("id")

    args = parser.parse_args(argv)
    store = DeviceStore(args.store)

    if args.command == "pair":
        server = args.server.rstrip("/").replace("https://", "wss://", 1).replace("http://", "ws://", 1)
        device, token = store.pair(args.name, args.owner)
        print(f"Paired {device.name} (id {device.id}). Paste this key into Aura > Settings > Pairing key:\n")
        print(pairing_key(server, token))
        print("\nThe key is shown only once.")
    elif args.command == "list":
        devices = store.list()
        if not devices:
            print("No computers are paired.")
        for d in devices:
            print(f"{d.id}  {d.name}  owner={d.owner or '-'}  paired {d.created_at}")
    elif args.command == "revoke":
        if not store.revoke(args.id):
            print(f"No computer with id {args.id}.", file=sys.stderr)
            return 1
        print("Unpaired. If it is connected, it is disconnected the next time it reconnects.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
