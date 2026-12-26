import DOMPurify from './purify.js';
import { changeOf } from './diff.js';
import { groupOf } from './group.js';
import { marked } from './marked.js';

const $ = id => document.getElementById(id);
const load = (k, d) => { try { return JSON.parse(localStorage.getItem(k)) ?? d; } catch { return d; } };
const save = (k, v) => localStorage.setItem(k, JSON.stringify(v));

const LABEL = { needs: 'Needs you', running: 'Running', finished: 'Finished', all: 'All' };
const MODES = { default: 'Ask before acting', acceptEdits: 'Accept file edits', plan: 'Plan first', auto: 'Auto' };
const SHOWN = 5;

let sessions = null;
let view = { id: undefined, isNew: false };
let chat = null;
let filter = load('filter', 'all');
let pins = new Set(load('pins', []));
let folded = new Set(load('folded', []));
let expanded = new Set();
let showArchived = false;
let seen = load('seen', null) ?? { base: Date.now(), at: {} };
let catalog = load('catalog', { models: [], commands: [] });
let needing = null;
let images = [];
const drafts = new Map();
save('seen', seen);

// ---------- helpers
function el(tag, props = {}, ...kids) {
  const n = document.createElement(tag);
  for (const [k, v] of Object.entries(props)) {
    if (v == null || v === false) continue;
    if (k.startsWith('on')) n.addEventListener(k.slice(2), v);
    else if (k in n && !k.startsWith('aria')) n[k] = v;
    else n.setAttribute(k, v);
  }
  n.append(...kids.flat().filter(x => x != null && x !== false));
  return n;
}
DOMPurify.addHook('afterSanitizeAttributes', n => {
  if (n.tagName === 'A') { n.setAttribute('target', '_blank'); n.setAttribute('rel', 'noreferrer noopener'); }
});
// Tags typed in a message are shown as text, never as page elements.
marked.use({ renderer: { html: ({ text }) => text.replace(/&/g, '&amp;').replace(/</g, '&lt;') } });
const md = text => {
  const n = el('div', { className: 'md' });
  n.innerHTML = DOMPurify.sanitize(marked.parse(text), { FORBID_TAGS: ['style', 'form', 'button', 'textarea', 'select'], FORBID_ATTR: ['style', 'id', 'class'] });
  return n;
};
const ago = t => {
  const m = Math.max(0, (Date.now() - t) / 60000);
  return m < 1 ? 'now' : m < 60 ? `${Math.floor(m)}m` : m < 1440 ? `${Math.floor(m / 60)}h` : `${Math.floor(m / 1440)}d`;
};
let toastTimer;
function fail(e) {
  $('toast').textContent = e.message ?? String(e);
  $('toast').hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { $('toast').hidden = true; }, 8000);
}
async function api(path, body) {
  const r = await fetch(`/api/${path}`, body === undefined ? {} : { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) })
    .catch(() => { throw new Error('Claude Deck is not running. Start it again with start.cmd.'); });
  const data = await r.json().catch(() => ({ error: 'Open Claude Deck with start.cmd.' }));
  if (!r.ok) throw new Error(data.error);
  return data;
}
const act = f => async (...a) => { try { return await f(...a); } catch (e) { fail(e); } };
const current = () => sessions?.find(s => s.id === view.id);
const seenAt = s => seen.at[s.id] ?? seen.base;
const stateOf = s => groupOf(s, seenAt(s));

