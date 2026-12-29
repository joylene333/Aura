import pytest
from starlette.testclient import TestClient

from flowdesk_server import settings
from flowdesk_server.config import get_config
from flowdesk_server.server import app
from flowdesk_server.this_computer import ITSELF, ITSELF_V6

ADMIN = {"Authorization": "Bearer admin-secret"}


@pytest.fixture(autouse=True)
def no_entered_model():
    settings.set_llm_settings(None)
    yield
    settings.set_llm_settings(None)


def body(**overrides):
    return {"provider": "openai-compatible", "endpoint": "https://openrouter.ai/api/v1", "model": "gpt-4.1",
            "apiKey": "page-entered-key-123", **overrides}


def test_admin_page_is_served_with_a_strict_policy():
    client = TestClient(app)
    page = client.get("/flowdesk/")
    assert page.status_code == 200 and "FlowDesk admin" in page.text
    # Only the computers: the model comes from the environment, and tips and routines are behind FLOWDESK_ADMIN_ADVANCED.
    assert 'id="computers"' in page.text and 'id="modelLine"' in page.text and "Add computer" in page.text
    assert 'id="llmMarks"' not in page.text and 'id="vision"' not in page.text and "<body data-advanced" not in page.text
    assert "script-src 'self'" in page.headers["content-security-policy"]
    assert client.get("/flowdesk/admin.js").headers["content-type"].startswith("text/javascript")
    redirect = client.get("/flowdesk", follow_redirects=False)
    assert redirect.status_code == 307 and redirect.headers["location"] == "flowdesk/"


def test_model_api_needs_the_admin_token(monkeypatch):
    client = TestClient(app)
    assert client.get("/flowdesk/llm").status_code == 401
    assert client.put("/flowdesk/llm", json=body(), headers={"Authorization": "Bearer wrong"}).status_code == 401
    assert client.delete("/flowdesk/llm").status_code == 401

    monkeypatch.delenv("FLOWDESK_ADMIN_TOKEN")
    get_config.cache_clear()
    response = client.get("/flowdesk/llm", headers=ADMIN)
    assert response.status_code == 404 and "FLOWDESK_ADMIN_TOKEN" in response.json()["error"]


def test_entered_model_replaces_the_environment_and_the_key_is_never_returned():
    client = TestClient(app)
    before = client.get("/flowdesk/llm", headers=ADMIN).json()
    assert before["entered"] is None
    assert before["environment"]["hasKey"] is True and "test-api-key" not in str(before)

    saved = client.put("/flowdesk/llm", json=body(endpoint="https://openrouter.ai/api/v1/"), headers=ADMIN)
    assert saved.status_code == 200
    assert "page-entered-key-123" not in saved.text
    shown = client.get("/flowdesk/llm", headers=ADMIN)
    assert "page-entered-key-123" not in shown.text
    assert shown.json()["entered"] == {**shown.json()["entered"], "provider": "openai-compatible",
                                       "endpoint": "https://openrouter.ai/api/v1", "model": "gpt-4.1", "hasKey": True}

    assert settings.current_llm_settings(get_config()) == {
        "provider": "openai-compatible", "model": "gpt-4.1", "apiKey": "page-entered-key-123",
        "endpoint": "https://openrouter.ai/api/v1", "screenMarks": "controls", "webPages": "controls"}

    assert client.delete("/flowdesk/llm", headers=ADMIN).status_code == 204
    assert settings.current_llm_settings(get_config())["apiKey"] == "test-api-key"


def test_the_key_is_not_logged(caplog):
    caplog.set_level("INFO", logger="flowdesk_server")
    TestClient(app).put("/flowdesk/llm", json=body(), headers=ADMIN)
    assert "gpt-4.1" in caplog.text and "page-entered-key-123" not in caplog.text


