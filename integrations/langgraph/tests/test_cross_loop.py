import asyncio
import threading

from flowdesk_langgraph.broker import MemoryBroker


async def test_graph_runs_on_another_loop_can_reach_the_socket_and_wait_for_events():
    """`langgraph dev` serves WebSockets on one loop and runs graphs on another thread's loop."""
    broker = MemoryBroker()
    delivered_on = []

    async def deliver(message):
        delivered_on.append((threading.get_ident(), message))

    await broker.attach_device("dev", deliver)
    socket_thread = threading.get_ident()
    outcome = {}

    def graph_thread():
        async def run():
            outcome["sent"] = await broker.send_to_device("dev", {"type": "task.start"})
            outcome["events"] = await broker.wait_events("t1", 0, timeout=5)
        asyncio.run(run())

    worker = threading.Thread(target=graph_thread)
    worker.start()
    await asyncio.sleep(0.3)
    await broker.append_event("t1", {"type": "task.progress"})
    await asyncio.to_thread(worker.join, 5)

    assert outcome == {"sent": True, "events": [{"type": "task.progress"}]}
    assert delivered_on == [(socket_thread, {"type": "task.start"})]
