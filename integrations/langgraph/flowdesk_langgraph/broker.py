"""Moves messages between the WebSocket a computer is connected to and the graph run that is
waiting on its task. Both usually live in one process (`langgraph dev`), but a self-hosted
deployment can run several API/queue processes, so the Redis broker shares everything through
Redis, which those deployments already have."""

from __future__ import annotations

import asyncio
import json
import time
from collections.abc import Awaitable, Callable
from typing import Any, Protocol

Deliver = Callable[[dict], Awaitable[None]]


class Broker(Protocol):
    # Computers
    async def attach_device(self, device_id: str, deliver: Deliver) -> None: ...
    async def detach_device(self, device_id: str, deliver: Deliver) -> None: ...
    async def set_status(self, device_id: str, status: dict) -> None: ...
    async def list_statuses(self) -> dict[str, dict]: ...
    async def send_to_device(self, device_id: str, message: dict) -> bool: ...

    # Tasks
    async def claim_session(self, key: str, task_id: str) -> str: ...
    async def get_session(self, key: str) -> str | None: ...
    async def set_task_device(self, task_id: str, device_id: str) -> None: ...
    async def get_task_device(self, task_id: str) -> str | None: ...
    async def append_event(self, task_id: str, event: dict) -> None: ...
    async def read_events(self, task_id: str, start: int) -> list[dict]: ...
    async def wait_events(self, task_id: str, start: int, timeout: float) -> list[dict]: ...
    async def mark_once(self, key: str) -> bool: ...
    async def set_value(self, key: str, value: str) -> None: ...
    async def get_value(self, key: str) -> str | None: ...

    # Screenshots
    async def put_blob(self, blob_id: str, data: bytes, media_type: str) -> None: ...
    async def get_blob(self, blob_id: str) -> tuple[bytes, str] | None: ...


class MemoryBroker:
    """Everything in this process. Fine for `langgraph dev` and single-process servers."""

    def __init__(self, ttl_seconds: int = 24 * 3600, blob_ttl_seconds: int = 24 * 3600):
        self._ttl = ttl_seconds
        self._blob_ttl = blob_ttl_seconds
        # Each socket belongs to the event loop that accepted it. LangGraph runs graphs on other
        # loops (worker threads), so sends are handed to the socket's own loop.
        self._devices: dict[str, tuple[Deliver, asyncio.AbstractEventLoop]] = {}
        self._statuses: dict[str, dict] = {}
        self._sessions: dict[str, tuple[str, float]] = {}
        self._task_devices: dict[str, str] = {}
        self._events: dict[str, list[dict]] = {}
        self._touched: dict[str, float] = {}
        self._once: dict[str, float] = {}
        self._values: dict[str, tuple[str, float]] = {}
        self._blobs: dict[str, tuple[bytes, str, float]] = {}
        # Waiters may sit on another event loop (a graph run in a worker thread), so each one is
        # woken through its own loop.
        self._waiters: dict[str, set[tuple[asyncio.AbstractEventLoop, asyncio.Event]]] = {}

    async def attach_device(self, device_id: str, deliver: Deliver) -> None:
        self._devices[device_id] = (deliver, asyncio.get_running_loop())

    async def detach_device(self, device_id: str, deliver: Deliver) -> None:
        # A reconnect may already have replaced this connection.
        current = self._devices.get(device_id)
        if current is not None and current[0] is deliver:
            del self._devices[device_id]
            self._statuses.pop(device_id, None)

    async def set_status(self, device_id: str, status: dict) -> None:
        if device_id in self._devices:
            self._statuses[device_id] = status

    async def list_statuses(self) -> dict[str, dict]:
        return {k: v for k, v in self._statuses.items() if k in self._devices}

    async def send_to_device(self, device_id: str, message: dict) -> bool:
        entry = self._devices.get(device_id)
        if entry is None:
            return False
        deliver, loop = entry
        try:
            if loop is asyncio.get_running_loop():
                await deliver(message)
            else:
                await asyncio.wrap_future(asyncio.run_coroutine_threadsafe(deliver(message), loop))
            return True
        except Exception:  # the socket closed under us
            return False

    async def claim_session(self, key: str, task_id: str) -> str:
        self._sweep()
        existing = self._sessions.get(key)
        if existing:
            return existing[0]
        self._sessions[key] = (task_id, time.monotonic())
        return task_id

    async def get_session(self, key: str) -> str | None:
        existing = self._sessions.get(key)
        return existing[0] if existing else None

    async def set_task_device(self, task_id: str, device_id: str) -> None:
        self._task_devices[task_id] = device_id

    async def get_task_device(self, task_id: str) -> str | None:
        return self._task_devices.get(task_id)

    async def append_event(self, task_id: str, event: dict) -> None:
        self._events.setdefault(task_id, []).append(event)
        self._touched[task_id] = time.monotonic()
        for loop, waiter in list(self._waiters.get(task_id, ())):
            try:
                loop.call_soon_threadsafe(waiter.set)
            except RuntimeError:  # loop closed
                pass

    async def read_events(self, task_id: str, start: int) -> list[dict]:
        return list(self._events.get(task_id, [])[start:])

    async def wait_events(self, task_id: str, start: int, timeout: float) -> list[dict]:
        events = await self.read_events(task_id, start)
        if events or timeout <= 0:
            return events
        waiter = (asyncio.get_running_loop(), asyncio.Event())
        self._waiters.setdefault(task_id, set()).add(waiter)
        try:
            events = await self.read_events(task_id, start)
            if not events:
                try:
                    await asyncio.wait_for(waiter[1].wait(), timeout)
                except asyncio.TimeoutError:
                    pass
                events = await self.read_events(task_id, start)
            return events
        finally:
            self._waiters[task_id].discard(waiter)

    async def mark_once(self, key: str) -> bool:
        if key in self._once:
            return False
        self._once[key] = time.monotonic()
        return True

    async def set_value(self, key: str, value: str) -> None:
        self._sweep()
        self._values[key] = (value, time.monotonic())

    async def get_value(self, key: str) -> str | None:
        entry = self._values.get(key)
        return entry[0] if entry and time.monotonic() - entry[1] <= self._ttl else None

    async def put_blob(self, blob_id: str, data: bytes, media_type: str) -> None:
        self._sweep()
        self._blobs[blob_id] = (data, media_type, time.monotonic())

    async def get_blob(self, blob_id: str) -> tuple[bytes, str] | None:
        blob = self._blobs.get(blob_id)
        if blob is None or time.monotonic() - blob[2] > self._blob_ttl:
            return None
        return blob[0], blob[1]

    def _sweep(self) -> None:
        now = time.monotonic()
        for key, (_, at) in list(self._sessions.items()):
            if now - at > self._ttl:
                del self._sessions[key]
        for task_id, at in list(self._touched.items()):
            if now - at > self._ttl and not self._waiters.get(task_id):
                self._events.pop(task_id, None)
                self._task_devices.pop(task_id, None)
                del self._touched[task_id]
        for key, at in list(self._once.items()):
            if now - at > self._ttl:
                del self._once[key]
        for key, (_, at) in list(self._values.items()):
            if now - at > self._ttl:
                del self._values[key]
        for blob_id, (_, _, at) in list(self._blobs.items()):
            if now - at > self._blob_ttl:
                del self._blobs[blob_id]


