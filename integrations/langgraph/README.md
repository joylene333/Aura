# FlowDesk for LangGraph

This package lets a LangGraph agent, such as a deep agent served by a self-hosted LangGraph Server and
used from [Agent Chat UI](https://github.com/langchain-ai/agent-chat-ui), hand desktop work to FlowDesk on the
user's own Windows computer. The chat shows the work as it happens:

* **A live card** under the agent's message: what FlowDesk sees (a screenshot each step), what its model said
  and what it did.
* **Approvals and questions in the chat.** When FlowDesk needs a go-ahead before saving, or a value it doesn't
  have, the run pauses with an Accept / Respond / Ignore panel. The answer goes back to FlowDesk on the PC,
  which carries on.

| While FlowDesk works | FlowDesk asks before saving | Finished |
|---|---|---|
| ![Live card](../../docs/images/langgraph-live-card.png) | ![Approval](../../docs/images/langgraph-approval.png) | ![Done](../../docs/images/langgraph-done.png) |

*Captured from Agent Chat UI talking to `langgraph dev`, with the real FlowDesk WebSocket host. The screen
and the model were test fakes, so the "ERP" is a drawn form.*

## How it fits together

```
 Agent Chat UI ──HTTP/SSE──▶ LangGraph Server ◀──WebSocket (wss, device token)── FlowDesk tray app
                              │ deep agent                                         │ computer-use loop
                              │  └ run_on_desktop tool ── task.start ─────────────▶│ (Microsoft Agent
                              │       ▲  live card  ◀─── steps + screenshots ──────│  Framework)
                              │       │  interrupt ◀─── task.input_request ────────│ ask_user tool
                              │       └─ answer ─────── task.reply ───────────────▶│
                              │          summary ◀───── task.result ───────────────│
```

* FlowDesk connects **out** to the LangGraph server at `/flowdesk/ws` with its device token, so nothing listens on
  the PC.
* `run_on_desktop` sends the task, then streams a generative-UI card (`flowdesk_desktop_run`) as FlowDesk reports
  each step. Screenshots stay out of graph state. They are stored for 24 hours and shown through signed
  links (`/flowdesk/screenshots/...`).
* When FlowDesk calls its `ask_user` tool, the graph pauses with a LangGraph `interrupt` in the Agent Inbox
  format, which Agent Chat UI renders as an approval panel. On resume, the answer is forwarded to FlowDesk.
* FlowDesk's model (entered on the admin page, or `FLOWDESK_LLM_*`) goes to FlowDesk with each task over the
  authenticated socket. Its key is never put in graph state, interrupts or the card.
* The admin page at `/flowdesk/` pairs computers and sets FlowDesk's model, signed in with `FLOWDESK_ADMIN_TOKEN`.
  It also lists the applications each computer found installed and, under **Names**, maps the names people
  use to them (`ERP = LegacyERP Client 7`), or to the full path of a program the Start menu doesn't have
  (`Billing = C:\Apps\Billing\billing.exe`). Each task carries them as `applicationNames`. FlowDesk checks a
  path on the PC before opening it (it must exist there; no network paths, arguments, Windows-folder
  programs, command shells or system tools), and ignores paths when it may open only its listed applications.

## Add it to your LangGraph server

1. **Install the package** in the server's environment, from this folder or straight from the repo:

   ```bash
   pip install "flowdesk-langgraph @ git+https://github.com/joylene333/flowdesk#subdirectory=integrations/langgraph"
   # or, in langgraph.json "dependencies": ["./path/to/integrations/langgraph", "."]
   ```

2. **Give your agent the tools** with the middleware. It also adds the `ui` state channel the card needs:

   ```python
   from deepagents import create_deep_agent
   from flowdesk_langgraph import FlowDeskMiddleware

   agent = create_deep_agent(
       model="anthropic:claude-opus-5-5",
       tools=[...your scraping tools...],
       system_prompt="... when data must go into a desktop app, call run_on_desktop ...",
       middleware=[FlowDeskMiddleware(require_approval=True)],
   )
   ```

   This adds `run_on_desktop(instructions, data, application?, computer?)` and `list_desktop_computers`.
   Options: `require_approval` (FlowDesk asks before anything that saves, submits or deletes; default on),
   `allow_questions`, `max_steps`, `timeout_seconds`, and `llm=` (a function of the run config that
   returns `{provider, model, apiKey, endpoint?}`, for per-user keys). Put the middleware on the main
   agent, not on a subagent, so the card reaches the chat.

3. **Wire up `langgraph.json`.** Add the routes, and the card under your graph's id (the assistant id the
   chat uses):

   ```json
   {
     "http": { "app": "flowdesk_langgraph.server:app" },
     "ui":   { "agent": "./ui/flowdesk_desktop_run.tsx" }
   }
   ```

   Copy `ui/flowdesk_desktop_run.tsx` into your project. If you already have a custom `http.app`, call
   `include_flowdesk_routes(app)` on it instead. If you already have a UI file for that graph, add
   `flowdesk_desktop_run` to its default export.

