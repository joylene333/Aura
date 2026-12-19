// FlowDesk demo page: an A2A client of this server's own agents, with the computer's A2A key typed on the page.
// The key stays in this tab (sessionStorage) and goes only to this server. Everything FlowDesk sends back is shown as
// text (never as HTML), and screenshots and live pages are opened from this server whatever its public address is.
'use strict';

const $ = id => document.getElementById(id);
const KEY = 'flowdeskDemoKey';
const AGENTS = { desktop: '../a2a', search: '../a2a/search', routine: '../a2a/routines' };
const EXAMPLES = {
  desktop: [
    'Open Notepad (TextEdit on a Mac) and type: Hello from FlowDesk! This text was typed by an AI agent.',
    'Open the Calculator, work out 1234 × 56, and tell me the result.',
    'Open Excel, type Month and Sales in A1 and B1, January to March in A2:A4 with sales 1200, 1500 and 1800, and put =SUM(B2:B4) in B5.',
  ],
  routine: [
    'Open https://tax.gov.ae/en/Legislation.aspx, select the category as Corporate Tax, click Search and download the PDF files.',
    'Open https://tax.gov.ae/en/Legislation.aspx, select the category as Excise Tax, click Search and download the PDF files.',
  ],
  search: [
    'What is the latest stable version of Python, and when was it released?',
    'Who won the most recent Nobel Prize in Physics, and for what?',
    'What is the tallest building in the world, and how tall is it?',
  ],
};
const INTRO = {
  desktop: ['What should FlowDesk do?', 'FlowDesk works on the computer like a person: it opens applications, types, clicks and checks its work. You see every step here, and it asks before it saves or submits.'],
  search: ['What should FlowDesk look up?', 'FlowDesk searches the web in its own browser on the computer, reads the top pages, and answers with numbered sources.'],
  routine: ['What should FlowDesk do on a website?', 'Say it in plain words, with the web address. FlowDesk does it in its own browser on the computer and saves the files there. The first time, it works it out with the model and keeps the steps; after that, the same kind of request runs those steps without the model.'],
};

let key = sessionStorage.getItem(KEY) || '';
let computer = null;
let mode = 'desktop';
let busy = false;
let contextId = uuid();
let refresh = null;

// ---- helpers ----------------------------------------------------------------------------

function uuid() {
  const b = crypto.getRandomValues(new Uint8Array(16)); // randomUUID needs https; this works on plain http too
  return [...b].map(x => x.toString(16).padStart(2, '0')).join('');
}

function el(tag, attrs, ...children) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') e.className = v;
    else if (k === 'text') e.textContent = v;
    else if (k.startsWith('on')) e[k] = v;
    else e.setAttribute(k, v);
  }
  for (const c of children) if (c !== null && c !== undefined) e.append(c);
  return e;
}

/** A link FlowDesk gave (screenshot, live page) as an address on this server, so it opens whatever FLOWDESK_PUBLIC_URL says. */
function local(url) {
  try {
    const u = new URL(url, location.href);
    const at = u.pathname.indexOf('/flowdesk/');
    return at >= 0 ? '../' + u.pathname.slice(at + '/flowdesk/'.length) + u.search : null;
  } catch { return null; }
}

function seconds(ms) {
  const s = Math.round(ms / 1000);
  return s < 60 ? `${s} s` : `${Math.floor(s / 60)} min ${s % 60} s`;
}

/** A .NET TimeSpan as FlowDesk sends it ("00:00:12.5", "1.02:03:04") in seconds, or null. */
function timespan(value) {
  if (typeof value === 'number') return value;
  const m = /^(?:(\d+)\.)?(\d+):(\d+):(\d+(?:\.\d+)?)$/.exec(String(value || ''));
  return m ? (+(m[1] || 0)) * 86400 + (+m[2]) * 3600 + (+m[3]) * 60 + parseFloat(m[4]) : null;
}

function scrollDown() { const t = $('timeline'); t.scrollTop = t.scrollHeight; }

