# RobilityFlow's model gateway: FlowDesk on the Agent's own model

**In short:** add one file and two lines to RobilityFlow's backend and one line to its `.env`. FlowDesk then works on the
model chosen in the flow, and each of its model calls shows in that flow's trace. The provider's key stays in RobilityFlow:
FlowDesk only gets a token for one run.

It works the same for computers on Windows, Mac and Linux, and the FlowDesk app needs no change for it. Until you set it
up, FlowDesk keeps using the `FLOWDESK_LLM_…` model of its own server. Written for and tested with Langflow 1.12, the
version RobilityFlow is based on.

## Step 1: Add the gateway file

If your backend's package is not called `langflow`, use its own folder and name in these steps. For example, with
`src/backend/robilityflow/api/v1/`, the import line is `from robilityflow.api.v1.flowdesk_gateway import …`.

Copy [integrations/robilityflow/backend/flowdesk_gateway.py](../integrations/robilityflow/backend/flowdesk_gateway.py) to
`src/backend/base/langflow/api/v1/flowdesk_gateway.py`, next to the `flowdesk.py` of the [menu guide](ROBILITYFLOW-MENU.md).

## Step 2: Register it

Open `src/backend/base/langflow/api/router.py` and add two lines:

1. With the other imports at the top:

   ```python
   from langflow.api.v1.flowdesk_gateway import router as flowdesk_gateway_router
   ```

2. Below `router_v1.include_router(api_key_router)`:

   ```python
   router_v1.include_router(flowdesk_gateway_router)
   ```

There is no migration to write. The file makes its two small tables in RobilityFlow's database on first use, and Langflow's
own migrations leave them alone.

## Step 3: Turn it on

In the `.env` that RobilityFlow and the FlowDesk server share:

```ini
FLOWDESK_MODEL_GATEWAY_URL=http://192.168.1.20:8080/api/v1/flowdesk/gateway/v1
```

- Use the address people open RobilityFlow at in their browser, and add `/api/v1/flowdesk/gateway/v1`. **Not one that only works
  on the server itself**:
  FlowDesk on each computer calls this address itself.
- `http` is accepted on a local network. Use `https` for anything else: screenshots go over this connection.
- With two separate `.env` files, put the line in both.

Restart RobilityFlow's backend and the FlowDesk server.

**Check:** on a computer that runs FlowDesk, open the address with `/chat/completions` at its end in a browser. It should
say `{"detail":"Method Not Allowed"}`: the computer reaches the gateway. A page that does not load means that the address or
a firewall is in the way. `{"detail":"Not Found"}` means that Step 2 is missing or the backend was not restarted.

## Step 4: Update the FlowDesk component

Copy the new [flowdesk.py](../integrations/robilityflow/components/flowdesk/flowdesk.py) over the one in your components
folder and restart the backend. In flows that already have the component, press **Update** on it. It has a new setting,
**Model**:

| Model | What FlowDesk uses |
|---|---|
| Same as the Agent (the default) | The model of the Agent that the component is connected to, at the same address and with the same key as the Agent itself, wherever it has them from |
| Choose a model | The model picked in **FlowDesk's Model**, from the same list the Agent has |

Pick a model on the component when:

- the component is a step of its own, with no Agent;
- the Agent's model comes from a separate connected model block, which does not say whose model it is;
- the Agent's model does not accept images. Desktop tasks need one that does. Web searches and web routines work with
  text only.

**Try it:** ask an Agent for a web search, then open the flow's **Traces**. Under the Agent there is one line for the tool,
`flowdesk_web_search` (or `flowdesk_desktop_task`), with the time and the tokens of the whole run. Open it for each model
call, such as "FlowDesk web search, answer", with the model, its time and its tokens. The trace's total counts each token
once. In the Playground, the time and the tokens shown with the answer are those of the whole run: the Agent's own and
FlowDesk's.

## Step 5: Remove FlowDesk's own model

Once your flows work, delete the four `FLOWDESK_LLM_…` lines from the `.env` and restart the FlowDesk server. Every run then
uses a model chosen in RobilityFlow. Keep them for as long as something still needs them: flows with the earlier FlowDesk
components, the general A2A component and FlowDesk's demo page send no token.

## How it stays safe

- **One token, one run, one model.** It ends with the run, or 5 minutes after the run's time limit at the latest. While a
  task waits for a person's answer, the token waits too.
