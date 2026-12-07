// Source-level YAML editing. Document.toString() reflows every pack (flow collections, long strings), so nothing is ever
// re-serialised: each edit is a splice { start, end, text } over the node's source range and every other byte is kept.
import { Document, LineCounter, isMap, isSeq, isScalar, parseDocument } from '../vendor/yaml/browser/index.js';

export function parse(text) {
  const lineCounter = new LineCounter();
  const doc = parseDocument(text, { lineCounter, keepSourceTokens: false });
  return { doc, lineCounter };
}

export const lineStart = (text, pos) => text.lastIndexOf('\n', pos - 1) + 1;
export const lineEnd = (text, pos) => { const i = text.indexOf('\n', pos); return i < 0 ? text.length : i; };
export const colOf = (text, pos) => pos - lineStart(text, pos);

/** End of a node's own source: range[1] without the trailing line break(s) block nodes include. */
export function nodeEnd(text, node) {
  let end = node.range[1];
  if (isScalar(node) && node.type?.startsWith('BLOCK')) return text[end - 1] === '\n' ? end - 1 : end;
  while (end > node.range[0] && /\s/.test(text[end - 1])) end--;
  return end;
}

/** The engine's reading of a plain scalar (YamlLoader.cs): null, bool, long, double or string. */
export function coerce(source) {
  if (/^(|~|null|Null|NULL)$/.test(source)) return null;
  if (/^(true|True|TRUE)$/.test(source)) return true;
  if (/^(false|False|FALSE)$/.test(source)) return false;
  if (/^[-+]?[0-9]+$/.test(source) || /^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$/.test(source)) return Number(source);
  return source;
}

/** The value the engine sees for a scalar node: only plain scalars are typed, quoted and block scalars are strings. */
export function engineValue(node) {
  if (node == null) return null;
  if (!isScalar(node)) return String(node);
  if (node.type && node.type !== 'PLAIN') return String(node.value ?? '');
  return typeof node.source === 'string' ? coerce(node.source) : node.value;
}

/**
 * YAML text of one scalar, in the given style where the value allows it. `indent` is the column block-scalar lines
 * get; `flow` formats for use inside a flow collection.
 */
export function formatScalar(value, style, { flow = false, indent = 2 } = {}) {
  // A JSON string is a valid one-line double-quoted YAML scalar; the library would break it at every \n instead.
  if (style === 'QUOTE_DOUBLE' && typeof value === 'string') return JSON.stringify(value);
  const doc = new Document(flow ? [value] : { k: value });
  const scalar = flow ? doc.contents.items[0] : doc.contents.items[0].value;
  if (typeof value === 'string' && style) scalar.type = style;
  if (flow) doc.contents.flow = true;
  const out = doc.toString({ lineWidth: 0, flowCollectionPadding: false }).replace(/\n$/, '');
  if (flow) return out.slice(1, -1);
  return out.slice(3).replace(/\n {2}/g, '\n' + ' '.repeat(indent));
}

const flowItem = value => formatScalar(coerce(value) === value ? value : coerce(value), 'PLAIN', { flow: true });

/** Splice that sets the scalar at `src` ({ node, pair, flow }) to `value`, keeping its quoting style. */
export function scalarSplice(text, src, value) {
  const { node, pair } = src;
  if (node == null) {
    if (!pair) throw new Error('Nothing to replace here; edit the YAML instead.');
    const colon = text.indexOf(':', pair.key.range[1]);
    return { start: colon + 1, end: colon + 1, text: ' ' + formatScalar(value, null, { flow: src.flow }) };
  }
  if (!isScalar(node)) throw new Error('This value is not a scalar; edit the YAML instead.');
  const anchor = pair ? pair.key.range[0] : lineStart(text, node.range[0]) + /^ */.exec(text.slice(lineStart(text, node.range[0])))[0].length;
  const style = typeof value === 'string' ? node.type : null;
  const formatted = formatScalar(value, style, { flow: src.flow, indent: colOf(text, anchor) + 2 });
  // An empty value (`key:`) sits right behind the colon and needs the separating space.
  return { start: node.range[0], end: nodeEnd(text, node), text: (text[node.range[0] - 1] === ':' ? ' ' : '') + formatted };
}

