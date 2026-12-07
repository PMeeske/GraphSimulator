// Logic: every step list (program, action, function, hook, guard, tool, operation, agent, seed) as a readable flow,
// the program call graph, and the step editor. Clicking a step selects its line in the editor.
import { h, link, plural, s, section, table } from '../dom.js';
import { tokenize, vocab } from '../dsl.js';
import { walkFlow } from '../flow.js';
import { sourceLinks, targetOf, usedBy, yamlSection } from '../forms.js';
import { glyph, sideList } from './parts.js';

const GROUPS = [['program', 'Programs'], ['action', 'Actions'], ['function', 'Functions'], ['hook', 'Hooks'], ['guard', 'Guards'], ['tool', 'MCP tools'],
  ['operation', 'Bot operations'], ['agent', 'Agents'], ['seed', 'Seed']];
const NODE_W = 196, NODE_H = 20, GAP_X = 64, GAP_Y = 5;

const find = ctx => ctx.model.lists.get(ctx.route.id) ?? [...ctx.model.programs.values()].find(program => program.id === ctx.route.id) ?? null;
const open = (ctx, list) => () => ctx.nav({ view: 'logic', id: list.id });

function shortLabel(list) {
  if (!list.res) return list.label;
  const tail = list.label.includes(' › ') ? ' › ' + list.label.split(' › ').pop() : '';
  return `${list.res.parent ? '…/' : '/'}${list.res.name}${tail}`;
}

function side(ctx) {
  const lists = [...ctx.model.lists.values()];
  return sideList(ctx, 'Filter step lists', GROUPS.map(([kind, title]) => ({
    title, open: kind === 'program',
    rows: lists.filter(list => list.kind === kind).map(list => ({
      kind, label: shortLabel(list), detail: list.res ? list.label.split(' › ')[0] : list.kind === 'program' ? '' : list.label,
      nav: { view: 'logic', id: list.id }, selected: list.id === ctx.route.id,
    })),
  })).filter(group => group.rows.length));
}

function code(text, max = 240) {
  const shown = text.length > max ? text.slice(0, max - 1) + '…' : text;
  return h('code', { class: 'expr', title: text.length > max ? text : null },
    tokenize(shown).map(token => (token.kind === 'ws' || token.kind === 'ident' ? token.text : h('span', { class: 't-' + token.kind }, token.text))));
}

function stepBox(ctx, step) {
  const known = ctx.model.programs.has(step.target);
  const args = step.kind === 'run' ? step.args.filter((arg, i) => arg.key !== null || i > 0) : step.args;
  const note = args.find(arg => arg.key === 'description');
  const reveal = event => { event.stopPropagation(); ctx.state.yaml?.reveal(step.m.src?.node ?? step.m.src?.pair?.key); };
  return h('div', { class: `step s-${step.kind}`, onClick: reveal, title: 'Click to select this step in the editor' },
    note ? h('div', { class: 'step-note' }, note.text) : null,
    h('div', { class: 'step-head' },
      h('span', { class: 'step-name' }, step.name || '?'),
      step.kind === 'run' ? h('button', { class: known ? 'link run' : 'link run bad', type: 'button', title: known ? 'Open this program' : 'This program is not declared',
        onClick: event => { event.stopPropagation(); if (known) ctx.nav({ view: 'logic', id: `program:${step.target}` }); } }, `▸ ${step.target || '?'}`) : null,
      args.filter(arg => arg !== note).map(arg => h('span', { class: 'arg' }, arg.key ? h('span', { class: 'arg-key' }, arg.key, '=') : null, code(arg.text))),
      step.as ? h('span', { class: 'step-as', title: 'Result is bound to this name' }, '→ ', step.as) : null,
      step.when ? h('span', { class: 'step-when' }, 'when ', code(step.when)) : null,
      step.exit ? h('span', { class: 'step-exit', title: 'Error exit' }, '✗ ', [step.exit.status, step.exit.code].filter(Boolean).join(' '),
        step.exit.message ? h('span', { class: 'exit-msg' }, step.exit.message) : null) : null,
      step.kind === 'exit' ? h('span', { class: 'step-end', title: 'Ends the request' }, '⏹') : null,
      step.error ? h('span', { class: 'step-err' }, step.error) : null),
    step.branches.map(branch => h('div', { class: `branch b-${branch.label}` }, h('span', { class: 'branch-label' }, branch.label),
      branch.steps.length ? flow(ctx, branch.steps) : h('span', { class: 'none' }, 'nothing'))));
}

