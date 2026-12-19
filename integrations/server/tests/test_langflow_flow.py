"""The Langflow flow shipped in integrations/langflow: an agent whose tools are two A2A Agent components pointed at this
server (desktop tasks, and web search), with the computer's A2A key taken from a Langflow global variable and no model
chosen for the user."""

import json
from pathlib import Path

from flowdesk_server.a2a import A2A_PATH, wait_seconds
from flowdesk_server import search

FLOW = Path(__file__).resolve().parents[2] / "langflow" / "flowdesk-flow.json"


DESKTOP, SEARCH = "A2AAgent-FlwDk", "A2AAgent-WbSrc"


def nodes() -> dict:
    """The flow's nodes by type, with each A2A Agent under its own id, and its edges."""
    flow = json.loads(FLOW.read_text())
    by_type = {n["data"]["type"]: n for n in flow["data"]["nodes"] if n["data"]["type"] != "A2AAgent"}
    by_type |= {n["id"]: n for n in flow["data"]["nodes"] if n["data"]["type"] == "A2AAgent"}
    return by_type, flow["data"]["edges"]


def a2a_agent(node_id: str) -> dict:
    return nodes()[0][node_id]["data"]["node"]


def test_chat_input_goes_through_the_agent_to_chat_output_with_flowdesk_as_its_tools():
    by_type, edges = nodes()
    assert {"ChatInput", "Agent", DESKTOP, SEARCH, "ChatOutput"} <= set(by_type)
    wires = {(e["source"], e["target"], e["data"]["targetHandle"]["fieldName"]) for e in edges}
    agent = by_type["Agent"]["id"]
    assert wires == {(by_type["ChatInput"]["id"], agent, "input_value"),
                     (DESKTOP, agent, "tools"), (SEARCH, agent, "tools"),
                     (agent, by_type["ChatOutput"]["id"], "input_value")}


def test_the_a2a_agent_is_a_tool_for_this_server_with_the_key_from_a_global_variable():
    node = a2a_agent(DESKTOP)
    t = node["template"]
    assert node["tool_mode"] and [o["name"] for o in node["outputs"]] == ["component_as_tool"]
    assert t["mode"]["value"] == "External"
    assert t["agent_url"]["value"].endswith(A2A_PATH)
    assert t["api_key"]["value"] == "FLOWDESK_A2A_KEY" and t["api_key"]["load_from_db"]
    assert t["timeout"]["value"] > wait_seconds()     # FlowDesk answers "still working" before Langflow gives up
    [action] = t["tools_metadata"]["value"]
    # Langflow matches an action to its tool by tags[0]; the name the agent sees can change.
    assert action["tags"][0] == "send_to_agent" and action["status"] and action["name"] == "run_on_flowdesk"


def test_web_search_is_a_second_tool_on_the_search_address_with_the_same_key():
    node = a2a_agent(SEARCH)
    t = node["template"]
    assert node["tool_mode"] and [o["name"] for o in node["outputs"]] == ["component_as_tool"]
    assert t["mode"]["value"] == "External"
    assert t["agent_url"]["value"].endswith(search.SEARCH_PATH)
    assert t["api_key"]["value"] == "FLOWDESK_A2A_KEY" and t["api_key"]["load_from_db"]
    assert t["timeout"]["value"] > search.wait_seconds()  # the server answers before Langflow gives up
    [action] = t["tools_metadata"]["value"]
    assert action["tags"][0] == "send_to_agent" and action["status"] and action["name"] == "search_the_web"
    assert "sources" in action["description"]
    # The agent knows which tool is which.
    prompt = nodes()[0]["Agent"]["data"]["node"]["template"]["system_prompt"]["value"]
    assert "search_the_web" in prompt and "do not make up an answer" in prompt
    # Small models answer from memory when they think they know: anything that changes over time is always searched,
    # and the agent can look up today's date.
    assert "always call search_the_web first, even if you think you know the answer" in prompt
    assert "winners and results" in action["description"]
    assert nodes()[0]["Agent"]["data"]["node"]["template"]["add_current_date_tool"]["value"] is True


def test_the_agent_is_told_to_pass_flowdesks_questions_to_the_person_and_no_model_is_chosen():
    by_type, _ = nodes()
    t = by_type["Agent"]["data"]["node"]["template"]
    prompt = t["system_prompt"]["value"]
    assert "Never answer FlowDesk's question yourself" in prompt and "exactly their reply" in prompt
    # Something new while a task is unfinished goes as a new task, which FlowDesk asks about before stopping the other.
    assert 'starting with "new task:"' in prompt
    # Langflow shows nothing between tool calls, so the agent passes on every step FlowDesk reports, with its pictures.
    assert "every screenshot as an image" in prompt and "Do not shorten" in prompt and "live page link" in prompt
    assert t["model"]["value"] in ("", None, [])     # any provider: the person picks it in Langflow
    assert not t["api_key"]["value"]


def test_the_flow_carries_no_secrets():
    text = FLOW.read_text()
    for secret in ("flowdesk_a2a_", "flowdesk_dt_", "sk-", "Bearer "):
        assert secret not in text.replace("sk-server", "")
