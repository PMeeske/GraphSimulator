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

/** replaceChildren() that skips null/undefined/false (replaceChildren(null) would insert the text "null"). */
export function fill(el, ...children) {
  el.replaceChildren();
  append(el, children);
  return el;
}

export function svgIcon(name) {
  const paths = {
    chat: 'M4 4h16v11H8l-4 4V4zm2 2v8.2L7.2 13H18V6H6z',
    teams: 'M9 7a3 3 0 1 1 0-6 3 3 0 0 1 0 6zm7 1a2.5 2.5 0 1 1 0-5 2.5 2.5 0 0 1 0 5zM3 10h12v6a6 6 0 0 1-12 0v-6zm14 1h4v4a4 4 0 0 1-4.6 4A7.9 7.9 0 0 0 17 16v-5z',
    compose: 'M3 17.2V21h3.8l11-11-3.8-3.8-11 11zM20.7 7a1 1 0 0 0 0-1.4l-2.3-2.3a1 1 0 0 0-1.4 0l-1.8 1.8 3.8 3.8L20.7 7z',
    send: 'M2 21l21-9L2 3v7l15 2-15 2v7z',
    reply: 'M10 9V5l-7 7 7 7v-4.1c5 0 8.5 1.6 11 5.1-1-5-4-10-11-11z',
    close: 'M6 6l12 12M18 6L6 18',
  };
  const ns = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(ns, 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  svg.classList.add('icon');
  const path = document.createElementNS(ns, 'path');
  path.setAttribute('d', paths[name] || '');
  if (name === 'close') {
    path.setAttribute('stroke', 'currentColor');
    path.setAttribute('stroke-width', '2');
    path.setAttribute('fill', 'none');
  }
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
  return `hsl(${hash % 360} 45% 42%)`;
}

const PRESENCE_CLASS = {
  Available: 'available', AvailableIdle: 'available', Busy: 'busy', BusyIdle: 'busy', DoNotDisturb: 'dnd',
  Away: 'away', BeRightBack: 'away', Offline: 'offline', PresenceUnknown: 'unknown',
};

export const PRESENCE_LABEL = {
  Available: 'Available', AvailableIdle: 'Available', Busy: 'Busy', BusyIdle: 'Busy', DoNotDisturb: 'Do not disturb',
  Away: 'Away', BeRightBack: 'Be right back', Offline: 'Offline', PresenceUnknown: 'Status unknown',
};

export function presenceDot(userId, availability) {
  const dot = h('span', { class: 'presence', dataset: { user: userId || '' } });
  setPresenceClass(dot, availability);
  return dot;
}

export function setPresenceClass(dot, availability) {
  dot.className = `presence ${PRESENCE_CLASS[availability] || 'unknown'}`;
  dot.title = PRESENCE_LABEL[availability] || 'Status unknown';
}

export function avatar(user, options = {}) {
  const { size = 32, square = false } = options;
  const name = user?.displayName || user?.name || '?';
  const el = h('span', {
    class: `avatar${square ? ' square' : ''}`,
    style: { '--size': `${size}px`, background: colorFor(user?.id || name) },
    title: name,
    'aria-hidden': 'true',
  }, initials(name));
  // Pass `presence` (even undefined = not known yet) to get a dot that refreshPresenceDots() keeps current.
  if (Object.hasOwn(options, 'presence') && user?.id) el.append(presenceDot(user.id, options.presence));
  return el;
}

export function parseTime(iso) {
  const t = Date.parse(iso || '');
  return Number.isNaN(t) ? 0 : t;
}

export function formatTime(iso) {
  const t = parseTime(iso);
  if (!t) return '';
  const date = new Date(t);
  const now = new Date();
  if (date.toDateString() === now.toDateString()) {
    return date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  }
  if (now - date < 6 * 864e5) return date.toLocaleDateString([], { weekday: 'short' });
  return date.toLocaleDateString([], { month: 'numeric', day: 'numeric' });
}

export function formatFull(iso) {
  const t = parseTime(iso);
  return t ? new Date(t).toLocaleString() : '';
}

/**
 * Keyed list update: reuses children whose signature is unchanged, re-renders changed ones (render may update and
 * return the old element to keep nested state such as an open reply box), removes stale ones, keeps order.
 */
export function reconcile(container, items, keyOf, sigOf, render) {
  const existing = new Map();
  for (const el of [...container.children]) {
    if (el.dataset.key) existing.set(el.dataset.key, el);
    else el.remove();
  }
  const keep = new Set();
  items.forEach((item, index) => {
    const key = keyOf(item);
    const sig = sigOf(item);
    let el = existing.get(key);
    if (!el || el.dataset.sig !== sig) {
      const fresh = render(item, el);
      fresh.dataset.key = key;
      fresh.dataset.sig = sig;
      if (el && el !== fresh) el.replaceWith(fresh);
      el = fresh;
    }
    keep.add(key);
    const at = container.children[index];
    if (at !== el) container.insertBefore(el, at || null);
  });
  for (const [key, el] of existing) if (!keep.has(key)) el.remove();
}