/** Markdown as FlowDesk's search answers use it: paragraphs, lists, **bold**, [links](https://…) and [1] citations. */
function markdown(text) {
  const box = el('div', { class: 'answer' });
  const inline = (line, into) => {
    const re = /\*\*(.+?)\*\*|\[([^\]]+)\]\((https?:\/\/[^\s)]+)\)|(https?:\/\/[^\s<>()]+)|\[(\d{1,2})\]/g;
    let last = 0, m;
    while ((m = re.exec(line))) {
      into.append(line.slice(last, m.index));
      if (m[1] !== undefined) into.append(el('strong', { text: m[1] }));
      else if (m[2] !== undefined) into.append(el('a', { href: m[3], target: '_blank', rel: 'noopener noreferrer', text: m[2] }));
      else if (m[4] !== undefined) into.append(el('a', { href: m[4], target: '_blank', rel: 'noopener noreferrer', text: m[4] }));
      else into.append(el('sup', { text: `[${m[5]}]` }));
      last = re.lastIndex;
    }
    into.append(line.slice(last));
  };
  for (const block of String(text || '').split(/\n\s*\n/)) {
    const lines = block.split('\n').filter(l => l.trim());
    if (!lines.length) continue;
    if (lines.every(l => /^\s*(\d+\.|[-*])\s+/.test(l))) {
      const list = el(/^\s*\d+\./.test(lines[0]) ? 'ol' : 'ul');
      for (const l of lines) { const li = el('li'); inline(l.replace(/^\s*(\d+\.|[-*])\s+/, ''), li); list.append(li); }
      box.append(list);
    } else if (lines.length === 1 && /^#{1,4}\s/.test(lines[0])) {
      const h = el('h4'); inline(lines[0].replace(/^#+\s*/, ''), h); box.append(h);
    } else {
      const p = el('p');
      lines.forEach((l, i) => { if (i) p.append(el('br')); inline(l, p); });
      box.append(p);
    }
  }
  return box;
}

// ---- talking to the server ----------------------------------------------------------------

function headers(json) {
  return { 'x-api-key': key, ...(json ? { 'Content-Type': 'application/json' } : {}) };
}

function message(text, data, taskId) {
  const parts = [];
  if (text) parts.push({ kind: 'text', text });
  if (data) parts.push({ kind: 'data', data });
  const m = { kind: 'message', messageId: uuid(), role: 'user', parts, contextId };
  if (taskId) m.taskId = taskId;
  return m;
}

function rpcError(body, status) {
  const e = body && body.error;
  return new Error(e ? (e.message || JSON.stringify(e)) : `The server answered ${status}.`);
}

async function rpc(url, method, params) {
  const res = await fetch(url, { method: 'POST', headers: headers(true), body: JSON.stringify({ jsonrpc: '2.0', id: uuid(), method, params }) });
  let body = null;
  try { body = await res.json(); } catch { /* not JSON */ }
  if (!res.ok || !body || body.error) throw rpcError(body, res.status);
  return body.result;
}

/** A JSON-RPC call answered as server-sent events: calls onEvent with each result, until the server ends it. */
async function rpcStream(url, method, params, onEvent, signal) {
  const res = await fetch(url, {
    method: 'POST', signal, headers: { ...headers(true), Accept: 'text/event-stream' },
    body: JSON.stringify({ jsonrpc: '2.0', id: uuid(), method, params }),
  });
  if (!res.ok || !res.body) {
    let body = null;
    try { body = await res.json(); } catch { /* not JSON */ }
    throw rpcError(body, res.status);
  }
  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = '';
  for (;;) {
    const { value, done } = await reader.read();
    if (done) break;
    buffer += decoder.decode(value, { stream: true }).replace(/\r\n/g, '\n');
    let cut;
    while ((cut = buffer.indexOf('\n\n')) >= 0) {
      const chunk = buffer.slice(0, cut);
      buffer = buffer.slice(cut + 2);
      const data = chunk.split('\n').filter(l => l.startsWith('data:')).map(l => l.slice(5).trimStart()).join('\n');
      if (!data) continue; // a keep-alive comment
      const body = JSON.parse(data);
      if (body.error) throw rpcError(body, res.status);
      onEvent(body.result);
    }
  }
}

// ---- connecting ----------------------------------------------------------------------------

async function loadComputer() {
  const res = await fetch('computer', { headers: headers(false) });
  let body = null;
  try { body = await res.json(); } catch { /* not JSON */ }
  if (!res.ok) throw new Error((body && body.error) || `The server answered ${res.status}.`);
  return body;
}

function showComputer() {
  const online = computer.online;
  $('pill').classList.remove('hidden');
  $('pillDot').className = 'dot' + (online ? (computer.state === 'busy' ? ' busy' : ' on') : '');
  $('pillName').textContent = computer.name;
  $('pillState').textContent = online ? (computer.state || 'online') : 'offline';
  $('watch').href = '../' + computer.watch;
  for (const id of ['watch', 'newChat', 'change']) $(id).classList.remove('hidden');
  const features = computer.features || [];
  const banner = !online ? `FlowDesk on ${computer.name} is not connected. Start FlowDesk on that computer (it runs in the system tray) and check it is paired with this server.`
    : mode === 'search' && !features.includes('webSearch') ? `FlowDesk on ${computer.name} is a version without web search. Update FlowDesk on that computer.`
      : mode === 'routine' && !features.includes('webRoutines') ? `FlowDesk on ${computer.name} is a version without web routines. Update FlowDesk on that computer.`
        : '';
  $('banner').textContent = banner;
  $('banner').classList.toggle('hidden', !banner);
  $('send').disabled = $('routineRun').disabled = busy || !!banner;
}

async function connect(entered) {
  try {
    if (entered !== undefined) key = entered.trim();
    if (!key) throw new Error('Paste the computer\'s A2A key.');
    computer = await loadComputer();
  } catch (e) {
    sessionStorage.removeItem(KEY);
    $('connect').classList.remove('hidden');
    $('chat').classList.add('hidden');
    $('connectMsg').textContent = entered !== undefined || key ? e.message : '';
    $('connectMsg').className = 'msg bad';
    return;
  }
  sessionStorage.setItem(KEY, key);
  $('key').value = '';
  $('connect').classList.add('hidden');
  $('chat').classList.remove('hidden');
  fillRoutines();
  showComputer();
  if (!$('timeline').children.length) showEmpty();
  clearInterval(refresh);
  refresh = setInterval(async () => {
    try { const latest = await loadComputer(); const had = JSON.stringify(computer.routines); computer = latest; if (JSON.stringify(latest.routines) !== had) fillRoutines(); showComputer(); }
    catch { /* keep the last state; the next try may work */ }
  }, 5000);
  $('prompt').focus();
}

$('connectBtn').onclick = () => connect($('key').value);
$('key').onkeydown = e => { if (e.key === 'Enter') $('connectBtn').click(); };
$('change').onclick = () => {
  clearInterval(refresh);
  key = ''; computer = null; sessionStorage.removeItem(KEY);
  for (const id of ['pill', 'watch', 'newChat', 'change']) $(id).classList.add('hidden');
  $('timeline').textContent = '';
  $('connectMsg').textContent = '';
  $('chat').classList.add('hidden');
  $('connect').classList.remove('hidden');
  $('key').focus();
};
$('newChat').onclick = () => { if (busy) return; contextId = uuid(); $('timeline').textContent = ''; showEmpty(); };

// ---- modes and the empty page ----------------------------------------------------------------

function setMode(next) {
  mode = next;
  for (const b of document.querySelectorAll('.modes button')) b.setAttribute('aria-selected', String(b.dataset.mode === mode));
  $('savedRoutines').classList.toggle('hidden', mode !== 'routine' || !((computer && computer.routines) || []).length);
  $('prompt').placeholder = mode === 'search' ? 'Ask a question…' : mode === 'routine' ? 'Open https://…, choose …, click Search and download the PDF files'
    : 'Tell FlowDesk what to do…';
  $('hint').textContent = mode === 'search' ? 'Ctrl+Enter to send. The answer cites the pages FlowDesk read.'
    : mode === 'routine' ? 'Ctrl+Enter to send. Files are saved on the computer, in the folder set in FlowDesk.'
      : 'Ctrl+Enter to send. FlowDesk asks here before it saves or submits anything.';
  const empty = $('timeline').querySelector('.empty');
  if (empty || !$('timeline').children.length) showEmpty();
  if (computer) showComputer();
}
for (const b of document.querySelectorAll('.modes button')) b.onclick = () => setMode(b.dataset.mode);

function showEmpty() {
  $('timeline').textContent = '';
  const [title, text] = INTRO[mode];
  const examples = el('div', { class: 'examples' });
  for (const sample of EXAMPLES[mode] || []) {
    examples.append(el('button', { type: 'button', text: sample, onclick: () => { $('prompt').value = sample; grow(); $('prompt').focus(); } }));
  }
  $('timeline').append(el('div', { class: 'empty' }, el('h2', { text: title }), el('p', { text }), examples));
}

function clearEmpty() { const e = $('timeline').querySelector('.empty'); if (e) e.remove(); }

function grow() { const t = $('prompt'); t.style.height = 'auto'; t.style.height = Math.min(t.scrollHeight, 180) + 'px'; }
$('prompt').oninput = grow;
$('prompt').onkeydown = e => { if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); $('send').click(); } };

