// Application state: the pack files as loaded and as edited, the model and diagnostics derived from them, and the
// undo stack of unsaved edits. Every change re-parses the touched file and rebuilds the model.
import { api } from './api.js';
import { diagnose } from './diagnostics.js';
import { extendVocab } from './dsl.js';
import { buildModel } from './model.js';
import { parse } from './yamlsrc.js';

export const store = {
  info: null,
  files: new Map(),   // path → { path, text, saved, sha256, doc, lineCounter }
  model: null,
  diagnostics: [],
  undoStack: [],      // { path, text, label }: the text before each edit
  rev: 0,             // bumped on every rebuild; handlers rendered for an older rev are stale
  engine: null,
};

const listeners = new Set();
export const subscribe = fn => listeners.add(fn);
const emit = () => listeners.forEach(fn => fn());

function rebuild() {
  store.model = buildModel(store.files, store.info.manifest);
  store.diagnostics = diagnose(store.model);
  store.rev++;
  emit();
}

function setText(file, text, parsed) {
  file.text = text;
  Object.assign(file, parsed ?? parse(text));
}

export async function load() {
  store.info = await api.info();
  extendVocab(store.info.dsl);
  const { files } = await api.files();
  const loaded = await Promise.all(files.map(file => api.file(file.path)));
  store.files = new Map(loaded.map(file => [file.path, { path: file.path, text: file.text, saved: file.text, sha256: file.sha256, ...parse(file.text) }]));
  store.undoStack = [];
  rebuild();
}

/** Replaces a file's text as one undoable edit; `parsed` is an optional parse of `text` the caller already has. */
export function edit(path, text, label, parsed) {
  const file = store.files.get(path);
  if (text === file.text) return false;
  store.undoStack.push({ path, text: file.text, label });
  setText(file, text, parsed);
  rebuild();
  return true;
}

export function undo() {
  const last = store.undoStack.pop();
  if (!last) return null;
  setText(store.files.get(last.path), last.text);
  rebuild();
  return last;
}

export const isDirty = file => file.text !== file.saved;
export const dirtyFiles = () => [...store.files.values()].filter(isDirty);
export const revert = path => edit(path, store.files.get(path).saved, `revert ${path}`);

const candidates = () => dirtyFiles().map(file => ({ path: file.path, sha256: file.sha256, text: file.text }));

export const validateDirty = () => api.validate(candidates().map(({ path, text }) => ({ path, text })));

/** Saves every dirty file as one validated batch; throws the server's refusal (error.data) otherwise. */
export async function save() {
  const sent = candidates();
  const result = await api.save(sent);
  for (const saved of result.files) {
    const file = store.files.get(saved.path);
    file.saved = sent.find(candidate => candidate.path === saved.path).text;
    file.sha256 = saved.sha256;
  }
  emit();
  return result;
}

/** Takes the version on disk (after a stale-file refusal); the local edit stays reachable through undo. */
export async function reloadFromDisk(path) {
  const disk = await api.file(path);
  const file = store.files.get(path);
  file.saved = disk.text;
  file.sha256 = disk.sha256;
  if (!edit(path, disk.text, `reload ${path}`)) emit();
}

/** Asks the server to load the packs on disk with the real engine; the result lands in store.engine. */
export async function checkEngine() {
  store.engine = await api.engine().catch(error => ({ engine: 'error', ok: false, output: error.message, counts: null }));
}
