// Route tree: a service's resources as an indented tree with the effective URL template and behaviour badges. The
// inspector edits the selected service or resource: structured fields, every key as a tree, and the node's YAML.
import { badge, brk, few, filterBox, h, link, plural, section, table } from '../dom.js';
import { fields, nodeTree, sourceLinks, targetOf, yamlSection } from '../forms.js';
import { AUTH_MARK, applyFilter, glyph, sideList } from './parts.js';

const PROTOCOLS = ['odata', 'entra', 'arm', 'mcp', 'a2a', 'botconnector', 'botframework-openid'];
const METHODS = ['GET', 'POST', 'PUT', 'PATCH', 'DELETE'];
const BOOL = { type: 'bool', hint: 'false' };

function* walk(resources) {
  for (const res of resources) { yield res; yield* walk(res.children); }
}

function current(ctx) {
  const { model, route } = ctx;
  const res = model.resources.get(route.id);
  const service = res?.service ?? model.services.get(route.id) ?? (route.id === 'fragments' && model.fragments.size ? model.fragmentService : null);
  return { service, res };
}

const programNames = ctx => () => [...ctx.model.programs.keys()];
const ownLists = (model, service) => [...model.lists.values()].filter(list => list.service === service.name && !list.res);
const listLinks = (ctx, lists) => h('ul', { class: 'refs' }, lists.map(list => h('li', null, glyph(list.kind),
  link(list.label.split(' › ').pop() === list.label ? list.label : `${list.kind} › ${list.label.split(' › ').pop()}`, () => ctx.nav({ view: 'logic', id: list.id })),
  h('span', { class: 'count' }, plural(list.steps.length, 'step')))));

function side(ctx) {
  const { model } = ctx;
  const { service, res } = current(ctx);
  const rows = [...model.services.values()].map(svc => ({
    kind: 'service', label: svc.name, detail: `${svc.protocol} · ${plural([...walk(svc.resources)].length, 'route')}`, nav: { view: 'routes', id: svc.name }, selected: svc === service,
    mark: h('span', { class: `auth-mark auth-${svc.auth.mode}`, title: svc.auth.label }, AUTH_MARK[svc.auth.mode]),
  }));
  const fragments = model.fragmentService.resources.map(fragment => ({
    kind: fragment.kind, label: fragment.name, detail: `fragment · used ${model.uses.fragment.get(fragment.name)?.length ?? 0}×`,
    nav: { view: 'routes', id: fragment.id }, selected: res === fragment,
  }));
  return sideList(ctx, 'Filter services', [{ rows }, ...(fragments.length ? [{ title: 'Fragments (use:)', open: true, rows: fragments }] : [])]);
}

function badges(ctx, res) {
  const m = res.m, out = [];
  const add = (text, kind, title, open) => out.push(open
    ? h('button', { class: `badge ${kind}`, type: 'button', title, onClick: event => { event.stopPropagation(); ctx.nav(open); } }, text)
    : badge(text, kind, title));
  const guard = res.lists.find(list => list.kind === 'guard');
  const hooks = res.lists.filter(list => list.kind === 'hook');
  if (res.typeName) add(`τ ${res.typeName}`, 'b-type', 'Type — open', { view: 'types', id: res.typeName });
  if (res.permission) add(`§ ${res.permission}`, 'b-perm', 'Permission set — open', { view: 'perms', id: res.permission });
  if (m.val('anonymous') === true) add('anonymous', 'b-anon', 'Pre-authenticated URL: served without a token');
  if (guard) add('guard', 'b-guard', `Guard — ${plural(guard.steps.length, 'step')}, open`, { view: 'logic', id: guard.id });
  if (hooks.length) add(`hooks ${hooks.length}`, 'b-hooks', hooks.map(list => list.label.split(' › ').pop()).join(', '), { view: 'logic', id: hooks[0].id });
  if (m.has('deny')) add(`deny ${m.list('deny').join(' ')}`, 'b-deny', 'Operations this route refuses');
  if (m.has('notFound')) add(`404 ${m.str('notFound', 'code') ?? ''}`.trim(), 'b-nf', m.str('notFound', 'message') ?? 'Custom not-found error');
  if (m.val('delta') === true) add('delta', 'b-delta', 'Answers delta queries (adds a delta function)');
  if (m.has('media') && res.kind !== 'media') add('media', 'b-media', 'Has a media stream');
  if (m.has('upsert')) add('upsert', 'b-delta', 'PUT/PATCH creates a missing item');
  for (const fragment of m.uses) add(`⧉ ${fragment}`, 'b-frag', 'Uses this fragment — open', { view: 'routes', id: `fragments/${fragment}` });
  if (res.via && !m.uses.length) out.push(badge(`via ${res.via}`, 'b-frag', 'This route exists through a fragment'));
  return out;
}

