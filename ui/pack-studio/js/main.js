// Shell: top bar, the three panes (list | main | inspector), hash router, command palette, shortcuts and toasts.
import { fill, h, plural } from './dom.js';
import { searchIndex } from './model.js';
import { checkEngine, dirtyFiles, load, store, subscribe, undo } from './store.js';
import { changesView } from './views/changes.js';
import { configView } from './views/config.js';
import { filesView } from './views/files.js';
import { logicView } from './views/logic.js';
import { mapView } from './views/map.js';
import { glyph } from './views/parts.js';
import { permsView } from './views/perms.js';
import { problemsView } from './views/problems.js';
import { routesView } from './views/routes.js';
import { typesView } from './views/types.js';

const VIEWS = [mapView, routesView, logicView, typesView, permsView, configView, filesView, problemsView, changesView];
const MAX_HITS = 60;

const tabs = h('nav', { class: 'tabs', ariaLabel: 'Views' });
const engine = h('button', { class: 'pill', type: 'button', onClick: () => nav({ view: 'changes' }) });
const undoButton = h('button', { type: 'button', title: 'Undo the last unsaved edit (Ctrl+Z outside a text field)', onClick: undoLast }, 'Undo');
const saveButton = h('button', { class: 'primary', type: 'button', title: 'Review the diff and save (Ctrl+S)', onClick: () => nav({ view: 'changes' }) });
const side = h('aside', { class: 'side', ariaLabel: 'List' });
const main = h('main', { class: 'main' });
const insp = h('aside', { class: 'insp', ariaLabel: 'Inspector' });
const status = h('footer', { class: 'status' });
const toasts = h('div', { class: 'toasts', role: 'status', ariaLive: 'polite' });
const names = { type: h('datalist', { id: 'names-type' }), permission: h('datalist', { id: 'names-permission' }) };
const paletteInput = h('input', { class: 'palette-in', type: 'search', spellcheck: false, autocomplete: 'off', placeholder: 'Search names, routes and step text…', ariaLabel: 'Search', onInput: () => search() });
const paletteList = h('ul', { class: 'palette-list', role: 'listbox' });
const palette = h('div', { class: 'palette', hidden: true, onMousedown: event => { if (event.target === palette) closePalette(); } },
  h('div', { class: 'palette-box', role: 'dialog', ariaLabel: 'Search' }, paletteInput, paletteList,
    h('p', { class: 'palette-hint' }, '↑↓ move · Enter open · Esc close · several words narrow the result')));

let route = { view: 'map', id: '', line: null };
let lastKey = '';
const states = new Map();
const stateOf = id => states.get(id) ?? states.set(id, {}).get(id);

function parseHash() {
  const params = new URLSearchParams(location.hash.slice(1));
  const view = VIEWS.some(v => v.id === params.get('view')) ? params.get('view') : 'map';
  return { view, id: params.get('id') ?? '', line: Number(params.get('line')) || null };
}

function nav(next) {
  const to = { view: next.view, id: next.id ?? '', line: next.line ?? null };
  if (to.view !== route.view || to.id !== route.id) Object.assign(stateOf(to.view), { target: null, src: null });
  route = to;
  const params = new URLSearchParams({ view: to.view });
  if (to.id) params.set('id', to.id);
  if (to.line) params.set('line', to.line);
  if (location.hash.slice(1) !== params.toString()) history.pushState(null, '', '#' + params);
  render();
}

function toast(message, kind = '') {
  const el = h('div', { class: `toast ${kind}`.trim(), onClick: () => el.remove() }, message);
  toasts.append(el);
  setTimeout(() => el.remove(), kind === 'bad' ? 9000 : 5000);
}

/** Re-runs the engine on the packs on disk and updates the pill; panes are left alone so no typing is lost. */
const recheck = () => checkEngine().then(chrome);

function undoLast() {
  const undone = undo();
  toast(undone ? `Undone: ${undone.label}` : 'Nothing to undo.');
}

