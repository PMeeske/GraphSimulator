// Editing widgets shared by the views: structured fields, the generic key tree, the node YAML editor, source links
// and where-used lists. Every commit goes through ctx.act, which reports refusals and ignores stale handlers.
import { h, link, section } from './dom.js';
import { codeEditor } from './editor.js';
import * as edits from './edits.js';
import { locate } from './model.js';
import { store } from './store.js';
import { applySplice, coerce, nodeSource, nodeSourceSplice, parse } from './yamlsrc.js';

const clip = (text, max = 110) => (text.length > max ? text.slice(0, max - 1) + '…' : text);
const option = (value, text) => h('option', { value }, text);
const pathKey = m => m.path().join('/');

function origin(m) {
  if (m?.via) return h('span', { class: 'origin', title: `Comes from fragment '${m.via}'; editing it changes every resource that uses the fragment.` }, `⧉ ${m.via}`);
  return null;
}

/**
 * One structured field for `path` below the mapping `root`.
 * spec: { label, type: text | number | bool | enum | list | type | permission, options: [..], hint }
 * Emptying a field removes the key (the engine default applies again); filling an absent one adds the key.
 */
export function field(ctx, root, path, spec = {}) {
  const m = root.get(...path);
  const type = spec.type ?? 'text';
  const props = { dataset: { fk: `f:${pathKey(root)}:${path.join('/')}` } };
  const commit = value => ctx.act(() => {
    if (value === undefined) { if (m) edits.removeKey(m); return; }
    if (Array.isArray(value)) { if (m) edits.setList(m, value); else edits.addPath(root, path, edits.flowList(value), spec.home); return; }
    if (m) { if (m.value !== value) edits.setScalar(m, value); } else edits.addPath(root, path, edits.flowScalar(value), spec.home);
  });
  let control;
  if (m && m.kind !== (type === 'list' ? 'seq' : 'scalar')) {
    control = h('button', { class: 'field-note', type: 'button', onClick: () => ctx.target(m) }, `${m.kind === 'seq' ? 'list' : m.kind === 'map' ? 'mapping' : 'scalar'} — edit as YAML`);
  } else if (type === 'bool' || type === 'enum') {
    const choices = type === 'bool' ? ['true', 'false'] : spec.options;
    const current = m ? String(m.value) : '';
    control = h('select', { ...props, onChange: event => commit(event.target.value === '' ? undefined : type === 'bool' ? event.target.value === 'true' : event.target.value) },
      option('', spec.hint ? `default (${spec.hint})` : 'default'), [...new Set([...choices, ...(current ? [current] : [])])].map(choice => option(choice, choice)));
    control.value = current;
  } else if (type === 'list') {
    control = h('input', { ...props, type: 'text', spellcheck: false, value: m ? m.list().join(', ') : '', placeholder: spec.hint ?? 'comma separated',
      onChange: event => { const values = event.target.value.split(',').map(v => v.trim()).filter(Boolean); commit(values.length ? values : undefined); } });
  } else {
    control = h('input', { ...props, type: 'text', spellcheck: false, list: type === 'type' || type === 'permission' ? `names-${type}` : null,
      value: m ? String(m.value ?? '') : '', placeholder: spec.hint ?? '',
      onChange: event => {
        const text = event.target.value.trim();
        if (text === '') return commit(undefined);
        if (type !== 'number') return commit(m && typeof m.value !== 'string' ? coerce(text) : text);
        if (!Number.isFinite(Number(text))) return ctx.act(() => { throw new Error(`'${text}' is not a number.`); });
        return commit(Number(text));
      } });
  }
  return h('label', { class: m ? 'field' : 'field unset' }, h('span', { class: 'field-label' }, spec.label ?? path.join('.')), control, origin(m));
}

/** A titled group of fields: specs are [path, spec] pairs. */
export const fields = (ctx, title, root, specs) => section(title, h('div', { class: 'fields' }, specs.map(([path, spec]) => field(ctx, root, path, spec))));

function scalarControl(ctx, m) {
  const value = m.value;
  const props = { dataset: { fk: `t:${pathKey(m)}` } };
  if (typeof value === 'boolean') {
    const select = h('select', { ...props, class: 'tree-val', onChange: event => ctx.act(() => edits.setScalar(m, event.target.value === 'true')) }, option('true', 'true'), option('false', 'false'));
    select.value = String(value);
    return select;
  }
  if (typeof value === 'string' && (value.includes('\n') || value.length > 140)) {
    return h('button', { class: 'tree-long', type: 'button', title: 'Edit as YAML', onClick: () => ctx.target(m) }, clip(value.replace(/\s+/g, ' ')));
  }
  return h('input', { ...props, class: typeof value === 'string' ? 'tree-val' : 'tree-val typed', type: 'text', spellcheck: false, value: value === null ? '' : String(value),
    placeholder: value === null ? 'null' : '', onChange: event => ctx.act(() => edits.setScalar(m, typeof value === 'string' ? event.target.value : coerce(event.target.value.trim()))) });
}