function setBusy(value) { busy = value; showComputer(); $('newChat').disabled = value; }

// ---- cards -----------------------------------------------------------------------------------

function card(title) {
  const spin = el('span', { class: 'spinner' });
  const time = el('span', { class: 'time' });
  const head = el('div', { class: 'card-head' }, spin, el('span', { class: 'title', text: title }), el('span', { class: 'grow' }), time);
  const body = el('div', { class: 'card-body' });
  const box = el('div', { class: 'card' }, head, body);
  $('timeline').append(box);
  const started = Date.now();
  const timer = setInterval(() => { time.textContent = seconds(Date.now() - started); }, 1000);
  return {
    box, head, body, started,
    title(text) { head.querySelector('.title').textContent = text; },
    done(badge, cls) { clearInterval(timer); time.textContent = seconds(Date.now() - started); spin.replaceWith(el('span', { class: 'badge ' + cls, text: badge })); },
  };
}

function errorCard(text) {
  $('timeline').append(el('div', { class: 'card error' }, el('div', { class: 'card-head' }, el('span', { class: 'badge bad', text: 'Error' })), el('div', { class: 'card-body', text })));
  scrollDown();
}

function you(text) { clearEmpty(); $('timeline').append(el('div', { class: 'you', text })); scrollDown(); }

