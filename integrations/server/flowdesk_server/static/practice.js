// The practice pages: small stand-ins for the pages people work on. What is saved on one goes back to this server only.
'use strict';
const all = (css, from = document) => [...from.querySelectorAll(css)];
const one = (css) => document.querySelector(css);

for (const form of all('form[data-save]')) {
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const values = {};
    for (const field of all('input, select, textarea', form)) {
      if (!field.name || (field.type === 'radio' && !field.checked)) continue;
      values[field.name] = field.type === 'checkbox' ? (field.checked ? 'yes' : 'no') : field.value;
    }
    const status = one('[role=status]');
    const empty = (form.dataset.required || '').split(',').filter((name) => name && !(values[name] || '').trim());
    if ('Time' in values && !values.Time) empty.push('a time');
    if (empty.length) { status.textContent = 'Not saved. Please fill in: ' + empty.join(', '); return; }
    status.textContent = 'Saving…';
    try {
      const answer = await fetch('saved', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(values) });
      status.textContent = answer.ok ? 'Saved. Thank you.' : 'Not saved. This page is no longer in use.';
    } catch { status.textContent = 'Not saved. The server did not answer.'; }
  });
  for (const button of all('[data-clear]', form)) button.addEventListener('click', () => form.reset());
}

// The pop-up window, the bar over the foot of the page, and the times to choose from.
for (const button of all('[data-close]')) button.addEventListener('click', () => { one('[data-cover]').hidden = true; });
for (const button of all('[data-join]')) button.addEventListener('click', () => { one('input[name="Signed up"]').value = 'yes'; });
for (const button of all('[data-hide]')) button.addEventListener('click', () => { one('[data-bar]').hidden = true; });
for (const button of all('[data-slot]')) {
  button.addEventListener('click', () => {
    all('.chosen').forEach((each) => each.classList.remove('chosen'));
    button.classList.add('chosen');
    one('[data-chosen]').textContent = one('input[name=Time]').value = button.dataset.slot;
  });
}

// The mailbox: one listener on the table, as large mail applications do it, and the address changes with the open mail.
const mails = one('.mails');
if (mails) {
  const inbox = document.title;
  const show = () => {
    const open = one(`template[data-body="${(location.hash.match(/^#mail(\d+)$/) || [])[1]}"]`);
    one('[data-list]').hidden = !!open;
    one('[data-one]').hidden = !open;
    if (open) one('[data-text]').replaceChildren(open.content.cloneNode(true));
    document.title = open ? one('[data-text] h2').textContent + ' - Lakeside Mail' : inbox;
    window.scrollTo(0, 0);
  };
  mails.addEventListener('click', (event) => {
    const box = event.target.closest('[role=checkbox]');
    if (box) { box.setAttribute('aria-checked', String(box.getAttribute('aria-checked') !== 'true')); return; }
    const row = event.target.closest('tr');
    if (row && !event.target.closest('[role=button]')) location.hash = 'mail' + row.dataset.open;
  });
  one('[data-back]').addEventListener('click', () => { location.hash = 'inbox'; });
  window.addEventListener('hashchange', show);
  show();
}

// The shop: ten products a page, a search by words, and a page for each product.
const shop = one('[data-results]');
if (shop) {
  const items = all('[data-item]');
  let found = items, page = 0;
  const show = () => {
    const pages = Math.max(1, Math.ceil(found.length / 10));
    page = Math.min(Math.max(page, 0), pages - 1);
    const now = new Set(found.slice(page * 10, page * 10 + 10));
    items.forEach((item) => { item.hidden = !now.has(item); });
    one('[data-count]').textContent = found.length ? `${found.length} product${found.length === 1 ? "" : "s"}` : 'Nothing was found.';
    one('[data-page]').textContent = `Page ${page + 1} of ${pages}`;
    one('[data-previous]').disabled = page === 0;
    one('[data-next]').disabled = page === pages - 1;
  };
  const open = () => {
    const link = all('[data-item] a').find((each) => each.getAttribute('href') === location.hash);
    shop.hidden = !!link;
    one('[data-detail]').hidden = !link;
    if (link) one('[data-text]').replaceChildren(link.closest('article').querySelector('template').content.cloneNode(true));
    window.scrollTo(0, 0);
  };
  one('[data-search]').addEventListener('submit', (event) => {
    event.preventDefault();
    const words = event.target.elements.q.value.toLowerCase().split(/[\s,]+/).filter(Boolean);
    found = items.filter((item) => words.every((word) => item.querySelector('h3').textContent.toLowerCase().includes(word)));
    page = 0;
    location.hash = 'results';
    show();
  });
  one('[data-previous]').addEventListener('click', () => { page--; show(); window.scrollTo(0, 0); });
  one('[data-next]').addEventListener('click', () => { page++; show(); window.scrollTo(0, 0); });
  one('[data-detail] [data-back]').addEventListener('click', () => { location.hash = 'results'; });
  window.addEventListener('hashchange', open);
  show();
  open();
}