// ---------- session list
function statusText(s, g) {
  if (g === 'needs') return s.pending ? 'Waiting for your answer' : { 'permission prompt': 'Waiting for approval', 'input needed': 'Has a question' }[s.waitingFor] ?? 'Waiting for you';
  return s.archived ? 'Archived' : { running: 'Running', finished: 'Finished' }[g] ?? '';
}
function row(s, showProject) {
  const g = stateOf(s);
  const words = statusText(s, g);
  return el('button', { className: `row ${g}`, 'data-key': `s:${s.id}`, 'data-id': s.id, 'aria-current': s.id === view.id ? 'true' : null, title: s.title, onclick: () => go(s.id) },
    el('span', { className: 'row-title' }, s.title),
    el('span', { className: 'row-time' }, ago(s.modified)),
    (words || showProject) && el('span', { className: 'row-sub' }, words && el('span', { className: `st-${g}` }, words), words && showProject && ', ', showProject && s.project.name));
}
const matches = s => {
  const q = $('search').value.trim().toLowerCase();
  return !q || q.split(/\s+/).every(w => `${s.title} ${s.project.name} ${s.cwd ?? ''} ${s.branch ?? ''}`.toLowerCase().includes(w));
};
function toggle(set, key, name) { set.has(key) ? set.delete(key) : set.add(key); if (name) save(name, [...set]); drawList(); }

function drawList() {
  if (!sessions) return;
  const focus = document.activeElement?.dataset?.key;
  const matching = sessions.filter(matches);
  const found = matching.filter(s => !s.archived);
  const archived = matching.filter(s => s.archived);
  const by = { needs: [], running: [], finished: [], idle: [] };
  for (const s of found) by[stateOf(s)].push(s);

  $('filters').replaceChildren(...Object.entries(LABEL).map(([k, label]) => {
    const n = k === 'all' ? found.length : by[k].length;
    return el('button', { className: k, 'data-key': `f:${k}`, 'aria-pressed': String(filter === k), onclick: () => { filter = k; save('filter', k); drawList(); } }, label, ' ', el('span', { className: `count${n ? ' some' : ''}` }, String(n)));
  }));

  const out = [];
  if (by.needs.length && filter === 'all') out.push(el('section', { className: 'group attention' }, el('h2', {}, 'Needs you'), by.needs.map(s => row(s, true))));
  const rest = filter === 'all' ? found.filter(s => !by.needs.includes(s)) : by[filter];
  const projects = new Map();
  for (const s of rest) {
    if (!projects.has(s.project.key)) projects.set(s.project.key, { ...s.project, items: [] });
    projects.get(s.project.key).items.push(s);
  }
  const searching = !!$('search').value.trim() || filter !== 'all';
  for (const p of [...projects.values()].sort((a, b) => pins.has(b.key) - pins.has(a.key))) {
    const open = searching || !folded.has(p.key);
    const all = searching || expanded.has(p.key);
    const pinned = pins.has(p.key);
    out.push(el('section', { className: 'group' },
      el('div', { className: 'group-head' },
        el('button', { className: 'group-name quiet', 'data-key': `p:${p.key}`, 'aria-expanded': String(open), title: p.path, onclick: () => toggle(folded, p.key, 'folded') }, el('span', {}, p.name), el('span', { className: 'count' }, String(p.items.length))),
        el('button', { className: 'group-tool quiet', 'data-key': `pin:${p.key}`, 'aria-pressed': String(pinned), 'aria-label': `${pinned ? 'Unpin' : 'Pin'} ${p.name}`, onclick: () => toggle(pins, p.key, 'pins') }, pinned ? 'Unpin' : 'Pin'),
        p.path && el('button', { className: 'group-tool quiet', 'data-key': `new:${p.key}`, 'aria-label': `New session in ${p.name}`, onclick: () => startNew(p.path) }, 'New')),
      open && (all ? p.items : p.items.slice(0, SHOWN)).map(s => row(s)),
      open && !searching && p.items.length > SHOWN && el('button', { className: 'group-tool quiet', 'data-key': `more:${p.key}`, onclick: () => toggle(expanded, p.key) }, all ? 'Show fewer' : `Show ${p.items.length - SHOWN} more`)));
  }
  if (!out.length) out.push(el('p', { className: 'empty' }, $('search').value.trim() ? 'No sessions match this search.' : { needs: 'Nothing is waiting for you.', running: 'Nothing is running.', finished: 'No newly finished sessions.' }[filter] ?? 'No sessions yet. Start one with New session.'));
  if (archived.length && filter === 'all') out.push(el('section', { className: 'group' },
    el('button', { className: 'group-tool quiet', 'data-key': 'archived', 'aria-expanded': String(showArchived), onclick: () => { showArchived = !showArchived; drawList(); } }, `${showArchived ? 'Hide' : 'Show'} ${archived.length} archived`),
    showArchived && archived.map(s => row(s, true))));
  $('list').replaceChildren(...out);
  if (focus) document.querySelector(`[data-key="${CSS.escape(focus)}"]`)?.focus({ preventScroll: true });
}