function textOf(parts) { return (parts || []).filter(p => p.kind === 'text').map(p => p.text).join('\n'); }
function dataOf(parts) { return Object.assign({}, ...(parts || []).filter(p => p.kind === 'data').map(p => p.data || {})); }
function fileOf(parts) { const f = (parts || []).find(p => p.kind === 'file' && p.file); return f ? (f.file.uri || f.file.url) : null; }

// ---- a desktop task ----------------------------------------------------------------------------

function desktopTask(text) {
  you(text);
  const c = card(`FlowDesk is working on ${computer.name}`);
  const steps = el('ol', { class: 'steps' });
  const shotBox = el('div', { class: 'hidden' });
  const work = el('div', { class: 'work no-shot' }, steps, shotBox);
  const live = el('div', { class: 'actions' });
  const stop = el('button', { class: 'danger small', text: 'Stop' });
  live.append(stop);
  c.body.append(work, live);
  const task = { id: null, ended: false, page: null, controller: null };

  const step = (line, cls) => { steps.append(el('li', { class: cls, text: line })); steps.scrollTop = steps.scrollHeight; scrollDown(); };
  const screenshot = url => {
    const src = local(url);
    if (!src) return;
    shotBox.className = '';
    work.classList.remove('no-shot');
    shotBox.textContent = '';
    shotBox.append(el('a', { class: 'shot', href: src, target: '_blank', rel: 'noopener noreferrer', title: 'Open full size' },
      el('img', { src, alt: 'What FlowDesk sees on the computer' })), el('div', { class: 'shot-cap', text: 'What FlowDesk sees (click to enlarge)' }));
  };
  const pageLink = url => {
    const href = local(url);
    if (!href || task.page) return;
    task.page = href;
    live.append(el('a', { class: 'button secondary small', href, target: '_blank', rel: 'noopener noreferrer', text: 'Open the task\'s live page' }));
  };

  const show = msg => {
    if (!msg) return;
    const t = textOf(msg.parts).trim();
    const shot = fileOf(msg.parts);
    if (shot) screenshot(shot);
    if (t && !t.startsWith('Screenshot: ')) step(t, t.startsWith('Sent to FlowDesk') ? 'note' : (/^Step \d+: Warning/.test(t) ? 'warn' : undefined));
  };

  const finish = (badge, cls, summaryText, data) => {
    task.ended = true;
    stop.remove();
    c.done(badge, cls);
    c.title(badge === 'Completed' ? `FlowDesk finished on ${computer.name}` : `FlowDesk on ${computer.name}`);
    const res = el('div', { class: 'result' });
    const summary = (data && data.summary) || summaryText;
    res.append(el('div', { class: 'summary', text: summary || 'FlowDesk stopped.' }));
    const meta = el('div', { class: 'meta' });
    if (data && data.stepsTaken !== undefined && data.stepsTaken !== null) meta.append(el('span', {}, el('b', { text: String(data.stepsTaken) }), ' steps'));
    meta.append(el('span', {}, el('b', { text: seconds(Date.now() - c.started) }), ' in all'));
    const thinking = data && data.timing ? timespan(data.timing.model) : null;
    if (thinking >= 1) meta.append(el('span', {}, el('b', { text: seconds(thinking * 1000) }), ' thinking (model)'));
    res.append(meta);
    c.body.append(res);
    if (data && data.screenshot) screenshot(data.screenshot);
    if (data && data.taskPage) pageLink(data.taskPage);
    scrollDown();
  };

  const ask = (msg, data) => {
    const prompt = data.prompt || textOf(msg.parts);
    const approval = data.kind === 'approval';
    const box = el('div', { class: 'ask' }, el('div', { class: 'q', text: (approval ? 'FlowDesk asks for approval: ' : 'FlowDesk asks: ') + prompt }));
    const row = el('div', { class: 'row' });
    const input = el('input', { placeholder: approval ? 'Optional: what to do instead' : 'Your answer', maxlength: '2000' });
    const answer = (textValue, reply) => {
      box.remove();
      step(reply === 'approved' ? 'You approved.' : reply === 'rejected' ? `You did not approve${textValue ? ': ' + textValue : '.'}` : `You answered: ${textValue}`, 'note');
      follow('message/stream', { message: message(textValue, reply ? { reply, ...(textValue ? { text: textValue } : {}) } : null, task.id) });
    };
    if (approval) {
      row.append(el('button', { class: 'ok', text: 'Approve', onclick: () => answer('', 'approved') }), input,
        el('button', { class: 'secondary', text: 'Do not approve', onclick: () => answer(input.value.trim(), 'rejected') }));
    } else {
      const send = () => { if (input.value.trim()) answer(input.value.trim(), null); };
      input.onkeydown = e => { if (e.key === 'Enter') send(); };
      row.append(input, el('button', { text: 'Send answer', onclick: send }));
    }
    box.append(row);
    c.body.insertBefore(box, live);
    if (data.taskPage) pageLink(data.taskPage);
    c.title(`FlowDesk on ${computer.name} is waiting for you`);
    (approval ? row.querySelector('button') : input).focus();
    scrollDown();
  };

  const terminal = { 'completed': ['Completed', 'ok'], 'failed': ['Failed', 'bad'], 'canceled': ['Stopped', 'wait'], 'rejected': ['Not started', 'bad'] };

  const onEvent = ev => {
    if (!ev) return;
    if (ev.kind === 'task') {
      task.id = ev.id;
      const state = ev.status && ev.status.state;
      if (terminal[state]) { finish(...terminal[state], textOf(ev.status.message && ev.status.message.parts)); return; }
      if (state !== 'input-required') show(ev.status && ev.status.message); // when answering, the task starts at its question
    } else if (ev.kind === 'status-update') {
      task.id = ev.taskId || task.id;
      const state = ev.status && ev.status.state;
      const msg = ev.status && ev.status.message;
      if (state === 'input-required') { ask(msg, dataOf(msg && msg.parts)); return; }
      if (terminal[state]) { if (!task.ended) finish(...terminal[state], textOf(msg && msg.parts), task.result); return; }
      c.title(`FlowDesk is working on ${computer.name}`);
      show(msg);
    } else if (ev.kind === 'artifact-update') {
      task.result = dataOf(ev.artifact && ev.artifact.parts);
    } else if (ev.kind === 'message') {
      const d = dataOf(ev.parts);
      if (d.taskId) task.id = d.taskId;
      if (d.state && terminal[d.state]) finish(...terminal[d.state], textOf(ev.parts));
      else step(textOf(ev.parts));
    }
  };

  const follow = async (method, params) => {
    setBusy(true);
    task.controller = new AbortController();
    try {
      await rpcStream(AGENTS.desktop, method, params, onEvent, task.controller.signal);
    } catch (e) {
      if (e.name !== 'AbortError' && !task.ended) { finish('Failed', 'bad', e.message); }
    } finally {
      // The stream also ends while FlowDesk waits for an answer: the page stays busy until it is given (or stopped).
      const waiting = !task.ended && !!c.body.querySelector('.ask');
      if (!task.ended && !waiting) finish('Stopped', 'wait', 'The connection to the server ended before the task did. Open the task\'s live page to follow it.');
      setBusy(waiting);
    }
  };

  stop.onclick = async () => {
    if (!task.id) return;
    stop.disabled = true;
    step('Stopping…', 'note');
    const asking = c.body.querySelector('.ask');
    if (asking) {  // no stream is open while FlowDesk waits: stopping is the answer, and its end comes on a new stream
      asking.remove();
      follow('message/stream', { message: message('stop', { stop: true }, task.id) });
      return;
    }
    try { await rpc(AGENTS.desktop, 'tasks/cancel', { id: task.id }); }
    catch (e) { step(`Could not stop it: ${e.message}`, 'warn'); stop.disabled = false; }
  };

  follow('message/stream', { message: message(text) });
}

