// Architecture map: hosts → services → top-level routes as one SVG schematic, with the auth posture of each service,
// the cross-service calls between them, and a table of what each file contributes in load order.
import { few, h, link, plural, s, section, table } from '../dom.js';
import { AUTH_MARK, letter } from './parts.js';

const HOST_W = 236, BOX_X = 250, BOX_W = 214, BOX_H = 66, GUTTER = 104, CHIP_W = 132, CHIP_H = 18, GAP = 5, PAD = 9, HEAD = 26;
const CHIPS_X = BOX_X + BOX_W + GUTTER;
const MAX_HOSTS = 5;

const trunc = (text, max) => (text.length > max ? text.slice(0, max - 1) + '…' : text);
const sizeOf = res => 1 + res.children.reduce((sum, child) => sum + sizeOf(child), 0);
const edgeKey = edge => `${edge.from}→${edge.to}`;
const opLists = (model, service) => [...model.lists.values()].filter(list => list.service === service.name && !list.res);

function lanes(model, width) {
  const cols = Math.max(1, Math.floor((width - CHIPS_X - 12) / (CHIP_W + GAP)));
  let y = HEAD;
  return [...model.services.values()].map(service => {
    const hostRows = Math.min(service.hosts.length, MAX_HOSTS + 1);
    const chipRows = Math.ceil(service.resources.length / cols);
    const height = Math.max(BOX_H, hostRows * 14, chipRows * (CHIP_H + GAP) - GAP) + 2 * PAD;
    const lane = { service, y, height, cy: y + height / 2, cols };
    y += height;
    return lane;
  });
}

function drawLane(ctx, lane, selected) {
  const { service, y, height, cy, cols } = lane;
  const boxY = cy - BOX_H / 2;
  const hosts = service.hosts.length > MAX_HOSTS + 1 ? [...service.hosts.slice(0, MAX_HOSTS), `+${service.hosts.length - MAX_HOSTS} more`] : service.hosts;
  const hostY = i => cy - (hosts.length - 1) * 7 + i * 14;
  const anon = service.auth.anonymousResources.length;
  const select = () => { ctx.state.edge = null; ctx.nav({ view: 'map', id: service.name }); };
  const open = res => ctx.nav({ view: 'routes', id: res ? res.id : service.name });
  const key = action => event => { if (event.key === 'Enter') action(); };
  const ops = opLists(ctx.model, service);

  return s('g', { class: selected === service.name ? 'lane on' : selected ? 'lane dim' : 'lane', dataset: selected === service.name ? { selected: '' } : null },
    s('rect', { class: 'lane-bg', x: 0, y, width: '100%', height }),
    hosts.map((host, i) => s('g', null,
      s('text', { class: 'host', x: HOST_W - 10, y: hostY(i) + 4, 'text-anchor': 'end' }, trunc(host, 34), s('title', null, i < MAX_HOSTS ? host : service.hosts.slice(MAX_HOSTS).join('\n'))),
      s('path', { class: 'wire', d: `M${HOST_W - 6} ${hostY(i)}H${HOST_W + 2}` }))),
    hosts.length ? s('path', { class: 'wire', d: `M${HOST_W + 2} ${hostY(0)}V${hostY(hosts.length - 1)}M${HOST_W + 2} ${cy}H${BOX_X}` }) : null,
    s('g', { class: `svc auth-${service.auth.mode}`, tabindex: 0, role: 'button', onClick: select, onDblclick: () => open(), onKeydown: key(select) },
      s('title', null, `${service.name}: ${service.auth.label}. Click to inspect, double-click for the route tree.`),
      s('rect', { class: 'svc-box', x: BOX_X, y: boxY, width: BOX_W, height: BOX_H }),
      s('text', { class: 'svc-name', x: BOX_X + 9, y: boxY + 17 }, trunc(service.name, 20)),
      s('text', { class: 'svc-proto', x: BOX_X + BOX_W - 8, y: boxY + 17, 'text-anchor': 'end' }, service.protocol),
      s('text', { class: 'svc-line', x: BOX_X + 9, y: boxY + 32 }, trunc((service.prefix || '/') + (service.versions.length ? `  ${service.versions.join(' ')}` : ''), 32)),
      s('text', { class: 'svc-auth', x: BOX_X + 9, y: boxY + 46 }, `${AUTH_MARK[service.auth.mode]} ${service.auth.label.replace(/ \(.*/, '')}${anon ? `  +${anon} anon ${anon === 1 ? 'route' : 'routes'}` : ''}`),
      s('text', { class: 'svc-line', x: BOX_X + 9, y: boxY + 59 }, trunc([...service.flags.filter(flag => flag !== 'anonymous'), plural(service.files.length, 'file')].join(' · '), 34))),
    service.resources.map((res, i) => {
      const x = CHIPS_X + (i % cols) * (CHIP_W + GAP), top = y + PAD + Math.floor(i / cols) * (CHIP_H + GAP);
      const count = sizeOf(res);
      return s('g', { class: res.m.val('anonymous') === true ? `chip k-${res.kind} anon` : `chip k-${res.kind}`, tabindex: 0, role: 'link', onClick: () => open(res), onKeydown: key(() => open(res)) },
        s('title', null, `${res.kind} ${res.url}${count > 1 ? ` — ${count} routes` : ''}`),
        s('rect', { x, y: top, width: CHIP_W, height: CHIP_H }),
        s('text', { class: 'chip-kind', x: x + 6, y: top + 13 }, letter(res.kind)),
        s('text', { class: 'chip-name', x: x + 19, y: top + 13 }, trunc(res.name, 13)),
        count > 1 ? s('text', { class: 'chip-count', x: x + CHIP_W - 5, y: top + 13, 'text-anchor': 'end' }, count) : null);
    }),
    service.resources.length ? null : s('text', { class: 'no-routes', x: CHIPS_X, y: cy + 4, tabindex: 0, role: 'link', onClick: () => open(), onKeydown: key(() => open()) },
      ops.length ? `${plural(ops.length, 'step list')} (${[...new Set(ops.map(list => list.kind))].join(', ')}) — no declared routes` : `built-in ${service.protocol} protocol handler — no declared routes`));
}