/** A step list as an ordered flow; the stages of one pipe string share a row, joined by the pipe bar. */
function flow(ctx, steps) {
  const groups = [];
  for (const step of steps) {
    const last = groups[groups.length - 1];
    if (step.stage > 0 && last?.[0].m === step.m) last.push(step); else groups.push([step]);
  }
  return h('ol', { class: 'flow' }, groups.map(group => h('li', { class: group.length > 1 ? 'pipe' : null },
    group.map((step, i) => [i ? h('span', { class: 'pipe-bar', title: 'pipe: the next stage runs after this one' }, '|') : null, stepBox(ctx, step)]))));
}

/** Program → program `run` edges as a layered graph: callers left, callees right. */
function callGraph(ctx) {
  const { model } = ctx;
  const names = [...model.programs.keys()];
  const callees = new Map(names.map(name => [name, [...model.programs.get(name).runs].filter(target => model.programs.has(target) && target !== name)]));
  const callers = new Map(names.map(name => [name, []]));
  for (const [name, targets] of callees) for (const target of targets) callers.get(target).push(name);
  const linked = names.filter(name => callees.get(name).length || callers.get(name).length);
  const depths = new Map();
  const depthOf = (name, trail) => {
    if (depths.has(name)) return depths.get(name);
    if (trail.has(name)) return 0;
    trail.add(name);
    const depth = Math.max(-1, ...callers.get(name).map(caller => depthOf(caller, trail))) + 1;
    trail.delete(name);
    depths.set(name, depth);
    return depth;
  };
  const columns = [];
  for (const name of linked) (columns[depthOf(name, new Set())] ??= []).push(name);
  const at = new Map();
  columns.forEach((column, x) => {
    const weight = name => { const rows = callers.get(name).map(caller => at.get(caller)?.row).filter(row => row !== undefined); return rows.length ? rows.reduce((a, b) => a + b, 0) / rows.length : 0; };
    column.sort((a, b) => (x ? weight(a) - weight(b) : 0) || a.localeCompare(b)).forEach((name, row) => at.set(name, { row, x: 8 + x * (NODE_W + GAP_X), y: 8 + row * (NODE_H + GAP_Y) }));
  });
  const height = 16 + Math.max(0, ...columns.map(column => column.length)) * (NODE_H + GAP_Y);
  const edges = linked.flatMap(name => callees.get(name).map(target => {
    const from = at.get(name), to = at.get(target);
    const x1 = from.x + NODE_W, y1 = from.y + NODE_H / 2, x2 = to.x - 4, y2 = to.y + NODE_H / 2, bend = Math.max(24, (x2 - x1) / 2);
    return s('path', { class: 'edge-line', d: `M${x1} ${y1}C${x1 + bend} ${y1},${x2 - bend} ${y2},${x2} ${y2}`, 'marker-end': 'url(#call-arrow)' }, s('title', null, `${name} runs ${target}`));
  }));
  const nodes = linked.map(name => {
    const { x, y } = at.get(name), go = () => ctx.nav({ view: 'logic', id: `program:${name}` });
    return s('g', { class: 'call-node', tabindex: 0, role: 'link', onClick: go, onKeydown: event => { if (event.key === 'Enter') go(); } },
      s('title', null, `${name} — run from ${plural(model.uses.program.get(name)?.length ?? 0, 'place')}`),
      s('rect', { x, y, width: NODE_W, height: NODE_H }),
      s('text', { x: x + 7, y: y + 14 }, name.length > 27 ? name.slice(0, 26) + '…' : name),
      s('text', { class: 'chip-count', x: x + NODE_W - 5, y: y + 14, 'text-anchor': 'end' }, `×${model.uses.program.get(name)?.length ?? 0}`));
  });
  return { linked, svg: s('svg', { class: 'calls', width: 16 + columns.length * (NODE_W + GAP_X), height, role: 'img', 'aria-label': 'Program call graph' },
    s('defs', null, s('marker', { id: 'call-arrow', viewBox: '0 0 8 8', refX: 7, refY: 4, markerWidth: 7, markerHeight: 7, orient: 'auto' }, s('path', { class: 'arrow', d: 'M0 0L8 4L0 8z' }))),
    edges, nodes) };
}