// ---- a web search ------------------------------------------------------------------------------

async function webSearch(text) {
  you(text);
  setBusy(true);
  const c = card(`Searching the web on ${computer.name}…`);
  try {
    const reply = await rpc(AGENTS.search, 'message/send', { message: message(text) });
    const msg = reply.kind === 'message' ? reply : (reply.status && reply.status.message) || reply;
    const d = dataOf(msg.parts);
    const ok = d.outcome === 'succeeded';
    c.done(ok ? 'Answered' : d.outcome === 'nothingFound' ? 'Nothing found' : 'Failed', ok ? 'ok' : 'bad');
    c.title('FlowDesk\'s answer');
    const answer = textOf(msg.parts).split(/\n\*\*Sources\*\*/)[0];
    c.body.append(markdown(answer));
    if ((d.sources || []).length) {
      const list = el('div', { class: 'sources' });
      for (const s of d.sources) {
        list.append(el('a', { href: s.url, target: '_blank', rel: 'noopener noreferrer' },
          el('span', { text: `[${s.number}] ${s.title || s.url}` }), el('small', { text: s.url })));
      }
      c.body.append(el('details', { open: '' }, el('summary', { text: `Sources (${d.sources.length})` }), list));
    }
    const meta = el('div', { class: 'meta' });
    if (d.engine) meta.append(el('span', {}, 'Searched ', el('b', { text: d.engine })));
    if (d.durationSeconds !== undefined) meta.append(el('span', {}, el('b', { text: `${Number(d.durationSeconds).toFixed(1)} s` }), d.fromCache ? ' (remembered)' : ''));
    c.body.append(meta);
  } catch (e) {
    c.done('Failed', 'bad');
    c.body.append(el('div', { class: 'msg bad', text: e.message }));
  } finally {
    setBusy(false);
    scrollDown();
  }
}

