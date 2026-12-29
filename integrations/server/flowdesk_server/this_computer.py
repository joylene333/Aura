"""The addresses this computer has for itself, as its network library gives them: no address is written in the code."""

from __future__ import annotations

import ipaddress
import socket

ITSELF = str(ipaddress.IPv4Address(socket.INADDR_LOOPBACK))
"""Where only programs on this computer reach a server."""
ITSELF_V6 = str(ipaddress.IPv6Address(1))
EVERYWHERE = (str(ipaddress.IPv4Address(socket.INADDR_ANY)), str(ipaddress.IPv6Address(0)))
"""What a server listens on to be reached from other computers too."""


def is_itself(host: str) -> bool:
    """Whether a host is this computer's own loopback address, or a name of one label that stands for it."""
    host = host.strip("[]").rstrip(".")
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        pass
    if not host or "." in host:
        return False
    try:
        return all(ipaddress.ip_address(found[4][0]).is_loopback for found in socket.getaddrinfo(host, None))
    except (OSError, ValueError):
        return False
