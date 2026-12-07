// The effective model: all pack files merged in include order (objects merge, lists concatenate, scalars replace),
// fragments expanded under services, and the indexes the views read (routes, step lists, call graph, where-used).
// Every model node keeps its source nodes, so each value can be traced to a file and edited in place.
import { isMap, isSeq } from '../vendor/yaml/browser/index.js';
import { buildFlow, walkFlow } from './flow.js';
import { engineValue, keyText } from './yamlsrc.js';

export class MNode {
  constructor(key = '', parent = null) {
    this.key = key;
    this.parent = parent;
    this.kind = 'scalar';
    this.value = null;
    this.entries = new Map();
    this.items = [];
    this.srcs = [];      // { file, node, pair, flow } per contributing file; the last one is the effective source
    this.via = null;     // fragment name when the node exists only through `use:`
    this.uses = [];      // fragment names of a resolved `use:`
  }

  get src() { return this.srcs[this.srcs.length - 1] ?? null; }
  get files() { return [...new Set(this.srcs.map(s => s.file))]; }

  get(...path) {
    let m = this;
    for (const key of path) {
      m = m.kind === 'map' ? m.entries.get(key) : m.kind === 'seq' ? m.items[key] : undefined;
      if (!m) return undefined;
    }
    return m;
  }

  has(key) { return this.kind === 'map' && this.entries.has(key); }
  val(...path) { const m = this.get(...path); return m?.kind === 'scalar' ? m.value : undefined; }
  str(...path) { const v = this.val(...path); return v == null ? undefined : String(v); }
  list(...path) { const m = this.get(...path); return m?.kind === 'seq' ? m.items.map(i => (i.kind === 'scalar' ? String(i.value) : JSON.stringify(i.js()))) : []; }

  js() {
    if (this.kind === 'map') return Object.fromEntries([...this.entries].map(([k, v]) => [k, v.js()]));
    return this.kind === 'seq' ? this.items.map(i => i.js()) : this.value;
  }

  path() {
    const keys = [];
    for (let m = this; m.parent; m = m.parent) keys.unshift(m.key);
    return keys;
  }
}

function setKind(m, kind) {
  if (m.kind === kind) return;
  m.kind = kind;
  m.entries = new Map();
  m.items = [];
  m.value = null;
}

function mergeAst(target, file, node, pair, flow) {
  target.srcs.push({ file, node, pair, flow });
  if (isMap(node)) {
    setKind(target, 'map');
    for (const p of node.items) {
      const key = keyText(p.key);
      let child = target.entries.get(key);
      if (!child) target.entries.set(key, child = new MNode(key, target));
      mergeAst(child, file, p.value, p, flow || node.flow === true);
    }
  } else if (isSeq(node)) {
    setKind(target, 'seq');
    for (const item of node.items) {
      const child = new MNode(target.items.length, target);
      target.items.push(child);
      mergeAst(child, file, item, null, flow || node.flow === true);
    }
  } else {
    setKind(target, 'scalar');
    target.value = engineValue(node);
  }
}

function clone(m, parent, via) {
  const copy = new MNode(m.key, parent);
  Object.assign(copy, { kind: m.kind, value: m.value, srcs: m.srcs, via, uses: m.uses });
  for (const [key, child] of m.entries) copy.entries.set(key, clone(child, copy, via));
  copy.items = m.items.map(child => clone(child, copy, via));
  return copy;
}

function overlay(target, source, via) {
  for (const [key, child] of source.entries) {
    const mine = target.entries.get(key);
    if (mine?.kind === 'map' && child.kind === 'map') { overlay(mine, child, via); mine.srcs = [...mine.srcs, ...child.srcs]; mine.via = via; }
    else if (mine?.kind === 'seq' && child.kind === 'seq') {
      for (const item of child.items) { const copy = clone(item, mine, via); copy.key = mine.items.length; mine.items.push(copy); }
    } else target.entries.set(key, clone(child, target, via));
  }
}