function drawEdges(ctx, rows, selected) {
  const index = new Map(rows.map((lane, i) => [lane.service.name, { lane, i, outs: 0, ins: 0 }]));
  const x = BOX_X + BOX_W;
  return ctx.model.edges.map(edge => {
    const from = index.get(edge.from), to = index.get(edge.to);
    if (!from || !to) return null;
    const y1 = from.lane.cy - 5 - Math.min(from.outs++, 4) * 5, y2 = to.lane.cy + 5 + Math.min(to.ins++, 4) * 5;
    const reach = 20 + Math.min(GUTTER - 34, Math.abs(from.i - to.i) * 9);
    const d = `M${x} ${y1}C${x + reach} ${y1},${x + reach} ${y2},${x + 5} ${y2}`;
    const on = ctx.state.edge === edgeKey(edge) || selected === edge.from || selected === edge.to;
    const pick = () => { ctx.state.edge = edgeKey(edge); ctx.nav({ view: 'map', id: '' }); };
    return s('g', { class: on ? 'edge on' : selected || ctx.state.edge ? 'edge dim' : 'edge', onClick: pick },
      s('title', null, `${edge.from} → ${edge.to}: ${plural(edge.sites.length, 'site')}`),
      s('path', { class: 'edge-hit', d }),
      s('path', { class: 'edge-line', d, 'marker-end': 'url(#arrow)' }));
  });
}

function fileRows(ctx) {
  const { model } = ctx;
  const main = ['services', 'types', 'programs', 'permissions'];
  const names = (sectionName, path) => [...(model.root.get(sectionName)?.entries ?? [])].filter(([, m]) => m.files.includes(path)).map(([name]) => name);
  const lists = [...model.lists.values()];
  return [...model.order, ...model.orphans].map((path, i) => [
    i < model.order.length ? String(i + 1) : '—',
    link(path, () => ctx.nav({ view: 'files', id: path })),
    few(names('services', path), 3, '-'),
    names('types', path).length || '',
    names('programs', path).length || '',
    names('permissions', path).length || '',
    lists.filter(list => (list.m.src ?? list.m.items[0]?.src)?.file === path).length || '',
    few([...model.root.entries].filter(([name, m]) => !main.includes(name) && m.files.includes(path)).map(([name]) => name), 3, '-'),
  ]);
}

function main(ctx) {
  const { model } = ctx;
  const rows = lanes(model, ctx.width);
  const last = rows[rows.length - 1];
  const height = last ? last.y + last.height : HEAD;
  const selected = model.services.has(ctx.route.id) ? ctx.route.id : null;
  const heading = (x, text, anchor) => s('text', { class: 'col-head', x, y: 16, 'text-anchor': anchor ?? 'start' }, text);
  return [
    h('div', { class: 'legend map-legend' },
      h('span', { class: 'auth-token' }, `${AUTH_MARK.token} token required`), h('span', { class: 'auth-tokenless' }, `${AUTH_MARK.tokenless} answers tokenless itself (requireToken: false)`),
      h('span', { class: 'auth-anonymous' }, `${AUTH_MARK.anonymous} anonymous service`), h('span', { class: 'auth-resources' }, '◍ dashed route: anonymous resource'),
      h('span', null, 'blue arrow: a step of one service touches another service\'s store')),
    h('div', { class: 'map-scroll' },
      s('svg', { class: 'map', width: Math.max(ctx.width - 2, CHIPS_X + CHIP_W + 12), height, role: 'img', 'aria-label': 'Hosts, services and top-level routes' },
        s('defs', null, s('marker', { id: 'arrow', viewBox: '0 0 8 8', refX: 7, refY: 4, markerWidth: 7, markerHeight: 7, orient: 'auto' }, s('path', { class: 'arrow', d: 'M0 0L8 4L0 8z' }))),
        heading(HOST_W - 10, 'HOSTS', 'end'), heading(BOX_X, 'SERVICE'), heading(BOX_X + BOX_W + 8, 'CALLS'), heading(CHIPS_X, 'TOP-LEVEL ROUTES'),
        rows.map(lane => drawLane(ctx, lane, selected)),
        drawEdges(ctx, rows, selected))),
    section(`Load order and contributions (${plural(model.order.length, 'file')})`,
      table(['#', 'file', 'services', 'types', 'programs', 'perm sets', 'steps', 'other sections'], fileRows(ctx))),
  ];
}

