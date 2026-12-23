# A FlowDesk menu in RobilityFlow

**In short:** RobilityFlow's backend gets one new endpoint, which uses the FlowDesk admin token (kept only on the
server) to ask FlowDesk for a one-time link for the signed-in user. The frontend gets a **FlowDesk** menu item that
opens that link, inside RobilityFlow or in a new tab, where the user pairs computers and gets A2A keys.

This works for RobilityFlow or any other Langflow-based application, without sharing its code: you add a few small
files to your own copy, following the steps below. The file names and code are those of **Langflow 1.12**, which
RobilityFlow is based on (checked against Langflow 1.12.10). If your copy differs, each step says how to find the
right place.

## What users get

Clicking **FlowDesk** opens FlowDesk's Computers page, signed in as the RobilityFlow user. There they can:

- **Add a computer**: type its name and get its **pairing key** (for FlowDesk on that PC) and its **A2A key** (for the
  A2A component in their flows), with the agent URLs to use;
- **Watch** what FlowDesk does on a computer, make a **New A2A key** when one is lost, and **Remove** a computer.

They never see or type the FlowDesk admin token. FlowDesk's model is set in the FlowDesk server's `.env`
(`FLOWDESK_LLM_*`), not on this page. **Settings** on the page sets how FlowDesk behaves on their own computers
(allowed applications, recording, logging, the screen frame, start at sign-in, names for applications), and each
computer's row has its folder for web routine downloads; the settings for all computers stay with the admin.