/** Resolves `use:` (SimulationModel.ExpandFragments): fragment first, then the object's own keys. */
function expandFragments(m, fragments, depth, unknown) {
  if (depth > 64) return m;
  if (m.kind === 'map' && m.entries.has('use')) {
    const use = m.entries.get('use');
    const names = use.kind === 'seq' ? use.items.map(i => String(i.value)) : [String(use.value)];
    const effective = new MNode(m.key, m.parent);
    Object.assign(effective, { kind: 'map', srcs: m.srcs, via: m.via, uses: names, useNode: use });
    for (const name of names) {
      const fragment = fragments.get(name);
      if (fragment?.kind === 'map') overlay(effective, fragment, name); else unknown.push({ name, m: use });
    }
    m.entries.delete('use');
    overlay(effective, m, m.via);
    m = effective;
  }
  for (const [key, child] of m.entries) m.entries.set(key, expandFragments(child, fragments, depth + 1, unknown));
  m.items = m.items.map(child => expandFragments(child, fragments, depth + 1, unknown));
  return m;
}

const KINDS = ['collection', 'singleton', 'alias', 'view', 'action', 'function', 'media'];
const STORE_PATH = /(?:^|[^\w/.:-])([A-Za-z][\w-]*):\/(?!\/)/g;

function* strings(m) {
  if (m.kind === 'scalar') { if (typeof m.value === 'string') yield m; return; }
  for (const child of m.kind === 'map' ? m.entries.values() : m.items) yield* strings(child);
}

function globToRegExp(pattern) {
  return new RegExp('^' + pattern.replace(/[.+^${}()|[\]\\]/g, '\\$&').replaceAll('*', '[^/]*').replaceAll('?', '[^/]') + '$');
}

/** Include closure of the manifest, in the order the engine merges files (SimulationModel.LoadInto). */
function loadOrder(files, manifest) {
  const order = [], missing = [], visited = new Set();
  const visit = path => {
    if (visited.has(path)) return;
    visited.add(path);
    const file = files.get(path);
    if (!file) return;
    order.push(path);
    const include = isMap(file.doc.contents) ? file.doc.contents.get('include', true) : null;
    if (!isSeq(include)) return;
    const dir = path.includes('/') ? path.slice(0, path.lastIndexOf('/') + 1) : '';
    for (const item of include.items) {
      const parts = [];
      for (const part of (dir + String(engineValue(item))).split('/')) {
        if (part === '..') parts.pop(); else if (part && part !== '.') parts.push(part);
      }
      const target = parts.join('/');
      const matches = /[*?]/.test(target) ? [...files.keys()].filter(p => globToRegExp(target).test(p)).sort() : files.has(target) ? [target] : [];
      if (matches.length === 0 && !/[*?]/.test(target)) missing.push({ entry: target, file: path, node: item });
      matches.forEach(visit);
    }
  };
  visit(manifest);
  return { order, missing, orphans: [...files.keys()].filter(p => !visited.has(p)).sort() };
}

function routeUrl(res) {
  const parent = res.parent;
  if (!parent) return res.service.prefix + '/' + res.name;
  const entity = res.mode === 'children' && (parent.kind === 'collection' || parent.kind === 'view');
  const keys = parent.m.list('keys');
  const key = keys.length && keys.join() !== 'id' ? keys.join('|') : `${parent.typeName ?? parent.name}-id`;
  return parent.url + (entity ? `/{${key}}` : '') + '/' + res.name;
}

function* descendants(resources) {
  for (const res of resources) { yield res; yield* descendants(res.children); }
}

/**
 * How a service treats a request without a token (SimulationEngine.RequiresToken): `anonymous` runs everything as the
 * system caller, else the service's own `requireToken`, else settings.auth.requireToken, else true.
 */
function authPosture(service, globalRequire) {
  const own = service.m.val('requireToken');
  const mode = service.m.val('anonymous') === true ? 'anonymous' : (typeof own === 'boolean' ? own : globalRequire !== false) ? 'token' : 'tokenless';
  const origin = typeof own === 'boolean' ? 'service requireToken' : 'global default';
  return {
    mode,
    anonymousResources: [...descendants(service.resources)].filter(res => res.m.val('anonymous') === true),
    label: { anonymous: 'anonymous service', token: `token required (${origin})`, tokenless: `answers tokenless (${origin})` }[mode],
  };
}