- **Only a hash of the token is stored.** The model choice stored beside it, with the address and key the Agent uses, is encrypted with RobilityFlow's own key. Both are
  deleted when the run ends.
- **The user's own providers.** The gateway opens the model as the Agent does, for the user whose flow it is, and follows
  RobilityFlow's rules on which providers are allowed.
- **No quiet switch.** If the model or the token is refused, the run stops and says why.
- **Screenshots pass through.** They are never stored, logged, cached or traced.

## Settings

All are optional, in RobilityFlow's `.env`:

| Setting | What it does |
|---|---|
| `FLOWDESK_TRACE_TEXT` | `true` also records the text of each call in the trace. That text can hold what was on the person's screen, so it is off by default: the trace then has the step, the model, the time, the tokens and the number of images. Images are never recorded |
| `FLOWDESK_MODEL_MAX_CALLS` | The most model calls one run may make. Default 1000 |

## If something goes wrong

| Message | What to do |
|---|---|
| The trace shows "[text not recorded]" | Set `FLOWDESK_TRACE_TEXT=true` in RobilityFlow's `.env` (not the FlowDesk server's), restart the backend and run again: earlier runs stay without text. Is only the input without text? Then copy the newest `flowdesk_gateway.py`. "[images left out]" always stays |
| "Choose a model. No Agent is connected…" | Set **Model** to **Choose a model** and pick one |
| "… / … cannot be used: … API key is required" | Set up that provider in RobilityFlow's model providers, for the user who runs the flow |
| "A model picked here needs the model gateway" | Do Step 3 |
| "… asks for a key, and none is set for the user who runs the flow" | Set the provider's key in RobilityFlow, under **Settings → Model Providers**, for the user who runs the flow |
| "… refused the request (HTTP 401 or 403), which was sent with …" | The message names the key: the one the Agent itself uses, the one in **Settings → Model Providers**, or **API Key** on the Agent block (clear it to use the one in the settings). After "It said" come the provider's own words. With 403 the key is often right, but may not do this, such as send pictures |
| "… no server address was found for …, so nothing was sent" | The provider's address is not in **Settings → Model Providers**. Set it there (the message names the settings that were found), or put it in RobilityFlow's `.env` as `<PROVIDER>_BASE_URL`, such as `VLLM_BASE_URL` for vLLM (with its key, if it needs one, as `VLLM_API_KEY`), and restart the backend, or set the component's **Model** to **Same as the Agent** and connect it to the Agent as a tool: it then uses the address the Agent uses |
| "The FlowDesk component in this flow is an older one" | A flow keeps the code its component was added with. Press **Update** on the component; without that button, delete it and add it again from the sidebar, or open its **Code** and paste the new `flowdesk.py` |
| "flowdesk_gateway.py is older than this component" | Copy `flowdesk_gateway.py` again, and restart RobilityFlow's backend |
| "… refused the key set for it" | The gateway file is an older one: copy `flowdesk_gateway.py` again, and restart RobilityFlow's backend |
| "No model came with this work, and the FlowDesk server has none of its own" (earlier: "No model is set up for FlowDesk") | RobilityFlow's backend does not have `FLOWDESK_MODEL_GATEWAY_URL`: check the `.env` **it** reads (Step 3), and restart the backend. Or the flow uses an earlier FlowDesk block or the A2A component, which send no model |
| "FLOWDESK_MODEL_GATEWAY_URL is set, but this server has no model gateway" | Do Steps 1 and 2 |
| "This message carries a model token, but the FlowDesk server has no model gateway set" | The FlowDesk server did not read the line of Step 3: check its `--env-file` and restart it |
| "The model gateway at … cannot be reached" | The computer cannot open the address: see the check in Step 3 |
| "Model access for this run has ended" | The run was stopped or took longer than its time limit. Start it again; raise **Time Limit** for long work |
| "… does not accept images" | Pick a model that does, for desktop tasks |
| Calls that take over 2 minutes fail behind IIS | Raise the proxy's time-out: IIS ends a request after 120 seconds by default |

## To take it out

Remove the line of Step 3 and restart both. FlowDesk uses its own server's model again, so the `FLOWDESK_LLM_…` settings must
be there. The file and its two empty tables (`flowdesk_model_run`, `flowdesk_model_call`) can stay.
