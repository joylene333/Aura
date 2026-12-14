"""The Langflow flow shipped in integrations/langflow: an agent whose one tool is the A2A Agent component, pointed at
this server, with the computer's A2A key taken from a Langflow global variable and no model chosen for the user."""

import json
from pathlib import Path

from flowdesk_server.a2a import A2A_PATH, wait_seconds

FLOW = Path(__file__).resolve().parents[2] / "langflow" / "flowdesk-flow.json"


def nodes() -> dict:
    flow = json.loads(FLOW.read_text())
    return {n["data"]["type"]: n for n in flow["data"]["nodes"]}, flow["data"]["edges"]


def test_chat_input_goes_through_the_agent_to_chat_output_with_flowdesk_as_its_tool():
    by_type, edges = nodes()
    assert {"ChatInput", "Agent", "A2AAgent", "ChatOutput"} <= set(by_type)
    wires = {(e["source"], e["target"], e["data"]["targetHandle"]["fieldName"]) for e in edges}
    agent = by_type["Agent"]["id"]
    assert wires == {(by_type["ChatInput"]["id"], agent, "input_value"),
                     (by_type["A2AAgent"]["id"], agent, "tools"),
                     (agent, by_type["ChatOutput"]["id"], "input_value")}


def test_the_a2a_agent_is_a_tool_for_this_server_with_the_key_from_a_global_variable():
    by_type, _ = nodes()
    node = by_type["A2AAgent"]["data"]["node"]
    t = node["template"]
    assert node["tool_mode"] and [o["name"] for o in node["outputs"]] == ["component_as_tool"]
    assert t["mode"]["value"] == "External"
    assert t["agent_url"]["value"].endswith(A2A_PATH)
    assert t["api_key"]["value"] == "FLOWDESK_A2A_KEY" and t["api_key"]["load_from_db"]
    assert t["timeout"]["value"] > wait_seconds()     # FlowDesk answers "still working" before Langflow gives up
    [action] = t["tools_metadata"]["value"]
    # Langflow matches an action to its tool by tags[0]; the name the agent sees can change.
    assert action["tags"][0] == "send_to_agent" and action["status"] and action["name"] == "run_on_flowdesk"


def test_the_agent_is_told_to_pass_flowdesks_questions_to_the_person_and_no_model_is_chosen():
    by_type, _ = nodes()
    t = by_type["Agent"]["data"]["node"]["template"]
    prompt = t["system_prompt"]["value"]
    assert "Never answer FlowDesk's question yourself" in prompt and "exactly their reply" in prompt
    # Langflow shows nothing between tool calls, so the agent passes on every step FlowDesk reports, with its pictures.
    assert "every screenshot as an image" in prompt and "Do not shorten" in prompt and "live page link" in prompt
    assert t["model"]["value"] in ("", None, [])     # any provider: the person picks it in Langflow
    assert not t["api_key"]["value"]


def test_the_flow_carries_no_secrets():
    text = FLOW.read_text()
    for secret in ("flowdesk_a2a_", "flowdesk_dt_", "sk-", "Bearer "):
        assert secret not in text.replace("sk-server", "")