export function buildModel(files, manifest) {
  const { order, missing, orphans } = loadOrder(files, manifest);
  const root = new MNode();
  root.kind = 'map';
  for (const path of order) {
    const contents = files.get(path).doc.contents;
    if (!isMap(contents)) continue;
    for (const pair of contents.items) {
      const key = keyText(pair.key);
      if (key === 'include' || key === 'apiVersion' || key === 'kind') continue;
      let child = root.entries.get(key);
      if (!child) root.entries.set(key, child = new MNode(key, root));
      mergeAst(child, path, pair.value, pair, false);
    }
  }

  const section = name => (root.get(name)?.kind === 'map' ? root.get(name).entries : new Map());
  const model = {
    root, files, manifest, order, orphans, missingIncludes: missing, unknownFragments: [],
    services: new Map(), types: section('types'), permissions: section('permissions'), fragments: section('fragments'),
    programs: new Map(), lists: new Map(), resources: new Map(),
    uses: { type: new Map(), permission: new Map(), fragment: new Map(), program: new Map() },
    edges: [],
  };
  const use = (index, name, ref) => { if (!index.has(name)) index.set(name, []); index.get(name).push(ref); };

  // Step lists are registered once per source node, so a fragment's logic appears once however often it is used.
  const bySource = new Map();
  const addList = (m, kind, label, context) => {
    if (!m || (m.kind === 'scalar' && m.value === null)) return null;
    const src = m.kind === 'seq' && m.items.length ? m.items[0].src : m.src;
    const sourceKey = `${src.file}:${src.node?.range?.[0] ?? src.pair?.key.range[0]}`;
    let list = bySource.get(sourceKey);
    if (!list) {
      const id = kind === 'program' ? `program:${m.key}` : m.path().join('/');
      list = { id, kind, label, m, steps: buildFlow(m), service: context.service ?? null, res: context.res ?? null, type: context.type ?? null, runs: new Set() };
      for (const step of walkFlow(list.steps)) if (step.kind === 'run' && step.target) list.runs.add(step.target);
      bySource.set(sourceKey, list);
      model.lists.set(id, list);
    }
    return list;
  };
  const addHooks = (hooks, label, context) => {
    if (hooks?.kind !== 'map') return [];
    return [...hooks.entries].map(([name, m]) => addList(m, 'hook', `${label} › ${name}`, context)).filter(Boolean);
  };

  for (const [name, m] of section('programs')) model.programs.set(name, addList(m, 'program', name, {}) ?? { id: `program:${name}`, kind: 'program', label: name, m, steps: [], runs: new Set() });
  for (const [name, m] of model.types) addHooks(m.get('hooks'), `type ${name}`, { type: name });

  const buildRes = (name, m, parent, service, mode) => {
    const kind = KINDS.find(k => m.has(k)) ?? 'namespace';
    const res = { name, kind, m, parent, service, mode, children: [], lists: [], via: m.via };
    const typeName = kind === 'view' ? m.val('view', 'type') : kind === 'collection' || kind === 'singleton' ? m.val(kind) : undefined;
    res.typeName = typeof typeName === 'string' ? typeName : undefined;
    res.url = routeUrl(res);
    res.id = (parent ? parent.id + '/' : service.name + '/') + (mode === 'collectionChildren' ? '~' : '') + name;
    res.label = `${service.name} ${res.url}`;
    const context = { service: service.name, res };
    const op = kind === 'action' || kind === 'function' ? m.get(kind) : null;
    res.permission = m.str('permissions') ?? op?.str('permissions');
    res.method = op ? (op.str('method') ?? (kind === 'action' ? 'POST' : 'GET')).toUpperCase() : null;
    res.lists.push(...[addList(m.get('guard'), 'guard', `${res.label} › guard`, context), op && addList(op.get('steps'), kind, res.label, context)].filter(Boolean),
      ...addHooks(m.get('hooks'), res.label, context));
    if (res.typeName) use(model.uses.type, res.typeName, { kind: 'resource', res, label: res.label });
    const returns = op?.str('returns');
    if (returns && model.types.has(returns)) use(model.uses.type, returns, { kind: 'resource', res, label: `${res.label} (returns)` });
    if (res.permission) use(model.uses.permission, res.permission, { kind: 'resource', res, label: res.label });
    for (const fragment of m.uses) use(model.uses.fragment, fragment, { kind: 'resource', res, label: res.label });
    model.resources.set(res.id, res);
    for (const group of ['children', 'collectionChildren']) {
      for (const [childName, child] of m.get(group)?.kind === 'map' ? m.get(group).entries : []) {
        if (child.kind === 'map') res.children.push(buildRes(childName, child, res, service, group));
      }
    }
    return res;
  };

  // Fragments first: their step lists are owned by the fragment, not by whichever resource happens to use it first.
  const fragmentService = { name: 'fragments', prefix: '…', m: root.get('fragments'), pseudo: true, hosts: [], files: root.get('fragments')?.files ?? [], resources: [] };
  for (const [name, m] of model.fragments) if (m.kind === 'map') fragmentService.resources.push(buildRes(name, m, null, fragmentService, 'top'));
  model.fragmentService = fragmentService;

  if (root.get('services')?.kind === 'map') expandFragments(root.get('services'), model.fragments, 0, model.unknownFragments);
  for (const [name, m] of section('services')) {
    if (m.kind !== 'map') continue;
    const versions = m.list('versions');
    const basePath = (m.str('basePath') ?? '').replace(/^\/+|\/+$/g, '');
    const service = {
      name, m, hosts: m.list('hosts'), protocol: m.str('protocol') ?? 'odata', versions, basePath, files: m.files, resources: [],
      prefix: (basePath ? '/' + basePath : '') + (versions.length ? (m.val('versionOptional') === true ? '/[{version}]' : '/{version}') : ''),
      flags: ['anonymous', 'partitionByHost', 'versionOptional', 'delegatedOnly'].filter(flag => m.val(flag) === true),
    };
    for (const [resName, res] of m.get('resources')?.kind === 'map' ? m.get('resources').entries : []) {
      if (res.kind === 'map') service.resources.push(buildRes(resName, res, null, service, 'top'));
    }
    service.auth = authPosture(service, root.val('settings', 'auth', 'requireToken'));
    for (const group of ['operations', 'tools']) {
      for (const [opName, op] of m.get(group)?.kind === 'map' ? m.get(group).entries : []) {
        addList(op.get?.('steps'), group.slice(0, -1), `${name} ${group.slice(0, -1)} ${opName}`, { service: name });
      }
    }
    addList(m.get('agent', 'steps'), 'agent', `${name} agent`, { service: name });
    model.services.set(name, service);
  }

  for (const [name, m] of section('agents')) addList(m.get?.('steps'), 'agent', `agent ${name}`, {});
  for (const [provider, p] of root.get('azure', 'providers')?.kind === 'map' ? root.get('azure', 'providers').entries : []) {
    for (const [typeName, t] of p.get('resourceTypes')?.kind === 'map' ? p.get('resourceTypes').entries : []) {
      const label = `arm ${provider}/${typeName}`;
      addHooks(t.get('hooks'), label, { service: 'arm' });
      for (const [action, m] of t.get('actions')?.kind === 'map' ? t.get('actions').entries : []) addList(m, 'action', `${label} › ${action}`, { service: 'arm' });
    }
  }
  if (root.get('seed')?.kind === 'seq') addList(root.get('seed'), 'seed', 'seed', {});

  for (const [name, m] of model.types) {
    const base = m.str('base');
    if (base) use(model.uses.type, base, { kind: 'type', name, label: `type ${name} (base)` });
  }
  for (const list of model.lists.values()) for (const target of list.runs) use(model.uses.program, target, { kind: 'list', list, label: list.label });

  model.edges = crossServiceEdges(model);
  return model;
}