function alertNeeds() {
  const now = new Map(sessions.filter(s => stateOf(s) === 'needs').map(s => [s.id, s]));
  document.title = now.size ? `(${now.size}) Claude Deck` : 'Claude Deck';
  if (needing) for (const [id, s] of now) {
    if (needing.has(id) || (document.hasFocus() && id === view.id)) continue;
    $('live').textContent = `${s.title} needs you`;
    if (globalThis.Notification?.permission === 'granted') {
      const n = new Notification(`${s.project.name} needs you`, { body: s.title, tag: id });
      n.onclick = () => { window.focus(); go(id); n.close(); };
    }
  }
  needing = now;
}
function drawAlerts() { $('alerts').hidden = globalThis.Notification?.permission !== 'default'; }
$('alerts').onclick = async () => { await Notification.requestPermission(); drawAlerts(); };

function markSeen() {
  const s = current();
  if (!s || document.hidden || s.status === 'busy' || seenAt(s) >= s.modified) return;
  seen.at[s.id] = s.modified;
  const known = new Set(sessions.map(x => x.id));
  for (const k of Object.keys(seen.at)) if (!known.has(k)) delete seen.at[k];
  save('seen', seen);
}

// ---------- conversation
let shown = new Set();
let tools = new Map();
let start = 0;
let shownAt = 0;
let liveEl = null;
let liveText = '';

const summary = input => {
  const v = input.description ?? input.command ?? input.file_path ?? input.pattern ?? input.path ?? input.url ?? input.query ?? input.prompt ?? input.skill ?? Object.values(input).find(x => typeof x === 'string');
  return typeof v === 'string' ? v.split('\n')[0] : '';
};
const nice = name => name.replace(/^mcp__(.+?)__/, (_, s) => `${s.replace(/_/g, ' ')}: `);
const inputText = input => typeof input.command === 'string' ? input.command
  : Object.entries(input).map(([k, v]) => `${k}: ${typeof v === 'string' ? v : JSON.stringify(v, null, 2)}`).join('\n');

function inputView(name, input) {
  const c = changeOf(name, input);
  if (!c) return [el('pre', { className: 'block' }, inputText(input))];
  return [el('p', { className: 'code file' }, c.file), c.note && el('p', { className: 'note' }, c.note),
    el('div', { className: 'block code diff' }, c.lines.map(([mark, line]) => el('div', { className: { '-': 'del', '+': 'add' }[mark] ?? '' }, `${mark} ${line}`)))];
}