The menu shows only Computers and Settings. Two other pages stay with the admin and are not in the menu: the
**Learned web tasks** list, with **Forget** (on the admin page, `/flowdesk/` with the admin token), and the **demo
page** (`/flowdesk/demo/`, opened with a computer's A2A key). Using FlowDesk in flows is in
[Step 7](#step-7-use-flowdesk-in-your-flows).

## What you will change

| Where | What | Step |
|---|---|---|
| FlowDesk server `.env` | 3 settings: public address, signing key, RobilityFlow's address | 1 |
| RobilityFlow backend environment | 2 settings: FlowDesk's address and admin token | 2 |
| RobilityFlow backend code | 1 new file (`flowdesk.py`) and 2 lines in `router.py` | 3 |
| RobilityFlow frontend code | **Way A** (inside RobilityFlow): 1 new page, 1 route, 1 menu item. **Way B** (new tab): 1 menu item only | 4 |
| IIS | Only if RobilityFlow uses https | 5 |
| Your flows | 1 to 3 A2A Agent components, with the timeouts below | 7 |

Choose the frontend way in Step 4:

| | Way A: inside RobilityFlow (recommended) | Way B: in a new tab |
|---|---|---|
| Looks like | A RobilityFlow page, with RobilityFlow's header and menu around it | A separate browser tab |
| Frontend changes | New page, route and menu item | One menu item |
| `FLOWDESK_EMBED_ORIGINS` | Needed | Not needed |
| https RobilityFlow with http FlowDesk | Needs Step 5 | Works, but the tab is http |

## How it works, and why the admin token stays on the server

Whoever has the admin token can pair computers and create A2A keys, and so can control those desktops. It must never
reach a browser. So RobilityFlow's **backend** keeps the token and asks FlowDesk for a short-lived link for the user
who is signed in:

```
Browser (FlowDesk menu)                      RobilityFlow backend                 FlowDesk server
───────────────────────                      ────────────────────                 ───────────────
1. POST /api/v1/flowdesk/link  ───────────►  user already signed in
                                             2. POST /flowdesk/embed/links ─────►  admin token checked
                                                {user: <id>, name: <username>}     link good for 2 min, once
   ◄──────────────── {url} ──────────────────  ◄────────────────────────────────
3. open url (frame or new tab)  ───────────────────────────────────────────────►  4. page swaps the link's code
                                                                                     for an 8-hour session
5. add, A2A keys, watch, remove  ─────────────────────────────────────────────►  only this user's computers
```

- A link works **once**, within **2 minutes**. Each click on the menu asks for a new one.
- The link's code is in the URL's `#fragment`, which browsers never send to a server, so it does not appear in IIS,
  proxy or FlowDesk logs. The page removes it from the address as soon as it has used it.
- The session lives only in that browser tab and ends after 8 hours; the page then says "Open the FlowDesk menu again".
- Each RobilityFlow user sees only the computers they paired from the menu. A team that shares its computers can set
  `FLOWDESK_EMBED_SHARED=true`, and then every user sees every computer, including those paired on the admin page.

---

## Step 1: Set up the FlowDesk server

Add these lines to the FlowDesk server's `.env`, then restart `flowdesk-server`. Replace the example addresses with
yours.

```ini
# Already set if you use the admin page: a long random string.
FLOWDESK_ADMIN_TOKEN=<long random string>

# The address browsers use to reach FlowDesk. Not localhost if people open RobilityFlow from other PCs.
FLOWDESK_PUBLIC_URL=http://192.168.1.20:2024

# So links and sessions survive a restart (and needed with more than one FlowDesk process).
FLOWDESK_SIGNING_KEY=<another long random string>

# Way A only: RobilityFlow's address exactly as in the browser's address bar: scheme, host and port, no path.
# List several with spaces between them (for example, both the IP address and a host name).
FLOWDESK_EMBED_ORIGINS=http://192.168.1.20:8080

# Optional: every RobilityFlow user sees and manages every computer.
# FLOWDESK_EMBED_SHARED=true
```

To make a random string in Command Prompt:

```bat
python -c "import secrets; print(secrets.token_urlsafe(32))"
```

**Check:** open `http://192.168.1.20:2024/flowdesk/embed/` in a browser. It should say "Open FlowDesk from its menu":
the page is served, and it correctly refuses to open without a link.

## Step 2: Give RobilityFlow's backend FlowDesk's address and token

Add these to the environment RobilityFlow's backend runs with: its `.env` file, or the IIS application's
environment variables. Then restart the backend.

```ini
FLOWDESK_SERVER_URL=http://192.168.1.20:2024
FLOWDESK_ADMIN_TOKEN=<the same token as in Step 1>
```

- `FLOWDESK_SERVER_URL` is how the **backend** reaches FlowDesk. It may be `http://localhost:2024` if both run on the
  same machine. The link it gets back uses `FLOWDESK_PUBLIC_URL`, the address the **browser** uses.
- Never put the token in frontend code, in a `VITE_...` variable, or in a flow.
- **One file for both.** If FlowDesk runs on the same machine, put the lines of Step 1 in RobilityFlow's `.env` too and
  start FlowDesk with `flowdesk-server --env-file /path/to/RobilityFlow/.env`. The token is then written once. FlowDesk
  reads only the names that start with `FLOWDESK_`, so the rest of the file stays RobilityFlow's own.

## Step 3: Add the backend endpoint

### 3a. Create the file

Create `src/backend/base/langflow/api/v1/flowdesk.py` (next to `api_key.py`) with exactly this:

```python
"""The FlowDesk menu: a one-time link to FlowDesk for the signed-in user. The admin token stays here."""

import os

import httpx
from fastapi import APIRouter, HTTPException

from langflow.api.utils import CurrentActiveUser

router = APIRouter(prefix="/flowdesk", tags=["FlowDesk"])


@router.post("/link")
async def flowdesk_link(current_user: CurrentActiveUser) -> dict:
    server = os.environ.get("FLOWDESK_SERVER_URL", "").rstrip("/")
    token = os.environ.get("FLOWDESK_ADMIN_TOKEN", "")
    if not server or not token:
        raise HTTPException(status_code=503, detail="FlowDesk is not set up: set FLOWDESK_SERVER_URL and FLOWDESK_ADMIN_TOKEN.")
    try:
        async with httpx.AsyncClient(timeout=10) as client:
            response = await client.post(
                f"{server}/flowdesk/embed/links",
                headers={"Authorization": f"Bearer {token}"},
                json={"user": str(current_user.id), "name": current_user.username},
            )
    except httpx.HTTPError as error:
        raise HTTPException(status_code=502, detail="FlowDesk server cannot be reached.") from error
    if response.status_code != 201:
        raise HTTPException(status_code=502, detail=f"FlowDesk refused the link ({response.status_code}).")
    return {"url": response.json()["url"]}
```

- `CurrentActiveUser` is what Langflow's own endpoints use (open `api_key.py` next to this file: it imports the same
  line). Only a signed-in user gets a link, and the link is made for that user.
- To show FlowDesk only to some users (for example admins), add your fork's role check at the start of the function.
- `httpx` is already installed with Langflow.

### 3b. Register it

Open `src/backend/base/langflow/api/router.py`. Make two additions:

1. With the other imports at the top of the file, add:

   ```python
   from langflow.api.v1.flowdesk import router as flowdesk_router
   ```

2. Find this line (in Langflow 1.12 it is about line 78):

   ```python
   router_v1.include_router(api_key_router)
   ```

   and add this line right below it:

   ```python
   router_v1.include_router(flowdesk_router)
   ```

To find the line from Command Prompt, in the root of your RobilityFlow folder:

```bat
findstr /s /n /c:"include_router(api_key_router)" src\backend\*.py
```

(If your copy's line starts with `router.` instead of `router_v1.`, an older Langflow, use the same word for yours.)

**Check:** restart the backend and open `http://<robilityflow address>/docs`. You should see
**FlowDesk → POST /api/v1/flowdesk/link**. Signed in, "Try it out" returns
`{"url": "http://…/flowdesk/embed/#code=fdc1…"}`; signed out, it returns 401 or 403.

## Step 4: Add the menu in the frontend

Three files in Langflow 1.12's frontend are involved:

| File | What is there |
|---|---|
| `src/frontend/src/controllers/API/api.tsx` | `api`, the helper every frontend call uses. It sends the user's sign-in for you. Import it with `import { api } from "@/controllers/API/api";`. Nothing to change in this file. |
| `src/frontend/src/components/core/appHeaderComponent/components/AccountMenu/index.tsx` | The account menu (the profile icon at the top right): **Settings**, **Docs**, **Logout**. The FlowDesk item goes here, below Settings. |
| `src/frontend/src/routes.tsx` | The pages and their addresses. Way A adds one line here. |

To find the menu from Command Prompt if your copy has moved it:

```bat
findstr /s /n /c:"menu_settings_button" src\frontend\src\*.tsx
```

### Way A: FlowDesk inside RobilityFlow (recommended)

**A1. The page.** Create the folder `src/frontend/src/pages/FlowDeskPage` and in it the file `index.tsx`:

```tsx
import { useEffect, useState } from "react";
import { api } from "@/controllers/API/api";

export default function FlowDeskPage() {
  const [url, setUrl] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    // A new one-time link each time the page opens: a link works once, for two minutes.
    api
      .post("/api/v1/flowdesk/link")
      .then((res) => !cancelled && setUrl(res.data.url))
      .catch((err) => !cancelled && setError(err?.response?.data?.detail ?? "FlowDesk cannot be opened."));
    return () => {
      cancelled = true;
    };
  }, []);

  if (error) return <div className="p-8 text-sm text-destructive">{error}</div>;
  if (!url) return <div className="p-8 text-sm text-muted-foreground">Opening FlowDesk…</div>;
  return (
    <iframe
      key={url}
      src={url}
      title="FlowDesk"
      allow="clipboard-write"
      className="h-full w-full border-0"
      style={{ minHeight: "calc(100vh - 48px)" }}
    />
  );
}
```

- Do **not** add a `sandbox` attribute: Watch opens a new tab, and Copy needs `allow="clipboard-write"`.
- Change `48px` to the height of RobilityFlow's header if it differs.

**A2. The route.** Open `src/frontend/src/routes.tsx`.

- With the other page imports at the top, add:

  ```tsx
  import FlowDeskPage from "./pages/FlowDeskPage";
  ```

- Find the Settings route:

  ```tsx
  <Route path="settings" element={<SettingsPage />}>
  ```

  and add this line **right above it** (same indentation, so it is inside the same signed-in section):

  ```tsx
  <Route path="flowdesk-menu" element={<FlowDeskPage />} />
  ```

The address is `/flowdesk-menu`, not `/flowdesk`, so it never clashes with FlowDesk's own `/flowdesk/...` addresses if
you serve both from one site (Step 5).

**A3. The menu item.** Open `AccountMenu/index.tsx`. Find the Settings item:

```tsx
<HeaderMenuItemButton
  onClick={() => {
    navigate("/settings");
  }}
>
  <span
    data-testid="menu_settings_button"
    id="menu_settings_button"
  >
    {t("account.settings")}
  </span>
</HeaderMenuItemButton>
```

and add this right below it:

```tsx
<HeaderMenuItemButton
  onClick={() => {
    navigate("/flowdesk-menu");
  }}
>
  <span data-testid="menu_flowdesk_button" id="menu_flowdesk_button">
    FlowDesk
  </span>
</HeaderMenuItemButton>
```

`HeaderMenuItemButton` and `navigate` are already in this file, so nothing else needs importing.

### Way B: FlowDesk in a new tab (fewest changes)

Only the menu file changes. Open `AccountMenu/index.tsx`.

1. With the other imports at the top, add:

   ```tsx
   import { api } from "@/controllers/API/api";
   ```

2. Inside the component, below the line `const navigate = useCustomNavigate();`, add:

   ```tsx
   const openFlowDesk = async () => {
     // Open the tab straight away, while the click is fresh, so the browser does not block it as a pop-up.
     const tab = window.open("", "_blank");
     if (tab) tab.opener = null;
     try {
       const res = await api.post("/api/v1/flowdesk/link");
       if (tab) tab.location.href = res.data.url;
       else window.location.href = res.data.url;
     } catch (err: any) {
       tab?.close();
       alert(err?.response?.data?.detail ?? "FlowDesk cannot be opened.");
     }
   };
   ```

3. Below the Settings item (shown in A3 above), add:

   ```tsx
   <HeaderMenuItemButton onClick={openFlowDesk}>
     <span data-testid="menu_flowdesk_button" id="menu_flowdesk_button">
       FlowDesk
     </span>
   </HeaderMenuItemButton>
   ```

Way B does not need `FLOWDESK_EMBED_ORIGINS`.

### Build

Rebuild the frontend the way you normally build RobilityFlow for IIS.

## Step 5 (Way A, only if RobilityFlow uses https): serve FlowDesk under the same site

A browser will not show an `http://` frame inside an `https://` page. Either give FlowDesk its own https address
(a certificate on its host), or let IIS serve FlowDesk under RobilityFlow's own site:

1. Install the **URL Rewrite** and **Application Request Routing** modules. In ARR, turn on **Enable proxy**, and add
   **WebSocket Protocol** in Windows Features, because computers connect to FlowDesk through a WebSocket.
2. In RobilityFlow's site, add a rule that sends `flowdesk/*` to FlowDesk. Put it before RobilityFlow's own rules:

   ```xml
   <rule name="FlowDesk" stopProcessing="true">
     <match url="^flowdesk/(.*)" />
     <action type="Rewrite" url="http://localhost:2024/flowdesk/{R:1}" />
   </rule>
   ```

3. Set `FLOWDESK_PUBLIC_URL=https://<robilityflow address>` (without `/flowdesk`). `FLOWDESK_EMBED_ORIGINS` can then
   stay empty, because the page is framed by its own site.

**Do not send your flows' A2A calls through this rule.** A desktop task or a web routine can take many minutes, and
ARR's proxy time-out is 120 seconds by default, so IIS would cut the call off long before FlowDesk answers. Point the
A2A components at FlowDesk directly instead (Step 7): the call goes from RobilityFlow's backend to FlowDesk, so it can
use `http://localhost:2024` or FlowDesk's internal address. If the calls must go through IIS, raise the time-out above
900 seconds: in IIS Manager, the server's **Application Request Routing Cache** → **Server Proxy Settings** →
**Time-out (seconds)**.

## Step 6: Try it

1. Sign in to RobilityFlow and click **FlowDesk**. You should see the Computers page with "Signed in as" your user name.
2. Type a computer name and click **Add computer**. The page shows two keys. On that PC, paste the **pairing key**
   into FlowDesk (tray icon → Settings → Pairing key). Within a few seconds the row shows **online**.
3. Copy the **A2A key**. Use it in your flow's A2A components as Step 7 shows. The A2A key is shown only once: if it
   is lost, click **New A2A key** (the old one stops working).
4. Sign in as another RobilityFlow user. They should **not** see your computer, unless `FLOWDESK_EMBED_SHARED=true`.
5. Way A: copy the frame's address (its `src`, in the browser's developer tools) and open it in a new tab. It should
   say "This link cannot be used", because the link was already used.

## Step 7: Use FlowDesk in your flows

The simplest way is FlowDesk's own components (**FlowDesk Desktop Task**, **FlowDesk Web Search**, **FlowDesk Web
Routine**): they show each step as it happens, stop the work when the flow is stopped, and give tables of files, links
and sources. See [ROBILITYFLOW-COMPONENTS.md](ROBILITYFLOW-COMPONENTS.md).