/** Splice that rewrites a list of scalars, reusing the source text of every item that is kept. */
export function listSplice(text, src, values) {
  const { node } = src;
  if (!isSeq(node)) throw new Error('This value is not a list; edit the YAML instead.');
  if (node.items.some(item => !isScalar(item))) throw new Error('This list holds objects; edit the YAML instead.');
  const flow = src.flow || node.flow === true;
  if (!flow && (node.comment || node.items.some(item => item.comment || item.commentBefore))) {
    throw new Error('This list carries comments; edit the YAML instead so they are kept.');
  }
  const originals = node.items.map(item => ({ value: String(engineValue(item)), source: text.slice(item.range[0], nodeEnd(text, item)), used: false }));
  const items = values.map(value => {
    const kept = originals.find(o => !o.used && o.value === value);
    if (kept) { kept.used = true; return kept.source; }
    return flow ? flowItem(value) : formatScalar(coerce(value), 'PLAIN');
  });
  if (flow) return { start: node.range[0], end: nodeEnd(text, node), text: '[' + items.join(', ') + ']' };
  if (items.length === 0) throw new Error('A block list cannot be emptied here; edit the YAML instead.');
  const pad = ' '.repeat(colOf(text, node.range[0]));
  return { start: node.range[0], end: nodeEnd(text, node), text: items.map((item, i) => (i ? pad : '') + '- ' + item).join('\n') };
}

/** Splice that adds `key: valueText` to a map in the map's own (block or flow) style: below the pair `after`, else last. */
export function insertKeySplice(text, src, key, valueText, after) {
  const { node } = src;
  if (!isMap(node)) throw new Error('Only a mapping can take a new key; edit the YAML instead.');
  const entry = formatScalar(key, 'PLAIN', { flow: true }) + ': ' + valueText;
  const endOf = pair => (pair.value ? nodeEnd(text, pair.value) : text.indexOf(':', pair.key.range[1]) + 1);
  if (src.flow || node.flow === true) {
    const last = node.items[node.items.length - 1];
    if (!last) return { start: node.range[0] + 1, end: node.range[0] + 1, text: entry };
    return { start: endOf(last), end: endOf(last), text: ', ' + entry };
  }
  if (node.items.length === 0) throw new Error('This mapping is empty; edit the YAML instead.');
  const at = lineEnd(text, Math.max((after ? endOf(after) : nodeEnd(text, node)) - 1, 0));
  return { start: at, end: at, text: '\n' + ' '.repeat(colOf(text, node.items[0].key.range[0])) + entry };
}

/** Splice that removes one `key: value` line group from a block map. */
export function deleteKeySplice(text, src, pair) {
  const { node } = src;
  if (src.flow || node.flow === true) throw new Error('Keys of an inline { } mapping are removed in the YAML editor.');
  if (node.items.length < 2) throw new Error('This is the only key; remove the parent in the YAML editor instead.');
  const start = lineStart(text, pair.key.range[0]);
  if (text.slice(start, pair.key.range[0]).trim()) throw new Error('This key shares its line; edit the YAML instead.');
  const valueEnd = pair.value ? nodeEnd(text, pair.value) : text.indexOf(':', pair.key.range[1]) + 1;
  const end = lineEnd(text, valueEnd);
  return { start, end: Math.min(end + 1, text.length), text: '' };
}

/** A node with its key (or list dash position), de-indented for editing: { start, end, indent, text }. */
export function nodeSource(text, src) {
  const { node, pair } = src;
  const start = pair ? pair.key.range[0] : node.range[0];
  const end = node ? nodeEnd(text, node) : text.indexOf(':', pair.key.range[1]) + 1;
  const indent = colOf(text, start);
  const strip = new RegExp(`^ {0,${indent}}`);
  const lines = text.slice(start, end).split('\n');
  return { start, end, indent, text: lines.map((line, i) => (i ? line.replace(strip, '') : line)).join('\n') };
}

/** Splice that puts edited, de-indented node text back at its original indentation. */
export function nodeSourceSplice(text, src, edited) {
  const { start, end, indent } = nodeSource(text, src);
  const pad = ' '.repeat(indent);
  const lines = edited.replace(/\s+$/, '').split('\n');
  return { start, end, text: lines.map((line, i) => (i && line.trim() ? pad + line : line.trimEnd())).join('\n') };
}

export const applySplice = (text, splice) => text.slice(0, splice.start) + splice.text + text.slice(splice.end);

export const keyText = key => String(isScalar(key) ? key.value : key);

/** Key/index path of a source ({ node, pair }) inside its document, or null when it is not part of it. */
export function astPath(doc, src) {
  const walk = (node, path) => {
    if (isMap(node)) {
      for (const pair of node.items) {
        const here = [...path, keyText(pair.key)];
        if (src.pair ? pair === src.pair : pair.value === src.node) return here;
        const found = walk(pair.value, here);
        if (found) return found;
      }
    } else if (isSeq(node)) {
      for (let i = 0; i < node.items.length; i++) {
        if (!src.pair && node.items[i] === src.node) return [...path, i];
        const found = walk(node.items[i], [...path, i]);
        if (found) return found;
      }
    }
    return null;
  };
  return !src.pair && doc.contents === src.node ? [] : walk(doc.contents, []);
}
