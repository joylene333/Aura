import asyncio

from flowdesk_langgraph.broker import RedisBroker


async def test_two_processes_share_devices_events_and_screenshots(redis_url):
    # Two brokers stand in for two server processes: the computer is connected to `a`,
    # the graph run happens in `b`.
    a, b = RedisBroker(redis_url, prefix="t1:"), RedisBroker(redis_url, prefix="t1:")
    try:
        received = []

        async def deliver(message):
            received.append(message)

        await a.attach_device("dev1", deliver)
        await a.set_status("dev1", {"name": "Front desk", "state": "idle"})
        assert (await b.list_statuses())["dev1"]["name"] == "Front desk"

        assert await b.send_to_device("dev1", {"type": "task.start", "task": {"taskId": "t1"}})
        for _ in range(50):
            if received:
                break
            await asyncio.sleep(0.02)
        assert received == [{"type": "task.start", "task": {"taskId": "t1"}}]

        assert await b.claim_session("thread:call", "t1") == "t1"
        assert await a.claim_session("thread:call", "t2") == "t1"
        await b.set_task_device("t1", "dev1")
        assert await a.get_task_device("t1") == "dev1"

        waiter = asyncio.create_task(b.wait_events("t1", 0, timeout=3))
        await asyncio.sleep(0.1)
        await a.append_event("t1", {"type": "task.progress", "progress": {"step": 1}})
        assert await waiter == [{"type": "task.progress", "progress": {"step": 1}}]
        assert await b.read_events("t1", 1) == []

        assert await a.mark_once("x") and not await b.mark_once("x")

        await a.put_blob("img", b"\xff\xd8jpeg", "image/jpeg")
        assert await b.get_blob("img") == (b"\xff\xd8jpeg", "image/jpeg")

        await a.detach_device("dev1", deliver)
        assert await b.list_statuses() == {}
        assert not await b.send_to_device("dev1", {"type": "task.cancel"})
    finally:
        await a.close()
        await b.close()