@pytest.mark.parametrize("endpoint", [
    "https://openrouter.ai/api/v1", "http://model-server:11434/v1", f"http://{ITSELF}:1234/v1",
    "http://192.168.1.20:8000/v1", "http://10.0.0.5/v1", "http://gpu-box:8000/v1", "http://llm.local/v1",
    f"http://[{ITSELF_V6}]:8000/v1",
])
def test_accepts_https_anywhere_and_http_on_the_local_network(endpoint):
    saved, error = settings.validate(body(endpoint=endpoint), None)
    assert error is None and saved.endpoint == endpoint


@pytest.mark.parametrize("endpoint, message", [
    ("http://api.openai.com/v1", "https"),
    ("http://8.8.8.8/v1", "https"),
    ("https://user:" "pass@example.com/v1", "API key box"),
    ("https://example.com/v1?key=1", "?"),
    ("example.com/v1", "base URL"),
    ("file:///etc/passwd", "base URL"),
    ("https://example.com:99999/v1", "base URL"),
])
def test_rejects_unsafe_or_malformed_urls(endpoint, message):
    saved, error = settings.validate(body(endpoint=endpoint), None)
    assert saved is None and message in error


def test_requires_a_model_and_a_supported_provider():
    assert "model" in settings.validate(body(model=" "), None)[1]
    assert "Choose one of" in settings.validate(body(provider="anthropic"), None)[1]
    response = TestClient(app).put("/flowdesk/llm", json=["not", "an", "object"], headers=ADMIN)
    assert response.status_code == 400


def test_a_blank_key_keeps_the_saved_one_unless_told_otherwise():
    saved, _ = settings.validate(body(apiKey="saved-key"), None)
    assert settings.validate(body(model="other", apiKey=""), saved)[0].api_key == "saved-key"
    assert settings.validate(body(apiKey="", keepKey=False), saved)[0].api_key == ""
    assert settings.validate(body(apiKey="new-key"), saved)[0].api_key == "new-key"
    assert "saved-key" not in repr(saved) and "saved-key" not in str(saved)


def test_a_server_address_in_the_model_box_is_refused_with_a_hint():
    saved, error = settings.validate(body(model="http://10.136.0.220:8013/v1"), None)
    assert saved is None and "looks like a web address" in error and "Base URL" in error
    assert settings.validate(body(model="Qwen/Qwen2.5-VL-7B-Instruct"), None)[1] is None


def test_settings_problems_are_named_before_a_task_is_sent():
    problem = settings.llm_settings_problem({"provider": "openai-compatible", "model": "http://u:pw@10.136.0.220:8013/v1"})
    assert "model name is set to a web address (http://10.136.0.220:8013/v1)" in problem
    assert "base URL is empty" in problem and "FLOWDESK_LLM_ENDPOINT" in problem and "pw" not in problem
    problem = settings.llm_settings_problem({"provider": "openai-compatible", "model": "http://h:1/v1", "endpoint": "http://h:1/v1"})
    assert "Enter the model's name instead" in problem
    assert "base URL is empty" in settings.llm_settings_problem({"provider": "openai-compatible", "model": "qwen2.5-vl:7b"})
    assert settings.llm_settings_problem({"provider": "openai-compatible", "model": "qwen2.5-vl:7b", "endpoint": "http://h:1/v1"}) is None
    assert settings.llm_settings_problem({"provider": "anthropic", "model": "claude-opus-5-5", "apiKey": "k"}) is None


def test_the_server_warns_at_start_about_an_address_in_the_model(monkeypatch, caplog):
    from flowdesk_server.config import FlowDeskConfig
    monkeypatch.setenv("FLOWDESK_LLM_PROVIDER", "openai-compatible")
    monkeypatch.setenv("FLOWDESK_LLM_MODEL", "http://10.136.0.220:8013/v1")
    monkeypatch.delenv("FLOWDESK_LLM_ENDPOINT", raising=False)
    monkeypatch.delenv("AURA_LLM_ENDPOINT", raising=False)
    with caplog.at_level("WARNING"):
        FlowDeskConfig.from_env()
    assert any("FLOWDESK_LLM_MODEL is set to a web address" in r.getMessage() for r in caplog.records)


