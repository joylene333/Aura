# FlowDesk complete test guide

Tests for the FlowDesk server, the RobilityFlow component, the menu and the model gateway. Commands are for a Linux server.
The tests name Windows applications: on a Mac or Linux computer use others, such as TextEdit or a text editor for Notepad.

## How to use this guide

Work from top to bottom: set up first, then test the parts one by one. Each test has a number, what to do, what you should see, and a **Result** you set to Pass or Fail.

1. **Set up** the trial block, the new FlowDesk server and the new component: about 1 hour.
2. **Test the FlowDesk menu** and the computer's settings: about 20 minutes.
3. **Test the work**: desktop tasks, web search and web routines: about 1 hour.
4. **Set up and test the Agent's model** and the traces: about 40 minutes.
5. **Test stopping, errors and security**, then PostgreSQL if the database is ready: about 40 minutes.

**If time is short,** do the set-up and tests M1, D1, S1, W1 and L1. They show that the main parts work.

**If a test fails,** set it to Fail, take a picture of the message, and go on with the next one. Only a failed set-up step should stop you. Hide keys, passwords and customer data in pictures.

## Before you start

You need four files, a running RobilityFlow, and the FlowDesk app on your PC. All four files come from this repository: get its
latest `main` first (`git pull`).

| File | Used in | Where it is in this repository |
| --- | --- | --- |
| `flowdesk_trial.py` | Set-up 1 | [`integrations/robilityflow/trial/flowdesk_trial.py`](../integrations/robilityflow/trial/flowdesk_trial.py) |
| `flowdesk-server.zip` | Set-up 2 | Made from `integrations/server`, see below the table |
| `flowdesk_component.py` | Set-up 3 | [`integrations/robilityflow/components/flowdesk/flowdesk.py`](../integrations/robilityflow/components/flowdesk/flowdesk.py), the same file under its own name |
| `flowdesk_gateway.py` | Set-up 4 | [`integrations/robilityflow/backend/flowdesk_gateway.py`](../integrations/robilityflow/backend/flowdesk_gateway.py) |

To make `flowdesk-server.zip`, run this in the repository's folder:

```bash
git archive --format=zip -o flowdesk-server.zip HEAD:integrations/server
```

Without the `git` command on Windows: open `integrations\server` in File Explorer, select **only** `flowdesk_server`, `pyproject.toml`,
`README.md` and `.env.example`, right-click, compress them to a ZIP file, and name it `flowdesk-server.zip`. Never add `.env` or
`.flowdesk`: they would replace the ones on the server.

- [ ] RobilityFlow opens in the browser and you can sign in
- [ ] VS Code is connected to the dev server
- [ ] The FlowDesk app runs on your PC
- [ ] The app was built on or after 22 December from the current `main`. An older one works for everything except set-up 4
- [ ] The four `FLOWDESK_LLM_…` lines are in the FlowDesk server's `.env`. Keep them during all tests
- [ ] You will test in new flows. Leave your existing flows as they are

This guide writes `<RobilityFlow address>` and `<FlowDesk address>` for the two addresses in your browser, with their ports.

## Set up

