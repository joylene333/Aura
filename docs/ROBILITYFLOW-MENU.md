# A FlowDesk menu in RobilityFlow

This guide adds a **FlowDesk** menu to RobilityFlow, or to any other Langflow-based application. Clicking it opens
FlowDesk inside RobilityFlow. There, each signed-in user can:

- **add a computer**: type its name and get, in one step, its **pairing key** (for FlowDesk on that PC) and its
  **A2A key** (for the A2A component in their flows), with the agent URLs to use;
- make a **New A2A key** when one is lost, **Watch** what FlowDesk does on a computer, and **Remove** it.

Then they go straight to the Playground and send tasks. Users do not type the FlowDesk admin token. There is no
"Langflow + preview" button. FlowDesk's model is set in the FlowDesk server's environment (`FLOWDESK_LLM_*` in its
`.env`), not on any page. With `FLOWDESK_ADMIN_ADVANCED=true` on the FlowDesk server, the menu also offers
application **Names**; tips and web routines stay on FlowDesk's own admin page. How RobilityFlow is to provide the
model later is described [at the end](#later-robilityflow-provides-the-model-and-the-traces).

## How it works, and why the admin token stays on the server

Whoever has the admin token can pair computers and create A2A keys, and so can control those desktops. It must
therefore never reach a browser, and the menu does not simply switch the token off. Instead, RobilityFlow's
**backend** keeps the token and asks FlowDesk for a short-lived link for the user who is signed in:

```
RobilityFlow page (FlowDesk menu)            RobilityFlow backend                 FlowDesk server
─────────────────────────────────            ────────────────────                 ───────────────
1. POST /api/v1/flowdesk/link  ───────────►  user already signed in
                                             2. POST /flowdesk/embed/links ─────►  admin token checked
                                                {user: <id>, name: <username>}     link good for 2 min, once
   ◄──────────────── {url} ──────────────────  ◄────────────────────────────────
3. <iframe src=url>  ──────────────────────────────────────────────────────────►  4. page swaps the code
                                                                                     for an 8-hour session
5. add, A2A keys, watch, remove  ─────────────────────────────────────────────►  only this user's computers
```

- The link's code is in the URL's `#fragment`. Browsers never send a fragment to a server, so the code does not
  appear in IIS, proxy or FlowDesk logs. The page removes it from the address as soon as it has used it.
- A link works **once**, within **2 minutes**. Each click on the menu asks for a new one.
- The session lives only in that browser tab (sessionStorage). It ends after 8 hours, and then the page says
  "Open the FlowDesk menu again".
- Each RobilityFlow user sees only the computers they paired from the menu. A team that shares its computers can
  turn on `FLOWDESK_EMBED_SHARED=true`, and then every user sees every computer, including those paired on the
  admin page.
- FlowDesk lets the page be framed only by the origins you list in `FLOWDESK_EMBED_ORIGINS`.

---

## Step 1: Set up the FlowDesk server

Add these lines to FlowDesk's `.env`, then restart `flowdesk-server`:

```ini
# Already set if you use the admin page: a long random string.
FLOWDESK_ADMIN_TOKEN=<long random string>

# The address browsers use to reach FlowDesk. Not localhost if people open RobilityFlow from other PCs.
FLOWDESK_PUBLIC_URL=http://10.100.26.230:2024

# Required whenever there is more than one FlowDesk process, and so that links and sessions survive a restart.
FLOWDESK_SIGNING_KEY=<another long random string>

# RobilityFlow's address exactly as in the browser's address bar: scheme, host and port, with no path.
# List several with spaces between them (for example, both the IP address and a host name).
FLOWDESK_EMBED_ORIGINS=http://10.100.26.230:8080

# Optional: every RobilityFlow user sees and manages every computer.
# FLOWDESK_EMBED_SHARED=true
```

To make a random string in Command Prompt:

```bat
python -c "import secrets; print(secrets.token_urlsafe(32))"
```

**Check:** open `http://10.100.26.230:2024/flowdesk/embed/` in a browser. It should say "Open FlowDesk from its
menu". That means the page is served, and it correctly refuses to open without a link.

## Step 2: Give RobilityFlow's backend the address and the token

Add these lines to the environment RobilityFlow's backend runs with: its `.env` file, or the IIS application's
environment variables.

```ini
FLOWDESK_SERVER_URL=http://10.100.26.230:2024
FLOWDESK_ADMIN_TOKEN=<the same token as in Step 1>
```

`FLOWDESK_SERVER_URL` is how the **backend** reaches FlowDesk; it may be `http://localhost:2024` if both run on the
same machine. The link it gets back uses `FLOWDESK_PUBLIC_URL`, the address the **browser** uses.

Never put the token in frontend code, in a `VITE_...` variable, or in a flow.

## Step 3: Add the backend endpoint

Create `src/backend/base/langflow/api/v1/flowdesk.py`:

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

- `CurrentActiveUser` is the dependency Langflow's own routers use (see `api_key.py` next to this file). It means
  only a signed-in RobilityFlow user can get a link, and the link is made for that user.
- If your fork has a role or permission check, such as "only admins see FlowDesk", add it here, before the call.
- `httpx` is already a Langflow dependency.

Then register the router in `src/backend/base/langflow/api/router.py`, next to the other `router_v1.include_router(...)`
lines:

```python
from langflow.api.v1.flowdesk import router as flowdesk_router

router_v1.include_router(flowdesk_router)
```

The endpoint is now `POST /api/v1/flowdesk/link`.

**Check:** restart the backend. Open `/docs` and find **FlowDesk → POST /api/v1/flowdesk/link**. Called while signed
in, it returns `{"url": "http://…/flowdesk/embed/#code=fdc1…"}`. Called without signing in, it returns 401 or 403.

## Step 4: Add the FlowDesk page in the frontend

Create `src/frontend/src/pages/FlowDeskPage/index.tsx`:

```tsx
import { useEffect, useState } from "react";
import { api } from "@/controllers/API/api";

export default function FlowDeskPage() {
  const [url, setUrl] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    // A new one-time link each time the menu opens: a link works once, for two minutes.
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

Notes:

- `api` is the axios instance RobilityFlow already uses for its own calls. It sends the user's sign-in for you. If
  your fork's file has another name, search the frontend for `axios.create(` and use that instance.
- Do **not** add a `sandbox` attribute. Watch opens a new tab, and Copy needs the clipboard; the
  `allow="clipboard-write"` above is what lets Copy work.
- Adjust `48px` to the height of RobilityFlow's header.

## Step 5: Add the route

In `src/frontend/src/routes.tsx`, find an existing page that requires sign-in, such as the settings page, and copy
its `<Route …>` for FlowDesk, keeping the same protection wrapper:

```tsx
import FlowDeskPage from "./pages/FlowDeskPage";

// next to the settings route, inside the same signed-in (protected) layout:
<Route path="flowdesk-menu" element={<FlowDeskPage />} />
```

The route is `flowdesk-menu` rather than `flowdesk`, so it can never clash with FlowDesk's own `/flowdesk/...`
addresses if you later serve both from one site (Step 7).

## Step 6: Add the "FlowDesk" menu item

Find where the existing menu items are defined. Search the frontend for the visible text of a neighbour, such as
`"Settings"` or `"Admin Page"`. In Langflow 1.x this is usually the account dropdown in
`src/frontend/src/components/core/appHeaderComponent/`, or the side bar. Copy one item, then change its label to
**FlowDesk** and its target to the new route:

```tsx
<DropdownMenuItem onClick={() => navigate("/flowdesk-menu")}>
  FlowDesk
</DropdownMenuItem>
```

Use whatever component the neighbouring items use: `DropdownMenuItem`, a sidebar link, or `<Link to="/flowdesk-menu">`.
Copy the neighbour's icon style if you want an icon.

Rebuild the frontend in the same way you normally build RobilityFlow for IIS.

## Step 7 (only if RobilityFlow uses https): serve FlowDesk under the same site

A browser will not show an `http://` frame inside an `https://` page. If RobilityFlow is served over https, either
give FlowDesk its own https address (a certificate on its host) or let IIS serve FlowDesk under RobilityFlow's own
site:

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

## Step 8: Try it

1. Sign in to RobilityFlow and click **FlowDesk**. You should see the Computers page, titled with your user name.
2. Type a computer name and click **Add computer**. The page shows two keys. On that PC, paste the **pairing key**
   into FlowDesk (tray icon → Settings → Pairing key). Within a few seconds the row shows **online**.
3. Copy the **A2A key**. In your flow's **A2A** component, set the Agent URL shown with it (`…/flowdesk/a2a` for
   desktop tasks, `…/flowdesk/a2a/search` for web search, `…/flowdesk/a2a/routines` for web routines) and paste the
   key. The A2A key is shown only once: if it is lost, click **New A2A key** (the old one stops working).
4. Sign in as another RobilityFlow user. They should **not** see your computer, unless `FLOWDESK_EMBED_SHARED=true`.
5. Copy the frame's address from the browser's developer tools and open it in a new tab. It should say "This link
   cannot be used", because the link was already used.

## If something goes wrong

| What you see | Why, and what to do |
|---|---|
| The frame is blank, or the browser console says "Refused to frame … frame-ancestors" | RobilityFlow's address is not in `FLOWDESK_EMBED_ORIGINS`. Copy it exactly from the address bar (`http://10.100.26.230:8080`, with no path or trailing slash), then restart FlowDesk. |
| The console says "Mixed Content" | RobilityFlow uses https and FlowDesk uses http: see Step 7. |
| "FlowDesk is not set up" | `FLOWDESK_SERVER_URL` or `FLOWDESK_ADMIN_TOKEN` is missing on RobilityFlow's backend (Step 2). |
| "FlowDesk refused the link (401)" | The token on RobilityFlow's backend differs from FlowDesk's `FLOWDESK_ADMIN_TOKEN`. |
| "FlowDesk refused the link (404)" | FlowDesk has no `FLOWDESK_ADMIN_TOKEN` set, or it is an older version without the menu. |
| "This FlowDesk link has expired" or "already used" | More than 2 minutes passed between the click and the page loading, or the page was reloaded with an old link. Click the menu again: each click makes a new link. |
| "Your FlowDesk session has ended" after a while | The 8-hour session ended, or FlowDesk restarted without `FLOWDESK_SIGNING_KEY`. Click the menu again. |
| Computers paired earlier on the admin page are missing | Each user sees only the computers they paired from the menu. Pair them again from the menu, or set `FLOWDESK_EMBED_SHARED=true`. |
| Copy does nothing | The iframe needs `allow="clipboard-write"` (Step 4). The key is selected instead, so Ctrl+C works. |

## The FlowDesk API this uses

| Call | Who calls it | What it does |
|---|---|---|
| `POST /flowdesk/embed/links` `{"user", "name"}` with `Authorization: Bearer <admin token>` | RobilityFlow's backend | Returns `{"url", "path", "expiresIn": 120}`. `user` is your application's id for the user (at most 128 characters). `name` is only shown on the page. |
| `GET /flowdesk/embed/` | The frame | The menu page. |
| `POST /flowdesk/embed/session` `{"code"}` | The menu page | Swaps a link's code, once, for an 8-hour session. |
| `GET/POST /flowdesk/devices`, `PUT/DELETE /flowdesk/devices/{id}/…` | The menu page, with its session | The same computer APIs as the admin page, limited to the user's own computers. The model settings and the tips are not reachable with a session. |

## Later: RobilityFlow provides the model and the traces

Planned, not built yet. Today FlowDesk's three agents (desktop tasks, web search and web routines) use the one model
in the FlowDesk server's `.env`, and RobilityFlow's traces show only the A2A call, not the model calls FlowDesk makes
behind it. The plan is to let the RobilityFlow agent that calls FlowDesk decide the model, and to see FlowDesk's work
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

The details (token format, how the gateway names the session, how long a token lives) are to be agreed before it is
built.