function nodesFor(m) {
  if (shown.has(m.uuid)) return [];
  shown.add(m.uuid);
  const out = [];
  for (const b of m.blocks) {
    if (b.t === 'text') { const n = md(b.text); if (m.role === 'user') n.classList.add('user'); out.push(n); }
    else if (b.t === 'note') out.push(el('p', { className: 'note' }, b.text));
    else if (b.t === 'image') out.push(el('p', { className: 'note user' }, 'Image attached'));
    else if (b.t === 'tool') {
      const body = el('div', {}, inputView(b.name, b.input));
      const state = el('span', { className: 'tool-state' });
      tools.set(b.id, { body, state });
      out.push(el('details', { className: 'tool' }, el('summary', {}, el('span', { className: 'tool-name' }, nice(b.name)), el('span', { className: 'tool-sum' }, summary(b.input)), state), body));
    } else if (b.t === 'result') {
      const t = tools.get(b.id);
      if (!t) continue;
      if (b.text) t.body.append(el('pre', { className: 'block' }, b.text));
      if (b.error) { t.state.textContent = 'Failed'; t.state.classList.add('bad'); }
    }
  }
  return out;
}
const atBottom = () => { const s = $('scroll'); return s.scrollHeight - s.scrollTop - s.clientHeight < 80; };
const toBottom = () => { $('scroll').scrollTop = $('scroll').scrollHeight; };
function add(...nodes) {
  if (!nodes.length) return;
  const stick = atBottom();
  $('talk').querySelector('.blank')?.remove();
  if (liveEl?.isConnected) liveEl.before(...nodes); else $('talk').append(...nodes);
  if (stick) toBottom();
}
function drawLive() {
  const busy = view.id && (chat?.busy || current()?.status === 'busy');
  if (!busy) { liveEl?.remove(); liveEl = null; return; }
  const stick = atBottom();
  const n = liveText ? md(liveText) : el('p', { className: 'working' }, chat?.pending?.length ? 'Waiting for your answer below.' : chat?.open && !chat.ready ? 'Starting Claude. The first start can take a minute or two.' : 'Working…');
  if (liveEl?.isConnected) liveEl.replaceWith(n); else $('talk').append(n);
  liveEl = n;
  if (stick) toBottom();
}
let frame;
const drawLiveSoon = () => { frame ??= requestAnimationFrame(() => { frame = null; drawLive(); }); };

function olderButton() {
  if (!start) return [];
  return [el('button', { className: 'older', onclick: act(async e => {
    e.currentTarget.disabled = true;
    const id = view.id;
    const page = await api(`messages?id=${id}&before=${start}`);
    if (view.id !== id) return;
    const s = $('scroll'), height = s.scrollHeight, top = s.scrollTop;
    start = page.start;
    $('talk').querySelector('.older')?.remove();
    $('talk').prepend(...olderButton(), ...page.messages.flatMap(nodesFor));
    s.scrollTop = top + s.scrollHeight - height;
  }) }, 'Show earlier messages')];
}

async function openSession(id) {
  shown = new Set(); tools = new Map(); start = 0; liveEl = null; liveText = ''; chat = null;
  $('talk').replaceChildren(el('p', { className: 'note' }, 'Loading conversation…'));
  drawAsk();
  try {
    const [page, info] = await Promise.all([api(`messages?id=${id}`), api(`chat?id=${id}`)]);
    if (view.id !== id) return;
    chat = info;
    liveText = info.partial;
    start = page.start;
    shownAt = current()?.modified ?? 0;
    const nodes = [...page.messages, ...info.recent].flatMap(nodesFor);
    $('talk').replaceChildren(...olderButton(), ...nodes);
    if (!nodes.length && !info.open) $('talk').append(el('p', { className: 'note blank' }, 'This session has no messages yet.'));
    drawAll();
    toBottom();
  } catch (e) {
    if (view.id === id) $('talk').replaceChildren(el('p', { className: 'note bad' }, e.message), el('button', { className: 'older', onclick: () => openSession(id) }, 'Try again'));
  }
}
// Sessions running in another window only reach us through their transcript.
const catchUp = act(async () => {
  const s = current();
  if (!s || !chat || chat.open || s.modified <= shownAt) return;
  shownAt = s.modified;
  const page = await api(`messages?id=${s.id}`);
  if (view.id === s.id) add(...page.messages.flatMap(nodesFor));
});

