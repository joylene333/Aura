// FlowDesk admin page. The admin token stays in this tab (sessionStorage) and goes only to this server.
// The same page is the FlowDesk menu inside another application such as RobilityFlow (/flowdesk/embed/, embed mode):
// there it shows only the computers, with a session from that application's one-time link instead of the admin token.
const $ = id => document.getElementById(id);
const label = p => p === 'openai-compatible' ? 'OpenAI-compatible' : p;
const embed = document.body.dataset.mode === 'embed';
const base = embed ? '../' : '';
const tokenKey = embed ? 'flowdeskEmbedSession' : 'flowdeskAdminToken';
let token = sessionStorage.getItem(tokenKey) || '';
let refreshTimer = null;

async function api(method, path, body) {
  const res = await fetch(base + path, {
    method,
    headers: { 'Authorization': `Bearer ${token}`, ...(body ? { 'Content-Type': 'application/json' } : {}) },
    body: body ? JSON.stringify(body) : undefined,
  });
  let data = null;
  try { data = res.status === 204 ? null : await res.json(); } catch { /* empty */ }
  return { ok: res.ok, status: res.status, data };
}

function message(id, text, ok) { $(id).textContent = text; $(id).className = 'msg ' + (ok ? 'ok' : 'bad'); }

function show(signedIn) {
  if (embed) { showMenu(signedIn); return; }
  document.body.classList.toggle('signed-in', signedIn);
  $('signin').classList.toggle('hidden', signedIn);
  for (const id of ['model', 'vision', 'computers', 'notes', 'routines', 'signout']) $(id).classList.toggle('hidden', !signedIn);
  clearInterval(refreshTimer);
  if (signedIn) { loadLlm(); loadVision(); loadComputers(); loadNotes(); loadRoutines(); refreshTimer = setInterval(loadComputers, 5000); }
}

async function signIn() {
  const r = await api('GET', 'llm');
  if (r.ok) { show(true); return true; }
  sessionStorage.removeItem('flowdeskAdminToken');
  show(false);
  if (r.status === 404 && r.data && r.data.error) { $('signinHint').textContent = r.data.error; $('signinBtn').disabled = true; }
  else if (token) message('signinMsg', 'That token is not right.', false);
  return false;
}

$('signinBtn').onclick = async () => {
  token = $('token').value.trim();
  if (await signIn()) { sessionStorage.setItem('flowdeskAdminToken', token); $('token').value = ''; }
};
$('token').onkeydown = e => { if (e.key === 'Enter') $('signinBtn').click(); };
$('signout').onclick = () => { token = ''; sessionStorage.removeItem('flowdeskAdminToken'); message('signinMsg', '', true); show(false); };

// ---- model ----

async function loadLlm() {
  const r = await api('GET', 'llm');
  if (!r.ok) return;
  const { entered, environment, sharedAcrossProcesses } = r.data;
  const status = $('llmStatus');
  status.textContent = '';
  const b = document.createElement('b');
  if (entered) {
    b.textContent = `${label(entered.provider)} · ${entered.model}`;
    status.append('Tasks use ', b, ` at ${entered.endpoint} (${entered.hasKey ? 'key saved' : 'no key'}), entered here.`);
    $('llmProvider').value = entered.provider;
    $('llmEndpoint').value = entered.endpoint;
    $('llmModel').value = entered.model;
    $('llmNoKey').checked = !entered.hasKey;
    $('llmMarks').value = entered.screenMarks || 'controls';
    $('llmWebPages').value = entered.webPages || 'controls';
  } else if (environment.hasKey || (environment.provider === 'openai-compatible' && environment.endpoint)) {
    b.textContent = `${label(environment.provider)} · ${environment.model}`;
    status.append('Tasks use the model from .env: ', b, '. Enter another below to use it instead.');
    $('llmMarks').value = environment.screenMarks || 'controls';
    $('llmWebPages').value = environment.webPages || 'controls';
  } else {
    status.append('No model is set up yet. Enter one below before running a desktop task.');
  }
  if (!sharedAcrossProcesses) status.append(' This server runs several processes, so set the model in .env instead: an entry here only reaches one of them.');
  $('llmKey').value = '';
  $('llmKey').placeholder = entered && entered.hasKey ? 'Saved. Leave blank to keep it.' : 'sk-…';
  $('llmKey').disabled = $('llmNoKey').checked;
  $('llmReset').disabled = !entered;
}

