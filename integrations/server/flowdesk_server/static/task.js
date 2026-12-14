// The live page of a FlowDesk task (/flowdesk/tasks/{id}) or of a computer's tasks (/flowdesk/computers/{id}/watch).
// It reads `<this page>/data` with the page's own signed query every two seconds while something can still change,
// and shows every item: what was asked, each step with its screenshot, notes, questions, answers and the end.
// With ?view=preview (beside Langflow, see preview.js) it is compact: the latest screen on top, the steps below.
// Everything comes from FlowDesk and from what people typed, so it is only ever put on the page as text.
'use strict';

const path = location.pathname.replace(/\/$/, '');
const base = path.slice(0, path.indexOf('/flowdesk/') + '/flowdesk/'.length);  // works behind a path prefix
const dataUrl = path + '/data' + location.search;
const $ = id => document.getElementById(id);
const preview = new URLSearchParams(location.search).get('view') === 'preview';
if (preview) document.body.classList.add('preview');
const scroller = preview ? $('main') : document.scrollingElement;

// Follow new items while the person is at the end of the list; stop when they scroll back to read, and start
// again when they return to the end. The page's own scrolling doesn't count.
let pinned = true;
let autoScrollUntil = 0;
const nearEnd = () => scroller.scrollTop + scroller.clientHeight >= scroller.scrollHeight - 80;
(preview ? scroller : window).addEventListener('scroll', () => {
  if (Date.now() > autoScrollUntil) pinned = nearEnd();
}, { passive: true });

function followNewest(node) {
  autoScrollUntil = Date.now() + 1500;
  // A tall item (a question with its screenshot) is shown from its top, anything else to the end of the list.
  if (node.offsetHeight > scroller.clientHeight * 0.8) node.scrollIntoView({ behavior: 'smooth', block: 'start' });
  else scroller.scrollTo({ top: scroller.scrollHeight, behavior: 'smooth' });
}

const STATUS = {
  starting: 'Starting', running: 'Working', waiting: 'Waiting for an answer', succeeded: 'Finished',
  failed: 'Could not finish', cancelled: 'Stopped', rejected: 'Did not start',
};
const ANSWER = { approved: 'Approved', rejected: 'Not approved', answered: 'Answered', dismissed: 'Stopped the task' };

let shownTask = null;
let shown = [];  // the JSON of each item on the page, to redraw only what changed

function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (k === 'class') node.className = v; else node.setAttribute(k, v);
  }
  for (const child of children) {
    if (child == null || child === '') continue;
    node.append(child instanceof Node ? child : String(child));
  }
  return node;
}

function time(at) {
  return at ? el('time', { datetime: new Date(at * 1000).toISOString() }, new Date(at * 1000).toLocaleTimeString()) : null;
}

function shot(screenshot, label) {
  if (!screenshot) return null;
  const src = base + screenshot;
  return el('a', { class: 'shot', href: src, target: '_blank', rel: 'noopener', title: 'Open full size' },
    el('img', { src, alt: label, loading: 'lazy' }));
}

function resultTitle(item) {
  return item.outcome === 'succeeded' ? 'FlowDesk finished the task'
    : item.outcome === 'rejected' ? 'FlowDesk did not start the task'
    : ['cancelled', 'interrupted'].includes(item.outcome) ? 'FlowDesk stopped' : 'FlowDesk could not finish the task';
}

// One line about an item, under the latest screen in the compact view.
function caption(item) {
  switch (item.kind) {
    case 'sent': return 'Task sent: ' + (item.text || '');
    case 'step': return item.title + ': ' + (item.thoughts.join(' ') || item.actions.join('; ') || 'working');
    case 'question': return (item.questionKind === 'approval' ? 'FlowDesk asks for approval: ' : 'FlowDesk asks: ') + item.prompt;
    case 'answer': return 'Answer sent: ' + (ANSWER[item.reply] || 'Answered') + (item.text ? ': ' + item.text : '');
    case 'result': return resultTitle(item) + (item.summary ? ': ' + item.summary : '');
    default: return item.text || '';
  }
}

function showLive(task) {
  const live = $('live');
  const latest = task && [...task.items].reverse().find(item => item.screenshot);
  live.classList.toggle('on', Boolean(preview && latest));
  if (!preview || !latest) return;
  const src = base + latest.screenshot;
  if ($('live-link').getAttribute('href') !== src) {
    $('live-link').href = src;
    $('live-img').src = src;
  }
  $('live-caption').textContent = caption(task.items[task.items.length - 1]);
}

