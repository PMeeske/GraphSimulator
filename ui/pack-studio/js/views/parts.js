// Small pieces shared by the views: kind glyphs, the filterable sidebar list and badges for auth posture.
import { filterBox, h } from '../dom.js';

const LETTERS = {
  collection: 'C', singleton: 'S', alias: 'A', view: 'V', action: '!', function: 'ƒ', media: 'M', namespace: '/',
  program: 'P', hook: 'H', guard: 'G', tool: 'T', operation: 'O', agent: '@', seed: '+', service: '◆', type: 'τ', permission: '§', file: '▤',
};

export const letter = kind => LETTERS[kind] ?? '?';
export const glyph = kind => h('span', { class: `glyph k-${kind}`, title: kind }, letter(kind));

export const AUTH_MARK = { token: '●', tokenless: '○', anonymous: '◌' };

export function applyFilter(list, text) {
  const needle = text.trim().toLowerCase();
  for (const row of list.querySelectorAll('[data-ft]')) row.hidden = needle !== '' && !row.dataset.ft.includes(needle);
  for (const group of list.querySelectorAll('details.group')) {
    const any = group.querySelector('[data-ft]:not([hidden])');
    group.hidden = !any;
    if (needle && any) group.open = true;
  }
}

/**
 * Filter box plus list for the sidebar.
 * groups: [{ title, open, rows: [{ kind, label, detail, nav, selected, mark }] }]; a group without title is flat.
 * Arrow keys move between the visible rows.
 */
export function sideList(ctx, placeholder, groups) {
  const row = item => h('button', {
    class: item.selected ? 'row on' : 'row', type: 'button', title: item.detail || null,
    dataset: { ft: `${item.label} ${item.detail ?? ''}`.toLowerCase(), ...(item.selected ? { selected: '1' } : {}) },
    onClick: () => ctx.nav(item.nav),
  }, glyph(item.kind), h('span', { class: 'row-label' }, item.label), item.detail ? h('span', { class: 'row-detail' }, item.detail) : null, item.mark ?? null);
  const list = h('div', {
    class: 'list',
    onKeydown: event => {
      if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
      const rows = [...list.querySelectorAll('.row:not([hidden])')].filter(el => el.offsetParent);
      const next = rows[rows.indexOf(document.activeElement) + (event.key === 'ArrowDown' ? 1 : -1)];
      if (next) { next.focus(); event.preventDefault(); }
    },
  }, groups.map(group => (group.title
    ? h('details', { class: 'group', open: group.open || group.rows.some(item => item.selected) }, h('summary', null, group.title, h('span', { class: 'count' }, group.rows.length)), group.rows.map(row))
    : group.rows.map(row))));
  if (ctx.state.filter) applyFilter(list, ctx.state.filter);
  return [filterBox(placeholder, ctx.state.filter ?? '', text => { ctx.state.filter = text; applyFilter(list, text); }), list];
}