function rows(ctx, resources, depth, out) {
  for (const res of resources) {
    const on = res.id === ctx.route.id;
    out.push(h('div', {
      class: on ? 'rt-row on' : 'rt-row', role: 'treeitem', tabIndex: on ? 0 : -1, vars: { '--depth': depth },
      dataset: { ft: `${res.name} ${res.url} ${res.kind} ${res.typeName ?? ''} ${res.permission ?? ''}`.toLowerCase(), ...(on ? { selected: '1' } : {}) },
      onClick: () => ctx.nav({ view: 'routes', id: res.id }),
    }, glyph(res.kind), h('span', { class: 'rt-name' }, (res.mode === 'collectionChildren' ? '⌂ ' : '') + res.name), res.method ? h('span', { class: 'rt-method' }, res.method) : null,
    h('span', { class: 'rt-url' }, res.url), h('span', { class: 'rt-badges' }, badges(ctx, res))));
    rows(ctx, res.children, depth + 1, out);
  }
  return out;
}

function overview(ctx) {
  const services = [...ctx.model.services.values()];
  return [
    h('header', { class: 'page-head' }, h('h1', null, 'Services'), h('span', { class: 'kindline' }, 'Pick a service for its route tree.')),
    table(['service · protocol', 'URL prefix', 'hosts', 'routes', 'auth', 'files'], services.map(service => [
      [h('b', null, service.name), h('span', { class: 'under' }, service.protocol)], h('code', null, brk(service.prefix || '/', '/')), few(service.hosts, 3, '.'), [...walk(service.resources)].length,
      h('span', { class: `auth auth-${service.auth.mode} nowrap`, title: service.auth.label }, `${AUTH_MARK[service.auth.mode]} ${service.auth.label.replace(/ \(.*/, '')}`), few(service.files),
    ]), i => ctx.nav({ view: 'routes', id: services[i].name })),
  ];
}

function main(ctx) {
  const { service } = current(ctx);
  if (!service) return overview(ctx);
  const all = [...walk(service.resources)];
  const kinds = new Map();
  for (const res of all) kinds.set(res.kind, (kinds.get(res.kind) ?? 0) + 1);
  const tree = h('div', {
    class: 'rt', role: 'tree',
    onKeydown: event => {
      if (!['ArrowDown', 'ArrowUp', 'Enter'].includes(event.key) || !event.target.classList.contains('rt-row')) return;
      event.preventDefault();
      if (event.key === 'Enter') return event.target.click();
      const visible = [...tree.querySelectorAll('.rt-row:not([hidden])')];
      visible[visible.indexOf(event.target) + (event.key === 'ArrowDown' ? 1 : -1)]?.focus();
    },
  }, rows(ctx, service.resources, 0, []));
  if (!ctx.route.id.includes('/') && tree.firstChild) tree.firstChild.tabIndex = 0;
  if (ctx.state.treeFilter) applyFilter(tree, ctx.state.treeFilter);
  const lists = service.pseudo ? [] : ownLists(ctx.model, service);
  return [
    h('header', { class: 'page-head' }, glyph('service'), h('h1', null, service.name),
      h('span', { class: 'kindline' }, service.pseudo ? 'Reusable resource trees, merged into every resource that names one in use:' : `${service.protocol} · ${service.hosts.join(', ') || 'no hosts'}`),
      service.pseudo ? null : h('span', { class: `auth auth-${service.auth.mode}` }, `${AUTH_MARK[service.auth.mode]} ${service.auth.label}`)),
    h('div', { class: 'bar' },
      filterBox('Filter routes: name, URL, kind, type, permission', ctx.state.treeFilter ?? '', text => { ctx.state.treeFilter = text; applyFilter(tree, text); }),
      h('span', { class: 'legend' }, [...kinds].map(([kind, count]) => h('span', null, glyph(kind), `${count} ${kind}`)))),
    all.length ? tree : h('p', { class: 'none' }, `No declared routes: the ${service.protocol} protocol handler serves this service.`),
    lists.length ? section(`Logic outside routes (${lists.length})`, listLinks(ctx, lists)) : null,
  ];
}

function serviceInspector(ctx, service) {
  const m = service.m, home = { home: 'hosts' };
  const global = ctx.model.root.val('settings', 'auth', 'requireToken');
  return [
    h('header', { class: 'insp-head' }, h('h2', null, service.name), h('span', { class: 'kindline' }, `${service.protocol} service`), sourceLinks(ctx, m)),
    fields(ctx, 'Service', m, [
      [['hosts'], { type: 'list', ...home }], [['audiences'], { type: 'list', ...home }], [['protocol'], { type: 'enum', options: PROTOCOLS, hint: 'odata', ...home }],
      [['basePath'], home], [['versions'], { type: 'list', ...home }], [['versionOptional'], { ...BOOL, ...home }],
      [['partitionByHost'], { ...BOOL, ...home }], [['delegatedOnly'], { ...BOOL, ...home }],
    ]),
    fields(ctx, 'Tokens', m, [
      [['anonymous'], { ...BOOL, ...home }],
      [['requireToken'], { type: 'bool', hint: `global: ${global ?? true}`, ...home }],
      [['missingToken', 'code'], { hint: '401 error code', ...home }], [['missingToken', 'message'], home],
      [['missingToken', 'challenge'], { hint: 'WWW-Authenticate value', ...home }],
    ]),
    h('p', { class: `auth auth-${service.auth.mode}` }, `${AUTH_MARK[service.auth.mode]} ${service.auth.label}`,
      service.auth.anonymousResources.length ? ` · ${plural(service.auth.anonymousResources.length, 'anonymous resource')}` : ''),
    fields(ctx, 'Unknown segment', m, [
      [['unknownSegment', 'status'], { type: 'number', hint: '404', ...home }], [['unknownSegment', 'code'], home],
      [['unknownSegment', 'message'], { hint: 'may contain {segment}', ...home }],
    ]),
    section('All keys', nodeTree(ctx, m, 0)),
    yamlSection(ctx, targetOf(ctx, m), programNames(ctx)),
  ];
}