// ---------- header
let gitFor = null;
let git = null;
const loadGit = act(async dir => {
  if (!dir) { gitFor = null; git = null; return; }
  const value = await api(`git?dir=${encodeURIComponent(dir)}`);
  if (gitFor !== dir) return;
  git = value.branch ? value : null;
  drawHead();
});
function drawHead() {
  const s = current();
  const back = el('button', { className: 'back quiet', onclick: () => { location.hash = ''; } }, 'All sessions');
  if (!s) return $('head').replaceChildren(back, el('div', { className: 'head-text' }, el('h2', {}, view.isNew ? 'New session' : 'Choose a session')));
  if (gitFor !== s.cwd) { gitFor = s.cwd; git = null; loadGit(s.cwd); }
  const g = stateOf(s);
  $('head').replaceChildren(back,
    el('div', { className: 'head-text' }, el('h2', { title: s.title }, s.title),
      el('div', { className: 'head-meta' },
        statusText(s, g) && el('span', { className: `st-${g}` }, statusText(s, g)),
        el('span', { title: s.cwd }, s.project.name),
        git && el('span', {}, `Branch ${git.branch}`),
        git && el('span', {}, git.changes ? `${git.changes} unsaved ${git.changes === 1 ? 'change' : 'changes'}` : 'No unsaved changes'))),
    el('div', { className: 'actions' },
      s.link && el('a', { className: 'button', href: s.link }, 'Open in Claude app'),
      !s.elsewhere && el('button', { onclick: act(async () => { const title = prompt('Rename session', s.title); if (title?.trim()) await api('rename', { id: s.id, title }); }) }, 'Rename'),
      (s.archived || g === 'finished' || g === 'idle') && el('button', { onclick: act(() => api('archive', { id: s.id, archived: !s.archived })) }, s.archived ? 'Restore' : 'Archive'),
      el('button', { onclick: copy }, 'Continue as a copy'),
      s.cwd && el('button', { onclick: act(() => api('open-folder', { dir: s.cwd })) }, 'Open folder'),
      s.cwd && el('a', { className: 'button', href: `vscode://file/${encodeURI(s.cwd.replace(/\\/g, '/'))}` }, 'VS Code')));
}
const copy = act(async () => { const { id } = await api('fork', { id: view.id }); go(id); });

// ---------- approvals and questions
let askKey = '';
function drawAsk() {
  const pending = chat?.pending ?? [];
  const key = pending.map(p => p.requestId).join();
  if (key === askKey) return;
  askKey = key;
  const stick = atBottom();
  $('ask').replaceChildren(...pending.slice(0, 1).map(p => p.name === 'AskUserQuestion' ? questions(p) : approval(p, pending.length)));
  if (stick) toBottom();
  if (pending.length) $('live').textContent = 'Claude is waiting for your answer';
}
const answer = (p, body) => act(() => api('answer', { id: view.id, requestId: p.requestId, ...body }))();

function approval(p, total) {
  const plan = p.name === 'ExitPlanMode';
  const note = el('input', { type: 'text', placeholder: plan ? 'What should change? (optional)' : 'Tell Claude what to do instead (optional)', 'aria-label': plan ? 'What should change' : 'Tell Claude what to do instead' });
  return el('section', { className: 'ask', 'aria-label': 'Needs your approval' },
    el('h3', {}, plan ? 'Approve this plan?' : p.title ?? `Allow ${nice(p.name)}?`),
    plan && p.input.plan ? md(p.input.plan) : inputView(p.name, p.input),
    p.reason && el('p', { className: 'note' }, p.reason),
    note,
    el('div', { className: 'actions' },
      el('button', { className: 'primary', onclick: () => answer(p, { allow: true }) }, plan ? 'Approve plan' : 'Allow once'),
      !plan && p.always && el('button', { onclick: () => answer(p, { allow: true, always: true }) }, `Always: ${p.always.join('; ')}`),
      el('button', { onclick: () => answer(p, { allow: false, note: note.value || (plan ? 'Keep planning.' : '') }) }, plan ? 'Keep planning' : 'Deny')),
    total > 1 && el('p', { className: 'note' }, `${total - 1} more waiting after this.`));
}
function questions(p) {
  const list = p.input.questions ?? [];
  const form = el('form', { className: 'ask', 'aria-label': 'Claude has a question', onsubmit: e => {
    e.preventDefault();
    const answers = {};
    for (const [i, q] of list.entries()) {
      const other = form.elements[`o${i}`].value.trim();
      const picked = [...form.querySelectorAll(`[name="q${i}"]:checked`)].map(x => x.value);
      if (other && !q.multiSelect) picked.length = 0;
      if (other) picked.push(other);
      if (!picked.length) return fail(new Error(`Answer "${q.header ?? q.question}" first.`));
      answers[q.question] = picked.join(', ');
    }
    answer(p, { allow: true, answers });
  } },
    list.map((q, i) => el('fieldset', {}, el('legend', {}, q.question),
      (q.options ?? []).map(o => el('label', { className: 'opt' }, el('input', { type: q.multiSelect ? 'checkbox' : 'radio', name: `q${i}`, value: o.label }), el('span', {}, o.label, o.description && el('small', {}, o.description)))),
      el('input', { type: 'text', name: `o${i}`, placeholder: 'Or write your own answer', 'aria-label': `Your own answer to: ${q.question}` }))),
    el('div', { className: 'actions' }, el('button', { className: 'primary', type: 'submit' }, 'Send answer'), el('button', { type: 'button', onclick: () => answer(p, { allow: false, note: 'The user skipped this question.' }) }, 'Skip')));
  return form;
}

