# A model for each run, through the caller's model gateway

**In short:** an application that sends FlowDesk work over A2A, such as RobilityFlow, can let FlowDesk use the
application's own model for that run instead of the one in the FlowDesk server's `.env`. It puts a short-lived token in
the A2A message. FlowDesk then calls the model through the application's **model gateway**, with that token, and
labels each call so that the gateway can record it under the caller's trace.

This page covers FlowDesk's side. The gateway is the application's side: an OpenAI-compatible endpoint that checks the
token, calls the real model with the real key, and records the calls. This page is its contract. For RobilityFlow the
gateway is ready to add: see [ROBILITYFLOW-GATEWAY.md](ROBILITYFLOW-GATEWAY.md).

```
Calling agent (in the application)        FlowDesk server                         FlowDesk on the computer
──────────────────────────────────        ───────────────                         ────────────────────────
1. A2A message, with metadata   ───────►  2. takes the token out of the message,
   "flowdesk.modelToken": <token>            sends it with this run only ───────►  3. calls the model at
                                                                                       FLOWDESK_MODEL_GATEWAY_URL
4. The application's model gateway  ◄──────────────────────────────────────────────    with the token as its key
   checks the token, calls the agent's model with the real key, records each call
```

## Turn it on (FlowDesk server)

In the FlowDesk server's `.env`:

```
FLOWDESK_MODEL_GATEWAY_URL=https://flows.example.org/api/v1/flowdesk/gateway/v1
# Optional: the model name FlowDesk asks the gateway for, when the message names none. Default: default
FLOWDESK_MODEL_GATEWAY_MODEL=
```

- The gateway's address comes **only** from this setting, never from a message. A message cannot send FlowDesk's
  screenshots anywhere else.
- Plain `http` is allowed only for this computer or the local network (as for `FLOWDESK_LLM_ENDPOINT`). Use `https`
  for anything else.
- **The computers reach the gateway directly.** FlowDesk on each computer calls this address, as it calls
  `FLOWDESK_LLM_ENDPOINT` today, so it must be reachable from the computers, not only from the FlowDesk server.

Without this setting, nothing changes: messages without a token use the `.env` model, as before, and a message with a
token is refused (see below).

## What the caller sends

Any A2A message to the three agents (`/flowdesk/a2a`, `/flowdesk/a2a/search`, `/flowdesk/a2a/routines`) may carry,
in the message's `metadata`:

| Key | Value |
|---|---|
| `flowdesk.modelToken` | The run's token. Printable characters without spaces, at most 4096. It goes into an HTTP header |
| `flowdesk.model` | Optional: the model name to ask the gateway for. Default `FLOWDESK_MODEL_GATEWAY_MODEL`, else `default` |

```json
{"jsonrpc": "2.0", "id": 1, "method": "message/send", "params": {"message": {
  "messageId": "m-1", "role": "user", "kind": "message",
  "parts": [{"kind": "text", "text": "Open the notes app and write hello"}],
  "metadata": {"flowdesk.modelToken": "<token>", "flowdesk.model": "team-model"}}}}
```

- **The token is used only when the message starts a run.** When a message answers FlowDesk's question, checks on a
  task, or stops it, the token is dropped and the run goes on with the token it started with.
- When the person replies `yes` to "Stop that task and start your new one?", the new task takes the token of that
  `yes` message, not of the earlier one: FlowDesk keeps no token while it waits.
- Other metadata keys are left as they are.

## How FlowDesk calls the gateway

FlowDesk calls the gateway the way it calls any OpenAI-compatible server:

- `POST <FLOWDESK_MODEL_GATEWAY_URL>/chat/completions`, with `Authorization: Bearer <token>` and the model name in the body.
- **Two more headers** say what each call is for:

  | Header | Values |
  |---|---|
  | `X-FlowDesk-Agent` | `desktopTask`, `webSearch` or `webRoutine` |
  | `X-FlowDesk-Step` | `step 1`, `step 2`, … (a desktop task's steps), `data check`, `final check`, `vision look`, `answer` (web search), `learning step 1`, … (a web routine learned with the model), `routine match` |

- **Desktop tasks send screenshots** (images) in the calls. The model behind the gateway must accept images.
  **The gateway must not put the images in traces**: they can show anything on the person's screen. Web search and web
  routines send text only.
- FlowDesk does not resend a call by itself. It retries only temporary errors (such as HTTP 429, 503 and network
  errors), a few times, with waits in between. A 401 or 403 is never retried.
- A run with a token never uses the vision model set on the admin page: only the gateway.

## Errors

| What happens | What the caller gets |
|---|---|
| A token, and no `FLOWDESK_MODEL_GATEWAY_URL` on the server | The run is refused before it starts: "This message carries a model token, but the FlowDesk server has no model gateway set (FLOWDESK_MODEL_GATEWAY_URL), so it cannot use it…" |
| `FLOWDESK_MODEL_GATEWAY_URL` is wrong (not a web address, `http` on the internet, a user name in it) | The run is refused, naming the problem |
| A token that cannot go in a header (spaces, line breaks, too long) | "The model token in this message is not a valid token." |
| The gateway answers 401 or 403 (the token ended or was refused) | The run fails: "Model access for this run has ended, or the model gateway refused it (HTTP 401). Start the work again from the flow to get new access." |
| The gateway cannot be reached from the computer | The run fails: "The model gateway at https://… cannot be reached. Check FLOWDESK_MODEL_GATEWAY_URL on the FlowDesk server, and that the gateway is running and reachable from this computer." |
| Any other model error | The gateway's own message. A web search fails with "The model could not write the answer: …" |

**No silent fallback.** A run that came with a token never falls back to the `.env` model. When the gateway refuses,
the run stops and says so. A web search with a token whose answer call is refused fails with the gateway's message,
instead of listing the results.

## Where the token goes, and where it never goes

- **FlowDesk server:** taken out of the message as soon as it arrives, before anything else reads the message. It is
  never written to the task's events, the task page, the logs or the device store. The A2A library logs whole request
  bodies when its debug logging is on: FlowDesk blanks the token there (`"flowdesk.modelToken": "[hidden]"`).
- **Over the WebSocket:** it goes to the computer inside that run's request, as the `.env` key does today.
- **FlowDesk on the computer:** kept in memory for that run only. FlowDesk's logs hide it, and it is never saved,
  never shown, and never in recordings.
- **Back to the caller:** never in replies.

## Older FlowDesk versions

A FlowDesk app older than this change still runs a gateway run: it uses the gateway's address and the token as an
ordinary OpenAI-compatible server and key. It does not send the two `X-FlowDesk-…` headers, and the gateway's
refusals show as "Error: …" with the gateway's own words.