Without them, FlowDesk is three A2A agents. Add an **A2A Agent** component for each one the flow needs, in **Tool
mode**, connected to the flow's Agent, with the computer's A2A key as its **API key**:

| FlowDesk agent | Agent URL | Timeout | What for |
|---|---|---|---|
| Desktop tasks | `http://<flowdesk>:2024/flowdesk/a2a` | 900 | Work in the computer's applications, on its screen |
| Web search | `http://<flowdesk>:2024/flowdesk/a2a/search` | 120 | A question answered from web pages, with sources |
| Web routines | `http://<flowdesk>:2024/flowdesk/a2a/routines` | 900 | Downloads from a website: learned the first time, then replayed without the model |

- `<flowdesk>` is how **RobilityFlow's backend** reaches FlowDesk (the same as `FLOWDESK_SERVER_URL` in Step 2), not
  the IIS address of Step 5: see the time-out note there.
- The Timeout must be above FlowDesk's own wait (`FLOWDESK_A2A_WAIT_SECONDS`, 600 by default) and web search's
  (`FLOWDESK_SEARCH_WAIT_SECONDS`, 100). Langflow's default of 60 is too short for all three.
- The flow's Agent needs instructions for these tools. The sample flow
  [integrations/langflow/flowdesk-flow.json](../integrations/langflow/flowdesk-flow.json) has them for desktop tasks
  and web search; [WEB-ROUTINE-AGENT.md](WEB-ROUTINE-AGENT.md) adds those for web routines (how to word a request,
  and when to use which tool).