// ---------- composer
function options(select, entries, value) {
  const key = JSON.stringify(entries);
  if (select.dataset.key !== key) { select.dataset.key = key; select.replaceChildren(...entries.map(([v, t]) => el('option', { value: v }, t))); }
  if (document.activeElement !== select) select.value = entries.some(([v]) => v === value) ? value : '';
}
function drawComposer() {
  const s = current();
  const locked = !!s?.elsewhere;
  $('composer').hidden = !(view.isNew || (s && !locked));
  $('banner').hidden = !(locked || signedOut);
  if (locked) $('banner').replaceChildren(el('p', {}, 'This session is open in another Claude window, so it is read-only here. Reply there, or work on a copy.'),
    ...(s.link ? [el('a', { className: 'button primary', href: s.link }, 'Open in Claude app')] : []), el('button', { onclick: copy }, 'Continue as a copy'));
  else if (signedOut) $('banner').replaceChildren(el('p', {}, signedOut === 'missing' ? 'Claude Code was not found on this computer, so chat is off.' : 'Sign in once to chat here. Run this in a terminal: ', signedOut !== 'missing' && el('code', {}, 'claude auth login')),
    el('button', { onclick: checkAuth }, 'Check again'));
  $('stop').hidden = !chat?.busy;
  $('send').textContent = chat?.busy ? 'Queue' : 'Send';
  const model = chat?.model;
  const models = [['', 'Default model'], ...catalog.models.filter(m => m.value !== 'default').map(m => [m.value, m.name])];
  if (model && !models.some(([v]) => v === model)) models.push([model, model]);
  options($('model'), models, model ?? $('model').value);
  const modes = Object.entries(MODES);
  if (chat?.mode && !MODES[chat.mode]) modes.push([chat.mode, chat.mode]);
  options($('mode'), [['', 'Default permissions'], ...modes], chat?.mode ?? $('mode').value);
}
$('mode').onchange = act(async e => { if (chat?.open && e.target.value) await api('mode', { id: view.id, mode: e.target.value }); });
$('model').onchange = act(async e => { if (chat?.open) await api('model', { id: view.id, model: e.target.value || 'default' }); });
$('stop').onclick = act(() => api('stop', { id: view.id }));

const draftKey = () => view.id ?? 'new';
async function submit(trust) {
  const text = $('text').value.trim();
  if (!text && !images.length) return;
  const body = { text, images: images.map(({ type, data }) => ({ type, data })), mode: $('mode').value, model: $('model').value };
  if (view.isNew) Object.assign(body, { cwd: $('folder').value.trim(), trust });
  else body.id = view.id;
  const from = draftKey();
  $('send').disabled = true;
  try {
    const r = await api('send', body);
    if (r.needsTrust) return askTrust(r.needsTrust);
    drafts.delete(from);
    if (draftKey() === from) { $('text').value = ''; images = []; drawThumbs(); }
    if (view.isNew) go(r.id);
  } catch (e) { fail(e); } finally { $('send').disabled = false; }
}
function askTrust(dir) {
  askKey = 'trust';
  const done = () => { askKey = ''; $('ask').replaceChildren(); };
  $('ask').replaceChildren(el('section', { className: 'ask' }, el('h3', {}, 'Do you trust this folder?'),
    el('p', {}, `Claude has not worked in ${dir} before. It will load that folder's Claude settings, which can run commands. Only continue if you know where the files came from.`),
    el('div', { className: 'actions' }, el('button', { className: 'primary', onclick: () => { done(); submit(true); } }, 'Trust and start'), el('button', { onclick: done }, 'Cancel'))));
}
$('composer').onsubmit = e => { e.preventDefault(); submit(); };