// ---- a web routine -----------------------------------------------------------------------------

// How a routine ended: what was saved, where, and the steps.
function routineResult(c, d, text, title) {
  const ok = d.outcome === 'succeeded';
  c.done(ok ? 'Done' : d.outcome === 'cancelled' ? 'Stopped' : 'Failed', ok ? 'ok' : d.outcome === 'cancelled' ? 'wait' : 'bad');
  c.title(title);
  c.body.append(el('div', { class: 'summary', text: d.message || text }));
  const files = d.files || [];
  const count = s => files.filter(f => f.status === s).length;
  if (files.length || d.modelCalls !== undefined) {
    c.body.append(el('div', { class: 'stats' },
      el('div', { class: 'stat' }, el('b', { text: String(count('saved')) }), el('small', { text: 'files saved' })),
      el('div', { class: 'stat' }, el('b', { text: String(count('alreadyThere')) }), el('small', { text: 'already there' })),
      el('div', { class: 'stat' }, el('b', { text: String(count('failed')) }), el('small', { text: 'failed' })),
      el('div', { class: 'stat' }, el('b', { text: String(d.modelCalls ?? 0) }), el('small', { text: 'model calls' })),
      el('div', { class: 'stat' }, el('b', { text: d.durationSeconds !== undefined ? seconds(d.durationSeconds * 1000) : '—' }), el('small', { text: 'on the computer' }))));
  }
  if (d.folder) c.body.append(el('div', { class: 'meta' }, el('span', {}, 'Saved in ', el('b', { text: d.folder }))));
  if (files.length) {
    const table = el('table', { class: 'files' });
    for (const f of files) {
      const status = f.status === 'saved' ? ['Saved', 'ok'] : f.status === 'alreadyThere' ? ['Already there', 'info'] : ['Failed', 'bad'];
      table.append(el('tr', {}, el('td', { text: f.name }), el('td', {}, el('span', { class: 'badge ' + status[1], text: status[0] })),
        el('td', { text: f.error || (f.bytes ? `${Math.max(1, Math.round(f.bytes / 1024))} KB` : '') })));
    }
    c.body.append(el('div', { class: 'table-wrap', style: 'margin-top:10px' }, table));
  }
  if ((d.log || []).length) {
    const ol = el('ol');
    for (const line of d.log) ol.append(el('li', { text: line.replace(/^\d+\.\s*/, '') }));
    c.body.append(el('details', {}, el('summary', { text: 'Steps' }), ol));
  }
  if (d.usedRoutine || d.learnedRoutineName) {
    const meta = el('div', { class: 'meta' });
    if (d.learnedRoutineName) meta.append(el('span', {}, d.learnedRoutineApproved ? 'Steps kept as ' : 'Steps saved for approval as ', el('b', { text: d.learnedRoutineName })));
    else meta.append(el('span', {}, d.outcome === 'succeeded' ? 'Ran the saved routine ' : 'Tried the saved routine ', el('b', { text: d.usedRoutine })));
    c.body.append(meta);
  }
}

