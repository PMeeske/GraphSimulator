// Safe rendering of chatMessage bodies. HTML is parsed into an inert document (DOMParser: no scripts run, no
// resources load), then rebuilt element by element from an allowlist into the live document. No attribute is
// copied except a validated link href; unknown elements are unwrapped (their text kept); dangerous elements are
// dropped with their content. Nothing is ever assigned to innerHTML.

const MAP = {
  b: 'strong', strong: 'strong', i: 'em', em: 'em', u: 'u', s: 's', strike: 's', del: 's', ins: 'u',
  p: 'p', br: 'br', div: 'div', span: 'span', ul: 'ul', ol: 'ol', li: 'li', blockquote: 'blockquote',
  pre: 'pre', code: 'code', hr: 'hr', sub: 'sub', sup: 'sup',
  h1: 'strong', h2: 'strong', h3: 'strong', h4: 'strong', h5: 'strong', h6: 'strong',
  table: 'table', thead: 'thead', tbody: 'tbody', tr: 'tr', td: 'td', th: 'th',
};
const DROP = new Set([
  'script', 'style', 'iframe', 'frame', 'frameset', 'object', 'embed', 'applet', 'param', 'template', 'noscript',
  'svg', 'math', 'video', 'audio', 'source', 'track', 'picture', 'canvas', 'form', 'input', 'button', 'textarea',
  'select', 'option', 'link', 'meta', 'title', 'head', 'base', 'dialog', 'portal', 'slot', 'marquee',
]);
const BLOCK = new Set(['p', 'div', 'br', 'li', 'blockquote', 'pre', 'hr', 'tr', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6']);
const LINK_PROTOCOLS = new Set(['http:', 'https:', 'mailto:']);
const MAX_DEPTH = 24;
const MAX_LENGTH = 100_000;

function parse(content) {
  return new DOMParser().parseFromString(String(content).slice(0, MAX_LENGTH), 'text/html').body;
}

export function safeHref(raw) {
  if (typeof raw !== 'string' || !/^\s*(https?:|mailto:)/i.test(raw)) return null;
  try {
    const url = new URL(raw.trim());
    return LINK_PROTOCOLS.has(url.protocol) ? url.href : null;
  } catch {
    return null;
  }
}

function appendText(target, text) {
  const lines = String(text).split(/\r?\n/);
  lines.forEach((line, i) => {
    if (i) target.append(document.createElement('br'));
    if (line) target.append(document.createTextNode(line));
  });
}

function mentionFor(mentions, node) {
  const id = Number.parseInt(node.getAttribute('id') ?? '', 10);
  return (mentions || []).find((m) => Number(m?.id) === id) || null;
}

function walk(source, target, depth, ctx) {
  for (const node of source.childNodes) {
    if (node.nodeType === Node.TEXT_NODE) {
      target.append(document.createTextNode(node.data));
      continue;
    }
    if (node.nodeType !== Node.ELEMENT_NODE) continue; // comments, processing instructions
    const tag = node.localName.toLowerCase();
    if (DROP.has(tag)) continue;
    if (depth >= MAX_DEPTH) {
      target.append(document.createTextNode(node.textContent || ''));
      continue;
    }
    if (tag === 'at') {
      const span = document.createElement('span');
      span.className = 'mention';
      const mention = mentionFor(ctx.mentions, node);
      const mentionedId = mention?.mentioned?.user?.id;
      if (mentionedId && mentionedId === ctx.meId) span.classList.add('mention-me');
      span.textContent = node.textContent || mention?.mentionText || '';
      target.append(span);
      continue;
    }
    if (tag === 'img' || tag === 'emoji') {
      const alt = node.getAttribute('alt');
      target.append(document.createTextNode(alt || (tag === 'img' ? '[image]' : '')));
      continue;
    }
    if (tag === 'a') {
      const href = safeHref(node.getAttribute('href'));
      if (href) {
        const a = document.createElement('a');
        a.href = href;
        a.target = '_blank';
        a.rel = 'noopener noreferrer nofollow';
        walk(node, a, depth + 1, ctx);
        target.append(a);
      } else {
        walk(node, target, depth + 1, ctx);
      }
      continue;
    }
    const mapped = MAP[tag];
    if (mapped) {
      const el = document.createElement(mapped);
      walk(node, el, depth + 1, ctx);
      target.append(el);
    } else {
      walk(node, target, depth + 1, ctx); // unknown wrapper: keep its (sanitized) content
    }
  }
}

/** Renders a chatMessage body ({contentType, content}) into a DocumentFragment of allowlisted nodes. */
export function renderBody(body, { mentions = [], meId = null } = {}) {
  const fragment = document.createDocumentFragment();
  if (!body || typeof body.content !== 'string' || !body.content) return fragment;
  if (String(body.contentType || 'text').toLowerCase() !== 'html') {
    appendText(fragment, body.content.slice(0, MAX_LENGTH));
    return fragment;
  }
  walk(parse(body.content), fragment, 0, { mentions, meId });
  return fragment;
}

function collectText(node, out, depth) {
  for (const child of node.childNodes) {
    if (child.nodeType === Node.TEXT_NODE) out.push(child.data);
    else if (child.nodeType === Node.ELEMENT_NODE) {
      const tag = child.localName.toLowerCase();
      if (DROP.has(tag) || depth > MAX_DEPTH) continue;
      if (tag === 'img' || tag === 'emoji') out.push(child.getAttribute('alt') || '');
      else collectText(child, out, depth + 1);
      if (BLOCK.has(tag)) out.push(' ');
    }
  }
}

/** Single-line plain text of a body, for chat list previews and notifications. */
export function plainText(body) {
  if (!body || typeof body.content !== 'string') return '';
  if (String(body.contentType || 'text').toLowerCase() !== 'html') return body.content.replace(/\s+/g, ' ').trim();
  const out = [];
  collectText(parse(body.content), out, 0);
  return out.join('').replace(/\s+/g, ' ').trim();
}