function drawThumbs() {
  $('thumbs').replaceChildren(...images.map((im, i) => el('button', { type: 'button', 'aria-label': `Remove image ${i + 1}`, title: 'Remove image', onclick: () => { images.splice(i, 1); drawThumbs(); } }, el('img', { src: `data:${im.type};base64,${im.data}`, alt: '' }))));
}
$('text').addEventListener('paste', e => {
  const files = [...e.clipboardData.files].filter(f => f.type.startsWith('image/'));
  if (!files.length) return;
  e.preventDefault();
  for (const f of files) {
    if (!/^image\/(png|jpeg|gif|webp)$/.test(f.type)) { fail(new Error('Only PNG, JPEG, GIF and WebP images can be attached.')); continue; }
    const r = new FileReader();
    r.onload = () => { images.push({ type: f.type, data: r.result.split(',')[1] }); drawThumbs(); };
    r.readAsDataURL(f);
  }
});

let picked = 0;
function drawMenu() {
  const m = /^\/(\S*)$/.exec($('text').value);
  const hits = m ? catalog.commands.filter(c => c.name.toLowerCase().includes(m[1].toLowerCase())).sort((a, b) => b.name.startsWith(m[1]) - a.name.startsWith(m[1])).slice(0, 30) : [];
  picked = Math.min(picked, Math.max(0, hits.length - 1));
  $('menu').hidden = !hits.length;
  $('menu').replaceChildren(...hits.map((c, i) => el('button', { type: 'button', role: 'option', 'aria-selected': String(i === picked), onclick: () => { $('text').value = `/${c.name} `; $('text').focus(); drawMenu(); } }, `/${c.name}`, el('small', {}, c.description))));
  $('menu').children[picked]?.scrollIntoView({ block: 'nearest' });
}
$('text').oninput = () => { drafts.set(draftKey(), $('text').value); picked = 0; drawMenu(); };
$('text').onkeydown = e => {
  if (e.isComposing) return;
  const items = $('menu').hidden ? [] : [...$('menu').children];
  if (items.length && ['ArrowDown', 'ArrowUp'].includes(e.key)) { e.preventDefault(); picked = (picked + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length; return drawMenu(); }
  if (items.length && e.key === 'Escape') { $('menu').hidden = true; return; }
  if (items.length && ['Tab', 'Enter'].includes(e.key) && !e.shiftKey && items[picked].firstChild.data !== $('text').value) { e.preventDefault(); return items[picked].click(); }
  if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); $('menu').hidden = true; submit(); }
};

let signedOut = null;
const checkAuth = act(async () => {
  const a = await api('auth');
  signedOut = a.missing ? 'missing' : a.loggedIn === false ? 'yes' : null;
  drawComposer();
});

// ---------- navigation
const go = id => { location.hash = id; };
let newFolder = '';
function startNew(dir = '') { newFolder = dir; if (location.hash === '#new') route(); else location.hash = 'new'; }
$('new').onclick = () => startNew(current()?.project.path ?? '');

