// Aura admin page. The admin token stays in this tab (sessionStorage) and goes only to this server.
const $ = id => document.getElementById(id);
const label = p => p === 'openai-compatible' ? 'OpenAI-compatible' : p;
let token = sessionStorage.getItem('auraAdminToken') || '';
let refreshTimer = null;

async function api(method, path, body) {
  const res = await fetch(path, {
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
  $('signin').classList.toggle('hidden', signedIn);
  for (const id of ['model', 'computers', 'signout']) $(id).classList.toggle('hidden', !signedIn);
  clearInterval(refreshTimer);
  if (signedIn) { loadLlm(); loadComputers(); refreshTimer = setInterval(loadComputers, 5000); }
}

async function signIn() {
  const r = await api('GET', 'llm');
  if (r.ok) { show(true); return true; }
  sessionStorage.removeItem('auraAdminToken');
  show(false);
  if (r.status === 404 && r.data && r.data.error) { $('signinHint').textContent = r.data.error; $('signinBtn').disabled = true; }
  else if (token) message('signinMsg', 'That token is not right.', false);
  return false;
}

$('signinBtn').onclick = async () => {
  token = $('token').value.trim();
  if (await signIn()) { sessionStorage.setItem('auraAdminToken', token); $('token').value = ''; }
};
$('token').onkeydown = e => { if (e.key === 'Enter') $('signinBtn').click(); };
$('signout').onclick = () => { token = ''; sessionStorage.removeItem('auraAdminToken'); message('signinMsg', '', true); show(false); };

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
  } else if (environment.hasKey || (environment.provider === 'openai-compatible' && environment.endpoint)) {
    b.textContent = `${label(environment.provider)} · ${environment.model}`;
    status.append('Tasks use the model from .env: ', b, '. Enter another below to use it instead.');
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
    apiKey: noKey ? '' : $('llmKey').value, keepKey: !noKey,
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

// ---- computers ----

async function loadComputers() {
  const r = await api('GET', 'devices');
  if (r.status === 401) { show(false); return; }
  if (!r.ok) return;
  const rows = r.data.map(d => {
    const tr = document.createElement('tr');
    const s = d.status || {};
    const cells = [
      d.name + (s.machineName ? ` (${s.machineName})` : ''),
      null,
      d.owner || 'shared',
      (s.applications || []).join(', ') || '—',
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
    const btn = document.createElement('button');
    btn.className = 'danger'; btn.textContent = 'Unpair';
    btn.onclick = async () => {
      if (!confirm(`Unpair ${d.name}? Aura on that PC disconnects and needs a new key.`)) return;
      await api('DELETE', `devices/${encodeURIComponent(d.id)}`);
      loadComputers();
    };
    td.appendChild(btn); tr.appendChild(td);
    return tr;
  });
  const body = $('pcs');
  body.innerHTML = '';
  if (rows.length) rows.forEach(tr => body.appendChild(tr));
  else body.innerHTML = '<tr><td colspan="5" class="hint">No computers paired yet.</td></tr>';
}

$('pairBtn').onclick = async () => {
  const name = $('pcName').value.trim();
  if (!name) { message('pairMsg', 'Give the computer a name.', false); return; }
  const r = await api('POST', 'devices', { name, owner: $('pcOwner').value.trim() || null });
  if (!r.ok) { message('pairMsg', (r.data && r.data.error) || `Error ${r.status}`, false); return; }
  message('pairMsg', '', true);
  $('newKeyName').textContent = r.data.name;
  $('newKeyValue').textContent = r.data.pairingKey;
  $('newKey').style.display = 'block';
  $('pcName').value = ''; $('pcOwner').value = '';
  loadComputers();
};

$('copyKey').onclick = async () => {
  try { await navigator.clipboard.writeText($('newKeyValue').textContent); $('copyKey').textContent = 'Copied'; }
  catch { /* select it for manual copy */ getSelection().selectAllChildren($('newKeyValue')); }
  setTimeout(() => { $('copyKey').textContent = 'Copy'; }, 2000);
};

if (token) signIn(); else api('GET', 'llm').then(r => {
  if (r.status === 404 && r.data && r.data.error) { $('signinHint').textContent = r.data.error; $('signinBtn').disabled = true; }
});