/** Services reached by a `service:/path` store path, attributed to the services whose requests can run that logic. */
function crossServiceEdges(model) {
  // Which services can end up running a program or a type's hooks.
  const programOwners = new Map(), typeOwners = new Map();
  const own = (index, key, service) => { if (!index.has(key)) index.set(key, new Set()); const set = index.get(key); const before = set.size; set.add(service); return set.size > before; };
  for (const [typeName, refs] of model.uses.type) for (const ref of refs) if (ref.res && !ref.res.service.pseudo) own(typeOwners, typeName, ref.res.service.name);
  const ownersOf = list => (list.service ? [list.service] : list.kind === 'program' ? [...(programOwners.get(list.label) ?? [])] : list.type ? [...(typeOwners.get(list.type) ?? [])] : []);
  for (let changed = true; changed;) {
    changed = false;
    for (const list of model.lists.values()) {
      for (const service of ownersOf(list)) for (const target of list.runs) changed = own(programOwners, target, service) || changed;
    }
  }

  const edges = new Map();
  const scan = (m, owners, label, nav) => {
    for (const text of strings(m)) {
      for (const match of text.value.matchAll(STORE_PATH)) {
        const to = match[1];
        if (!model.services.has(to)) continue;
        for (const from of owners) {
          if (from === to || from === 'fragments') continue;
          const key = `${from}→${to}`;
          if (!edges.has(key)) edges.set(key, { from, to, sites: [] });
          const edge = edges.get(key);
          if (!edge.sites.some(site => site.label === label)) edge.sites.push({ label, nav });
        }
      }
    }
  };
  for (const list of model.lists.values()) scan(list.m, ownersOf(list), list.label, { view: 'logic', id: list.id });
  for (const res of model.resources.values()) {
    if (res.service.pseudo) continue;
    for (const key of ['view', 'alias', 'listWhere', 'media']) if (res.m.get(key)) scan(res.m.get(key), [res.service.name], `${res.label} › ${key}`, { view: 'routes', id: res.id });
  }
  for (const [name, m] of model.types) {
    for (const key of ['properties', 'defaults']) if (m.get(key)) scan(m.get(key), [...(typeOwners.get(name) ?? [])], `type ${name} › ${key}`, { view: 'types', id: name });
  }
  return [...edges.values()];
}