function edgeList(ctx, edges) {
  return h('ul', { class: 'refs' }, edges.map(edge => h('li', null,
    link(`${edge.from} → ${edge.to}`, () => { ctx.state.edge = edgeKey(edge); ctx.nav({ view: 'map', id: '' }); }), h('span', { class: 'count' }, edge.sites.length))));
}

function inspector(ctx) {
  const { model } = ctx;
  const service = model.services.get(ctx.route.id);
  if (service) {
    const out = model.edges.filter(edge => edge.from === service.name), into = model.edges.filter(edge => edge.to === service.name);
    return [
      h('header', { class: 'insp-head' }, h('h2', null, service.name), h('span', { class: 'kindline' }, `${service.protocol} service`),
        link('Open route tree →', () => ctx.nav({ view: 'routes', id: service.name }))),
      section('Reached at', h('ul', { class: 'plain mono' }, service.hosts.map(host => h('li', null, host + (service.prefix || '/'))))),
      section('Auth posture', h('p', { class: `auth auth-${service.auth.mode}` }, `${AUTH_MARK[service.auth.mode]} ${service.auth.label}`),
        service.auth.anonymousResources.length
          ? h('ul', { class: 'refs' }, service.auth.anonymousResources.map(res => h('li', null, link(res.url, () => ctx.nav({ view: 'routes', id: res.id })), h('span', { class: 'count' }, 'anonymous'))))
          : h('p', { class: 'none' }, 'No resource is marked anonymous.')),
      section('Contributed by', h('ul', { class: 'refs' }, service.files.map(path => h('li', null, link(path, () => ctx.nav({ view: 'files', id: path })))))),
      section(`Calls out (${out.length})`, out.length ? edgeList(ctx, out) : h('p', { class: 'none' }, 'No step touches another service.')),
      section(`Called by (${into.length})`, into.length ? edgeList(ctx, into) : h('p', { class: 'none' }, 'No other service touches this one.')),
    ];
  }
  const edge = model.edges.find(candidate => edgeKey(candidate) === ctx.state.edge);
  const modes = ['token', 'tokenless', 'anonymous'].map(mode => [mode, [...model.services.values()].filter(svc => svc.auth.mode === mode)]);
  const withAnon = [...model.services.values()].filter(svc => svc.auth.anonymousResources.length);
  return [
    h('header', { class: 'insp-head' }, h('h2', null, 'Architecture'), h('span', { class: 'kindline' },
      `${plural(model.services.size, 'service')} · ${plural(new Set([...model.services.values()].flatMap(svc => svc.hosts)).size, 'host')} · ${plural(model.resources.size - model.fragmentService.resources.reduce((sum, res) => sum + sizeOf(res), 0), 'route')}`)),
    edge ? section(`${edge.from} → ${edge.to} (${plural(edge.sites.length, 'site')})`,
      h('ul', { class: 'refs' }, edge.sites.map(site => h('li', null, link(site.label, () => ctx.nav(site.nav)))))) : null,
    section('Auth posture',
      h('p', { class: 'note' }, 'settings.auth.requireToken = ', h('b', null, String(model.root.val('settings', 'auth', 'requireToken') ?? 'unset (true)')), ' ', link('edit', () => ctx.nav({ view: 'config', id: 'settings' }))),
      modes.map(([mode, list]) => h('p', { class: `auth auth-${mode}` }, `${AUTH_MARK[mode]} ${mode === 'token' ? 'token required' : mode === 'tokenless' ? 'answers tokenless itself' : 'anonymous service'} (${list.length})`,
        h('span', { class: 'auth-names' }, list.map(svc => link(svc.name, () => ctx.nav({ view: 'map', id: svc.name })))))),
      h('p', { class: 'auth auth-resources' }, `◍ has anonymous resources (${withAnon.length})`,
        h('span', { class: 'auth-names' }, withAnon.map(svc => link(`${svc.name} +${svc.auth.anonymousResources.length}`, () => ctx.nav({ view: 'map', id: svc.name })))))),
    section(`Cross-service calls (${model.edges.length})`, h('p', { class: 'note' }, 'A step, view or alias that names another service\'s store path (service:/path).'), edgeList(ctx, model.edges)),
  ];
}

export const mapView = { id: 'map', title: 'Map', main, inspector };
