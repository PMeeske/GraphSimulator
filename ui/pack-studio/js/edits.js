// Edits addressed by model node. Each one becomes a source splice in the file the node came from; an edit that would
// add a YAML syntax error is refused, so structured editing can never leave a file unparseable.
import { isMap } from '../vendor/yaml/browser/index.js';
import { edit, store } from './store.js';
import * as Y from './yamlsrc.js';

function commit(file, splice, label) {
  const current = store.files.get(file);
  const text = Y.applySplice(current.text, splice);
  const parsed = Y.parse(text);
  if (parsed.doc.errors.length > current.doc.errors.length) {
    const issue = parsed.doc.errors[0];
    throw new Error(`Not applied, the result is not valid YAML: ${issue.message.split('\n')[0]}`);
  }
  return edit(file, text, label, parsed);
}

const textOf = src => store.files.get(src.file).text;
const name = m => m.path().join('.');

/** The source mapping of `m` that new keys go to: the file that declares `homeKey`, else the last one holding a mapping. */
function mapSource(m, homeKey) {
  const maps = m.srcs.filter(s => isMap(s.node));
  const src = maps.find(s => homeKey && s.node.has(homeKey)) ?? maps[maps.length - 1];
  if (!src) throw new Error('This is not a mapping in the source; edit the YAML instead.');
  return src;
}

export const flowScalar = value => Y.formatScalar(value, typeof value === 'string' ? 'PLAIN' : null, { flow: true });
export const flowList = values => '[' + values.map(value => flowScalar(Y.coerce(value))).join(', ') + ']';

export function setScalar(m, value) {
  return commit(m.src.file, Y.scalarSplice(textOf(m.src), m.src, value), `set ${name(m)}`);
}

export function setList(m, values) {
  return commit(m.src.file, Y.listSplice(textOf(m.src), m.src, values), `set ${name(m)}`);
}

/**
 * Adds `path` (one or more keys) below the mapping `m`; missing intermediate mappings are created inline. The key goes
 * below `homeKey` in the file that declares it (e.g. a service's `hosts`), else to the end of the last source mapping.
 */
export function addPath(m, path, valueText, homeKey) {
  let parent = m, at = 0;
  while (at < path.length - 1 && parent.get(path[at])) parent = parent.get(path[at++]);
  if (parent.kind !== 'map') throw new Error(`'${name(parent)}' is not a mapping; edit the YAML instead.`);
  const nested = path.slice(at + 1).reduceRight((inner, key) => `{ ${flowScalar(key)}: ${inner} }`, valueText);
  const src = mapSource(parent, parent === m ? homeKey : null);
  const after = parent === m && homeKey ? src.node.items.find(pair => Y.keyText(pair.key) === homeKey) : undefined;
  return commit(src.file, Y.insertKeySplice(textOf(src), src, path[at], nested, after), `add ${[...parent.path(), ...path.slice(at)].join('.')}`);
}

export function removeKey(m) {
  const { file, pair } = m.src;
  const owner = m.parent?.srcs.find(s => s.file === file && isMap(s.node) && s.node.items.includes(pair));
  if (!owner) throw new Error('This key cannot be removed here; edit the YAML instead.');
  return commit(file, Y.deleteKeySplice(textOf(owner), owner, pair), `remove ${name(m)}`);
}

/** Replaces the source of one node (as shown by nodeSource) with edited text. */
export function setYaml(src, edited, label) {
  return commit(src.file, Y.nodeSourceSplice(textOf(src), src, edited), label);
}
