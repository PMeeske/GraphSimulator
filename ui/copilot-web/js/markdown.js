// A small Markdown renderer for agent replies. It builds DOM nodes directly (no innerHTML), so whatever an agent or a
// note says can only ever become text. Supported: paragraphs, # headings, - and 1. lists, ``` code blocks, **bold**,
// *italic*, `code`, [text](https://link).
import { h } from './dom.js';

const INLINE = /(\*\*([^*]+)\*\*)|(`([^`]+)`)|(\[([^\]]+)\]\(([^)\s]+)\))|(\*([^*\s][^*]*)\*)/g;

function safeHref(raw) {
  try {
    const url = new URL(raw);
    return ['http:', 'https:', 'mailto:'].includes(url.protocol) ? url.href : null;
  } catch {
    return null;
  }
}

function inline(text) {
  const out = [];
  let last = 0;
  for (const match of text.matchAll(INLINE)) {
    if (match.index > last) out.push(text.slice(last, match.index));
    if (match[1]) out.push(h('strong', {}, match[2]));
    else if (match[3]) out.push(h('code', {}, match[4]));
    else if (match[5]) {
      const href = safeHref(match[7]);
      out.push(href ? h('a', { href, target: '_blank', rel: 'noopener noreferrer' }, match[6]) : match[0]);
    } else if (match[8]) out.push(h('em', {}, match[9]));
    last = match.index + match[0].length;
  }
  if (last < text.length) out.push(text.slice(last));
  return out;
}

export function renderMarkdown(source) {
  const root = h('div', { class: 'md' });
  const lines = String(source || '').replace(/\r\n/g, '\n').split('\n');
  let paragraph = [];
  let list = null;
  const flush = () => {
    if (paragraph.length) {
      const p = h('p', {});
      paragraph.forEach((line, index) => {
        if (index) p.append(h('br', {}));
        p.append(...inline(line));
      });
      root.append(p);
      paragraph = [];
    }
    list = null;
  };
  for (let i = 0; i < lines.length; i += 1) {
    const line = lines[i];
    if (line.startsWith('```')) {
      flush();
      const code = [];
      for (i += 1; i < lines.length && !lines[i].startsWith('```'); i += 1) code.push(lines[i]);
      root.append(h('pre', {}, h('code', {}, code.join('\n'))));
      continue;
    }
    const heading = /^(#{1,4})\s+(.*)$/.exec(line);
    const bullet = /^\s*[-*]\s+(.*)$/.exec(line);
    const numbered = /^\s*\d+[.)]\s+(.*)$/.exec(line);
    if (heading) {
      flush();
      root.append(h(`h${Math.min(heading[1].length + 2, 6)}`, {}, ...inline(heading[2])));
    } else if (bullet || numbered) {
      const tag = bullet ? 'ul' : 'ol';
      if (paragraph.length) {
        const keep = list;
        flush();
        list = keep;
      }
      if (!list || list.tagName.toLowerCase() !== tag || list.parentNode !== root || root.lastChild !== list) {
        list = h(tag, {});
        root.append(list);
      }
      list.append(h('li', {}, ...inline((bullet || numbered)[1])));
    } else if (!line.trim()) {
      flush();
    } else {
      if (list) list = null;
      paragraph.push(line);
    }
  }
  flush();
  return root;
}
