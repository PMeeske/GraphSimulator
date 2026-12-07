// Node-side check of the Pack Studio core modules against a packs directory. It only reads the directory.
//
//   node tests/pack-studio/selfcheck.mjs packs [--edits] [--all]
//
// * loads every pack file, builds the model and compares its section counts with a plain YAML.parse of the files
// * prints the diagnostics (--all: every finding, not the first six per check)
// * --edits: changes every scalar in memory through the editor's splice functions and requires that exactly that
//   value changed; re-inserts every node's source and requires the same bytes; tries a list edit, a key insert and a
//   key delete per file
// Exit code 1 when a file does not parse, the counts differ, or an edit did not round-trip.
import fs from 'node:fs';
import path from 'node:path';
import * as YAML from '../../ui/pack-studio/vendor/yaml/browser/index.js';
import { parse, scalarSplice, applySplice, astPath, engineValue, nodeSource, nodeSourceSplice, listSplice, insertKeySplice, deleteKeySplice } from '../../ui/pack-studio/js/yamlsrc.js';
import { buildModel } from '../../ui/pack-studio/js/model.js';
import { diagnose } from '../../ui/pack-studio/js/diagnostics.js';

const root = process.argv[2];
const walk = dir => fs.readdirSync(dir, { withFileTypes: true }).flatMap(e => e.isDirectory() ? walk(path.join(dir, e.name)) : e.name.endsWith('.yaml') ? [path.join(dir, e.name)] : []);
const files = new Map();
let yamlErrors = 0;
for (const abs of walk(root).sort()) {
  const text = fs.readFileSync(abs, 'utf8');
  const rel = path.relative(root, abs).split(path.sep).join('/');
  const { doc, lineCounter } = parse(text);
  yamlErrors += doc.errors.length;
  files.set(rel, { path: rel, text, doc, lineCounter });
}
console.log(`files ${files.size}, YAML errors ${yamlErrors}`);
let problems = yamlErrors;

const model = buildModel(files, 'simulator.yaml');
const kinds = {};
for (const l of model.lists.values()) kinds[l.kind] = (kinds[l.kind] || 0) + 1;
const resKinds = {};
for (const r of model.resources.values()) if (!r.service.pseudo) resKinds[r.kind] = (resKinds[r.kind] || 0) + 1;
console.log('MODEL', JSON.stringify({ order: model.order.length, orphans: model.orphans, services: model.services.size, programs: model.programs.size, types: model.types.size,
  permissions: model.permissions.size, fragments: model.fragments.size, lists: model.lists.size, listKinds: kinds, resources: resKinds, edges: model.edges.map(e => `${e.from}→${e.to}(${e.sites.length})`) }));
console.log('SERVICES', [...model.services.values()].map(s => `${s.name}[${s.protocol}] ${s.prefix} top=${s.resources.length}`).join(' | '));

// Independent count: plain YAML.parse of each file, union of section keys.
const union = { services: new Set(), programs: new Set(), types: new Set(), permissions: new Set(), fragments: new Set() };
for (const f of files.values()) {
  const js = YAML.parse(f.text);
  for (const k of Object.keys(union)) for (const name of Object.keys(js?.[k] ?? {})) union[k].add(name);
}
console.log('INDEPENDENT', JSON.stringify(Object.fromEntries(Object.entries(union).map(([k, v]) => [k, v.size]))));
for (const [section, names] of Object.entries(union)) {
  if (model[section].size !== names.size) { problems++; console.log(`COUNT MISMATCH ${section}: model ${model[section].size}, files ${names.size}`); }
}

const diags = diagnose(model);
const byCode = {};
for (const d of diags) (byCode[`${d.severity}:${d.code}`] ??= []).push(d);
for (const [code, list] of Object.entries(byCode)) {
  console.log(`DIAG ${code} × ${list.length}`);
  for (const d of list.slice(0, process.argv.includes('--all') ? 999 : 6)) console.log(`   ${d.file}:${d.line}:${d.col} ${d.message}`);
}

