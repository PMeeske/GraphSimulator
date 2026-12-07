// DOM builders. Everything shown comes from YAML text, so nodes are always built with textContent, never innerHTML.

const SVG_NS = 'http://www.w3.org/2000/svg';

function build(el, props, children) {
  for (const [key, value] of Object.entries(props ?? {})) {
    if (value == null) continue;
    if (key === 'class') { if (value) el.setAttribute('class', value); }
    else if (key === 'dataset') Object.assign(el.dataset, value);
    else if (key === 'vars') for (const [name, v] of Object.entries(value)) el.style.setProperty(name, String(v));
    else if (key.startsWith('on')) { if (value) el.addEventListener(key.slice(2).toLowerCase(), value); }
    else if (key !== 'list' && key in el && !(el instanceof SVGElement)) el[key] = value;
    else if (value !== false) el.setAttribute(key, value === true ? '' : String(value));
  }
  for (const child of children.flat(Infinity)) {
    if (child == null || child === false) continue;
    el.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return el;
}

/** h('div', { class, onClick, dataset, vars: { '--depth': 2 } }, ...children) */
export const h = (tag, props, ...children) => build(document.createElement(tag), props, children);
export const s = (tag, props, ...children) => build(document.createElementNS(SVG_NS, tag), props, children);

export function fill(el, ...children) {
  el.replaceChildren(...children.flat(Infinity).filter(c => c != null && c !== false).map(c => (c instanceof Node ? c : document.createTextNode(String(c)))));
  return el;
}

export const badge = (text, kind = '', title = '') => h('span', { class: `badge ${kind}`.trim(), title: title || null }, text);

/** A link-styled button that navigates inside the app. */
export const link = (text, onClick, title = '') => h('button', { class: 'link', type: 'button', onClick, title: title || null }, text);

/** Section with a small caps heading. */
export const section = (title, ...children) => h('section', { class: 'sect' }, h('h3', null, title), ...children);

/** Table from header labels and rows of cells (strings or nodes); `onRow(i)` makes rows selectable. */
export function table(headers, rows, onRow) {
  return h('table', { class: 'grid' },
    h('thead', null, h('tr', null, headers.map(text => h('th', null, text)))),
    h('tbody', null, rows.map((cells, i) => h('tr', onRow ? { class: 'pick', tabIndex: 0, onClick: () => onRow(i), onKeydown: e => { if (e.key === 'Enter') onRow(i); } } : null,
      cells.map(cell => h('td', null, cell))))));
}

/**
 * A long path or dotted name in a table cell: it may break after the given marks, so the table fits its pane.
 * `loose` also lets one long token break, for names without any mark; the column still keeps a readable width.
 */
export function brk(text, marks = '/,', loose = false) {
  const parts = String(text).split(new RegExp(`(?<=[${marks}])`)).map((part, i) => (i ? [h('wbr'), part] : part));
  return loose ? h('span', { class: 'loose' }, parts) : parts;
}

/** The first `keep` items in full and the rest as a count; the whole list is the tooltip. */
export function few(items, keep = 3, marks = '/') {
  const shown = items.slice(0, keep), rest = items.length - shown.length;
  // Each item is one box: a line breaks between items first, and inside an item only when it alone is too long.
  return h('span', { title: rest > 0 ? items.join('\n') : null },
    shown.map((item, i) => h('span', { class: 'item' }, brk(i < shown.length - 1 ? `${item},` : item, marks))),
    rest > 0 && h('span', { class: 'more' }, `+${rest} more`));
}

export const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;

/** Filter box that calls `onInput(text)`; '/' focuses the first one on the page (see main.js). */
export const filterBox = (placeholder, value, onInput) => h('input', {
  class: 'filter', type: 'search', placeholder, value, spellcheck: false, autocomplete: 'off', onInput: e => onInput(e.target.value),
});