$('llmNoKey').onchange = () => { $('llmKey').disabled = $('llmNoKey').checked; if ($('llmNoKey').checked) $('llmKey').value = ''; };

$('llmSave').onclick = async () => {
  const noKey = $('llmNoKey').checked;
  const r = await api('PUT', 'llm', {
    provider: $('llmProvider').value, endpoint: $('llmEndpoint').value, model: $('llmModel').value,
    apiKey: noKey ? '' : $('llmKey').value, keepKey: !noKey, screenMarks: $('llmMarks').value,
    webPages: $('llmWebPages').value,
  });
  $('llmKey').value = '';
  if (!r.ok) { message('llmMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  message('llmMsg', 'Saved. The next desktop task uses this model.', true);
  loadLlm();
};

$('llmReset').onclick = async () => {
  await api('DELETE', 'llm');
  $('llmEndpoint').value = ''; $('llmModel').value = ''; $('llmNoKey').checked = false;
  message('llmMsg', 'Removed. Tasks use the model from .env.', true);
  loadLlm();
};

// ---- vision model ----

async function loadVision() {
  const r = await api('GET', 'llm/vision');
  if (!r.ok) return;
  const entered = r.data.entered;
  const status = $('visionStatus');
  status.textContent = '';
  if (entered) {
    const b = document.createElement('b');
    b.textContent = `${label(entered.provider)} · ${entered.model}`;
    status.append('Hard looks use ', b, ` at ${entered.endpoint} (${entered.hasKey ? 'key saved' : 'no key'}).`);
    $('visionProvider').value = entered.provider;
    $('visionEndpoint').value = entered.endpoint;
    $('visionModel').value = entered.model;
    $('visionNoKey').checked = !entered.hasKey;
  } else {
    status.append('None set: the main model does every look.');
  }
  $('visionKey').value = '';
  $('visionKey').placeholder = entered && entered.hasKey ? 'Saved. Leave blank to keep it.' : 'sk-…';
  $('visionKey').disabled = $('visionNoKey').checked;
  $('visionReset').disabled = !entered;
}

$('visionNoKey').onchange = () => { $('visionKey').disabled = $('visionNoKey').checked; if ($('visionNoKey').checked) $('visionKey').value = ''; };

$('visionSave').onclick = async () => {
  const noKey = $('visionNoKey').checked;
  const r = await api('PUT', 'llm/vision', {
    provider: $('visionProvider').value, endpoint: $('visionEndpoint').value, model: $('visionModel').value,
    apiKey: noKey ? '' : $('visionKey').value, keepKey: !noKey,
  });
  $('visionKey').value = '';
  if (!r.ok) { message('visionMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  message('visionMsg', 'Saved. The next desktop task can use it for hard looks.', true);
  loadVision();
};

$('visionReset').onclick = async () => {
  await api('DELETE', 'llm/vision');
  $('visionEndpoint').value = ''; $('visionModel').value = ''; $('visionNoKey').checked = false;
  message('visionMsg', 'Removed. The main model does every look.', true);
  loadVision();
};

// ---- tips about applications ----

async function loadNotes() {
  const r = await api('GET', 'notes');
  if (!r.ok) return;
  const body = $('noteRows');
  body.innerHTML = '';
  // Tips waiting for approval first.
  const notes = r.data.slice().sort((a, b) => (a.approved - b.approved) || a.application.localeCompare(b.application));
  const waiting = notes.filter(n => !n.approved).length;
  $('navTips').textContent = String(waiting);
  $('navTips').classList.toggle('hidden', waiting === 0);
  if (!notes.length) { body.innerHTML = '<tr><td colspan="4" class="hint">No tips yet.</td></tr>'; return; }
  for (const n of notes) {
    const tr = document.createElement('tr');
    const app = document.createElement('input'); app.value = n.application; app.maxLength = 80;
    const text = document.createElement('input'); text.value = n.note; text.maxLength = 300;
    const status = document.createElement('td');
    const badge = document.createElement('span');
    badge.className = 'badge ' + (n.approved ? 'ok' : 'wait');
    badge.textContent = n.approved ? 'Approved' : 'Waiting for approval';
    status.appendChild(badge);
    if (!n.approved) status.append(` learned${n.computer ? ' on ' + n.computer : ''}`);
    const tdApp = document.createElement('td'); tdApp.appendChild(app);
    const tdText = document.createElement('td'); tdText.appendChild(text);
    const actions = document.createElement('td');
    const save = document.createElement('button');
    save.textContent = n.approved ? 'Save' : 'Approve';
    save.onclick = async () => {
      const u = await api('PUT', `notes/${encodeURIComponent(n.id)}`, { application: app.value, note: text.value, approved: true });
      if (!u.ok) { message('noteMsg', (u.data && u.data.error) || `Error ${u.status}`, false); return; }
      message('noteMsg', n.approved ? 'Saved.' : 'Approved: new tasks get this tip.', true);
      loadNotes();
    };
    actions.appendChild(save);
    const del = document.createElement('button');
    del.className = 'danger'; del.textContent = 'Delete';
    del.style.marginLeft = '6px';
    del.onclick = async () => { await api('DELETE', `notes/${encodeURIComponent(n.id)}`); loadNotes(); };
    actions.appendChild(del);
    tr.append(tdApp, tdText, status, actions);
    body.appendChild(tr);
  }
}

$('noteAdd').onclick = async () => {
  const r = await api('POST', 'notes', { application: $('noteApp').value, note: $('noteText').value });
  if (!r.ok) { message('noteMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  $('noteApp').value = ''; $('noteText').value = '';
  message('noteMsg', 'Added. New tasks get this tip.', true);
  loadNotes();
};

// ---- web routines ----

const example = {
  name: 'Legislation PDFs',
  description: 'Downloads the PDFs of one category.',
  inputs: [{ name: 'category', default: 'Corporate Tax', label: 'Category' }],
  steps: [
    { action: 'open', url: 'https://example.org/legislation' },
    { action: 'choose', label: 'Category', value: '{category}' },
    { action: 'click', label: 'Search' },
    { action: 'collect', target: 'div.results > div.row', where: '{category}', fileTypes: ['pdf'] },
    { action: 'download' },
  ],
};
$('routineJson').value = JSON.stringify(example, null, 2);

function fillRoutineComputers(devices) {
  const select = $('routineDevice');
  const chosen = select.value;
  const online = devices.filter(d => d.online);
  select.innerHTML = '';
  if (!online.length) { select.add(new Option('No computer online', '')); return; }
  for (const d of online) {
    const features = (d.status && d.status.features) || [];
    const label = d.name + (features.includes('webRoutines') ? '' : ' (update FlowDesk for routines)');
    select.add(new Option(label, d.id));
  }
  if (online.some(d => d.id === chosen)) select.value = chosen;
}

function el(tag, text, className) {
  const e = document.createElement(tag);
  if (text !== undefined && text !== null) e.textContent = text;
  if (className) e.className = className;
  return e;
}

function routineJson(r) {
  return JSON.stringify({ name: r.name, description: r.description, inputs: r.inputs, steps: r.steps }, null, 2);
}

function showRun(result, title) {
  const out = $('routineOut');
  const lines = [title, result.message || ''];
  if (result.folder) lines.push(`Folder: ${result.folder}`);
  const files = result.files || [];
  if (files.length) {
    const count = s => files.filter(f => f.status === s).length;
    lines.push(`Files: ${count('saved')} saved, ${count('alreadyThere')} already there, ${count('failed')} failed`);
    for (const f of files.slice(0, 40)) lines.push(`  ${f.status === 'failed' ? '✗' : '✓'} ${f.name}${f.error ? ' (' + f.error + ')' : ''}`);
    if (files.length > 40) lines.push(`  …and ${files.length - 40} more`);
  }
  if (result.modelCalls !== undefined) lines.push(`Model calls: ${result.modelCalls}`);
  if (result.durationSeconds !== undefined) lines.push(`Took ${Math.round(result.durationSeconds)} s`);
  if ((result.log || []).length) lines.push('', 'Steps:', ...result.log.map(l => '  ' + l));
  out.textContent = lines.filter(l => l !== '').join('\n');
}

let routinePoll = null;
async function followRun(runId, title) {
  clearTimeout(routinePoll);
  const started = Date.now();
  const tick = async () => {
    const r = await api('GET', `routines/runs/${encodeURIComponent(runId)}`);
    if (!r.ok) { message('routineMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
    if (r.data.state === 'done') {
      const ok = r.data.result.outcome === 'succeeded';
      message('routineMsg', ok ? 'Done.' : 'It did not work.', ok);
      showRun(r.data.result, title);
      loadRoutines();
      return;
    }
    const steps = r.data.progress || [];
    message('routineMsg', `${title}: working on the computer… ${Math.round((Date.now() - started) / 1000)} s` +
      (steps.length ? ` · ${steps[steps.length - 1]}` : ''), true);
    routinePoll = setTimeout(tick, 3000);
  };
  tick();
}

$('routineLearn').onclick = async () => {
  const deviceId = $('routineDevice').value;
  if (!deviceId) { message('routineMsg', 'Choose a computer that is online.', false); return; }
  const r = await api('POST', 'routines/learn', { deviceId, name: $('routineLearnName').value, instructions: $('routineLearnText').value });
  if (!r.ok) { message('routineMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  $('routineOut').textContent = '';
  followRun(r.data.runId, 'Learning');
};

$('routineAdd').onclick = async () => {
  let body;
  try { body = JSON.parse($('routineJson').value); } catch { message('routineMsg', 'That is not valid JSON.', false); return; }
  const r = await api('POST', 'routines', body);
  if (!r.ok) { message('routineMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  message('routineMsg', `Added "${r.data.name}".`, true);
  loadRoutines();
};

function tryPanel(r, row) {
  const tr = el('tr', null, 'panel');
  const td = el('td'); td.colSpan = 4;
  const fields = el('div', null, 'fields');
  const boxes = {};
  for (const input of r.inputs) {
    const box = el('div');
    const id = `try-${r.id}-${input.name}`;
    const label = el('label', input.label || input.name); label.htmlFor = id;
    const field = el('input'); field.id = id; field.value = input.default || ''; field.maxLength = 500;
    box.append(label, field); fields.appendChild(box); boxes[input.name] = field;
  }
  const folderBox = el('div');
  const folderLabel = el('label', 'Folder inside the download folder (optional)'); folderLabel.htmlFor = `try-${r.id}-folder`;
  const folder = el('input'); folder.id = `try-${r.id}-folder`; folder.placeholder = r.name; folder.maxLength = 200;
  folderBox.append(folderLabel, folder); fields.appendChild(folderBox);
  const actions = el('div', null, 'actions tight');
  const run = el('button', 'Run on the chosen computer');
  run.onclick = async () => {
    const deviceId = $('routineDevice').value;
    if (!deviceId) { message('routineMsg', 'Choose a computer that is online.', false); return; }
    const inputs = Object.fromEntries(Object.entries(boxes).map(([k, f]) => [k, f.value]));
    const res = await api('POST', `routines/${encodeURIComponent(r.id)}/run`, { deviceId, inputs, folder: folder.value || undefined });
    if (!res.ok) { message('routineMsg', (res.data && res.data.error) || `Error ${res.status}`, false); return; }
    $('routineOut').textContent = '';
    followRun(res.data.runId, `Running "${r.name}"`);
    tr.remove();
  };
  const close = el('button', 'Close', 'secondary'); close.onclick = () => tr.remove();
  actions.append(run, close);
  td.append(fields, actions); tr.appendChild(td);
  row.after(tr);
}

function editPanel(r, row) {
  const tr = el('tr', null, 'panel');
  const td = el('td'); td.colSpan = 4;
  const area = el('textarea', null, 'json'); area.value = routineJson(r); area.spellcheck = false;
  const actions = el('div', null, 'actions tight');
  const save = el('button', 'Save');
  save.onclick = async () => {
    let body;
    try { body = JSON.parse(area.value); } catch { message('routineMsg', 'That is not valid JSON.', false); return; }
    const res = await api('PUT', `routines/${encodeURIComponent(r.id)}`, { ...body, approved: r.approved });
    if (!res.ok) { message('routineMsg', (res.data && res.data.error) || `Error ${res.status}`, false); return; }
    message('routineMsg', 'Saved.', true);
    loadRoutines();
  };
  const close = el('button', 'Close', 'secondary'); close.onclick = () => tr.remove();
  actions.append(save, close);
  td.append(area, actions); tr.appendChild(td);
  row.after(tr);
}

async function loadRoutines() {
  const r = await api('GET', 'routines');
  if (!r.ok) return;
  const body = $('routineRows');
  body.innerHTML = '';
  const routines = r.data.slice().sort((a, b) => (a.approved - b.approved) || a.name.localeCompare(b.name));
  const waiting = routines.filter(x => !x.approved).length;
  $('navRoutines').textContent = String(waiting);
  $('navRoutines').classList.toggle('hidden', waiting === 0);
  if (!routines.length) { body.innerHTML = '<tr><td colspan="4" class="hint">No routines yet.</td></tr>'; return; }
  for (const x of routines) {
    const tr = el('tr');
    const name = el('td', x.name);
    if (x.description) name.appendChild(el('span', x.description, 'small'));
    const inputs = x.inputs.map(i => i.default ? `${i.name} = ${i.default}` : i.name).join(', ');
    name.appendChild(el('span', inputs ? `Inputs: ${inputs}` : 'No inputs', 'small'));
    if (x.instructions && x.instructions !== x.description) name.appendChild(el('span', `Learned from: ${x.instructions}`, 'small'));
    const steps = el('td');
    const ol = el('ol');
    for (const s of x.stepsInWords) ol.appendChild(el('li', s));
    steps.appendChild(ol);
    const status = el('td');
    status.appendChild(el('span', x.approved ? 'Approved' : 'Waiting for approval', 'badge ' + (x.approved ? 'ok' : 'wait')));
    if (x.source === 'learned') status.appendChild(el('span', `learned${x.computer ? ' on ' + x.computer : ''}`, 'small'));
    if (x.lastRun) status.appendChild(el('span', `Last run: ${x.lastRun.outcome}, ${x.lastRun.files} file(s), ${x.lastRun.at.replace('T', ' ').slice(0, 16)}`, 'small'));
    const actions = el('td');
    const approve = el('button', x.approved ? 'Unapprove' : 'Approve', x.approved ? 'secondary' : '');
    approve.onclick = async () => {
      const res = await api('PUT', `routines/${encodeURIComponent(x.id)}`, { approved: !x.approved });
      if (!res.ok) { message('routineMsg', (res.data && res.data.error) || `Error ${res.status}`, false); return; }
      message('routineMsg', x.approved ? 'Unapproved: A2A clients can no longer run it.' : 'Approved: A2A clients can run it.', true);
      loadRoutines();
    };
    const tryBtn = el('button', 'Try', 'secondary'); tryBtn.title = 'Run it on the computer chosen above';
    tryBtn.onclick = () => tryPanel(x, tr);
    const edit = el('button', 'Edit', 'secondary'); edit.onclick = () => editPanel(x, tr);
    const del = el('button', 'Delete', 'danger');
    del.onclick = async () => {
      if (!confirm(`Delete the routine "${x.name}"?`)) return;
      await api('DELETE', `routines/${encodeURIComponent(x.id)}`);
      loadRoutines();
    };
    actions.append(approve, tryBtn, edit, del);
    tr.append(name, steps, status, actions);
    body.appendChild(tr);
  }
}

// ---- computers ----

async function loadComputers() {
  const r = await api('GET', 'devices');
  if (r.status === 401) {
    if (embed) { sessionStorage.removeItem(tokenKey); token = ''; notice('Your FlowDesk session has ended', (r.data && r.data.error) || reopen); }
    show(false); return;
  }
  if (!r.ok) return;
  const rows = r.data.map(d => {
    const tr = document.createElement('tr');
    const s = d.status || {};
    const installed = (s.installedApplications || []).length;
    const names = Object.keys(d.appNames || {}).length;
    const cells = [
      d.name + (s.machineName ? ` (${s.machineName})` : '') + (d.hasA2aKey ? ' · A2A key' : ''),
      null,
      s.onlyListedApplications
        ? `only: ${(s.applications || []).join(', ') || 'none'}`
        : [d.online ? `${installed} installed` : null, (s.applications || []).length ? `listed: ${s.applications.join(', ')}` : null,
           names ? `${names} name${names === 1 ? '' : 's'}` : null].filter(Boolean).join(' · ') || '—',
    ];
    cells.forEach((text, i) => {
      const td = document.createElement('td');
      if (i === 1) {
        const dot = document.createElement('span');
        dot.className = 'dot' + (d.online ? ' on' : '');
        td.append(dot, d.online ? (s.state || 'online') : 'offline');
      } else td.textContent = text;
      tr.appendChild(td);
    });
    const td = document.createElement('td');
    const watchBtn = document.createElement('button');
    watchBtn.textContent = 'Watch';
    watchBtn.title = 'Open a live page of what FlowDesk does on this computer: every step with its screenshot, '
      + 'the questions and answers. Its link works for 24 hours without signing in.';
    watchBtn.onclick = () => window.open(d.watchUrl, '_blank', 'noopener');
    td.appendChild(watchBtn);
    if (d.previewUrl) {
      const previewBtn = document.createElement('button');
      previewBtn.className = 'secondary'; previewBtn.textContent = 'Langflow + preview';
      previewBtn.title = 'Open Langflow with a live preview of this computer beside it. Use the same host name for '
        + 'Langflow and this server (both localhost, say), or Langflow cannot keep you signed in there.';
      previewBtn.onclick = () => window.open(d.previewUrl, '_blank', 'noopener');
      td.appendChild(previewBtn);
    }
    const namesBtn = document.createElement('button');
    namesBtn.className = 'secondary'; namesBtn.textContent = 'Names';
    namesBtn.onclick = () => openNames(d);
    td.appendChild(namesBtn);
    const a2aBtn = document.createElement('button');
    a2aBtn.className = 'secondary'; a2aBtn.textContent = d.hasA2aKey ? 'New A2A key' : 'A2A key';
    a2aBtn.title = 'The key A2A clients (such as Langflow) use to send this computer tasks';
    a2aBtn.onclick = () => createA2aKey(d);
    td.appendChild(a2aBtn);
    if (d.hasA2aKey) {
      const removeA2a = document.createElement('button');
      removeA2a.className = 'danger'; removeA2a.textContent = 'Remove A2A key';
      removeA2a.onclick = async () => {
        if (!confirm(`Remove the A2A key of ${d.name}? A2A clients using it can no longer send it tasks.`)) return;
        await api('DELETE', `devices/${encodeURIComponent(d.id)}/a2a-key`);
        loadComputers();
      };
      td.appendChild(removeA2a);
    }
    const btn = document.createElement('button');
    btn.className = 'danger'; btn.textContent = 'Unpair';
    btn.onclick = async () => {
      if (!confirm(`Unpair ${d.name}? FlowDesk on that PC disconnects and needs a new key.`)) return;
      await api('DELETE', `devices/${encodeURIComponent(d.id)}`);
      loadComputers();
    };
    td.appendChild(btn); tr.appendChild(td);
    return tr;
  });
  if (!embed) fillRoutineComputers(r.data);
  $('statPaired').textContent = String(r.data.length);
  $('statOnline').textContent = String(r.data.filter(d => d.online).length);
  $('navPcs').textContent = String(r.data.length);
  const body = $('pcs');
  body.innerHTML = '';
  if (rows.length) rows.forEach(tr => body.appendChild(tr));
  else body.innerHTML = '<tr><td colspan="4" class="hint">No computers paired yet.</td></tr>';
}

async function createA2aKey(d) {
  if (d.hasA2aKey && !confirm(`Replace the A2A key of ${d.name}? A2A clients using the old key stop working.`)) return;
  const r = await api('POST', `devices/${encodeURIComponent(d.id)}/a2a-key`);
  if (!r.ok) { message('pairMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  showKey('A2A key', d.name, r.data.a2aKey,
    `A2A clients send it in the x-api-key header (or as a bearer token). Agent URL: ${new URL(base + 'a2a', location.href)}`);
  loadComputers();
}

function showKey(kind, name, value, hint) {
  $('newKeyKind').textContent = kind;
  $('newKeyName').textContent = name;
  $('newKeyValue').textContent = value;
  $('newKeyHint').textContent = hint || '';
  $('newKey').style.display = 'block';
}

// ---- application names ----

let namesDevice = null;
let installedApps = [];

function openNames(d) {
  namesDevice = d;
  installedApps = ((d.status || {}).installedApplications || []).slice().sort((a, b) => a.localeCompare(b));
  $('namesPc').textContent = d.name;
  $('namesText').value = Object.entries(d.appNames || {}).map(([k, v]) => `${k} = ${v}`).join('\n');
  $('installedFilter').value = '';
  $('installedHint').textContent = d.online
    ? (installedApps.length ? '' : 'FlowDesk on this computer has not reported any installed applications (it may only open its listed ones).')
    : 'The computer is offline: start FlowDesk there to see its installed applications.';
  renderInstalled();
  message('namesMsg', '', true);
  $('names').classList.remove('hidden');
  $('names').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
}

function renderInstalled() {
  const filter = $('installedFilter').value.trim().toLowerCase();
  const list = $('installedList');
  list.innerHTML = '';
  for (const app of installedApps.filter(a => !filter || a.toLowerCase().includes(filter)).slice(0, 300)) {
    const li = document.createElement('li');
    li.textContent = app;
    li.onclick = () => {
      const text = $('namesText');
      text.value = (text.value.trim() ? text.value.trimEnd() + '\n' : '') + ` = ${app}`;
      text.focus();
      const start = text.value.lastIndexOf('\n') + 1;
      text.setSelectionRange(start, start);
    };
    list.appendChild(li);
  }
}

$('installedFilter').oninput = renderInstalled;
$('namesClose').onclick = () => { $('names').classList.add('hidden'); namesDevice = null; };

$('namesSave').onclick = async () => {
  if (!namesDevice) return;
  const names = {};
  const lines = $('namesText').value.split('\n');
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i].trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    const alias = eq > 0 ? line.slice(0, eq).trim() : '';
    const app = eq > 0 ? line.slice(eq + 1).trim() : '';
    if (!alias || !app) { message('namesMsg', `Line ${i + 1}: write it as  Name = Installed application  or  Name = C:\\path\\to\\program.exe`, false); return; }
    names[alias] = app;
  }
  const r = await api('PUT', `devices/${encodeURIComponent(namesDevice.id)}/applications`, { names });
  if (!r.ok) { message('namesMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  namesDevice.appNames = r.data.appNames;
  const isPath = v => /[\\/]/.test(v) || /\.exe"?$/i.test(v);
  const unknown = installedApps.length ? Object.values(names).filter(v => !isPath(v) && !installedApps.some(a => a.toLowerCase() === v.toLowerCase())) : [];
  message('namesMsg', unknown.length
    ? `Saved. Not an exact installed name (FlowDesk will look for the closest): ${unknown.join(', ')}`
    : 'Saved. New tasks use these names.', true);
  loadComputers();
};

$('pairBtn').onclick = async () => {
  const name = $('pcName').value.trim();
  if (!name) { message('pairMsg', 'Give the computer a name.', false); return; }
  const r = await api('POST', 'devices', { name });
  if (!r.ok) { message('pairMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  message('pairMsg', '', true);
  showKey('Pairing key', r.data.name, r.data.pairingKey, 'Paste it into FlowDesk on that PC (tray icon → Settings → Pairing key).');
  $('pcName').value = '';
  loadComputers();
};

$('copyKey').onclick = async () => {
  try { await navigator.clipboard.writeText($('newKeyValue').textContent); $('copyKey').textContent = 'Copied'; }
  catch { /* select it for manual copy */ getSelection().selectAllChildren($('newKeyValue')); }
  setTimeout(() => { $('copyKey').textContent = 'Copy'; }, 2000);
};

// ---- the FlowDesk menu in another application (embed mode) ----

const reopen = 'Open FlowDesk again from the FlowDesk menu.';

function notice(title, text) {
  $('embedTitle').textContent = title;
  $('embedText').textContent = text;
}

function showMenu(signedIn) {
  document.body.classList.toggle('signed-in', signedIn);
  for (const id of ['signin', 'model', 'vision', 'notes', 'routines', 'signout']) $(id).classList.add('hidden');
  $('computers').classList.toggle('hidden', !signedIn);
  $('embedNotice').classList.toggle('hidden', signedIn);
  clearInterval(refreshTimer);
  if (signedIn) { loadComputers(); refreshTimer = setInterval(loadComputers, 5000); }
}

async function openMenu() {
  document.title = 'FlowDesk';
  document.querySelector('.topbar h1').textContent = 'FlowDesk';
  document.querySelector('.topbar p').textContent = 'Pair your computers, then give your flows their A2A keys.';
  // A new link from the menu: swap its one-time code for a session, and take it out of the address.
  const code = new URLSearchParams(location.hash.slice(1)).get('code');
  if (code) {
    history.replaceState(null, '', location.pathname + location.search);
    const r = await api('POST', 'embed/session', { code });
    if (!r.ok) { notice('This link cannot be used', (r.data && r.data.error) || reopen); showMenu(false); return; }
    token = r.data.token;
    sessionStorage.setItem(tokenKey, token);
    if (r.data.name) document.querySelector('.topbar p').textContent = `Signed in as ${r.data.name}. Pair your computers, then give your flows their A2A keys.`;
  }
  if (!token) { notice('Open FlowDesk from its menu', 'This page opens from the FlowDesk menu of the application you use with FlowDesk. ' + reopen); showMenu(false); return; }
  showMenu(true);
}

if (embed) openMenu();
else if (token) signIn(); else api('GET', 'llm').then(r => {
  if (r.status === 404 && r.data && r.data.error) { $('signinHint').textContent = r.data.error; $('signinBtn').disabled = true; }
});

// The side bar marks the section in view.
const sections = ['model', 'vision', 'computers', 'notes', 'routines'];
const links = [...document.querySelectorAll('#nav a')];
function markSection() {
  let current = sections[0];
  for (const id of sections) if ($(id).getBoundingClientRect().top < 140) current = id;
  if (window.innerHeight + window.scrollY >= document.body.scrollHeight - 4) current = sections[sections.length - 1];
  for (const a of links) a.classList.toggle('on', a.getAttribute('href') === '#' + current);
}
if (!embed) window.addEventListener('scroll', markSection, { passive: true });
