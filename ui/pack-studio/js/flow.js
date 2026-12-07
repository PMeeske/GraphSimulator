// Step lists as flow trees. A list is a pipe string, or a YAML list whose items are pipe strings or mapping steps.
import { BRANCH_KEYS, MODIFIERS, parsePipe, unquote } from './dsl.js';

const EXIT_KEYS = ['status', 'code', 'message'];
const TERMINALS = new Set(['respond', 'return', 'fail']);

function kindOf(name) {
  if (name === 'if' || name === 'foreach' || name === 'validate' || name === 'run') return name;
  return TERMINALS.has(name) ? 'exit' : 'step';
}

const brief = m => (m.kind === 'scalar' ? String(m.value) : JSON.stringify(m.js()));

function fromStage(stage, m, index, count) {
  const step = { name: stage.name, kind: kindOf(stage.name), args: [], m, stage: index, stages: count, raw: stage.raw, branches: [], error: stage.error };
  if (stage.error) step.kind = 'invalid';
  for (const text of stage.positional) step.args.push({ key: null, text });
  for (const [key, text] of stage.named) {
    if (key === 'when') step.when = text;
    else if (key === 'as') step.as = unquote(text);
    else if (EXIT_KEYS.includes(key) && (step.kind === 'validate' || step.name === 'fail')) (step.exit ??= {})[key] = unquote(text);
    else step.args.push({ key, text });
  }
  if (step.kind === 'run') step.target = unquote(stage.positional[0] ?? '');
  return step;
}

function fromMapping(m) {
  const keys = [...m.entries.keys()];
  const name = keys.find(key => !MODIFIERS.has(key)) ?? keys[0] ?? '';
  const step = { name, kind: kindOf(name), args: [], m, stage: null, stages: 1, raw: null, branches: [], error: null };
  const argument = m.entries.get(name);
  if (argument?.kind === 'map') {
    for (const [key, child] of argument.entries) step.args.push({ key, text: brief(child), m: child });
  } else if (argument && !(argument.kind === 'scalar' && argument.value === null)) {
    step.args.push({ key: null, text: brief(argument), m: argument });
  }
  for (const key of keys) {
    const child = m.entries.get(key);
    if (key === name) continue;
    if (BRANCH_KEYS.includes(key)) step.branches.push({ label: key, steps: buildFlow(child) });
    else if (key === 'when') step.when = brief(child);
    else if (key === 'as') step.as = brief(child);
    else if (EXIT_KEYS.includes(key)) (step.exit ??= {})[key] = brief(child);
    else step.args.push({ key, text: brief(child), m: child });
  }
  if (step.kind === 'run') step.target = argument?.kind === 'scalar' ? String(argument.value) : '';
  return step;
}

function fromItem(m) {
  if (m.kind === 'map') return [fromMapping(m)];
  if (m.kind === 'scalar' && typeof m.value === 'string') {
    const { stages, error } = parsePipe(m.value);
    const steps = stages.map((stage, i) => fromStage(stage, m, i, stages.length));
    if (error) steps[0].error ??= error;
    return steps;
  }
  return [{ name: '', kind: 'invalid', args: [], m, stage: null, stages: 1, raw: brief(m), branches: [], error: 'A step is a pipe string or a mapping' }];
}

/** Flow tree of the step list held by `m` (a string, a list, or absent). */
export function buildFlow(m) {
  if (!m || (m.kind === 'scalar' && m.value === null)) return [];
  return m.kind === 'seq' ? m.items.flatMap(fromItem) : fromItem(m);
}

/** Every step of a flow, depth first, with nested branches. */
export function* walkFlow(steps) {
  for (const step of steps) {
    yield step;
    for (const branch of step.branches) yield* walkFlow(branch.steps);
  }
}