function render(item) {
  switch (item.kind) {
    case 'sent': {
      const node = el('li', { class: 'item sent' }, el('h3', {}, 'Task sent to FlowDesk', time(item.at)),
        el('p', {}, item.text || '(no instructions)'));
      if (item.application) node.append(el('p', { class: 'hint' }, 'Application: ' + item.application));
      if (item.data != null) node.append(el('pre', {}, JSON.stringify(item.data, null, 2)));
      return node;
    }
    case 'step': {
      const text = el('div', { class: 'text' }, el('h3', {}, item.title, time(item.at)));
      if (item.thoughts.length) text.append(el('p', {}, el('span', { class: 'who-said' }, 'FlowDesk: '), item.thoughts.join(' ')));
      if (item.actions.length) text.append(el('ul', {}, ...item.actions.map(a => el('li', {}, a))));
      return el('li', { class: 'item step' }, text, shot(item.screenshot, item.title));
    }
    case 'note':
      return el('li', { class: 'item note' }, item.text);
    case 'question':
      return el('li', { class: 'item question' },
        el('h3', {}, item.questionKind === 'approval' ? 'FlowDesk asks for approval' : 'FlowDesk has a question', time(item.at)),
        el('p', {}, item.prompt), shot(item.screenshot, 'What FlowDesk saw when it asked'));
    case 'answer':
      return el('li', { class: 'item answer' }, el('h3', {}, 'Answer sent to FlowDesk', time(item.at)),
        el('p', {}, (ANSWER[item.reply] || 'Answered') + (item.text ? ': ' + item.text : '')));
    case 'result': {
      const ok = item.outcome === 'succeeded';
      const node = el('li', { class: 'item result ' + (ok ? 'ok' : 'bad') }, el('h3', {}, resultTitle(item), time(item.at)));
      if (item.summary) node.append(el('p', {}, item.summary));
      if (item.stepsTaken != null) node.append(el('p', { class: 'hint' }, `Steps taken: ${item.stepsTaken}`));
      return node;
    }
    case 'error':
      return el('li', { class: 'item error' }, el('h3', {}, 'The task ended', time(item.at)), el('p', {}, item.text));
    default:
      return el('li', { class: 'item note' }, JSON.stringify(item));
  }
}

function show(body) {
  const task = body.task;
  $('problem').style.display = 'none';
  $('who').textContent = body.watching
    ? `Watching ${body.computer}` + (body.online ? '' : ' (not connected)')
    : `Task on ${task.computer}`;
  $('status').textContent = task ? (STATUS[task.status] || task.status) : (body.online ? 'Idle' : 'Not connected');
  $('status').className = 'pill ' + (task ? task.status : '');
  document.title = `FlowDesk · ${task ? (STATUS[task.status] || task.status) : 'Idle'} · ${body.computer || task.computer}`;
  $('info').textContent = body.watching
    ? 'This page follows whatever task FlowDesk is working on, and moves on to the next one by itself.'
    : (task.finished ? 'This task has ended.' : 'This page updates by itself while FlowDesk works.');

  showLive(task);
  if (!task) {
    $('timeline').replaceChildren(); shown = []; shownTask = null;
    $('empty').style.display = 'block';
    $('empty').textContent = `No task yet. FlowDesk's next task on ${body.computer} shows up here as soon as it starts.`;
    return;
  }
  $('empty').style.display = 'none';
  const list = $('timeline');
  if (task.taskId !== shownTask) { list.replaceChildren(); shown = []; shownTask = task.taskId; pinned = true; }
  let added = false;
  task.items.forEach((item, i) => {
    const json = JSON.stringify(item);
    if (shown[i] === json) return;
    const node = render(item);
    if (i < list.children.length) list.children[i].replaceWith(node); else { list.append(node); added = true; }
    shown[i] = json;
  });
  while (list.children.length > task.items.length) { list.lastElementChild.remove(); shown.pop(); }
  if (added && $('follow').checked && pinned) {
    followNewest(list.lastElementChild);
  }
}

function problem(text) {
  $('problem').textContent = text;
  $('problem').style.display = 'block';
}

async function load() {
  let response;
  try {
    response = await fetch(dataUrl, { cache: 'no-store' });
  } catch {
    problem('Cannot reach the FlowDesk server. Trying again…');
    return setTimeout(load, 5000);
  }
  if (response.status === 403) { $('who').textContent = ''; return problem(await response.text()); }
  let body;
  try { body = await response.json(); } catch { body = {}; }
  if (!response.ok) { $('who').textContent = ''; return problem(body.error || `The server answered ${response.status}.`); }
  show(body);
  if (body.watching || !body.task.finished) setTimeout(load, 2000);
}

load();

$('follow').addEventListener('change', () => {
  pinned = $('follow').checked;
  if (pinned && $('timeline').lastElementChild) followNewest($('timeline').lastElementChild);
});