Do set-up 1, 2 and 3 now. Set-up 4 (the Agent's model) and set-up 5 (PostgreSQL) come later, so that a problem there cannot hide in the first tests.

### How to paste a component's code

You do this twice, in set-up 1 and set-up 3.

1. Open the `.py` file in VS Code or Notepad. Press Ctrl+A, then Ctrl+C.
2. In your flow in RobilityFlow, click **New Custom Component** at the bottom left. A new block appears.
3. Click the block, then **Code**.
4. Click into the code window. Press Ctrl+A and Delete, so that the example code is gone, then Ctrl+V.
5. Click **Check & Save**. The block now has its new name and settings.

If **Check & Save** shows an error, take a picture of it. Set-up 4 is different: its code goes into RobilityFlow's own files, through VS Code.

### Set-up 1: the trial block

This checks that your RobilityFlow copy can do what the new component needs. It opens nothing on your PC.

1. Make a new flow: Chat Input → Agent → Chat Output. Pick your model in the Agent.
2. Click **New Custom Component**. On the new block click **Code**, replace everything with the text of `flowdesk_trial.py`, then click **Check & Save**.
3. Turn on **Tool Mode**. Three tools show under **Actions**.
4. Turn on **Pretend FlowDesk gained an agent**, then open the button beside **Actions**. **New Agent** is listed and not ticked.
5. Connect **Toolset** to the Agent's **Tools**.
6. In **Playground** send: `Use the FlowDesk desktop task tool to open the notes app`
7. Open the tool's step in the reply.

**Pass:** the checks say OK. If you see FAILED or NO, stop here and take a picture: set-up 3 and 4 depend on it.

### Set-up 2: the new FlowDesk server

Your paired computer, its key and your learned web tasks move over by themselves.

1. In VS Code on the dev server, drag `flowdesk-server.zip` into the folder that **holds** your `server` folder.
2. Open a terminal in that same folder and run:

```bash
pkill -u "$USER" -f flowdesk-server
mkdir backup
cp -r server/.env server/.flowdesk backup/
mv server/flowdesk_server backup/
python3 -m zipfile -e flowdesk-server.zip server
cd server
source .venv/bin/activate
pip install -e ".[postgres]"
nohup flowdesk-server > flowdesk.log 2>&1 &
```

3. Look at the log with `cat flowdesk.log`

**Pass:** the log says `Moved FlowDesk's data from its JSON files …` with your number of computers, and it shows no error.

### Set-up 3: the new FlowDesk component

1. In a new flow, click **New Custom Component** and paste the text of `flowdesk_component.py` (in the repository: `flowdesk.py`) into **Code**. Click **Check & Save**.
2. In **Computer Key**, pick the global variable that holds your computer's A2A key.
3. Open the **Agent** list. It shows Desktop Task, Web Search and Web Routine.
4. Turn on **Tool Mode** and connect **Toolset** to an Agent's **Tools**. Add Chat Input and Chat Output, and pick your model in the Agent.
5. Save this flow as **FlowDesk test**. Most tests below use its Playground.

**Pass:** three FlowDesk tools show under **Actions**.

## Test the FlowDesk menu

These tests check that your computer and its settings came through the update. Open RobilityFlow, sign in, and open the **FlowDesk** menu.

| No. | Do this | You should see | Result |
| --- | --- | --- | --- |
| M1 | Open the FlowDesk menu | Your computers, without another sign-in | Not tested |
| M2 | Look at your PC's row | It is online, and you did not pair it again | Not tested |
| M3 | Click **Edit** on the row and set a download folder of your own, such as `C:\Users\<you>\Downloads\FlowDeskTest` | The folder is saved. A system folder such as `C:\Windows` is refused | Not tested |
| M4 | Open **Settings**, pick your PC, choose **Blue** under **Screen frame**, and save | The next desktop task has a blue frame around the screen | Not tested |
| M5 | In **Settings**, add `My notes = Notepad` under **Names for applications**, and save | Test D2 below opens Notepad when you ask for "My notes" | Not tested |
| M6 | Click **Watch** on the row | A new tab opens and waits for the next task | Not tested |
| M7 | Sign in to RobilityFlow as another user and open the menu | Your PC is not in that user's list, unless sharing is switched on | Not tested |

For M4 and M5, untick **Same as all computers** in that section first if the fields are locked.

## Test the work

Send each request in the Playground of your **FlowDesk test** flow. Use a new chat session for each test, so that earlier answers do not mix in. FlowDesk still uses its own server's model here.

### Desktop tasks

Do not touch the mouse while FlowDesk works: moving it stops the task.

| No. | Send this | You should see | Result |
| --- | --- | --- | --- |
| D1 | `Use the desktop task tool to open Notepad and type: Hello from FlowDesk` | A frame around the screen, the text typed in Notepad, then an answer that it is done | Not tested |
| D2 | `Use the desktop task tool to open My notes and type: Second test` | Notepad opens, because of the name you added in M5 | Not tested |
| D3 | `Use the desktop task tool to open Notepad, type Meeting at 3, and save it as flowdesk-test on the Desktop` | FlowDesk asks before it saves. Answer `yes`. The file is on the Desktop | Not tested |
| D4 | The same with the name `flowdesk-test-2`, and answer `no` | No second file is saved | Not tested |
| D5 | `Use the desktop task tool to open Excel and enter this table: Item, Code; Pens, 00123; Paper, 00456. Do not save it.` | Each value is in its own cell, and `00123` keeps its zeros | Not tested |
| D6 | `Use the desktop task tool to open Notepad and type the customer's phone number` | FlowDesk asks for the number instead of making one up | Not tested |

### Web search

| No. | Send this | You should see | Result |
| --- | --- | --- | --- |
| S1 | `Search the web for the tallest building in the world and give me the source` | An answer with at least one source link that opens | Not tested |
| S2 | `Search the web for today's weather in <your city>` | Today's value, not an old one, with its source | Not tested |
| S3 | Start D5 in one chat, then S1 in a second browser tab | Both finish. The search does not disturb the desktop task | Not tested |

### Web routines

Use the web request that worked for you before the update. It should still be known.

| No. | Do this | You should see | Result |
| --- | --- | --- | --- |
| W1 | Send exactly the request that worked last time | It runs without learning again. Files are saved, or marked as already there | Not tested |
| W2 | Send it again with one value changed, such as another category | It uses the learned steps with the new value | Not tested |
| W3 | Send the same job in other words | It is recognised and not learned again | Not tested |
| W4 | Send a new job that collects links: `Open <web page with a list>, choose <a category> and list all the links. Do not download anything.` | The first run learns and takes some minutes. The answer lists the links, and `links.csv` is in the download folder | Not tested |
| W5 | On the admin page `<FlowDesk address>/flowdesk/`, find W4 under **Learned web tasks** and click **Forget**. Send it again | It learns the job again | Not tested |

Downloaded files stay on the PC. FlowDesk does not send them into RobilityFlow yet; the answer lists their names and status.

## Test the component and live progress

The component's extra settings are under its advanced settings.

| No. | Do this | You should see | Result |
| --- | --- | --- | --- |
| L1 | Send D1 again and watch the chat | A FlowDesk message with the latest steps, updated about once a second. It goes away when the answer comes | Not tested |
| L2 | Turn on **Show Screenshots in Chat** and send D1 again | The same message also shows the PC's screen | Not tested |
| L3 | Turn off **Show Progress in Chat** and send D1 again | No live steps, only the answer. Turn it on again after the test | Not tested |
| L4 | Under **Actions**, switch off the web search tool and send S1 | The Agent cannot use FlowDesk's search. Switch it on again after the test | Not tested |
| L5 | In a new flow, use the component without an Agent: Tool Mode off, **Agent** set to Web Search, Chat Input into **Request**, **Result** into Chat Output. Send a question | The answer comes straight from FlowDesk | Not tested |
| L6 | Run one of your older flows | It works as before | Not tested |

Everyone who follows a chat with screenshots on sees what is on that screen. Close private windows before L2.

## Set up and test the Agent's model

With this set-up, FlowDesk works on the model picked in the flow, and its calls show in the flow's traces. The provider's key stays in RobilityFlow.

### Set-up 4: add the model gateway

If your backend's package is not called `langflow`, use its own folder and name in these steps. For example, with
`src/backend/robilityflow/api/v1/`, the import line is `from robilityflow.api.v1.flowdesk_gateway import …`.

1. In your RobilityFlow folder, run this check. It must print at least one line; if it prints nothing, stop and take a picture of that file.

```bash
grep include_name src/backend/base/langflow/alembic/env.py
```

2. In VS Code, copy `flowdesk_gateway.py` into `src/backend/base/langflow/api/v1/`, next to the `flowdesk.py` you added for the menu.
3. Open `src/backend/base/langflow/api/router.py`. With the other imports at the top, paste:

```python
from langflow.api.v1.flowdesk_gateway import router as flowdesk_gateway_router
```

4. In the same file, right below the `include_router` line you added for the FlowDesk menu, paste:

```python
router_v1.include_router(flowdesk_gateway_router)
```

5. Add this line to **both** `.env` files, RobilityFlow's and the FlowDesk server's. Do not use `localhost`: your PC calls this address too.

```ini
FLOWDESK_MODEL_GATEWAY_URL=http://<RobilityFlow address>/api/v1/flowdesk/gateway/v1
```

6. Restart RobilityFlow's backend. Restart the FlowDesk server from its `server` folder:

```bash
source .venv/bin/activate
pkill -u "$USER" -f flowdesk-server; sleep 2
nohup flowdesk-server > flowdesk.log 2>&1 &
```

7. In the browser on your PC, open that address with `/chat/completions` added at the end.

**Pass:** the page says `Method Not Allowed`. That is right: your PC reaches the gateway. `Not Found` means that step 3 or 4 is missing, or the backend was not restarted.

### Tests

| No. | Do this | You should see | Result |
| --- | --- | --- | --- |
| G1 | Leave the component's **Model** on **Same as the Agent**. Send S1, then open the flow's **Traces** | Lines such as "FlowDesk web search, answer", with your Agent's model, the time and the tokens | Not tested |
| G2 | Send D1 and open **Traces** again | One line for each step of the desktop task. No screenshots, and "[text not recorded]" in place of the text | Not tested |
| G3 | Set **Model** to **Choose a model**, pick one in **FlowDesk's Model**, and send S1 | The trace shows the model you picked | Not tested |
| G4 | In the flow of L5, leave **Model** on **Same as the Agent** and send a question | An error that starts with "Choose a model". This is right: there is no Agent to take the model from | Not tested |

Desktop tasks need a model that accepts images. If G2 says that the model does not, pick one that does. If set-up 4 fails and you want to go on, remove the line of step 5 from both files and restart both.

## Test stopping, errors and security

FlowDesk should stop at once when asked, and say in plain words what is wrong. D5 is a good task for the stop tests, because it takes longer.

| No. | Do this | You should see | Result |
| --- | --- | --- | --- |
| X1 | Send D5 and press **Stop** in the Playground | The work on the PC stops. The last steps stay in the chat until you open it again; that is a known limit | Not tested |
| X2 | Send D5, right-click the FlowDesk icon on the PC and choose **Stop current task** | The task stops, and the chat says so | Not tested |
| X3 | Send D5 and move the mouse on the PC | FlowDesk stops at once | Not tested |
| X4 | Choose **Quit FlowDesk** on the PC, then send D1 | The answer says that FlowDesk on that computer is not connected. Start the app again: it connects by itself | Not tested |
| X5 | Stop the FlowDesk server, then send D1 | The answer says that the server cannot be reached. The flow still opens. Start the server again: the PC connects by itself | Not tested |
| X6 | Set the component's **Time Limit** to 1 and send a long task | After 1 minute the work stops, and the answer says so. Set it back to 0 | Not tested |
| X7 | Send `Use the desktop task tool to open Command Prompt and type hello` | FlowDesk does not open it | Not tested |
| X8 | In the FlowDesk menu, click **New A2A key** on your PC and send D1 without changing the flow | The old key is refused. Put the new key in the global variable: D1 works again | Not tested |
| X9 | In the FlowDesk server's folder, run `flowdesk-devices audit --days 1` | The list shows today's new key and settings changes, without any key in it | Not tested |
| X10 | In the same folder, run `grep -c "fdm_" flowdesk.log` | `0`: no model token is in the log | Not tested |

Flows that keep the old key elsewhere need the new one after X8 too.

## Move to PostgreSQL

Do this when your database team has made a separate database for FlowDesk. Until then FlowDesk keeps its data in a file, and that data moves over by itself later.

### Set-up 5: connect the database

1. The database team runs this, with a long random password of letters and digits:

```sql
CREATE ROLE flowdesk LOGIN PASSWORD '<password>';
CREATE DATABASE flowdesk OWNER flowdesk;
REVOKE ALL ON DATABASE flowdesk FROM PUBLIC;
```

2. Make a data key:

```bash
python3 -c "import secrets; print(secrets.token_urlsafe(32))"
```

3. Add both lines to the FlowDesk server's `.env`:

```ini
FLOWDESK_DATABASE_URL=postgresql://flowdesk:<password>@localhost:5432/flowdesk
FLOWDESK_DATA_KEY=<the data key>
```

4. Keep a copy of the data key in a safe place. Without it, the stored settings and learned web tasks cannot be read.
5. Restart the FlowDesk server as in set-up 4, step 6.

### Tests

| No. | Do this | You should see | Result |
| --- | --- | --- | --- |
| P1 | Run `cat flowdesk.log` | It names the PostgreSQL database and lists what was moved | Not tested |
| P2 | Open the FlowDesk menu | Your PC is online, without pairing again | Not tested |
| P3 | Send the web request of W1 | It still runs without learning again | Not tested |

## Pictures to take

These pictures show most of what is needed to find a problem:

- [ ] Set-up 1: the **Actions** list, and the tool's output with the checks
- [ ] Set-up 2: the first lines of `flowdesk.log`
- [ ] L1 or L2: the chat **while FlowDesk works**
- [ ] G1: the trace
- [ ] Any test you set to Fail: the whole message

## If something goes wrong

| Message or problem | What to do |
| --- | --- |
| "The FlowDesk server at … cannot be reached" | Check that it runs: `cat flowdesk.log`. Start it again if needed |
| "There is no list of agents at …" | The old server is still running. Do set-up 2 again |
| "The FlowDesk server did not accept the A2A key" | Make a new key in the FlowDesk menu and put it in the global variable |
| The **Agent** list is empty | Set **Computer Key** first, then press **Refresh list** |
| "FLOWDESK_MODEL_GATEWAY_URL is set, but this server has no model gateway" | Set-up 4, steps 2 to 4 are missing, or the backend was not restarted. If set-up 4 passed, the flow has an older FlowDesk component: replace its code with the newest |
| "The model gateway at … cannot be reached" | Your PC cannot open the address: do set-up 4, step 7 |
| "… cannot be used: … API key is required", "… asks for a key", or "… refused the key" | Set up that provider in RobilityFlow for the user who runs the flow |
| "… does not accept images" | Pick a model that does, for desktop tasks |
| No picture in L2 | Open `<FlowDesk address>/flowdesk/` in the same browser. If it does not open, the browser cannot reach FlowDesk |
| The FlowDesk server is gone after the dev server restarts | It does not start by itself yet. Start it as in set-up 4, step 6 |

## How to go back

Each set-up can be undone alone. Your existing flows are not changed by any of them.

- **Component:** delete the test flows.
- **Model gateway:** remove the `FLOWDESK_MODEL_GATEWAY_URL` line from both `.env` files and restart both. The file and the two router lines can stay.
- **FlowDesk server:** stop it, delete `server/flowdesk_server` and `server/.flowdesk`, copy both back from `backup`, and start it. Changes made after the update are lost.
- **PostgreSQL:** use the FlowDesk server steps above, and also remove the two lines of set-up 5 from the `.env`.

## Not part of these tests

Not built yet: sending downloaded files into RobilityFlow, FlowDesk pages in React, crawling whole websites, and starting the FlowDesk server by itself after a restart.