function render() {
  if (!store.model) return;
  const view = VIEWS.find(v => v.id === route.view);
  const rev = store.rev, state = stateOf(view.id);
  const key = `${route.view}|${route.id}`;
  const keep = key === lastKey ? [main.scrollTop, insp.scrollTop] : null;
  const sideScroll = side.scrollTop, sameView = lastKey.startsWith(route.view + '|');
  const focusKey = document.activeElement?.dataset?.fk;
  side.hidden = !view.side;
  insp.hidden = !view.inspector;
  const ctx = {
    model: store.model, route, state, nav, toast, refresh: render, recheck, width: main.clientWidth,
    /** Runs an edit; a refusal is reported and the form is reset to the model. Handlers of an older render do nothing. */
    act(fn) {
      if (rev !== store.rev) return;
      try { fn(); } catch (error) { toast(error.message, 'bad'); render(); }
    },
    /** Points the inspector's YAML editor at a sub-node. */
    target(m) { state.target = m.path(); render(); },
  };
  fill(names.type, [...store.model.types.keys()].map(name => h('option', { value: name })));
  fill(names.permission, [...store.model.permissions.keys()].map(name => h('option', { value: name })));
  fill(side, view.side?.(ctx) ?? []);
  fill(main, view.main(ctx));
  fill(insp, view.inspector?.(ctx) ?? []);
  main.dataset.view = view.id;
  if (keep) [main.scrollTop, insp.scrollTop] = keep;
  else { main.scrollTop = 0; insp.scrollTop = 0; main.querySelector('[data-selected]')?.scrollIntoView({ block: 'center' }); }
  if (sameView) side.scrollTop = sideScroll;
  if (!sameView || !keep) side.querySelector('[data-selected]')?.scrollIntoView({ block: 'nearest' });
  if (focusKey) document.querySelector(`[data-fk="${CSS.escape(focusKey)}"]`)?.focus({ preventScroll: true });
  lastKey = key;
  view.shown?.(ctx);
  chrome();
}

function chrome() {
  const { model, diagnostics, info } = store;
  const dirty = dirtyFiles().length;
  const by = severity => diagnostics.filter(d => d.severity === severity).length;
  fill(tabs, VIEWS.map((view, i) => {
    const count = view.id === 'problems' ? by('error') + by('warning') : view.id === 'changes' ? dirty : 0;
    return h('button', { class: view.id === route.view ? 'tab on' : 'tab', type: 'button', title: `${view.title} (Alt+${i + 1})`, ariaCurrent: view.id === route.view ? 'page' : null,
      onClick: () => nav({ view: view.id, id: view.id === route.view ? '' : stateOf(view.id).last ?? '' }) },
    view.title, count ? h('span', { class: view.id === 'problems' ? 'tab-count bad' : 'tab-count' }, count) : null);
  }));
  stateOf(route.view).last = route.id;

  saveButton.textContent = dirty ? `Review ${plural(dirty, 'change')}…` : 'No changes';
  saveButton.disabled = dirty === 0;
  undoButton.disabled = store.undoStack.length === 0;

  const state = store.engine;
  const text = !state ? 'engine: checking…'
    : state.engine === 'disabled' ? 'engine off — saves are unvalidated'
      : state.engine === 'missing' ? 'engine not built — saves are refused'
        : state.ok && state.counts ? `engine OK · ${state.counts.files} files · ${state.counts.services} services · ${state.counts.types} types`
          : 'engine rejects the packs on disk';
  engine.textContent = text;
  engine.className = !state ? 'pill' : state.ok ? 'pill good' : state.engine === 'available' || state.engine === 'error' ? 'pill bad' : 'pill warn';
  engine.title = state?.output || 'Result of `graphsim validate` on the packs on disk';

  const routes = [...model.resources.values()].filter(res => !res.service.pseudo).length;
  const count = (id, n, word) => h('span', { dataset: { count: id, n } }, plural(n, word));
  fill(status,
    h('span', { class: 'counts' }, count('files', model.files.size, 'file'), count('services', model.services.size, 'service'), count('routes', routes, 'route'),
      count('programs', model.programs.size, 'program'), count('types', model.types.size, 'type'), count('permissions', model.permissions.size, 'permission set'),
      count('fragments', model.fragments.size, 'fragment'), count('lists', model.lists.size, 'step list')),
    h('button', { class: 'link diag', type: 'button', onClick: () => nav({ view: 'problems' }) },
      h('span', { class: by('error') ? 'sev error' : 'sev' }, plural(by('error'), 'error')), h('span', { class: by('warning') ? 'sev warning' : 'sev' }, plural(by('warning'), 'warning')),
      h('span', { class: 'sev hint' }, plural(by('hint'), 'hint'))),
    h('span', { class: 'packs', title: info.packs }, info.readOnly ? 'read-only · ' : '', info.packs));
}

// --- command palette ------------------------------------------------------------------------------------------------

let entries = [], entriesRev = -1, hits = [], active = 0;

function index() {
  if (entriesRev !== store.rev) {
    entries = searchIndex(store.model).map(entry => ({ ...entry, lname: entry.name.toLowerCase(), ldetail: entry.detail.toLowerCase(), ltext: entry.text.toLowerCase() }));
    entriesRev = store.rev;
  }
  return entries;
}

