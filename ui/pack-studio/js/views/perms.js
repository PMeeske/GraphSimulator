// Permission sets: which scopes grant which access to which principal, the deny error and property restrictions.
import { brk, h, plural, section, table } from '../dom.js';
import { fields, nodeTree, sourceLinks, targetOf, usedBy, yamlSection } from '../forms.js';
import { glyph, sideList } from './parts.js';

const PRINCIPALS = ['self', 'other', 'app'];
const scopes = list => (list.length ? h('span', { class: 'scopes' }, list.map(scope => h('code', null, scope))) : h('span', { class: 'none' }, '—'));
const accessKeys = m => [...m.entries].filter(([key, child]) => key !== 'deny' && child.kind === 'map').map(([key]) => key);

function side(ctx) {
  const { model } = ctx;
  return sideList(ctx, 'Filter permission sets', [{ rows: [...model.permissions.keys()].map(name => ({
    kind: 'permission', label: name, detail: `${model.uses.permission.get(name)?.length ?? 0}×`, nav: { view: 'perms', id: name }, selected: name === ctx.route.id,
  })) }]);
}

function overview(ctx) {
  const { model } = ctx;
  const names = [...model.permissions.keys()];
  const count = (m, access) => PRINCIPALS.reduce((sum, principal) => sum + m.list(access, principal).length, 0);
  return [
    h('header', { class: 'page-head' }, h('h1', null, 'Permission sets'), h('span', { class: 'kindline' }, `${plural(names.length, 'set')} · settings.auth.enforcePermissions = ${model.root.val('settings', 'auth', 'enforcePermissions') ?? 'unset'}`)),
    table(['set', 'read scopes', 'write scopes', 'other access', 'restrict', 'used by', 'file'], names.map(name => {
      const m = model.permissions.get(name);
      return [h('b', null, name), count(m, 'read'), count(m, 'write'), m.kind === 'map' ? accessKeys(m).filter(key => key !== 'read' && key !== 'write').join(', ') : '',
        m.get('restrict')?.items.length || '', model.uses.permission.get(name)?.length ?? 0, brk(m.files.join(', '))];
    }), i => ctx.nav({ view: 'perms', id: names[i] })),
  ];
}

function main(ctx) {
  const { model } = ctx;
  const name = ctx.route.id, m = model.permissions.get(name);
  if (!m || m.kind !== 'map') return overview(ctx);
  const access = accessKeys(m);
  const principals = [...new Set([...PRINCIPALS, ...access.flatMap(key => [...m.get(key).entries.keys()])])];
  const restrict = m.get('restrict')?.kind === 'seq' ? m.get('restrict').items : [];
  return [
    h('header', { class: 'page-head' }, glyph('permission'), h('h1', null, name), h('span', { class: 'kindline' }, 'permission set')),
    section('Scopes that grant access', access.length
      ? table(['access', ...principals], access.map(key => [h('b', null, key), ...principals.map(principal => scopes(m.list(key, principal)))]))
      : h('p', { class: 'none' }, 'No access is declared.'),
    h('p', { class: 'note' }, 'self: the signed-in user acts on their own data · other: on someone else\'s · app: application permissions. Any one listed scope is enough.')),
    section('When denied', table(['code', 'message'], [[h('code', null, m.str('deny', 'code') ?? 'Authorization_RequestDenied'), m.str('deny', 'message') ?? 'Insufficient privileges to complete the operation.']]),
      m.has('deny') ? null : h('p', { class: 'note' }, 'Engine defaults; set deny.code / deny.message to change them.')),
    restrict.length ? section(`Property restrictions (${restrict.length})`, table(['with only these scopes', 'only', 'omit'],
      restrict.map(rule => [scopes(rule.list('permissions')), scopes(rule.list('only')), scopes(rule.list('omit'))]))) : null,
    usedBy(ctx, 'Used by', model.uses.permission.get(name)),
  ];
}

function inspector(ctx) {
  const m = ctx.model.permissions.get(ctx.route.id);
  if (!m || m.kind !== 'map') {
    return [h('header', { class: 'insp-head idle' }, h('h2', null, 'Permission sets'), h('span', { class: 'kindline' }, 'Select a set.')),
      h('p', { class: 'note' }, 'A resource names a set in permissions:. The set lists the scopes that allow read and write per principal, the error when none matches, and optional restrict rules that trim properties for weak scopes.')];
  }
  const lists = access => PRINCIPALS.map(principal => [[access, principal], { type: 'list', label: `${access}.${principal}`, hint: 'scopes, comma separated' }]);
  return [
    h('header', { class: 'insp-head' }, glyph('permission'), h('h2', null, ctx.route.id), h('span', { class: 'kindline' }, 'permission set'), sourceLinks(ctx, m)),
    fields(ctx, 'Read', m, lists('read')),
    fields(ctx, 'Write', m, lists('write')),
    fields(ctx, 'Deny', m, [[['deny', 'code'], { hint: 'Authorization_RequestDenied' }], [['deny', 'message'], { hint: 'Insufficient privileges…' }]]),
    section('All keys', nodeTree(ctx, m, 1)),
    yamlSection(ctx, targetOf(ctx, m), () => [...ctx.model.programs.keys()]),
  ];
}

export const permsView = { id: 'perms', title: 'Permissions', side, main, inspector };