**What the demo page shows is what your flows get.** The demo page calls these same three agents with the same key,
so the work on the computer, the files, the learned steps and the results are the same. What differs is that a
RobilityFlow agent sits between the person and FlowDesk:

| | Demo page | In a flow |
|---|---|---|
| Steps | Shown live, as FlowDesk works | All in the reply at the end: Langflow's component waits for one complete answer |
| A long run | Keeps showing progress | After 600 seconds the reply is "FlowDesk is still working… Send another message to check on it". Any next message, such as "status", gets the result (a learning run with a slow model can take this long) |
| Stop | The Stop button | Send `stop`, or stop the flow |
| The request | Sent as typed | The agent sends it, and may reword it. A web routine asked in other words is still recognised, with one short model call the first time |
| A question during a desktop task | A question box | The agent shows the question; the answer is the person's next message |
| The answer | FlowDesk's own text | The agent writes it from FlowDesk's reply, and may shorten it |
| Model calls | FlowDesk's only | FlowDesk's, plus the flow's Agent: about two more calls (choosing the tool, writing the answer) |

## If something goes wrong

| What you see | Why, and what to do |
|---|---|
| Way B: nothing opens, or the browser says a pop-up was blocked | Allow pop-ups for RobilityFlow's address once, or use Way A. |
| The frame is blank, or the browser console says "Refused to frame … frame-ancestors" | RobilityFlow's address is not in `FLOWDESK_EMBED_ORIGINS`. Copy it exactly from the address bar (`http://192.168.1.20:8080`, with no path or trailing slash), then restart FlowDesk. |
| The console says "Mixed Content" | RobilityFlow uses https and FlowDesk uses http: see Step 5. |
| "FlowDesk is not set up" | `FLOWDESK_SERVER_URL` or `FLOWDESK_ADMIN_TOKEN` is missing on RobilityFlow's backend (Step 2). |
| "FlowDesk refused the link (401)" | The token on RobilityFlow's backend differs from FlowDesk's `FLOWDESK_ADMIN_TOKEN`. |
| "FlowDesk refused the link (404)" | FlowDesk has no `FLOWDESK_ADMIN_TOKEN` set, or it is an older version without the menu. |
| "This FlowDesk link has expired" or "already used" | More than 2 minutes passed between the click and the page loading, or the page was reloaded with an old link. Click the menu again: each click makes a new link. |
| "Your FlowDesk session has ended" after a while | The 8-hour session ended, or FlowDesk restarted without `FLOWDESK_SIGNING_KEY`. Click the menu again. |
| Computers paired earlier on the admin page are missing | Each user sees only the computers they paired from the menu. Pair them again from the menu, or set `FLOWDESK_EMBED_SHARED=true`. |
| A flow's FlowDesk call fails after about 2 minutes, while the computer keeps working | The call goes through IIS (Step 5), whose proxy time-out is 120 seconds. Point the A2A component at FlowDesk directly, or raise ARR's time-out (Step 5). |
| A flow's FlowDesk call fails after 60 seconds | The A2A component's **Timeout** is Langflow's default. Set it as in Step 7. |
| The flow says FlowDesk is still working | A run took longer than `FLOWDESK_A2A_WAIT_SECONDS`. Send another message ("status") to get the result, or `stop` to end it. |
| Copy does nothing | The iframe needs `allow="clipboard-write"` (Step 4, Way A). The key is selected instead, so Ctrl+C works. |