class RedisBroker:
    """Shares connections, task events and screenshots between processes through Redis.

    Each process delivers to the computers connected to it; other processes reach them through a
    pub/sub channel per computer. Task events are a Redis list per task, so a graph run that resumes
    in another process (after an approval, say) still sees the whole history."""

    PRESENCE_SECONDS = 60

    def __init__(self, url: str, prefix: str = "flowdesk:", ttl_seconds: int = 24 * 3600, blob_ttl_seconds: int = 24 * 3600):
        import redis.asyncio  # optional dependency

        self._url = url
        self._factory = redis.asyncio.from_url
        # A redis.asyncio client belongs to one event loop, and LangGraph runs graphs on other
        # loops than the one serving the WebSocket, so keep one client per loop.
        self._clients: dict[asyncio.AbstractEventLoop, Any] = {}
        self._prefix = prefix
        self._ttl = ttl_seconds
        self._blob_ttl = blob_ttl_seconds
        self._local: dict[str, Deliver] = {}
        self._pubsub = None
        self._listener: asyncio.Task | None = None
        self._heartbeat: asyncio.Task | None = None
        self._statuses: dict[str, dict] = {}

    @property
    def _redis(self):
        loop = asyncio.get_running_loop()
        client = self._clients.get(loop)
        if client is None:
            client = self._clients[loop] = self._factory(self._url)
        return client

    def _k(self, *parts: str) -> str:
        return self._prefix + ":".join(parts)

    async def _ensure_listener(self) -> None:
        if self._pubsub is None:
            self._pubsub = self._redis.pubsub()
            await self._pubsub.subscribe(self._k("noop"))
            self._listener = asyncio.create_task(self._listen())
            self._heartbeat = asyncio.create_task(self._beat())

    async def _listen(self) -> None:
        async for item in self._pubsub.listen():
            if item.get("type") != "message":
                continue
            channel = item["channel"].decode() if isinstance(item["channel"], bytes) else item["channel"]
            device_id = channel.rsplit(":", 1)[-1]
            deliver = self._local.get(device_id)
            if deliver is not None:
                try:
                    await deliver(json.loads(item["data"]))
                except Exception:
                    pass

    async def _beat(self) -> None:
        while True:
            await asyncio.sleep(self.PRESENCE_SECONDS / 3)
            for device_id, status in list(self._statuses.items()):
                if device_id in self._local:
                    await self._redis.set(self._k("status", device_id), json.dumps(status), ex=self.PRESENCE_SECONDS)

    async def attach_device(self, device_id: str, deliver: Deliver) -> None:
        await self._ensure_listener()
        self._local[device_id] = deliver
        await self._pubsub.subscribe(self._k("device", device_id))

    async def detach_device(self, device_id: str, deliver: Deliver) -> None:
        if self._local.get(device_id) is deliver:
            del self._local[device_id]
            self._statuses.pop(device_id, None)
            await self._pubsub.unsubscribe(self._k("device", device_id))
            await self._redis.delete(self._k("status", device_id))

    async def set_status(self, device_id: str, status: dict) -> None:
        if device_id in self._local:
            self._statuses[device_id] = status
            await self._redis.set(self._k("status", device_id), json.dumps(status), ex=self.PRESENCE_SECONDS)

    async def list_statuses(self) -> dict[str, dict]:
        result = {}
        async for key in self._redis.scan_iter(match=self._k("status", "*")):
            raw = await self._redis.get(key)
            if raw:
                key = key.decode() if isinstance(key, bytes) else key
                result[key.rsplit(":", 1)[-1]] = json.loads(raw)
        return result

    async def send_to_device(self, device_id: str, message: dict) -> bool:
        receivers = await self._redis.publish(self._k("device", device_id), json.dumps(message))
        return receivers > 0

    async def claim_session(self, key: str, task_id: str) -> str:
        await self._redis.set(self._k("session", key), task_id, nx=True, ex=self._ttl)
        return (await self.get_session(key)) or task_id

    async def get_session(self, key: str) -> str | None:
        raw = await self._redis.get(self._k("session", key))
        return raw.decode() if isinstance(raw, bytes) else raw

    async def set_task_device(self, task_id: str, device_id: str) -> None:
        await self._redis.set(self._k("task", task_id, "device"), device_id, ex=self._ttl)

    async def get_task_device(self, task_id: str) -> str | None:
        raw = await self._redis.get(self._k("task", task_id, "device"))
        return raw.decode() if isinstance(raw, bytes) else raw

    async def append_event(self, task_id: str, event: dict) -> None:
        key = self._k("task", task_id, "events")
        await self._redis.rpush(key, json.dumps(event))
        await self._redis.expire(key, self._ttl)

    async def read_events(self, task_id: str, start: int) -> list[dict]:
        raw = await self._redis.lrange(self._k("task", task_id, "events"), start, -1)
        return [json.loads(r) for r in raw]

    async def wait_events(self, task_id: str, start: int, timeout: float) -> list[dict]:
        deadline = time.monotonic() + max(0.0, timeout)
        while True:
            events = await self.read_events(task_id, start)
            if events or time.monotonic() >= deadline:
                return events
            await asyncio.sleep(0.25)

    async def mark_once(self, key: str) -> bool:
        return bool(await self._redis.set(self._k("once", key), "1", nx=True, ex=self._ttl))

    async def set_value(self, key: str, value: str) -> None:
        await self._redis.set(self._k("value", key), value, ex=self._ttl)

    async def get_value(self, key: str) -> str | None:
        raw = await self._redis.get(self._k("value", key))
        return raw.decode() if isinstance(raw, bytes) else raw

    async def put_blob(self, blob_id: str, data: bytes, media_type: str) -> None:
        await self._redis.set(self._k("blob", blob_id), media_type.encode() + b"\n" + data, ex=self._blob_ttl)

    async def get_blob(self, blob_id: str) -> tuple[bytes, str] | None:
        raw = await self._redis.get(self._k("blob", blob_id))
        if not raw:
            return None
        media_type, _, data = raw.partition(b"\n")
        return data, media_type.decode()

    async def close(self) -> None:
        for task in (self._listener, self._heartbeat):
            if task:
                task.cancel()
        if self._pubsub is not None:
            await self._pubsub.aclose()
        current = asyncio.get_running_loop()
        for loop, client in list(self._clients.items()):
            if loop is current:
                await client.aclose()
        self._clients.clear()


_broker: Any = None


def get_broker() -> Broker:
    """The process-wide broker: Redis when a Redis URL is configured, otherwise in memory."""
    global _broker
    if _broker is None:
        from .config import get_config

        config = get_config()
        if config.redis_url:
            _broker = RedisBroker(config.redis_url, ttl_seconds=config.session_ttl_seconds,
                                  blob_ttl_seconds=config.screenshot_ttl_seconds)
        else:
            _broker = MemoryBroker(config.session_ttl_seconds, config.screenshot_ttl_seconds)
    return _broker


def set_broker(broker: Broker | None) -> None:
    """Replace the broker (tests, or a custom implementation)."""
    global _broker
    _broker = broker
