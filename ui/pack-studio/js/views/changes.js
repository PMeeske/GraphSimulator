// Changes: the unified diff of every unsaved file, engine validation of the candidate, and the save itself.
import { unifiedDiff } from '../diff.js';
import { h, link, plural, section } from '../dom.js';
import { dirtyFiles, reloadFromDisk, revert, save, store, undo, validateDirty } from '../store.js';

const LABEL = { engine: 'engine-validated', unvalidated: 'NOT validated (engine off)' };

function diffOf(ctx, file) {
  const diff = unifiedDiff(file.saved, file.text);
  return h('section', { class: 'diff-file', dataset: { path: file.path } },
    h('header', null, link(file.path, () => ctx.nav({ view: 'files', id: file.path })), h('span', { class: 'd-add' }, `+${diff.added}`), h('span', { class: 'd-del' }, `−${diff.removed}`), h('span', { class: 'grow' }),
      h('button', { type: 'button', onClick: () => ctx.act(() => revert(file.path)) }, 'Revert file')),
    diff.hunks.map(hunk => h('div', { class: 'hunk' }, h('div', { class: 'hunk-head' }, hunk.header),
      hunk.lines.map(line => h('div', { class: line.op === '+' ? 'dl d-add' : line.op === '-' ? 'dl d-del' : 'dl' },
        h('span', { class: 'dn' }, line.a ?? ''), h('span', { class: 'dn' }, line.b ?? ''), h('span', { class: 'dop' }, line.op), h('span', { class: 'dt' }, line.text))))));
}

function resultPanel(ctx, result) {
  if (!result) return null;
  if (result.ok) {
    return h('div', { class: 'result good' },
      h('b', null, result.what === 'save' ? `Saved ${plural(result.files.length, 'file')} — ${LABEL[result.validation] ?? result.validation}.` : `The engine accepts this change (${result.seconds ?? '?'} s).`),
      result.output ? h('pre', null, result.output) : null,
      result.what === 'save' ? h('ul', { class: 'plain mono' }, result.files.map(file => h('li', null, file.backup ? `${file.path} → backup ${file.backup}` : `${file.path} — unchanged, nothing written`))) : null);
  }
  const stale = result.error === 'stale';
  return h('div', { class: 'result bad' },
    h('b', null, result.what === 'save' ? 'Not saved — nothing was written.' : 'Rejected.'), ' ', result.output ? 'The engine rejects the candidate:' : result.message ?? '',
    result.output ? h('pre', null, result.output) : null,
    stale ? h('button', { type: 'button', onClick: () => reloadFromDisk(result.path).then(() => ctx.toast(`${result.path} reloaded from disk; your edit is one Undo away.`)) },
      `Reload ${result.path} from disk`) : null);
}

function main(ctx) {
  const { state } = ctx;
  const dirty = dirtyFiles(), readOnly = store.info.readOnly;
  const run = async (what, job) => {
    state.busy = what;
    ctx.refresh();
    try { state.result = { what, ...(await job()) }; } catch (error) { state.result = { what, ok: false, message: error.message, ...error.data }; }
    state.busy = null;
    state.resultRev = store.rev;
    ctx.refresh();
  };
  const doSave = () => run('save', async () => { const result = await save(); ctx.recheck(); return result; });
  return [
    h('header', { class: 'page-head' }, h('h1', null, 'Changes'), h('span', { class: 'kindline' }, dirty.length ? `${plural(dirty.length, 'file')} ${dirty.length === 1 ? 'differs' : 'differ'} from disk` : 'Nothing to save.')),
    h('div', { class: 'bar' },
      h('button', { type: 'button', disabled: !dirty.length || Boolean(state.busy), onClick: () => run('validate', validateDirty) }, state.busy === 'validate' ? 'Validating…' : 'Validate with engine'),
      h('button', { class: 'primary', type: 'button', disabled: !dirty.length || readOnly || Boolean(state.busy), onClick: doSave, title: readOnly ? 'The server runs with --read-only' : 'Validate, back up and write' },
        state.busy === 'save' ? 'Saving…' : dirty.length ? `Save ${plural(dirty.length, 'file')}` : 'Save'),
      h('span', { class: 'note' }, readOnly ? 'Read-only server: saving is off.' : 'A save loads the whole model with the real engine from a temporary copy first, then writes atomically and keeps a backup.')),
    state.resultRev === store.rev ? resultPanel(ctx, state.result) : null,
    dirty.map(file => diffOf(ctx, file)),
  ];
}

function inspector(ctx) {
  const stack = store.undoStack;
  return [
    h('header', { class: 'insp-head' }, h('h2', null, 'Edit history'), h('span', { class: 'kindline' }, `${plural(stack.length, 'step')} this session`)),
    section('Undo stack (newest first, kept across saves)', stack.length
      ? h('ol', { class: 'order', reversed: true }, [...stack].reverse().map(entry => h('li', null, entry.label, h('span', { class: 'count' }, entry.path))))
      : h('p', { class: 'none' }, 'No edits yet.'),
    h('button', { type: 'button', disabled: !stack.length, onClick: () => { const undone = undo(); if (undone) ctx.toast(`Undone: ${undone.label}`); } }, 'Undo last edit')),
    section('Where saves go', h('dl', { class: 'facts' },
      h('dt', null, 'packs'), h('dd', { class: 'mono wrap' }, store.info.packs), h('dt', null, 'backups'), h('dd', { class: 'mono wrap' }, store.info.backups),
      h('dt', null, 'engine'), h('dd', null, store.info.engine))),
    h('p', { class: 'note' }, 'A file that changed on disk since it was loaded is not overwritten: the save is refused and you can reload it.'),
  ];
}

export const changesView = { id: 'changes', title: 'Changes', main, inspector };