/** Base chain of a type, nearest first; stops at an unknown base or a cycle. */
export function baseChain(model, name) {
  const chain = [];
  for (let base = model.types.get(name)?.str('base'); base && model.types.has(base) && !chain.includes(base) && base !== name; base = model.types.get(base).str('base')) chain.push(base);
  return chain;
}

/** A type's effective members of one section (properties, navigation, defaults, hooks): name → { m, from }. */
export function typeMembers(model, name, sectionName) {
  const members = new Map();
  for (const typeName of [...baseChain(model, name).reverse(), name]) {
    const section = model.types.get(typeName)?.get(sectionName);
    for (const [key, m] of section?.kind === 'map' ? section.entries : []) members.set(key, { m, from: typeName });
  }
  return members;
}

/** { file, line, col } of a model node's effective source, 1-based. */
export function locate(model, m) {
  const src = m?.src;
  if (!src) return null;
  const offset = src.node?.range?.[0] ?? src.pair?.key.range[0] ?? 0;
  const pos = model.files.get(src.file)?.lineCounter.linePos(offset);
  return { file: src.file, line: pos?.line ?? 1, col: pos?.col ?? 1 };
}

/** Searchable entries: [{ kind, name, detail, nav, text }]. */
export function searchIndex(model) {
  const entries = [];
  for (const service of model.services.values()) entries.push({ kind: 'service', name: service.name, detail: service.hosts.join(', '), nav: { view: 'routes', id: service.name }, text: '' });
  for (const res of model.resources.values()) entries.push({ kind: res.kind, name: res.name, detail: res.label, nav: { view: 'routes', id: res.id }, text: res.url });
  for (const name of model.types.keys()) entries.push({ kind: 'type', name, detail: model.types.get(name).str('odataType') ?? '', nav: { view: 'types', id: name }, text: '' });
  for (const name of model.permissions.keys()) entries.push({ kind: 'permission', name, detail: 'permission set', nav: { view: 'perms', id: name }, text: '' });
  for (const list of model.lists.values()) {
    entries.push({ kind: list.kind, name: list.kind === 'program' ? list.label : list.label.split(' › ').pop(), detail: list.label, nav: { view: 'logic', id: list.id },
      text: [...strings(list.m)].map(s => s.value).join('\n') });
  }
  for (const path of model.files.keys()) entries.push({ kind: 'file', name: path, detail: 'pack file', nav: { view: 'files', id: path }, text: '' });
  return entries;
}