function fillRoutines() {
  const select = $('routineName');
  const chosen = select.value;
  select.textContent = '';
  for (const r of (computer && computer.routines) || []) select.append(el('option', { value: r.name, text: r.name }));
  if ([...select.options].some(o => o.value === chosen)) select.value = chosen;
  showRoutine();
  $('savedRoutines').classList.toggle('hidden', mode !== 'routine' || !select.options.length);
}

function showRoutine() {
  const fields = $('routineFields');
  while (fields.children.length > 1) fields.lastChild.remove();
  const r = ((computer && computer.routines) || []).find(x => x.name === $('routineName').value);
  $('routineDesc').textContent = r ? (r.description || '') : '';
  if (!r) return;
  for (const input of r.inputs || []) {
    const id = 'in-' + input.name;
    fields.append(el('div', {}, el('label', { for: id, text: input.label || input.name }),
      el('input', { id, 'data-input': input.name, value: input.default || '', maxlength: '500' })));
  }
  fields.append(el('div', {}, el('label', { for: 'routineFolder', text: 'Folder (optional)' }),
    el('input', { id: 'routineFolder', placeholder: r.name, maxlength: '200' })));
}
$('routineName').onchange = showRoutine;

$('routineRun').onclick = async () => {
  if (busy) return;
  const name = $('routineName').value;
  if (!name) return;
  const inputs = {};
  for (const i of document.querySelectorAll('#routineFields input[data-input]')) inputs[i.dataset.input] = i.value.trim();
  const folder = ($('routineFolder') || {}).value || '';
  const said = Object.entries(inputs).map(([k, v]) => `${k} = ${v}`).join(', ');
  you(`Run "${name}"${said ? ' with ' + said : ''}${folder ? `, folder = ${folder}` : ''}`);
  setBusy(true);
  const c = card(`Running "${name}" on ${computer.name}…`);
  try {
    const data = { routine: name, inputs };
    if (folder.trim()) data.folder = folder.trim();
    const reply = await rpc(AGENTS.routine, 'message/send', { message: message('', data) });
    routineResult(c, dataOf(reply.parts), textOf(reply.parts), `"${name}" on ${computer.name}`);
  } catch (e) {
    c.done('Failed', 'bad');
    c.body.append(el('div', { class: 'msg bad', text: e.message }));
  } finally {
    setBusy(false);
    scrollDown();
  }
};