def test_screen_marks_are_chosen_with_the_model_and_sent_with_each_task():
    client = TestClient(app)
    assert client.get("/flowdesk/llm", headers=ADMIN).json()["environment"]["screenMarks"] == "controls"

    saved = client.put("/flowdesk/llm", json=body(screenMarks="grid"), headers=ADMIN)
    assert saved.status_code == 200 and saved.json()["screenMarks"] == "grid"
    assert client.get("/flowdesk/llm", headers=ADMIN).json()["entered"]["screenMarks"] == "grid"
    assert settings.current_llm_settings(get_config())["screenMarks"] == "grid"

    assert settings.validate(body(), None)[0].screen_marks == "controls"
    assert settings.validate(body(screenMarks=" OFF "), None)[0].screen_marks == "off"
    refused = client.put("/flowdesk/llm", json=body(screenMarks="sparkles"), headers=ADMIN)
    assert refused.status_code == 400 and "controls, grid, off" in refused.json()["error"]


def test_screen_marks_and_the_step_limit_can_be_set_in_the_environment(monkeypatch, caplog):
    assert "screenMarks" not in get_config().llm_settings() and get_config().max_steps is None

    monkeypatch.setenv("FLOWDESK_SCREEN_MARKS", "Off")
    monkeypatch.setenv("FLOWDESK_MAX_STEPS", "150")
    get_config.cache_clear()
    assert get_config().llm_settings()["screenMarks"] == "off" and get_config().max_steps == 150

    monkeypatch.setenv("FLOWDESK_SCREEN_MARKS", "sparkles")
    monkeypatch.setenv("FLOWDESK_MAX_STEPS", "9999")
    get_config.cache_clear()
    assert "screenMarks" not in get_config().llm_settings() and get_config().max_steps is None
    assert "FLOWDESK_SCREEN_MARKS must be one of" in caplog.text and "FLOWDESK_MAX_STEPS must be" in caplog.text


def test_how_web_pages_are_worked_is_chosen_with_the_model_and_sent_with_each_task():
    client = TestClient(app)
    assert client.get("/flowdesk/llm", headers=ADMIN).json()["environment"]["webPages"] == "controls"

    saved = client.put("/flowdesk/llm", json=body(webPages="pixels"), headers=ADMIN)
    assert saved.status_code == 200 and saved.json()["webPages"] == "pixels"
    assert client.get("/flowdesk/llm", headers=ADMIN).json()["entered"]["webPages"] == "pixels"
    assert settings.current_llm_settings(get_config())["webPages"] == "pixels"

    assert settings.validate(body(), None)[0].web_pages == "controls"
    assert settings.validate(body(webPages=" Pixels "), None)[0].web_pages == "pixels"
    refused = client.put("/flowdesk/llm", json=body(webPages="sparkles"), headers=ADMIN)
    assert refused.status_code == 400 and "controls, pixels" in refused.json()["error"]


def test_how_web_pages_are_worked_can_be_set_in_the_environment(monkeypatch, caplog):
    assert "webPages" not in get_config().llm_settings()

    monkeypatch.setenv("FLOWDESK_WEB_PAGES", "Pixels")
    get_config.cache_clear()
    assert get_config().llm_settings()["webPages"] == "pixels"

    monkeypatch.setenv("FLOWDESK_WEB_PAGES", "sparkles")
    get_config.cache_clear()
    assert "webPages" not in get_config().llm_settings()
    assert "FLOWDESK_WEB_PAGES must be one of" in caplog.text


def test_the_vision_model_is_not_sent_how_web_pages_are_worked():
    client = TestClient(app)
    assert client.put("/flowdesk/llm/vision", json=body(webPages="pixels"), headers=ADMIN).status_code == 200
    vision = settings.current_vision_settings()
    assert vision is not None and "webPages" not in vision and "screenMarks" not in vision
