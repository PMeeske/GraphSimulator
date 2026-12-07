// Tiny DOM helpers. Untrusted strings only ever become text nodes or attribute values; nothing uses innerHTML.

export function h(tag, props, ...children) {
  const el = document.createElement(tag);
  for (const [key, value] of Object.entries(props || {})) {
    if (value === undefined || value === null || value === false) continue;
    if (key === 'class') el.className = value;
    else if (key === 'text') el.textContent = value;
    else if (key === 'dataset') Object.assign(el.dataset, value);
    // CSSOM only: the CSP forbids inline style attributes.
    else if (key === 'style') for (const [prop, v] of Object.entries(value)) el.style.setProperty(prop, v);
    else if (key.startsWith('on') && typeof value === 'function') el.addEventListener(key.slice(2), value);
    else el.setAttribute(key, value === true ? '' : String(value));
  }
  append(el, children);
  return el;
}

function append(el, children) {
  for (const child of children.flat(Infinity)) {
    if (child === undefined || child === null || child === false) continue;
    el.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
}

/** replaceChildren() that skips null/undefined/false. */
export function fill(el, ...children) {
  el.replaceChildren();
  append(el, children);
  return el;
}

const ICONS = {
  send: 'M2 21l21-9L2 3v7l15 2-15 2v7z',
  plus: 'M11 4h2v7h7v2h-7v7h-2v-7H4v-2h7z',
  tool: 'M21 6.5a5.5 5.5 0 0 1-7.6 5.1L6 19l-2-2 7.4-7.4A5.5 5.5 0 0 1 17.5 2l-3 3 1.5 3 3 1.5 3-3z',
  link: 'M10.6 13.4a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1.2 1.2 1.4 1.4 1.2-1.2a2 2 0 1 1 2.9 2.9l-3 3a2 2 0 0 1-2.9 0l-1.4 1.4zm2.8-2.8a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1.2-1.2-1.4-1.4-1.2 1.2a2 2 0 1 1-2.9-2.9l3-3a2 2 0 0 1 2.9 0l1.4-1.4z',
  refresh: 'M17.7 6.3A8 8 0 1 0 20 12h-2a6 6 0 1 1-1.8-4.3L13 11h7V4l-2.3 2.3z',
};

export function icon(name) {
  const ns = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(ns, 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  svg.classList.add('icon');
  const path = document.createElementNS(ns, 'path');
  path.setAttribute('d', ICONS[name] || '');
  svg.append(path);
  return svg;
}

export function initials(name) {
  const parts = String(name || '?').trim().split(/\s+/).filter(Boolean);
  if (!parts.length) return '?';
  return ((parts[0][0] || '') + (parts.length > 1 ? parts[parts.length - 1][0] : '')).toUpperCase();
}

export function colorFor(key) {
  let hash = 0;
  for (const ch of String(key || '')) hash = (hash * 31 + ch.codePointAt(0)) >>> 0;
  return `hsl(${hash % 360} 42% 40%)`;
}

/** A person (round) or an agent (square). An agent's own icon (iconbase64 of the bot, PNG) is used when it has one. */
export function avatar(entity, { size = 32, square = false, image = null } = {}) {
  const name = entity?.displayName || entity?.name || '?';
  const el = h('span', { class: `avatar${square ? ' square' : ''}`, style: { '--size': `${size}px` }, title: name });
  if (image && /^[A-Za-z0-9+/=]+$/.test(image)) {
    el.append(h('img', { src: `data:image/png;base64,${image}`, alt: '' }));
  } else {
    el.style.setProperty('background', colorFor(entity?.id || name));
    el.append(initials(name));
  }
  return el;
}

export function formatTime(date) {
  return new Intl.DateTimeFormat(undefined, { hour: '2-digit', minute: '2-digit' }).format(date);
}