// Web work in plain words, as an A2A Agent in Langflow sends it: the steps stream in, and Stop ends it.
function webWork(text) {
  you(text);
  setBusy(true);
  const c = card(`FlowDesk is working on ${computer.name}`);
  const steps = el('ol', { class: 'steps' });
  const live = el('div', { class: 'actions' });
  const stop = el('button', { class: 'danger small', text: 'Stop' });
  live.append(stop);
  c.body.append(steps, live);
  const run = { id: null, ended: false, result: null };
  const step = (line, cls) => { steps.append(el('li', { class: cls, text: line })); steps.scrollTop = steps.scrollHeight; scrollDown(); };
  const end = (d, words) => {
    if (run.ended) return;
    run.ended = true;
    live.remove();
    if (!steps.children.length) steps.remove();
    routineResult(c, d, words, `FlowDesk on ${computer.name}`);
    scrollDown();
  };
  const onEvent = ev => {
    if (!ev) return;
    if (ev.kind === 'message') { end(dataOf(ev.parts), textOf(ev.parts)); return; }  // answered at once (offline, busy…)
    if (ev.kind === 'task') { run.id = ev.id; return; }
    if (ev.kind === 'artifact-update') { run.result = dataOf(ev.artifact && ev.artifact.parts); return; }
    if (ev.kind === 'status-update') {
      const msg = ev.status && ev.status.message;
      if (['completed', 'failed', 'canceled'].includes(ev.status.state)) end(run.result || { outcome: 'failed' }, textOf(msg && msg.parts));
      else if (msg) step(textOf(msg.parts), /^(Using the saved|No saved routine|FlowDesk does|Checking the saved|The saved routine)/.test(textOf(msg.parts)) ? 'note' : undefined);
    }
  };
  stop.onclick = async () => {
    if (!run.id) return;
    stop.disabled = true;
    step('Stopping…', 'note');
    try { await rpc(AGENTS.routine, 'tasks/cancel', { id: run.id }); }
    catch (e) { step(`Could not stop it: ${e.message}`, 'warn'); stop.disabled = false; }
  };
  rpcStream(AGENTS.routine, 'message/stream', { message: message(text) }, onEvent)
    .catch(e => { if (!run.ended) { run.ended = true; live.remove(); c.done('Failed', 'bad'); c.body.append(el('div', { class: 'msg bad', text: e.message })); } })
    .finally(() => {
      if (!run.ended) end({ outcome: 'failed' }, 'The connection to the server ended before FlowDesk did.');
      setBusy(false);
    });
}

// ---- sending -----------------------------------------------------------------------------------

$('send').onclick = () => {
  const text = $('prompt').value.trim();
  if (!text || busy) return;
  $('prompt').value = '';
  grow();
  if (mode === 'search') webSearch(text);
  else if (mode === 'routine') webWork(text);
  else desktopTask(text);
};

setMode('desktop');
if (key) connect(); else $('connect').classList.remove('hidden');