## The FlowDesk API this uses

| Call | Who calls it | What it does |
|---|---|---|
| `POST /flowdesk/embed/links` `{"user", "name"}` with `Authorization: Bearer <admin token>` | RobilityFlow's backend | Returns `{"url", "path", "expiresIn": 120}`. `user` is your application's id for the user (at most 128 characters). `name` is only shown on the page. |
| `GET /flowdesk/embed/` | The frame | The menu page. |
| `POST /flowdesk/embed/session` `{"code"}` | The menu page | Swaps a link's code, once, for an 8-hour session. |
| `GET/POST /flowdesk/devices`, `PUT/DELETE /flowdesk/devices/{id}/…` | The menu page, with its session | The same computer APIs as the admin page, limited to the user's own computers. The model settings and the tips are not reachable with a session. |

## Later: RobilityFlow provides the model and the traces

**FlowDesk's side is built; RobilityFlow's side is not yet.** FlowDesk takes a model token from an A2A message and
calls the model through the gateway set in `FLOWDESK_MODEL_GATEWAY_URL`, with each call labelled: see
[MODEL-GATEWAY.md](MODEL-GATEWAY.md), which is also the contract for the gateway. Until RobilityFlow has the gateway,
FlowDesk's three agents (desktop tasks, web search and web routines) use the one model in the FlowDesk server's `.env`,
and RobilityFlow's traces show only the A2A call, not the model calls FlowDesk makes behind it. The plan is to let the RobilityFlow agent that calls FlowDesk decide the model, and to see FlowDesk's work
in that agent's traces.