/**
 * Any model node as a collapsible key tree with editable scalars; unknown keys show up here like known ones.
 * Children render when first opened; open/closed state lives in ctx.state.tree so it survives re-rendering.
 */
export function nodeTree(ctx, m, openDepth = 1) {
  const open = (ctx.state.tree ??= new Map());
  const rows = m.kind === 'map' ? [...m.entries] : m.items.map((item, i) => [`[${i}]`, item]);
  return h('div', { class: 'tree' }, rows.map(([key, child]) => {
    const label = h('span', { class: 'tree-key' }, key);
    if (child.kind === 'scalar') return h('div', { class: 'tree-row' }, label, scalarControl(ctx, child), origin(child));
    const id = pathKey(child);
    const body = h('div', { class: 'tree-kids' });
    const grow = () => { if (!body.firstChild) body.append(nodeTree(ctx, child, openDepth - 1)); };
    const details = h('details', { open: open.get(id) ?? openDepth > 0, onToggle: () => { open.set(id, details.open); if (details.open) grow(); } },
      h('summary', null, label, h('span', { class: 'tree-count' }, child.kind === 'map' ? `{${child.entries.size}}` : `[${child.items.length}]`), origin(child),
        h('button', { class: 'mini', type: 'button', title: 'Edit this node as YAML', onClick: event => { event.preventDefault(); ctx.target(child); } }, 'yaml')),
      body);
    if (details.open) grow();
    return details;
  }));
}

/** Links to every source location of a node: `file:line`, opening the file view there. */
export function sourceLinks(ctx, m) {
  const seen = new Set();
  return h('span', { class: 'sources' }, m.srcs.map(src => {
    const at = locate({ files: ctx.model.files }, { src });
    const text = `${at.file}:${at.line}`;
    if (seen.has(text)) return null;
    seen.add(text);
    return link(text, () => ctx.nav({ view: 'files', id: at.file, line: at.line }), 'Open in the file editor');
  }));
}

/**
 * The YAML of one node, editable in place. `m` is the node to edit (a sub-node picked with ctx.target wins).
 * A node merged from several files is edited one file at a time.
 */
export function yamlSection(ctx, m, programs) {
  const sources = m.srcs.filter((src, i, all) => all.findIndex(other => other.file === src.file && other.pair === src.pair && other.node === src.node) === i);
  const chosen = ctx.state.src?.node === pathKey(m) ? sources.find(src => src.file === ctx.state.src.file) : null;
  const src = chosen ?? sources[sources.length - 1];
  const fileText = store.files.get(src.file).text;
  const source = nodeSource(fileText, src);
  const status = h('span', { class: 'yaml-status' });
  const check = text => {
    const { doc } = parse(applySplice(fileText, nodeSourceSplice(fileText, src, text)));
    const issue = doc.errors[0];
    status.textContent = issue ? `line ${issue.linePos?.[0].line ?? '?'}: ${issue.message.split(' at line ')[0]}` : text === source.text ? '' : 'modified — Ctrl+Enter applies';
    status.classList.toggle('bad', Boolean(issue));
  };
  const apply = text => ctx.act(() => edits.setYaml(src, text, `edit ${m.path().join('.')}`));
  const editor = codeEditor({ value: source.text, programs, onApply: apply, onInput: check });
  const el = h('section', { class: 'sect yaml' },
    h('h3', null, 'YAML', h('span', { class: 'crumbs' }, m.path().join(' › '))),
    h('div', { class: 'yaml-bar' },
      sources.length > 1
        ? h('select', { title: 'This node is merged from several files; pick the part to edit', onChange: event => { ctx.state.src = { node: pathKey(m), file: event.target.value }; ctx.refresh(); } },
          sources.map(s => h('option', { value: s.file, selected: s === src }, s.file)))
        : null,
      sourceLinks(ctx, { srcs: [src] }), origin(m), status,
      h('button', { type: 'button', onClick: () => apply(editor.value()) }, 'Apply')),
    editor.el);
  // Line of a source offset inside the edited text (1-based), for views that point at a step.
  const lineOf = offset => store.files.get(src.file).lineCounter.linePos(offset).line;
  el.reveal = node => { if (node?.range && node.range[0] >= source.start && node.range[0] <= source.end) editor.revealLine(lineOf(node.range[0]) - lineOf(source.start) + 1); };
  return el;
}

/** The node the YAML editor shows: the sub-node picked with ctx.target, else the entity itself. */
export const targetOf = (ctx, entity) => (ctx.state.target && ctx.model.root.get(...ctx.state.target)) || entity;

const refNav = ref => (ref.res ? { view: 'routes', id: ref.res.id } : ref.list ? { view: 'logic', id: ref.list.id } : { view: 'types', id: ref.name });

/** Where-used list for a type, permission set, fragment or program. */
export function usedBy(ctx, title, refs = []) {
  return section(`${title} (${refs.length})`, refs.length
    ? h('ul', { class: 'refs' }, refs.map(ref => h('li', null, link(ref.label, () => ctx.nav(refNav(ref))))))
    : h('p', { class: 'none' }, 'No references in the packs.'));
}