function resourceInspector(ctx, res) {
  const m = res.m, home = res.kind === 'namespace' ? {} : { home: res.kind };
  const type = { type: 'type', ...home }, permission = { type: 'permission', ...home };
  const own = {
    collection: [[['collection'], { ...type, label: 'collection (type)' }]],
    singleton: [[['singleton'], { ...type, label: 'singleton (type)' }]],
    alias: [[['alias'], { label: 'alias (target)' }]],
    view: [[['view', 'type'], type], [['view', 'source']], [['view', 'where']]],
    action: [[['action', 'method'], { type: 'enum', options: METHODS, hint: 'POST' }], [['action', 'status'], { type: 'number' }], [['action', 'returns']], [['action', 'access']],
      [['action', 'permissions'], { type: 'permission' }]],
    function: [[['function', 'method'], { type: 'enum', options: METHODS, hint: 'GET' }], [['function', 'returns']], [['function', 'context']], [['function', 'permissions'], { type: 'permission' }]],
  }[res.kind] ?? [];
  const listing = res.kind === 'collection' || res.kind === 'view';
  const media = m.has('media') || res.kind === 'media';
  return [
    h('header', { class: 'insp-head' }, glyph(res.kind), h('h2', null, res.name), h('span', { class: 'kindline' }, `${res.kind}${res.method ? ` · ${res.method}` : ''}`),
      h('code', { class: 'url' }, res.url), sourceLinks(ctx, m)),
    fields(ctx, 'Route', m, [...own, [['permissions'], permission], [['anonymous'], { ...BOOL, ...home }], [['delegatedOnly'], { ...BOOL, ...home }],
      [['deny'], { type: 'list', hint: 'create, update, delete, …', ...home }], [['contextName'], { hint: res.name, ...home }]]),
    listing ? fields(ctx, 'Listing', m, [[['keys'], { type: 'list', hint: 'id', ...home }], [['orderBy'], home], [['pageSize'], { type: 'number', ...home }], [['listWhere'], home],
      [['listOmit'], { type: 'list', ...home }], [['delta'], { ...BOOL, ...home }], [['defaultChild'], home]]) : null,
    fields(ctx, 'Errors', m, [[['notFound', 'code'], home], [['notFound', 'message'], home], ...(listing ? [[['upsert', 'createdStatus'], { type: 'number', ...home }]] : [])]),
    media ? fields(ctx, 'Media', m, [[['media', 'property'], { hint: '_content', ...home }], [['media', 'contentTypeProperty'], home], [['media', 'contentType'], home],
      [['media', 'encoding'], home], [['media', 'expression'], home]]) : null,
    res.lists.length ? section(`Logic (${res.lists.length})`, listLinks(ctx, res.lists)) : null,
    section('All keys', nodeTree(ctx, m, 0)),
    yamlSection(ctx, targetOf(ctx, m), programNames(ctx)),
  ];
}

function inspector(ctx) {
  const { service, res } = current(ctx);
  if (res) return resourceInspector(ctx, res);
  if (service && !service.pseudo) return serviceInspector(ctx, service);
  if (service) {
    return [h('header', { class: 'insp-head' }, h('h2', null, 'fragments'), h('span', { class: 'kindline' }, 'top-level section'), sourceLinks(ctx, service.m)),
      section('All keys', nodeTree(ctx, service.m, 0)), yamlSection(ctx, targetOf(ctx, service.m), programNames(ctx))];
  }
  return [h('header', { class: 'insp-head idle' }, h('h2', null, 'Routes'), h('span', { class: 'kindline' }, 'Select a service, then a route.')),
    section('Legend', h('ul', { class: 'plain' }, ['collection', 'singleton', 'alias', 'view', 'action', 'function', 'media', 'namespace'].map(kind => h('li', null, glyph(kind), ' ', kind))),
      h('p', { class: 'note' }, '⌂ marks a route bound to the collection itself (collectionChildren), not to one of its items.'))];
}

export const routesView = { id: 'routes', title: 'Routes', side, main, inspector };