function overview(ctx) {
  const { model } = ctx;
  const lists = [...model.lists.values()];
  const graph = callGraph(ctx);
  const steps = kind => lists.filter(list => list.kind === kind).reduce((sum, list) => sum + [...walkFlow(list.steps)].length, 0);
  return [
    h('header', { class: 'page-head' }, h('h1', null, 'Logic'), h('span', { class: 'kindline' }, `${plural(lists.length, 'step list')} · ${plural(model.programs.size, 'program')}`)),
    section(`Program call graph (${graph.linked.length} of ${model.programs.size} programs run or are run by another program)`,
      h('p', { class: 'note' }, 'Left runs right. ×N is the number of places a program is run from, routes and hooks included. The other programs are entered only from routes, hooks or agents.'),
      h('div', { class: 'map-scroll' }, graph.svg)),
    section('Step lists by kind', table(['kind', 'lists', 'steps'], GROUPS.map(([kind, title]) => [title, lists.filter(list => list.kind === kind).length, steps(kind)]))),
  ];
}

function main(ctx) {
  const list = find(ctx);
  if (!list) return overview(ctx);
  const total = [...walkFlow(list.steps)].length;
  const runs = [...list.runs];
  return [
    h('header', { class: 'page-head' }, glyph(list.kind), h('h1', null, list.label),
      h('span', { class: 'kindline' }, `${list.kind} · ${plural(total, 'step')}`),
      list.res ? link('route →', () => ctx.nav({ view: 'routes', id: list.res.id })) : null,
      list.type ? link(`type ${list.type} →`, () => ctx.nav({ view: 'types', id: list.type })) : null),
    list.steps.length ? flow(ctx, list.steps) : h('p', { class: 'none' }, 'No steps.'),
    section(`Runs (${runs.length})`, runs.length
      ? h('ul', { class: 'refs' }, runs.map(target => h('li', null, glyph('program'), ctx.model.programs.has(target) ? link(target, open(ctx, ctx.model.programs.get(target))) : h('span', { class: 'bad' }, `${target} (not declared)`))))
      : h('p', { class: 'none' }, 'Runs no program.')),
    list.kind === 'program' ? usedBy(ctx, 'Run by', ctx.model.uses.program.get(list.label)) : null,
  ];
}

function inspector(ctx) {
  const list = find(ctx);
  const reference = h('details', { class: 'sect' }, h('summary', null, `DSL vocabulary (${vocab.source}: ${vocab.steps.size} steps, ${vocab.functions.size} functions)`),
    h('p', { class: 'mono wrap' }, [...vocab.steps.values()].sort().join('  ')), h('p', { class: 'mono wrap' }, [...vocab.functions].sort().join('  ')));
  if (!list) {
    return [h('header', { class: 'insp-head idle' }, h('h2', null, 'Logic'), h('span', { class: 'kindline' }, 'Select a step list.')),
      section('Reading a flow', h('ul', { class: 'plain' },
        h('li', null, 'A pipe string a(…) | b(…) is one row of stages.'), h('li', null, 'if / foreach nest their then, else and do branches.'),
        h('li', null, '✗ marks an error exit (validate, fail) with status, code and message.'), h('li', null, '⏹ ends the request (respond, return, fail).'),
        h('li', null, '▸ name runs the program of that name.'))), reference];
  }
  const editor = yamlSection(ctx, targetOf(ctx, list.m), () => [...ctx.model.programs.keys()]);
  ctx.state.yaml = editor;
  return [
    h('header', { class: 'insp-head' }, glyph(list.kind), h('h2', null, list.kind === 'program' ? list.label : shortLabel(list)), h('span', { class: 'kindline' }, `${list.kind} steps`), sourceLinks(ctx, list.m)),
    editor,
    h('p', { class: 'note' }, 'Type for step, function and program completion (after run( only programs). Ctrl+Enter applies; the edit is refused if the file would no longer parse.'),
    reference,
  ];
}

export const logicView = { id: 'logic', title: 'Logic', side, main, inspector };
