// Files: the raw YAML of a whole pack file with line numbers and diagnostics in the gutter. Unlike the structured
// editors this one accepts text that does not parse, so a broken state shows up in Problems; the server refuses to save it.
import { h, link, plural, section } from '../dom.js';
import { codeEditor } from '../editor.js';
import { edit, isDirty, revert, store } from '../store.js';
import { keyText, parse } from '../yamlsrc.js';
import { sideList } from './parts.js';

const RANK = { error: 0, warning: 1, hint: 2 };
const current = ctx => store.files.get(ctx.route.id) ?? store.files.get(ctx.model.manifest) ?? [...store.files.values()][0];
const problems = file => store.diagnostics.filter(diagnostic => diagnostic.file === file.path);

function side(ctx) {
  const { model } = ctx;
  const selected = current(ctx);
  const row = (path, detail) => {
    const file = store.files.get(path), found = problems(file).filter(diagnostic => diagnostic.severity !== 'hint').length;
    return { kind: 'file', label: path, detail, nav: { view: 'files', id: path }, selected: file === selected,
      mark: [isDirty(file) ? h('span', { class: 'dirty', title: 'Unsaved changes' }, '●') : null, found ? h('span', { class: 'tab-count bad' }, found) : null] };
  };
  return sideList(ctx, 'Filter files', [
    { rows: model.order.map((path, i) => row(path, `#${i + 1}`)) },
    ...(model.orphans.length ? [{ title: 'Not included', open: true, rows: model.orphans.map(path => row(path, '')) }] : []),
  ]);
}

function main(ctx) {
  const file = current(ctx);
  const marks = new Map();
  for (const found of problems(file)) if (!marks.has(found.line) || RANK[found.severity] < RANK[marks.get(found.line).severity]) marks.set(found.line, found);
  const status = h('span', { class: 'yaml-status' });
  let timer = 0;
  const check = text => {
    clearTimeout(timer);
    timer = setTimeout(() => {
      const issue = parse(text).doc.errors[0];
      status.textContent = issue ? `line ${issue.linePos?.[0].line ?? '?'}: ${issue.message.split(' at line ')[0]}` : text === file.text ? '' : 'modified — Ctrl+Enter applies';
      status.classList.toggle('bad', Boolean(issue));
    }, 250);
  };
  const apply = text => ctx.act(() => { if (!edit(file.path, text, `edit ${file.path}`)) ctx.toast('Nothing changed.'); });
  const editor = codeEditor({ value: file.text, gutter: true, fillPane: true, programs: () => [...ctx.model.programs.keys()], onApply: apply, onInput: check });
  editor.setMarks(marks);
  ctx.state.editor = editor;
  return [
    h('div', { class: 'file-bar' }, h('b', null, file.path), isDirty(file) ? h('span', { class: 'dirty' }, '● unsaved') : h('span', { class: 'kindline' }, 'as on disk'), status, h('span', { class: 'grow' }),
      h('button', { type: 'button', onClick: () => apply(editor.value()) }, 'Apply'),
      h('button', { type: 'button', disabled: !isDirty(file), onClick: () => ctx.act(() => revert(file.path)) }, 'Revert file')),
    editor.el,
  ];
}

function inspector(ctx) {
  const { model } = ctx;
  const file = current(ctx), found = problems(file);
  const position = model.order.indexOf(file.path);
  const contents = file.doc.contents?.items ?? [];
  const size = node => (node?.items ? node.items.length : '');
  return [
    h('header', { class: 'insp-head' }, h('h2', null, file.path), h('span', { class: 'kindline' }, position < 0 ? 'not included by the manifest' : `loaded #${position + 1} of ${model.order.length}`)),
    section('File', h('dl', { class: 'facts' },
      h('dt', null, 'size'), h('dd', null, `${new TextEncoder().encode(file.text).length} bytes · ${file.text.split('\n').length} lines`),
      h('dt', null, 'sha256 on disk'), h('dd', { class: 'mono', title: file.sha256 }, file.sha256.slice(0, 16) + '…'),
      h('dt', null, 'state'), h('dd', null, isDirty(file) ? 'edited, not saved' : 'as on disk'))),
    section(`Top-level sections (${contents.length})`, h('ul', { class: 'refs' }, contents.map(pair => h('li', null,
      link(keyText(pair.key), () => ctx.nav({ view: 'files', id: file.path, line: file.lineCounter.linePos(pair.key.range[0]).line })), h('span', { class: 'count' }, size(pair.value)))))),
    section(`Problems in this file (${found.length})`, found.length
      ? h('ul', { class: 'refs' }, found.map(diagnostic => h('li', null, h('span', { class: `sev ${diagnostic.severity}` }, diagnostic.severity),
        link(`${diagnostic.line}:${diagnostic.col} ${diagnostic.message}`, () => ctx.nav({ view: 'files', id: file.path, line: diagnostic.line })))))
      : h('p', { class: 'none' }, `No findings. ${plural(file.doc.errors.length, 'YAML error')}.`)),
  ];
}

/** After the panes are in the document: jump to the requested line. */
function shown(ctx) {
  if (ctx.route.line) ctx.state.editor.revealLine(ctx.route.line);
}

export const filesView = { id: 'files', title: 'Files', side, main, inspector, shown };