function route() {
  const id = location.hash.slice(1);
  if (id === view.id && !view.isNew) return;
  images = []; drawThumbs();
  view = { id: id && id !== 'new' ? id : null, isNew: id === 'new' };
  $('app').classList.toggle('reading', !!id);
  $('text').value = drafts.get(draftKey()) ?? '';
  $('menu').hidden = true;
  $('mode').value = ''; $('model').value = '';
  if (view.id) openSession(view.id);
  else {
    chat = null; liveEl = null; liveText = ''; askKey = 'none';
    drawAsk();
    const folders = [...new Map((sessions ?? []).filter(s => s.project.path).map(s => [s.project.key, s.cwd])).values()];
    $('talk').replaceChildren(view.isNew
      ? el('label', { className: 'field' }, el('span', {}, 'Project folder'), el('input', { type: 'text', id: 'folder', value: newFolder, placeholder: 'D:\\projects\\my-app', autocomplete: 'off' }), folderList(folders))
      : el('p', { className: 'note' }, 'Pick a session on the left to read it and reply. Press / to search, J and K to move, and N to jump to the next one that needs you.'));
    if (view.isNew) (newFolder ? $('text') : $('folder')).focus();
  }
  drawAll();
  if (view.isNew && newFolder) $('text').focus();
}
function folderList(folders) {
  $('talk').querySelector('datalist')?.remove();
  const list = el('datalist', { id: 'folders' }, folders.map(f => el('option', { value: f })));
  queueMicrotask(() => $('folder')?.setAttribute('list', 'folders'));
  return list;
}
function drawAll() { markSeen(); drawList(); drawHead(); drawAsk(); drawComposer(); drawLive(); }
addEventListener('hashchange', route);
document.addEventListener('visibilitychange', () => { if (!document.hidden) { markSeen(); drawList(); } });
addEventListener('focus', () => { if (signedOut) checkAuth(); });
$('search').oninput = drawList;
$('search').onkeydown = e => { if (e.key === 'Escape') { $('search').value = ''; drawList(); $('search').blur(); } };

addEventListener('keydown', e => {
  if (e.ctrlKey || e.metaKey || e.altKey || e.target.closest?.('input, textarea, select')) return;
  const key = e.key.toLowerCase();
  if (key === '/') { e.preventDefault(); return $('search').focus(); }
  if (key === 'j' || key === 'k') {
    const ids = [...$('list').querySelectorAll('[data-id]')].map(n => n.dataset.id);
    const at = ids.indexOf(view.id);
    const id = ids[at < 0 ? 0 : Math.min(ids.length - 1, Math.max(0, at + (key === 'j' ? 1 : -1)))];
    if (id) { go(id); $('list').querySelector(`[data-id="${id}"]`)?.scrollIntoView({ block: 'nearest' }); }
  }
  if (key === 'n' && sessions) {
    const ids = sessions.filter(s => stateOf(s) === 'needs').map(s => s.id);
    if (ids.length) go(ids[(ids.indexOf(view.id) + 1) % ids.length]);
    else $('live').textContent = 'Nothing is waiting for you';
  }
});

// ---------- live updates
const events = new EventSource('/api/events');
const on = (name, f) => events.addEventListener(name, e => f(JSON.parse(e.data)));
let lost = false;
events.onerror = () => { lost = true; fail(new Error('Lost contact with Claude Deck. Start it again with start.cmd.')); };
events.onopen = () => { if (lost) { lost = false; $('toast').hidden = true; if (view.id) openSession(view.id); } };
on('sessions', list => {
  const first = !sessions;
  sessions = list;
  alertNeeds();
  if (first) route();
  drawAll();
  catchUp();
});
on('chat', info => {
  if (info.id !== view.id) return;
  chat = info;
  if (!info.busy) liveText = '';
  if (info.open) shownAt = Infinity; else if (shownAt === Infinity) shownAt = current()?.modified ?? 0;
  drawAsk(); drawComposer(); drawLive();
});
on('message', ({ id, message }) => {
  if (id !== view.id) return;
  const said = message.role === 'assistant' && message.blocks.find(b => b.t === 'text')?.text;
  if (said) liveText = '';
  if (said && /^Not logged in/.test(said)) checkAuth();
  add(...nodesFor(message));
  drawLive();
});
on('delta', ({ id, text }) => { if (id === view.id) { liveText += text; drawLiveSoon(); } });
on('note', ({ id, text, error }) => {
  if (id === view.id) add(el('p', { className: `note${error ? ' bad' : ''}` }, text));
});
on('catalog', c => { catalog = c; save('catalog', c); drawComposer(); });
setInterval(drawList, 60_000);
drawAlerts();
checkAuth();
