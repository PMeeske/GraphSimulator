// Static diagnostics over the parsed files and the merged model. Errors are things the engine rejects or that cannot
// work; warnings are silently ignored by the engine; hints are observations that may be intentional.
import { balance, isFunction, isStep, scanCalls, templates } from './dsl.js';
import { walkFlow } from './flow.js';
import { locate } from './model.js';

const EXPRESSION_KEYS = new Set(['computed', 'where', 'listWhere']);
const YAML_CODES = new Set(['yaml-syntax', 'duplicate-key', 'yaml-warning', 'checks-paused']);
const REFERENCE_CODES = new Set(['unknown-program', 'unknown-type', 'unknown-permission', 'unknown-fragment', 'unknown-base', 'unused-program', 'unused-fragment', 'unused-permission']);

function* stringsWithKey(m) {
  if (m.kind === 'scalar') { if (typeof m.value === 'string') yield m; return; }
  for (const child of m.kind === 'map' ? m.entries.values() : m.items) yield* stringsWithKey(child);
}

export function diagnose(model) {
  const found = [];
  const seen = new Set();
  // Files with a YAML syntax error: what the parser recovered behind the error is a guess, so only the YAML findings
  // are reported there, and name lookups across files are paused (a declaration may be missing from the guess).
  const broken = new Set();
  const add = (severity, code, message, where, nav) => {
    const at = where?.file ? where : locate(model, where) ?? { file: model.manifest, line: 1, col: 1 };
    if (!YAML_CODES.has(code) && (broken.has(at.file) || (broken.size && REFERENCE_CODES.has(code)))) return;
    const key = `${code}|${message}|${at.file}|${at.line}|${at.col}`;
    if (seen.has(key)) return;
    seen.add(key);
    found.push({ severity, code, message, file: at.file, line: at.line, col: at.col, nav: nav ?? { view: 'files', id: at.file, line: at.line } });
  };

  for (const [path, file] of model.files) {
    for (const issue of file.doc.errors) {
      const pos = issue.linePos?.[0] ?? { line: 1, col: 1 };
      const message = issue.message.split(' at line ')[0];
      if (issue.code !== 'DUPLICATE_KEY') broken.add(path);
      add('error', issue.code === 'DUPLICATE_KEY' ? 'duplicate-key' : 'yaml-syntax', message, { file: path, line: pos.line, col: pos.col });
    }
    for (const issue of file.doc.warnings) {
      const pos = issue.linePos?.[0] ?? { line: 1, col: 1 };
      add('warning', 'yaml-warning', issue.message.split(' at line ')[0], { file: path, line: pos.line, col: pos.col });
    }
  }
  for (const path of broken) add('hint', 'checks-paused', 'Other checks in this file, and unknown/unused name checks in all files, are paused until its YAML errors are fixed.', { file: path, line: 1, col: 1 });
  if (!model.files.has(model.manifest)) add('error', 'manifest-missing', `The manifest '${model.manifest}' was not found.`, { file: model.manifest, line: 1, col: 1 });
  for (const miss of model.missingIncludes) {
    const pos = model.files.get(miss.file).lineCounter.linePos(miss.node.range[0]);
    add('error', 'include-missing', `Included file '${miss.entry}' does not exist.`, { file: miss.file, line: pos.line, col: pos.col });
  }
  for (const path of model.orphans) add('hint', 'not-included', 'This file is not reached from the manifest, so the engine never loads it.', { file: path, line: 1, col: 1 });
  for (const { name, m } of model.unknownFragments) add('error', 'unknown-fragment', `Unknown fragment '${name}' in 'use:'. Declare it under 'fragments:'.`, m);

  // Expressions: lexical balance and function names. `where` is the model node the text came from.
  const checkExpression = (text, where, nav, what) => {
    const problem = balance(text);
    if (problem) { add('error', 'expression-syntax', `${problem} in ${what} '${clip(text)}'.`, where, nav); return; }
    for (const call of scanCalls(text)) {
      if (!isFunction(call.name)) add('error', 'unknown-function', `Unknown function '${call.name}' in ${what} '${clip(text)}'.`, where, nav);
    }
  };
  const checkTemplates = (m, nav) => {
    const { found: parts, error } = templates(m.value);
    if (error) add('error', 'template-syntax', `${error} in '${clip(m.value)}'.`, m, nav);
    for (const part of parts) checkExpression(part.expr, m, nav, 'template');
  };

  for (const list of model.lists.values()) {
    const nav = { view: 'logic', id: list.id };
    for (const step of walkFlow(list.steps)) {
      if (step.error) { add('error', 'step-syntax', `${step.error} in step '${clip(step.raw ?? step.name)}'.`, step.m, nav); continue; }
      if (!isStep(step.name)) add('error', 'unknown-step', `Unknown step '${step.name}'.`, step.m, nav);
      if (step.kind === 'run') {
        if (!step.target || step.target.includes('${')) add('error', 'run-not-literal', "'run' takes a literal program name.", step.m, nav);
        else if (!model.programs.has(step.target)) add('error', 'unknown-program', `Unknown program '${step.target}'. Declare it under 'programs:'.`, step.m, nav);
      }
      if (step.stage !== null) {
        // Pipe stage: every argument is an expression (quoted literals pass through scanCalls untouched).
        for (const arg of step.args) checkExpression(arg.text, step.m, nav, 'step argument');
        if (step.when) checkExpression(step.when, step.m, nav, 'when');
      } else {
        for (const key of ['validate', 'if', 'foreach', 'when']) {
          const m = step.m.get(key);
          if (m?.kind === 'scalar' && typeof m.value === 'string' && !m.value.includes('${')) checkExpression(m.value, m, nav, key);
        }
      }
    }
  }

  // Templates anywhere, and the keys that hold bare expressions.
  for (const m of stringsWithKey(model.root)) {
    if (m.value.includes('${')) checkTemplates(m);
    else if (EXPRESSION_KEYS.has(m.key) && m.parent?.kind === 'map' && m.path()[0] !== 'seed') checkExpression(m.value, m, undefined, m.key);
  }

  for (const res of model.resources.values()) {
    const nav = { view: 'routes', id: res.id };
    if (res.typeName && !model.types.has(res.typeName)) add('error', 'unknown-type', `Unknown type '${res.typeName}' on ${res.kind} '${res.label}'.`, res.m.get(res.kind === 'view' ? 'view' : res.kind), nav);
    if (res.permission && !model.permissions.has(res.permission)) add('error', 'unknown-permission', `Unknown permission set '${res.permission}' on '${res.label}'.`, res.m, nav);
  }
  for (const [name, m] of model.types) {
    const base = m.str('base');
    if (base && !model.types.has(base)) add('warning', 'unknown-base', `Type '${name}' names the base '${base}', which is not declared; the engine ignores it.`, m.get('base'), { view: 'types', id: name });
  }

  for (const [name, list] of model.programs) {
    if (!model.uses.program.has(name)) add('hint', 'unused-program', `Program '${name}' is not run by any step in the packs.`, list.m, { view: 'logic', id: list.id });
  }
  for (const [name, m] of model.fragments) {
    if (!model.uses.fragment.has(name)) add('hint', 'unused-fragment', `Fragment '${name}' is not used by any 'use:'.`, m, { view: 'routes', id: `fragments/${name}` });
  }
  for (const [name, m] of model.permissions) {
    if (!model.uses.permission.has(name)) add('hint', 'unused-permission', `Permission set '${name}' is not referenced by a resource.`, m, { view: 'perms', id: name });
  }

  const rank = { error: 0, warning: 1, hint: 2 };
  return found.sort((a, b) => rank[a.severity] - rank[b.severity] || a.file.localeCompare(b.file) || a.line - b.line);
}

const clip = text => (text.length > 90 ? text.slice(0, 87) + '…' : text).replace(/\s+/g, ' ');
