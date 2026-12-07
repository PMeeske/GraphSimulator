// Types: properties with base-chain inheritance, navigation, defaults and hooks; the inspector edits the type.
import { brk, h, link, plural, section, table } from '../dom.js';
import { tokenize } from '../dsl.js';
import { fields, nodeTree, sourceLinks, targetOf, usedBy, yamlSection } from '../forms.js';
import { baseChain, typeMembers } from '../model.js';
import { glyph, sideList } from './parts.js';

/** A property declaration, shorthand ("string readOnly") or mapping, as the engine reads it (BuildType). */
function property(m) {
  if (m.kind === 'map') {
    const readOnly = m.val('readOnly') === true || m.has('computed');
    return { type: m.str('type') ?? 'any', flags: [readOnly && 'readOnly', m.val('required') === true && 'required'].filter(Boolean), computed: m.str('computed'), values: m.list('enum') };
  }
  const [type = 'any', ...flags] = String(m.value ?? '').split(/\s+/).filter(Boolean);
  return { type, flags, computed: undefined, values: [] };
}

const expr = text => h('code', { class: 'expr' }, tokenize(text).map(token => (token.kind === 'ws' || token.kind === 'ident' ? token.text : h('span', { class: 't-' + token.kind }, token.text))));
const brief = m => (m.kind === 'scalar' ? String(m.value) : JSON.stringify(m.js()));

function side(ctx) {
  const { model } = ctx;
  return sideList(ctx, 'Filter types', [{ rows: [...model.types].map(([name, m]) => ({
    kind: 'type', label: name, detail: m.str('base') ? `: ${m.str('base')}` : '', nav: { view: 'types', id: name }, selected: name === ctx.route.id,
  })) }]);
}

function overview(ctx) {
  const { model } = ctx;
  const names = [...model.types.keys()];
  return [
    h('header', { class: 'page-head' }, h('h1', null, 'Types'), h('span', { class: 'kindline' }, plural(names.length, 'type'))),
    table(['type · base', 'key', 'odataType', 'properties', 'used by', 'file'], names.map(name => {
      const m = model.types.get(name);
      return [[h('b', null, name), m.str('base') ? h('span', { class: 'under' }, `: ${m.str('base')}`) : null], brk(m.str('key') ?? 'id', ',', true), brk(m.str('odataType') ?? '', '.', true), typeMembers(model, name, 'properties').size, model.uses.type.get(name)?.length ?? 0, brk(m.files.join(', '))];
    }), i => ctx.nav({ view: 'types', id: names[i] })),
  ];
}

function main(ctx) {
  const { model } = ctx;
  const name = ctx.route.id, m = model.types.get(name);
  if (!m || m.kind !== 'map') return overview(ctx);
  const chain = baseChain(model, name);
  const from = owner => (owner === name ? '' : link(owner, () => ctx.nav({ view: 'types', id: owner }), 'Inherited from this base type'));
  const members = sectionName => [...typeMembers(model, name, sectionName)];
  const properties = members('properties'), navigation = members('navigation'), defaults = members('defaults'), hooks = members('hooks');
  return [
    h('header', { class: 'page-head' }, glyph('type'), h('h1', null, name), h('span', { class: 'kindline' }, m.str('odataType') ?? 'no odataType'),
      chain.length ? h('span', { class: 'chain' }, 'extends ', chain.map((base, i) => [i ? ' ← ' : '', link(base, () => ctx.nav({ view: 'types', id: base }))])) : null,
      m.str('base') && !model.types.has(m.str('base')) ? h('span', { class: 'bad' }, `base '${m.str('base')}' is not declared`) : null),
    section(`Properties (${properties.length}${m.val('open') === true ? ', open type: other properties are kept as sent' : ''})`, properties.length
      ? table(['name', 'type', 'flags', 'computed / enum', 'from'], properties.map(([key, member]) => {
        const p = property(member.m);
        return [h('b', null, key), h('code', null, p.type), p.flags.join(' '), p.computed ? expr(p.computed) : p.values.join(' | '), from(member.from)];
      }))
      : h('p', { class: 'none' }, 'No declared properties.')),
    navigation.length ? section(`Navigation (${navigation.length})`, table(['name', 'expression', 'from'], navigation.map(([key, member]) => [h('b', null, key), expr(brief(member.m)), from(member.from)]))) : null,
    defaults.length ? section(`Defaults (${defaults.length})`, table(['property', 'value', 'from'], defaults.map(([key, member]) => [h('b', null, key), expr(brief(member.m)), from(member.from)]))) : null,
    hooks.length ? section(`Hooks (${hooks.length})`, h('ul', { class: 'refs' }, hooks.map(([key, member]) => {
      const list = model.lists.get(member.m.path().join('/'));
      return h('li', null, glyph('hook'), list ? link(key, () => ctx.nav({ view: 'logic', id: list.id })) : key, h('span', { class: 'count' }, member.from === name ? plural(list?.steps.length ?? 0, 'step') : `from ${member.from}`));
    }))) : null,
    usedBy(ctx, 'Used by', model.uses.type.get(name)),
  ];
}

function inspector(ctx) {
  const m = ctx.model.types.get(ctx.route.id);
  if (!m || m.kind !== 'map') {
    return [h('header', { class: 'insp-head idle' }, h('h2', null, 'Types'), h('span', { class: 'kindline' }, 'Select a type.')),
      h('p', { class: 'note' }, 'A property is shorthand ("string readOnly required") or a mapping { type, readOnly, required, computed, enum }. computed implies readOnly; the type defaults to any.')];
  }
  return [
    h('header', { class: 'insp-head' }, glyph('type'), h('h2', null, ctx.route.id), h('span', { class: 'kindline' }, 'type'), sourceLinks(ctx, m)),
    fields(ctx, 'Type', m, [[['base'], { type: 'type' }], [['key'], { hint: 'id' }], [['odataType']], [['idFormat'], { hint: 'guid' }], [['open'], { type: 'bool', hint: 'false' }],
      [['principal'], { type: 'bool', hint: 'false' }], [['updateResponse'], { hint: 'entity' }]]),
    section('All keys', nodeTree(ctx, m, 1)),
    yamlSection(ctx, targetOf(ctx, m), () => [...ctx.model.programs.keys()]),
  ];
}

export const typesView = { id: 'types', title: 'Types', side, main, inspector };
