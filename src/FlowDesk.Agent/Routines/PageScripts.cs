namespace FlowDesk.Agent.Routines;

/// <summary>
/// The JavaScript FlowDesk runs inside a web page for routines. It only reads the page (and watches it change): every
/// action is a real click or keystroke through Playwright. Results come back as JSON strings.
/// </summary>
internal static class PageScripts
{
    /// <summary>Puts <c>window.__flowdesk</c> on the page, once per document.</summary>
    public const string Helper = """
        () => {
          if (window.__flowdesk && window.__flowdesk.v === 1) return true;
          const fd = { v: 1, mutations: 0, lastMutation: performance.now() };
          const clean = t => String(t || '').replace(/\s+/g, ' ').trim();
          const esc = s => CSS.escape(s);
          const visible = el => {
            if (!el || !el.getBoundingClientRect) return false;
            const r = el.getBoundingClientRect();
            if (r.width <= 0 || r.height <= 0) return false;
            const s = getComputedStyle(el);
            return s.visibility !== 'hidden' && s.display !== 'none';
          };
          fd.visible = visible;
          // Within the page's width: slides of a carousel waiting off to the side are not rows of a list.
          const inPage = el => { const r = el.getBoundingClientRect(); return r.right > 0 && r.left < document.documentElement.clientWidth; };
          // Menus, headers and footers around the content.
          const chrome = el => !!el.closest('header, nav, footer, [role=navigation], [role=banner], [role=contentinfo], [aria-hidden=true]');
          const randomId = id => /\d{6,}|[a-f0-9]{12,}|^(ember|react-|mui-|radix-|headlessui-)|:r[0-9a-z]+:/i.test(id);
          const stableClass = c => c.length < 40 &&
            !/^(active|selected|current|open|opened|show|shown|hover|focus|focused|visible|hidden|disabled|odd|even|first|last|is-|has-|ng-|js-|v-|css-|sc-|jsx-)/i.test(c) &&
            !/\d{3,}/.test(c) && !/__[a-z0-9]{5,}$/i.test(c);
          const unique = (sel, el) => { try { const m = document.querySelectorAll(sel); return m.length === 1 && m[0] === el; } catch (e) { return false; } };
          const step = node => {
            let part = node.tagName.toLowerCase() + [...node.classList].filter(stableClass).slice(0, 3).map(c => '.' + esc(c)).join('');
            const parent = node.parentElement;
            if (parent) {
              const same = [...parent.children].filter(c => c.tagName === node.tagName);
              if (same.filter(c => c.matches(part)).length > 1) part += ':nth-of-type(' + (same.indexOf(node) + 1) + ')';
            }
            return part;
          };
          // A CSS selector that finds this element again, preferring its id or name.
          fd.css = el => {
            if (el.id && !randomId(el.id) && unique('#' + esc(el.id), el)) return '#' + esc(el.id);
            const tag = el.tagName.toLowerCase();
            const name = el.getAttribute('name');
            if (name && unique(tag + '[name="' + esc(name) + '"]', el)) return tag + '[name="' + esc(name) + '"]';
            const parts = [];
            let node = el;
            while (node && node.nodeType === 1 && node.tagName !== 'BODY' && node.tagName !== 'HTML') {
              const anchor = node !== el && node.id && !randomId(node.id) && unique('#' + esc(node.id), node);
              parts.unshift(anchor ? '#' + esc(node.id) : step(node));
              const sel = parts.join(' > ');
              if (unique(sel, el) || anchor) return sel;
              node = node.parentElement;
            }
            return parts.join(' > ');
          };
          const ownText = el => clean([...el.childNodes].filter(n => n.nodeType === 3).map(n => n.textContent).join(' '));
          fd.label = el => {
            const tag = el.tagName.toLowerCase();
            const aria = clean(el.getAttribute('aria-label'));
            if (aria) return aria;
            const by = el.getAttribute('aria-labelledby');
            if (by) { const t = clean(by.split(/\s+/).map(i => (document.getElementById(i) || {}).innerText || '').join(' ')); if (t) return t; }
            const kind = fd.kind(el);
            if (kind === 'button' || kind === 'link') {
              const t = clean(el.innerText || el.value || el.title || el.alt || (el.querySelector('img') || {}).alt);
              if (t) return t;
            }
            if (el.id) { const l = document.querySelector('label[for="' + esc(el.id) + '"]'); if (l && clean(l.innerText)) return clean(l.innerText); }
            const wrap = el.closest('label');
            if (wrap) {
              const t = ownText(wrap) || clean([...wrap.children].filter(c => c !== el && !c.contains(el) && c.tagName !== 'SELECT').map(c => c.innerText).join(' '));
              if (t) return t;
            }
            if (clean(el.placeholder)) return clean(el.placeholder);
            let node = el;
            for (let up = 0; up < 3 && node; up++) {
              let prev = node.previousElementSibling;
              for (let n = 0; prev && n < 3; n++, prev = prev.previousElementSibling) {
                if (prev.matches('input, select, textarea, button') || prev.querySelector('input, select, textarea, button')) break;
                const t = clean(prev.innerText);
                if (t && t.length <= 60) return t.replace(/[:*\s]+$/, '');
                if (t) break;
              }
              node = node.parentElement;
            }
            if (clean(el.title)) return clean(el.title);
            return clean(el.getAttribute('name') || el.id || '');
          };
          fd.kind = el => {
            const tag = el.tagName.toLowerCase();
            const role = (el.getAttribute('role') || '').toLowerCase();
            const type = tag === 'input' ? (el.getAttribute('type') || 'text').toLowerCase() : '';
            if (tag === 'select') return 'dropdown';
            if (tag === 'textarea' || el.isContentEditable) return 'textbox';
            if (tag === 'input') {
              if (type === 'hidden' || type === 'file') return '';
              if (type === 'password') return 'password';
              if (type === 'checkbox' || type === 'radio') return type;
              if (/^(submit|button|image|reset)$/.test(type)) return 'button';
              return 'textbox';
            }
            if (role === 'combobox' || role === 'listbox' || el.getAttribute('aria-haspopup') === 'listbox') return 'dropdown';
            if (role === 'checkbox' || role === 'radio' || role === 'switch') return 'checkbox';
            if (tag === 'button' || role === 'button') return 'button';
            if ((tag === 'a' && el.hasAttribute('href')) || role === 'link' || role === 'tab' || role === 'menuitem') return 'link';
            return '';
          };
          const FIELDS = 'select, input, textarea, button, a[href], [role=button], [role=combobox], [role=listbox], [aria-haspopup=listbox], ' +
                         '[role=checkbox], [role=radio], [role=switch], [role=tab], [role=link], [contenteditable=true]';
          const KNOWN = ['pdf', 'xls', 'xlsx', 'xlsm', 'csv', 'doc', 'docx', 'ppt', 'pptx', 'zip', 'rar', '7z', 'txt', 'xml', 'json', 'rtf', 'odt', 'ods', 'jpg', 'jpeg', 'png', 'tif', 'tiff'];
          fd.fileType = a => {
            if (!/^https?:/i.test(a.href || '')) return 'action';
            const path = decodeURIComponent((a.pathname || '').toLowerCase());
            const m = path.match(/\.([a-z0-9]{2,5})$/);
            if (m && KNOWN.includes(m[1])) return m[1];
            const words = clean((a.innerText || '') + ' ' + (a.title || '') + ' ' + (a.getAttribute('aria-label') || '') + ' ' +
              [...a.querySelectorAll('img')].map(i => i.alt).join(' ')).toLowerCase();
            for (const k of KNOWN) if (new RegExp('(^|[^a-z])' + k + '([^a-z]|$)').test(words)) return k;
            if (a.hasAttribute('download')) return 'file';
            return 'page';
          };
          const disabled = e => e.disabled || e.getAttribute('aria-disabled') === 'true' || /disabled/i.test(String(e.className || '')) ||
            /disabled/i.test(String((e.parentElement || {}).className || ''));
          const clickable = e => e.matches('a, button, [role=button], [role=link], input[type=submit], input[type=button]');
          const NEXT = /^(next|next page|›|»|>|>>|→|siguiente|suivant|weiter|التالي)$/i;
          const after = (a, b) => !!(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);
          // The page numbers and Next button below a list, looked for in ever larger parts of the page around it.
          fd.pager = l => {
            const last = l.rows[l.rows.length - 1];
            let scope = l.parent.parentElement;
            for (let up = 0; up < 6 && scope && scope !== document.documentElement; up++) {
              const near = [...scope.querySelectorAll('a, button, [role=button], [role=link], li, span')]
                .filter(e => after(last, e) && !l.rows.some(r => r.contains(e)) && visible(e));
              const numbers = near.filter(e => /^\d{1,4}$/.test(clean(e.innerText)) &&
                (clickable(e) || (!e.querySelector('a, button') && !e.parentElement.closest('a, button'))));
              const nexts = near.filter(e => clickable(e) && !/^\d/.test(clean(e.innerText)) &&
                (NEXT.test(clean(e.innerText)) || /next/i.test(e.getAttribute('aria-label') || '') || /next/i.test(e.title || '') ||
                 /(^|[-_\s])next([-_\s]|$)/i.test(String(e.className || '')) || /(^|[_$])(LinkButton)?Next$/i.test(e.id || '')));
              if (numbers.length >= 2 || nexts.length) {
                const pages = [...new Set(numbers.map(e => +clean(e.innerText)))].sort((a, b) => a - b);
                const cur = numbers.find(e => e.getAttribute('aria-current') ||
                  /(^|[\s_-])(current|active|selected)([\s_-]|$)/i.test(String(e.className || '') + ' ' + String((e.parentElement || {}).className || '')) ||
                  (!clickable(e) && !e.querySelector('a, button')));
                const current = cur ? +clean(cur.innerText) : null;
                const next = nexts.find(e => !disabled(e));
                const numberAfter = current !== null ? numbers.find(e => +clean(e.innerText) === current + 1 && (clickable(e) || e.querySelector('a, button'))) : null;
                return { pages, current, next: next || null, numberAfter: numberAfter || null, hasNext: !!(next || numberAfter) };
              }
              scope = scope.parentElement;
            }
            return null;
          };
          // Lists: three or more siblings alike (same tag and classes) with some text each, outside menus.
          fd.lists = () => {
            const found = [];
            for (const parent of document.body.querySelectorAll('*')) {
              if (parent.children.length < 3 || chrome(parent)) continue;
              const groups = new Map();
              for (const child of parent.children) {
                const sig = child.tagName.toLowerCase() + [...child.classList].filter(stableClass).sort().map(c => '.' + esc(c)).join('');
                if (/^(option|br|hr|script|style|td|th|link|meta|col)\b/.test(sig) || !visible(child) || !inPage(child)) continue;
                if (!groups.has(sig)) groups.set(sig, []);
                groups.get(sig).push(child);
              }
              for (const [sig, rows] of groups) {
                if (rows.length < 3) continue;
                const avg = rows.reduce((a, r) => a + clean(r.innerText).length, 0) / rows.length;
                if (avg < 20) continue;
                found.push({ parent, rows, sig, score: Math.pow(rows.length, 1.5) * Math.min(avg, 200) });
              }
            }
            found.sort((a, b) => b.score - a.score);
            const chosen = [];
            for (const f of found) {
              if (chosen.some(c => c.rows.some(r => r.contains(f.parent)) || f.rows.some(r => r.contains(c.parent)))) continue;
              chosen.push(f);
              if (chosen.length >= 4) break;
            }
            chosen.sort((a, b) => after(a.parent, b.parent) ? -1 : 1);
            for (const l of chosen) { l.rowsCss = fd.rowsCss(l); l.pager = fd.pager(l); }
            return chosen;
          };
          fd.rowsCss = l => {
            let sel = fd.css(l.parent) + ' > ' + l.sig;
            const first = l.rows[0];
            const extra = new Set();
            for (const c of l.parent.children) {
              if (l.rows.includes(c) || !c.matches(sel.split(' > ').pop())) continue;
              const own = [...c.classList].filter(x => !first.classList.contains(x));
              if (own.length) extra.add(own[0]);
            }
            for (const x of extra) sel += ':not(.' + esc(x) + ')';
            return sel;
          };
          const rowLines = r => String(r.innerText || '').split('\n').map(clean).filter(Boolean);
          fd.describeList = l => {
            const types = {};
            for (const r of l.rows) for (const a of r.querySelectorAll('a[href]')) { const t = fd.fileType(a); types[t] = (types[t] || 0) + 1; }
            return {
              rows: l.rows.length, rowsCss: l.rowsCss, links: types,
              sample: l.rows.slice(0, 3).map(r => rowLines(r).join(' | ').slice(0, 220)),
              pager: l.pager ? { pages: l.pager.pages, current: l.pager.current, hasNext: l.pager.hasNext } : null,
            };
          };
          // What a person would see: the form's fields and buttons, the lists, a little of the text.
          fd.view = all => {
            const lists = fd.lists();
            const inList = el => lists.some(l => l.rows.some(r => r.contains(el)));
            const pagerParts = el => lists.some(l => l.pager && (el === l.pager.next || el === l.pager.numberAfter ||
              (/^\d{1,4}$/.test(clean(el.innerText)) && after(l.rows[l.rows.length - 1], el))));
            const fields = [];
            const seen = new Set();
            let links = 0;
            for (const el of document.querySelectorAll(FIELDS)) {
              if (fields.length >= (all ? 150 : 60)) break;
              const kind = fd.kind(el);
              if (!kind || el.disabled) continue;
              const shown = visible(el);
              if (!shown && !(el.tagName === 'SELECT' && el.options.length > 1)) continue;
              if (!all && (chrome(el) || inList(el) || pagerParts(el))) continue;
              if (kind === 'link' && !all && links >= 15) continue;
              const label = fd.label(el);
              if (!label && kind !== 'textbox') continue;
              const key = kind + '|' + label.toLowerCase();
              if ((kind === 'link' || kind === 'button') && seen.has(key)) continue;
              seen.add(key);
              if (kind === 'link') links++;
              const f = { kind, label: label.slice(0, 80), css: fd.css(el) };
              if (el.tagName === 'SELECT') {
                f.options = [...el.options].map(o => clean(o.text)).filter(Boolean).slice(0, 80);
                f.optionCount = el.options.length;
                f.value = clean((el.selectedOptions[0] || {}).text);
              } else if (kind === 'textbox') f.value = String(el.value || (el.isContentEditable ? clean(el.innerText) : '')).slice(0, 60);
              else if (kind === 'checkbox' || kind === 'radio') f.value = (el.checked || el.getAttribute('aria-checked') === 'true') ? 'checked' : 'not checked';
              else if (kind === 'password') f.value = el.value ? 'filled' : 'empty';
              fields.push(f);
            }
            // Headings and messages ("52 Items found", "No results"), not the lists' rows again.
            const notes = [];
            for (const el of document.querySelectorAll('h1, h2, h3, p, [role=alert], [role=status], .alert, .message, .error, .notice')) {
              if (!visible(el) || chrome(el) || inList(el) || notes.some(n => n.el.contains(el))) continue;
              const t = clean(el.innerText);
              if (t && t.length < 300) notes.push({ el, t });
              if (notes.length >= 12) break;
            }
            return JSON.stringify({ title: document.title, url: location.href, fields, lists: lists.map(fd.describeList),
                                    text: notes.map(n => n.t).join(' · ').slice(0, 500) });
          };
          // The rows of a list now: their title, whether they have a part whose whole text is `where`, and their links.
          fd.rows = (rowsCss, linksCss, where) => {
            let rows;
            try { rows = [...document.querySelectorAll(rowsCss)]; } catch (e) { return JSON.stringify({ error: 'The list\'s selector is not valid: ' + rowsCss }); }
            rows = rows.filter(visible);
            const w = clean(where).toLowerCase();
            return JSON.stringify({ rows: rows.map(r => {
              const lines = rowLines(r);
              const title = lines.slice(0, 4).sort((a, b) => b.length - a.length)[0] || '';
              const match = !w || clean(r.innerText).toLowerCase() === w ||
                [...r.querySelectorAll('*')].some(e => visible(e) && clean(e.innerText).toLowerCase() === w);
              let links = [];
              try { links = [...r.querySelectorAll(linksCss || 'a[href]')]; } catch (e) { }
              // The row's main link: one in (or around) a heading, else one whose words are the row's title, else its
              // first link to a page, else its first link.
              const web = links.map((a, i) => ({ a, i })).filter(x => x.a.tagName === 'A' && /^https?:/i.test(x.a.href || ''));
              const lower = title.toLowerCase();
              const main = (web.find(x => x.a.closest('h1, h2, h3, h4, h5, h6') || x.a.querySelector('h1, h2, h3, h4, h5, h6'))
                || web.find(x => { const t = clean(x.a.innerText).toLowerCase(); return t.length >= 8 && (lower.includes(t) || t.includes(lower)); })
                || web.find(x => fd.fileType(x.a) === 'page') || web[0] || { i: -1 }).i;
              return { title: title.slice(0, 200), match, main, links: links.map(a => ({
                href: a.href || a.getAttribute('href') || '', text: clean(a.innerText) || clean(a.title) || clean(a.getAttribute('aria-label')),
                type: a.tagName === 'A' ? fd.fileType(a) : 'page' })) };
            }) });
          };
          fd.signature = rowsCss => {
            let rows = [];
            try { rows = [...document.querySelectorAll(rowsCss)].filter(visible); } catch (e) { }
            const text = r => r ? clean(r.innerText).slice(0, 300) : '';
            return rows.length + '|' + text(rows[0]) + '|' + text(rows[rows.length - 1]);
          };
          // How to reach the list's next page: the next page number (some sites' Next button does not always work), or Next.
          fd.nextPage = rowsCss => {
            let rows = [];
            try { rows = [...document.querySelectorAll(rowsCss)].filter(visible); } catch (e) { }
            if (!rows.length) return JSON.stringify(null);
            const pager = fd.pager({ parent: rows[0].parentElement, rows });
            if (!pager) return JSON.stringify(null);
            const pick = e => e && (clickable(e) ? e : e.querySelector('a, button'));
            const number = pick(pager.numberAfter);
            const next = pick(pager.next);
            return JSON.stringify({
              number: number ? fd.css(number) : null, next: next ? fd.css(next) : null,
              current: pager.current, pages: pager.pages });
          };
          // An element of this kind whose label is this text (exactly, else containing it), when its selector no longer works.
          fd.find = (kind, label) => {
            const want = clean(label).toLowerCase();
            if (!want) return null;
            const all = [...document.querySelectorAll(FIELDS)].filter(e => (!kind || fd.kind(e) === kind) && (visible(e) || e.tagName === 'SELECT'));
            const exact = all.find(e => fd.label(e).toLowerCase() === want);
            const near = exact || all.find(e => fd.label(e).toLowerCase().includes(want));
            return near ? fd.css(near) : null;
          };
          fd.watch = () => {
            fd.mutations = 0;
            fd.lastMutation = performance.now();
            if (!fd.observer) {
              fd.observer = new MutationObserver(m => { fd.mutations += m.length; fd.lastMutation = performance.now(); });
              fd.observer.observe(document, { subtree: true, childList: true, characterData: true });
            }
            return true;
          };
          fd.quiet = () => JSON.stringify({ mutations: fd.mutations, idle: performance.now() - fd.lastMutation });
          window.__flowdesk = fd;
          return true;
        }
        """;

    /// <summary>Fetches a file the way the page would (its cookies, its proxy), up to a size: JSON with the bytes in base64.</summary>
    public const string Fetch = """
        async ([url, max]) => {
          try {
            const r = await fetch(url, { credentials: 'include' });
            const head = { status: r.status, type: r.headers.get('content-type') || '', disposition: r.headers.get('content-disposition') || '', url: r.url };
            if (+(r.headers.get('content-length') || 0) > max) return JSON.stringify({ ...head, tooBig: true });
            const reader = r.body.getReader();
            const chunks = [];
            let total = 0;
            for (;;) {
              const { done, value } = await reader.read();
              if (done) break;
              total += value.length;
              if (total > max) { try { await reader.cancel(); } catch (e) { } return JSON.stringify({ ...head, tooBig: true }); }
              chunks.push(value);
            }
            const bytes = new Uint8Array(total);
            let at = 0;
            for (const c of chunks) { bytes.set(c, at); at += c.length; }
            let text = '';
            for (let i = 0; i < bytes.length; i += 0x8000) text += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
            return JSON.stringify({ ...head, data: btoa(text) });
          } catch (e) {
            return JSON.stringify({ error: String((e && e.message) || e) });
          }
        }
        """;
}