4. **Set the environment** (see `.env.example`):

   | Variable | What it is |
   |---|---|
   | `FLOWDESK_ADMIN_TOKEN` | Your password for the admin page (`/flowdesk/`) and the `/flowdesk/devices` and `/flowdesk/llm` APIs. Empty turns them off. |
   | `FLOWDESK_LLM_PROVIDER`, `FLOWDESK_LLM_MODEL`, `FLOWDESK_LLM_API_KEY`, `FLOWDESK_LLM_ENDPOINT` | Optional when you enter the model on the admin page, which takes precedence. The model FlowDesk drives the PC with: `anthropic` / `openai` / `azure-openai` / `openai-compatible` (any OpenAI-compatible server; set `FLOWDESK_LLM_ENDPOINT` to its base URL, and the key may be empty for a local server). Default `anthropic`, `claude-opus-5-5`. |
   | `FLOWDESK_PUBLIC_URL` | The LangGraph URL **as the browser reaches it**, the same as Agent Chat UI's apiUrl. With the Next.js API passthrough this is e.g. `https://chat.example.com/api`. Screenshots and the card's script load from here. |
   | `FLOWDESK_DEVICE_URL` | Where FlowDesk connects, if different from `FLOWDESK_PUBLIC_URL` (the passthrough can't carry WebSockets), e.g. `https://agents.example.com`. |
   | `FLOWDESK_SIGNING_KEY` | A long random string that signs screenshot links. Required with more than one server process. |
   | `FLOWDESK_DEVICE_STORE` | JSON file of paired PCs (token hashes only). Default `.flowdesk/devices.json`; put it on a volume. |
   | `REDIS_URI` / `FLOWDESK_REDIS_URL` | Used automatically when it is a real Redis URL (self-hosted LangGraph has one). It shares connections, task events and screenshots between processes and replicas. |

5. **Pair each PC and set FlowDesk's model** on the admin page: open `<server>/flowdesk/`, sign in with
   `FLOWDESK_ADMIN_TOKEN`, enter the model under **Model FlowDesk uses**, and click **Create pairing key** under
   **Computers**. Paste the key into FlowDesk (tray icon, then Settings, then Pairing key).

   The model entered there is kept in the server's memory and used for every task until you remove it or
   the server restarts. The key is never shown again. With several server processes or replicas, each
   keeps its own, so set `FLOWDESK_LLM_*` instead.

   Pairing also works from the command line:

   ```bash
   python -m flowdesk_langgraph pair "Front desk PC" --owner <langgraph user id>   # --owner is optional
   python -m flowdesk_langgraph list
   python -m flowdesk_langgraph revoke <id>
   ```

   Or use the API: `POST /flowdesk/devices {"name": "...", "owner": "..."}` with
   `Authorization: Bearer $FLOWDESK_ADMIN_TOKEN` returns `pairingKey`; `GET` lists PCs and who is online;
   `DELETE /flowdesk/devices/{id}` unpairs and disconnects. `GET`, `PUT` and `DELETE /flowdesk/llm` read, set and
   remove the model entered on the admin page (never returning the key).

   With LangGraph custom auth, a PC that has an `owner` is only used for runs by that user
   (`langgraph_auth_user_id`). PCs without an owner are shared.

## Try it locally

The repository's main [README](../../README.md#run-it) walks through running the server, Agent Chat UI and
FlowDesk step by step. In short:

```bash
cd integrations/langgraph
cp .env.example .env            # set AGENT_BASE_URL / AGENT_MODEL / AGENT_API_KEY and FLOWDESK_ADMIN_TOKEN
pip install -e ".[example,a2a]" "langgraph-cli[inmem]"
langgraph dev                   # http://localhost:2024 (on Windows: langgraph dev --no-reload)
```

Open `http://localhost:2024/flowdesk/` to enter FlowDesk's model and pair the PC, start FlowDesk with the key, then
point Agent Chat UI at `http://localhost:2024` with assistant id `agent`. Node.js is needed: LangGraph
bundles the card with `npx`. On Windows, run `langgraph dev --no-reload`: with auto-reload the server runs on
an event loop that cannot start that bundler, and startup fails with `NotImplementedError`.

The example agent (`examples/deep_agent.py`) uses an OpenAI-compatible server when `AGENT_BASE_URL` is set
(with `AGENT_MODEL` and `AGENT_API_KEY`), and otherwise `AGENT_MODEL` as a LangChain model id, by default
`anthropic:claude-opus-5-5` with `ANTHROPIC_API_KEY`.

## Use it from Langflow, or any A2A client

The same server also takes tasks over [A2A](https://a2a-protocol.org), so an agent in a Langflow playground
(or any other A2A client) can hand desktop work to FlowDesk. Nothing changes on the PC: FlowDesk stays
connected to this server, and the A2A endpoint sits next to the chat tools.

```
 Langflow agent ── A2A Agent tool ──HTTP (x-api-key)──▶ LangGraph server /flowdesk/a2a ◀──WebSocket── FlowDesk
 (playground)                                          (no LangGraph run, no chat needed)
```

1. **Install the A2A extra.** The example `langgraph.json` already does (`".[example,a2a]"`). Elsewhere:
   `pip install "flowdesk-langgraph[a2a]"`.
2. **Pair the computer** on the admin page (`/flowdesk/`) as usual, then press **A2A key** on its row. The key
   is shown once; it belongs to that one computer. Pressing **New A2A key** replaces it; **Remove A2A key** turns
   A2A off for that computer. The server keeps only a hash. From a shell:
   `flowdesk-devices a2a-key <computer id>` (add `--revoke` to remove it).
3. **In Langflow,** add the **A2A Agent** component and set:
   * **Agent URL:** `http://<server>:2024/flowdesk/a2a` (the card URL,
     `.../flowdesk/a2a/.well-known/agent-card.json`, works too).
   * **API key:** the computer's A2A key. It is sent in the `x-api-key` header.
   * **Timeout:** more than `FLOWDESK_A2A_WAIT_SECONDS` (600 by default), for example 900.

   Switch the component to **tool mode** and connect it to the deep agent as a tool. In the agent's
   instructions, tell it to show FlowDesk's questions to the person and pass their answer back word for word.
4. Ask the agent in the playground to do something on the computer.

**How a conversation goes.** Langflow sends one message per turn, without a task id. The server ties each
message to the computer's current A2A task:

* The first message starts a task. The reply comes back when FlowDesk **asks something** (a message that starts
  "FlowDesk on PC asks for approval: ..." with a link to the current screen), when it **finishes** (a completed
  task with FlowDesk's summary), or after `FLOWDESK_A2A_WAIT_SECONDS` with "FlowDesk is still working ... Last
  step: ...".
* While FlowDesk waits, **the next message is the answer**: `yes` approves, other text rejects with that note
  (or answers a question), `stop` ends the task. The reply again comes when FlowDesk asks, finishes or the wait
  runs out.
* While FlowDesk works, any message checks on it (it does not start a new task), and `stop` stops it.

Clients that keep the task id, and streaming clients (`SendStreamingMessage`), get every step and screenshot
link as a status update. The endpoint speaks A2A 1.0 (`SendMessage`, `SendStreamingMessage`, `GetTask`,
`CancelTask`, `SubscribeToTask`) and the 0.3 method names (`message/send`, `message/stream`, `tasks/get`, ...).
A data part in the first message is passed to FlowDesk as the task's data (`application` names the app).

Good to know:

* **Nothing is answered for the person.** The question asks the agent not to answer it itself, but whether it
  does so is up to the agent's model and instructions, so say it in the instructions too.
  `FLOWDESK_A2A_REQUIRE_APPROVAL=false` turns off asking before saving for A2A tasks (questions about missing
  values still come).
* **One task per computer,** shared with the chat. A request while another is running (from either side) is
  rejected and says where the other one is waiting. An unanswered A2A question is not stopped by the chat's
  watchdog; FlowDesk gives up on it after 30 minutes, or `stop` ends it at once.
* **Addresses.** Screenshot links use `FLOWDESK_PUBLIC_URL`, so set it to an address Langflow's users can
  open. The agent card names the endpoint from the request; behind a proxy set `FLOWDESK_A2A_URL` to the
  public endpoint URL. Langflow's SSRF protection blocks private network addresses; add the server's host to
  `LANGFLOW_SSRF_ALLOWED_HOSTS` if Langflow refuses it.
* **FlowDesk's model** comes from the admin page (or `FLOWDESK_LLM_*`), as for the chat. Keys never go into
  A2A messages.

## Good to know

* **During an approval, Agent Chat UI hides the live card.** LangGraph keeps nothing a step writes when
  that step pauses. The approval panel's *Description* tab shows the question with FlowDesk's current screen.
  The card comes back, with every step, as soon as you answer.
* **One task per PC at a time.** A second request gets "busy". The agent can pick another PC with
  `computer`.
* **If FlowDesk drops off the network,** it reconnects and carries on, and its questions are re-sent. The tool
  gives up after 10 minutes without the PC. If FlowDesk comes back without the task (it was restarted, or
  closed mid-task), the tool ends the run within about half a minute and says so, instead of waiting.
  Cancelling the run in the chat stops FlowDesk too.
* **FlowDesk never keeps working for nobody.** Pressing Stop in the chat (or closing the page) stops FlowDesk's
  task at once. If the chat moves on without answering FlowDesk's question (a new message instead of
  Accept / Respond / Ignore), the chat is deleted, or the run ends some other way, the server stops the task
  within about 20 seconds. A new request in the same chat takes over from an unanswered one. A request from
  another chat is told what FlowDesk is waiting for, so the user can answer it there.
* **The person at the PC can always take over:** moving the mouse stops FlowDesk. If they answer the chat on
  that same PC, FlowDesk brings the application back to the front first.
* **Agent Chat UI's repository is archived.** It still works (the screenshots above use it), and the
  same interrupts and UI messages work with any client built on `@langchain/langgraph-sdk`'s `useStream`.
* **The card's script.** LangGraph links generative-UI scripts with root-relative paths, which only work
  when the chat and the server share an origin. The routes here rewrite those links to `FLOWDESK_PUBLIC_URL`,
  so the card loads wherever the chat is hosted.

## Tests

```bash
pip install -e ".[test,example,a2a]"
pytest
```

They cover the WebSocket route and pairing, the admin page and model settings, and a full agent run (plain and inside `create_deep_agent`)
against a simulated FlowDesk: interrupts, answers, ignore, ownership, choosing a PC, and graphs running on
another event loop. `test_a2a.py` covers the A2A endpoint with the official A2A client (blocking, streaming,
0.3, questions, stop, busy and offline computers), and `test_langflow_client.py` runs Langflow's own A2A
client code against it when `lfx` is installed. The Redis broker is tested against a real `redis-server` when one is installed. In
the .NET tests, `LiveLangGraphTests` runs the real FlowDesk host against a running server when
`FLOWDESK_LIVE_URL` and `FLOWDESK_LIVE_TOKEN` are set.
