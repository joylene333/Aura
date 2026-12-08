import pytest
from starlette.testclient import TestClient

from flowdesk_langgraph import settings
from flowdesk_langgraph.config import get_config
from flowdesk_langgraph.server import app

ADMIN = {"Authorization": "Bearer admin-secret"}


@pytest.fixture(autouse=True)
def no_entered_model():
    settings.set_llm_settings(None)
    yield
    settings.set_llm_settings(None)


def body(**overrides):
    return {"provider": "openai-compatible", "endpoint": "https://openrouter.ai/api/v1", "model": "gpt-4.1",
            "apiKey": "sk-page-entered-123", **overrides}


def test_admin_page_is_served_with_a_strict_policy():
    client = TestClient(app)
    page = client.get("/flowdesk/")
    assert page.status_code == 200 and "FlowDesk admin" in page.text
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
    assert before["environment"]["hasKey"] is True and "sk-test" not in str(before)

    saved = client.put("/flowdesk/llm", json=body(endpoint="https://openrouter.ai/api/v1/"), headers=ADMIN)
    assert saved.status_code == 200
    assert "sk-page-entered-123" not in saved.text
    shown = client.get("/flowdesk/llm", headers=ADMIN)
    assert "sk-page-entered-123" not in shown.text
    assert shown.json()["entered"] == {**shown.json()["entered"], "provider": "openai-compatible",
                                       "endpoint": "https://openrouter.ai/api/v1", "model": "gpt-4.1", "hasKey": True}

    assert settings.current_llm_settings(get_config()) == {
        "provider": "openai-compatible", "model": "gpt-4.1", "apiKey": "sk-page-entered-123",
        "endpoint": "https://openrouter.ai/api/v1"}

    assert client.delete("/flowdesk/llm", headers=ADMIN).status_code == 204
    assert settings.current_llm_settings(get_config())["apiKey"] == "sk-test"


def test_the_key_is_not_logged(caplog):
    caplog.set_level("INFO", logger="flowdesk_langgraph")
    TestClient(app).put("/flowdesk/llm", json=body(), headers=ADMIN)
    assert "gpt-4.1" in caplog.text and "sk-page-entered-123" not in caplog.text


@pytest.mark.parametrize("endpoint", [
    "https://openrouter.ai/api/v1", "http://localhost:11434/v1", "http://127.0.0.1:1234/v1",
    "http://192.168.1.20:8000/v1", "http://10.0.0.5/v1", "http://gpu-box:8000/v1", "http://llm.local/v1",
    "http://[::1]:8000/v1",
])
def test_accepts_https_anywhere_and_http_on_the_local_network(endpoint):
    saved, error = settings.validate(body(endpoint=endpoint), None)
    assert error is None and saved.endpoint == endpoint


@pytest.mark.parametrize("endpoint, message", [
    ("http://api.openai.com/v1", "https"),
    ("http://8.8.8.8/v1", "https"),
    ("https://user:pass@example.com/v1", "API key box"),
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
    saved, _ = settings.validate(body(apiKey="sk-saved"), None)
    assert settings.validate(body(model="other", apiKey=""), saved)[0].api_key == "sk-saved"
    assert settings.validate(body(apiKey="", keepKey=False), saved)[0].api_key == ""
    assert settings.validate(body(apiKey="sk-new"), saved)[0].api_key == "sk-new"
    assert "sk-saved" not in repr(saved) and "sk-saved" not in str(saved)
