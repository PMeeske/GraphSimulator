// Configuration: tenant, settings and every other top-level section (seed, agents, azure, …) as forms and key trees.
import { h, link, plural, section } from '../dom.js';
import { fields, nodeTree, sourceLinks, targetOf, yamlSection } from '../forms.js';
import { sideList } from './parts.js';

const OWN_VIEWS = new Set(['services', 'types', 'programs', 'permissions', 'fragments']);
const BOOL = { type: 'bool' };
const sections = model => [...model.root.entries.keys()].filter(key => !OWN_VIEWS.has(key));
const size = m => (m.kind === 'map' ? `{${m.entries.size}}` : m.kind === 'seq' ? `[${m.items.length}]` : 'value');

function side(ctx) {
  const { model, route } = ctx;
  return sideList(ctx, 'Filter sections', [{ rows: [
    { kind: 'namespace', label: 'tenant & settings', detail: 'forms', nav: { view: 'config', id: '' }, selected: route.id === '' },
    ...sections(model).map(key => ({ kind: 'namespace', label: key, detail: `${size(model.root.get(key))} · ${model.root.get(key).files.join(', ')}`, nav: { view: 'config', id: key }, selected: route.id === key })),
  ] }]);
}

function forms(ctx) {
  const { model } = ctx;
  const tenant = model.root.get('tenant'), settings = model.root.get('settings');
  const missing = name => section(name, h('p', { class: 'none' }, `No ${name}: section in the packs.`));
  return [
    h('header', { class: 'page-head' }, h('h1', null, 'Tenant & settings'), h('span', { class: 'kindline' }, 'Emptying a field removes the key, so the engine default applies again.')),
    tenant?.kind === 'map' ? fields(ctx, 'Tenant', tenant, [[['id']], [['domain']], [['displayName']]]) : missing('tenant'),
    settings?.kind === 'map' ? [
      fields(ctx, 'Auth (settings.auth)', settings, [
        [['auth', 'requireToken'], { type: 'bool', hint: 'true', label: 'requireToken' }], [['auth', 'defaultUser'], { label: 'defaultUser', hint: 'user id used without a token' }],
        [['auth', 'acceptUnsignedTokens'], { ...BOOL, label: 'acceptUnsignedTokens' }], [['auth', 'validateLifetime'], { ...BOOL, label: 'validateLifetime' }],
        [['auth', 'validateAudience'], { ...BOOL, label: 'validateAudience' }], [['auth', 'enforcePermissions'], { ...BOOL, label: 'enforcePermissions' }],
      ]),
      h('p', { class: 'note' }, 'requireToken is the default for every service; a service overrides it with its own requireToken or anonymous (see Map and Routes).'),
      section('All settings', nodeTree(ctx, settings, 2)),
    ] : missing('settings'),
    section(`Load order (${plural(model.order.length, 'file')})`, h('ol', { class: 'order' }, model.order.map(path => h('li', null, link(path, () => ctx.nav({ view: 'files', id: path }))))),
      model.orphans.length ? h('p', { class: 'note' }, `Not included: ${model.orphans.join(', ')}`) : null,
      h('p', { class: 'note' }, 'Later files merge into earlier ones: mappings merge, lists append, scalars replace. Edit include: in the manifest file.')),
  ];
}

function main(ctx) {
  const m = ctx.model.root.get(ctx.route.id);
  if (!m || OWN_VIEWS.has(ctx.route.id)) return forms(ctx);
  return [
    h('header', { class: 'page-head' }, h('h1', null, ctx.route.id), h('span', { class: 'kindline' }, `top-level section · ${size(m)}`), sourceLinks(ctx, m)),
    m.kind === 'scalar' ? h('p', { class: 'mono' }, String(m.value)) : nodeTree(ctx, m, 1),
  ];
}

function inspector(ctx) {
  const { model, route } = ctx;
  const m = model.root.get(route.id && !OWN_VIEWS.has(route.id) ? route.id : 'settings');
  if (!m) return [h('header', { class: 'insp-head' }, h('h2', null, 'Configuration'))];
  return [
    h('header', { class: 'insp-head' }, h('h2', null, m.key), h('span', { class: 'kindline' }, 'top-level section'), sourceLinks(ctx, m)),
    yamlSection(ctx, targetOf(ctx, m), () => [...model.programs.keys()]),
    h('p', { class: 'note' }, 'The yaml button on a tree node points this editor at that node.'),
  ];
}

export const configView = { id: 'config', title: 'Config', side, main, inspector };