function search() {
  const terms = paletteInput.value.toLowerCase().split(/\s+/).filter(Boolean);
  const rank = entry => {
    if (!terms.every(term => entry.lname.includes(term) || entry.ldetail.includes(term) || entry.ltext.includes(term))) return -1;
    const [term] = terms;
    return entry.lname === term ? 0 : entry.lname.startsWith(term) ? 1 : entry.lname.includes(term) ? 2 : entry.ldetail.includes(term) ? 3 : 4;
  };
  hits = terms.length ? index().map(entry => ({ entry, rank: rank(entry) })).filter(hit => hit.rank >= 0)
    .sort((a, b) => a.rank - b.rank || a.entry.name.length - b.entry.name.length).slice(0, MAX_HITS) : [];
  active = 0;
  paintHits(terms[0]);
}

function snippet(entry, term) {
  const at = entry.ltext.indexOf(term);
  if (at < 0) return entry.detail;
  const from = Math.max(entry.text.lastIndexOf('\n', at) + 1, at - 40);
  return `${entry.detail} — ${entry.text.slice(from, from + 110).split('\n')[0].trim()}`;
}

function paintHits(term) {
  fill(paletteList, hits.map((hit, i) => h('li', { class: i === active ? 'on' : null, role: 'option', ariaSelected: i === active, onMousedown: event => { event.preventDefault(); openHit(i); } },
    glyph(hit.entry.kind), h('span', { class: 'hit-name' }, hit.entry.name), h('span', { class: 'hit-detail' }, hit.rank === 4 ? snippet(hit.entry, term) : hit.entry.detail))),
  paletteInput.value.trim() && !hits.length ? h('li', { class: 'none' }, 'Nothing matches.') : null);
  paletteList.querySelector('.on')?.scrollIntoView({ block: 'nearest' });
}

function openHit(i) {
  const hit = hits[i];
  if (!hit) return;
  closePalette();
  nav(hit.entry.nav);
}

function openPalette() {
  palette.hidden = false;
  paletteInput.value = '';
  search();
  paletteInput.focus();
}

function closePalette() { palette.hidden = true; }

paletteInput.addEventListener('keydown', event => {
  if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
    if (hits.length) active = (active + (event.key === 'ArrowDown' ? 1 : hits.length - 1)) % hits.length;
    paintHits(paletteInput.value.toLowerCase().split(/\s+/).filter(Boolean)[0]);
  } else if (event.key === 'Enter') openHit(active);
  else return;
  event.preventDefault();
});

// --- keyboard and window --------------------------------------------------------------------------------------------

document.addEventListener('keydown', event => {
  const typing = /^(INPUT|TEXTAREA|SELECT)$/.test(event.target.tagName);
  const mod = event.ctrlKey || event.metaKey;
  if (mod && event.key.toLowerCase() === 'k') openPalette();
  else if (mod && event.key.toLowerCase() === 's') nav({ view: 'changes' });
  else if (mod && event.key.toLowerCase() === 'z' && !typing && !event.shiftKey) undoLast();
  else if (event.key === 'Escape' && !palette.hidden) closePalette();
  else if (event.altKey && !mod && /^[1-9]$/.test(event.key) && VIEWS[event.key - 1]) nav({ view: VIEWS[event.key - 1].id, id: stateOf(VIEWS[event.key - 1].id).last ?? '' });
  else if (event.key === '/' && !typing && !mod) (side.hidden ? main : side).querySelector('.filter')?.focus();
  else return;
  event.preventDefault();
});

window.addEventListener('popstate', () => { route = parseHash(); render(); });
window.addEventListener('beforeunload', event => { if (dirtyFiles().length) event.preventDefault(); });
let resizeTimer = 0;
window.addEventListener('resize', () => { clearTimeout(resizeTimer); resizeTimer = setTimeout(() => { if (route.view === 'map') render(); }, 150); });

document.getElementById('app').replaceChildren(
  h('header', { class: 'top' },
    h('span', { class: 'brand' }, h('b', null, 'Pack Studio'), h('small', null, 'GraphSimulator')), tabs,
    h('button', { class: 'search', type: 'button', onClick: openPalette, title: 'Search everything (Ctrl+K)' }, 'Search', h('kbd', null, 'Ctrl K')),
    h('span', { class: 'grow' }), engine, undoButton, saveButton),
  h('div', { class: 'work' }, side, main, insp), status, palette, toasts, names.type, names.permission);

subscribe(render);
try {
  await load();
  route = parseHash();
  render();
  recheck();
} catch (error) {
  fill(main, h('div', { class: 'fatal' }, h('h2', null, 'Pack Studio could not load the packs'), h('p', null, error.message)));
}