```
RobilityFlow agent (its model provider)          FlowDesk server                    FlowDesk on the PC
───────────────────────────────────────          ───────────────                    ──────────────────
1. A2A call, with a short-lived model token ──►  2. passes the token on ─────────►  3. calls the model through
   (never the provider's real key)                                                     RobilityFlow's gateway
4. RobilityFlow's model gateway  ◄──────────────────────────────────────────────────  (OpenAI-compatible)
   checks the token, calls the agent's provider with the real key, and records
   a trace for each call under the agent's session
```

- **A model gateway in RobilityFlow.** An OpenAI-compatible endpoint (`/v1/chat/completions`) that forwards to the
  model provider configured on the calling agent. The provider's real key never leaves RobilityFlow: it is not put in
  A2A messages, not sent to FlowDesk and not stored there.
- **Short-lived tokens.** Each A2A call carries a token that is good only for that agent's task and expires soon
  after it (minutes, not days). FlowDesk keeps it in memory only, like today's key, and never logs it.
- **One provider for all three agents.** Desktop tasks, web search and web routines then use whichever provider the
  RobilityFlow agent uses; the FlowDesk server's `.env` model stays as the fallback when no token is sent.
- **Traces for FlowDesk too.** Every model call FlowDesk makes appears in RobilityFlow's traces under the same
  session as the agent that called it: which FlowDesk agent and step, timing and token counts, and the model's text.
  **Screenshots are never put in traces**: they can show anything on the user's screen.
- **The model must fit the task.** Desktop tasks need a model that accepts images. With a text-only model a desktop
  task stops at once with "The model … does not accept images" (FlowDesk already does this), while web search and web
  routines work with any model.

Still to be agreed on RobilityFlow's side: the token's format, how the gateway names the session, and how long a token
lives.