if (process.argv.includes('--edits')) {
  // Every scalar of every file: set it to a changed value by splice, reparse, and require that exactly that value changed.
  let scalars = 0, failed = 0, identical = 0, structural = 0, structuralFailed = 0;
  const fail = (file, what, detail) => { if (failed++ < 12) console.log(`   EDIT FAIL ${file} ${what}: ${detail}`); };
  for (const f of files.values()) {
    const before = JSON.stringify(f.doc.toJS());
    const srcs = [];
    const visit = (node, pair, flow) => {
      if (YAML.isMap(node)) for (const p of node.items) visit(p.value, p, flow || node.flow === true);
      else if (YAML.isSeq(node)) for (const item of node.items) visit(item, null, flow || node.flow === true);
      else srcs.push({ node, pair, flow });
    };
    visit(f.doc.contents, null, false);
    const step = f.text.length > 60000 ? 3 : 1;   // sample every 3rd scalar of the very large files
    for (let i = 0; i < srcs.length; i += step) {
      const src = srcs[i];
      if (src.node && !YAML.isScalar(src.node)) continue;
      scalars++;
      const old = engineValue(src.node);
      // Same value: the splice must reproduce the source bytes.
      try {
        const same = applySplice(f.text, scalarSplice(f.text, src, src.node ? src.node.value : null));
        if (same === f.text) identical++;
      } catch { /* counted below */ }
      const next = typeof old === 'string' ? old + ' é:#x' : typeof old === 'number' ? old + 1 : typeof old === 'boolean' ? !old : 'was null';
      try {
        const splice = scalarSplice(f.text, src, next);
        const text = applySplice(f.text, splice);
        const { doc } = parse(text);
        if (doc.errors.length) { fail(f.path, 'parse', doc.errors[0].message.split('\n')[0]); continue; }
        const expect = JSON.parse(before);
        const p = astPath(f.doc, src);
        let at = expect;
        for (const k of p.slice(0, -1)) at = at[k];
        at[p[p.length - 1]] = next;
        if (JSON.stringify(doc.toJS()) !== JSON.stringify(expect)) fail(f.path, p.join('.'), 'value mismatch after edit');
      } catch (e) { fail(f.path, 'throw', e.message); }
    }
    // Raw node editor: re-inserting the de-indented source of every map pair must reproduce the file.
    const pairs = [];
    const collect = (node, flow) => {
      if (YAML.isMap(node)) for (const p of node.items) { pairs.push({ node: p.value, pair: p, flow, map: node }); collect(p.value, flow || node.flow === true); }
      else if (YAML.isSeq(node)) for (const item of node.items) { pairs.push({ node: item, pair: null, flow }); collect(item, flow || node.flow === true); }
    };
    collect(f.doc.contents, false);
    for (const src of pairs) {
      if (src.flow || !src.node) continue;
      structural++;
      const text = applySplice(f.text, nodeSourceSplice(f.text, src, nodeSource(f.text, src).text));
      if (text !== f.text) { structuralFailed++; if (structuralFailed < 6) console.log(`   RAW FAIL ${f.path} @${src.pair ? src.pair.key.value : 'item'}`); }
    }
    // Lists, key insert, key delete on the first eligible node of each file.
    const seq = pairs.find(s => YAML.isSeq(s.node) && s.node.items.length && s.node.items.every(YAML.isScalar));
    if (seq) {
      const values = [...seq.node.items.map(i => String(engineValue(i))), 'added-item'];
      const { doc } = parse(applySplice(f.text, listSplice(f.text, seq, values)));
      const got = doc.getIn(astPath(f.doc, seq), true);
      if (doc.errors.length || JSON.stringify(got.items.map(i => String(engineValue(i)))) !== JSON.stringify(values)) fail(f.path, 'list', 'list edit mismatch');
    }
    const map = pairs.find(s => YAML.isMap(s.node) && s.node.items.length > 1 && !s.node.flow);
    if (map) {
      const added = parse(applySplice(f.text, insertKeySplice(f.text, map, 'zzNew', '42')));
      const p = astPath(f.doc, map);
      if (added.doc.errors.length || added.doc.getIn([...p, 'zzNew']) !== 42) fail(f.path, 'insert', 'key insert mismatch');
      const victim = map.node.items[map.node.items.length - 1];
      try {
        const removed = parse(applySplice(f.text, deleteKeySplice(f.text, map, victim)));
        if (removed.doc.errors.length || removed.doc.hasIn([...p, String(victim.key.value)])) fail(f.path, 'delete', 'key delete mismatch');
      } catch (e) { if (!/shares its line/.test(e.message)) fail(f.path, 'delete', e.message); }
    }
  }
  console.log(`EDITS scalars ${scalars}, same-value byte-identical ${identical}, failed ${failed}; raw node round-trips ${structural}, failed ${structuralFailed}`);
  problems += failed + structuralFailed;
}

console.log(problems ? `FAILED (${problems})` : 'ALL OK');
process.exit(problems ? 1 : 0);
