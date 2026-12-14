// Langflow beside a live preview of a computer (/flowdesk/computers/{id}/preview). The preview is the computer's
// watch page in its compact view, opened with this page's own signed query. The bar between them can be dragged
// (or moved with the arrow keys) and the preview hidden; both are remembered in this browser.
'use strict';

const $ = id => document.getElementById(id);
const side = $('side');
const MIN_SIDE = 300, MIN_LANGFLOW = 360;

$('preview').src = 'watch' + location.search + '&view=preview';

function setWidth(px) {
  const width = Math.round(Math.max(MIN_SIDE, Math.min(px, window.innerWidth - MIN_LANGFLOW)));
  side.style.width = width + 'px';
  try { localStorage.setItem('flowdesk.previewWidth', String(width)); } catch { /* private window */ }
}

function setCollapsed(collapsed) {
  document.body.classList.toggle('collapsed', collapsed);
  try { localStorage.setItem('flowdesk.previewHidden', collapsed ? '1' : ''); } catch { /* private window */ }
}

try {
  const saved = Number(localStorage.getItem('flowdesk.previewWidth'));
  if (saved) setWidth(saved);
  if (localStorage.getItem('flowdesk.previewHidden')) document.body.classList.add('collapsed');
} catch { /* private window */ }

const bar = $('bar');
bar.addEventListener('pointerdown', event => {
  if (event.target !== bar) return;  // the hide button
  bar.setPointerCapture(event.pointerId);
  document.body.classList.add('dragging');
});
bar.addEventListener('pointermove', event => {
  if (document.body.classList.contains('dragging')) setWidth(window.innerWidth - event.clientX - bar.offsetWidth / 2);
});
const stop = () => document.body.classList.remove('dragging');
bar.addEventListener('pointerup', stop);
bar.addEventListener('pointercancel', stop);
bar.addEventListener('keydown', event => {
  if (event.key === 'ArrowLeft') setWidth(side.offsetWidth + 40);
  else if (event.key === 'ArrowRight') setWidth(side.offsetWidth - 40);
  else return;
  event.preventDefault();
});
window.addEventListener('resize', () => { if (side.style.width) setWidth(side.offsetWidth); });

$('hide').addEventListener('click', () => setCollapsed(true));
$('show').addEventListener('click', () => setCollapsed(false));
