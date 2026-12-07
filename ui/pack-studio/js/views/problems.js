// Problems: the static diagnostics over all files, filterable by severity; a row opens the place it is about.
import { h, link, plural, section } from '../dom.js';
import { vocab } from '../dsl.js';
import { store } from '../store.js';

const SEVERITIES = ['error', 'warning', 'hint'];

function main(ctx) {
  const all = store.diagnostics;
  const only = ctx.state.only ?? null;
  const shown = only ? all.filter(diagnostic => diagnostic.severity === only) : all;
  const pick = severity => () => { ctx.state.only = severity; ctx.refresh(); };
  return [
    h('header', { class: 'page-head' }, h('h1', null, 'Problems'), h('span', { class: 'kindline' }, `${plural(all.length, 'finding')} in ${plural(store.files.size, 'file')}, checked on every edit`)),
    h('div', { class: 'bar' },
      h('button', { class: only ? 'chipbtn' : 'chipbtn on', type: 'button', onClick: pick(null) }, `all ${all.length}`),
      SEVERITIES.map(severity => h('button', { class: only === severity ? `chipbtn on sev ${severity}` : `chipbtn sev ${severity}`, type: 'button', onClick: pick(severity) },
        `${severity}s ${all.filter(diagnostic => diagnostic.severity === severity).length}`))),
    shown.length
      ? h('table', { class: 'grid problems' },
        h('thead', null, h('tr', null, ['severity', 'check', 'finding', 'location'].map(text => h('th', null, text)))),
        h('tbody', null, shown.map(diagnostic => h('tr', { class: 'pick', tabIndex: 0, onClick: () => ctx.nav(diagnostic.nav), onKeydown: event => { if (event.key === 'Enter') ctx.nav(diagnostic.nav); } },
          h('td', null, h('span', { class: `sev ${diagnostic.severity}` }, diagnostic.severity)), h('td', { class: 'mono' }, diagnostic.code), h('td', null, diagnostic.message),
          h('td', null, link(`${diagnostic.file}:${diagnostic.line}:${diagnostic.col}`, event => { event.stopPropagation(); ctx.nav({ view: 'files', id: diagnostic.file, line: diagnostic.line }); }, 'Open the file at this line'))))))
      : h('p', { class: 'none' }, only ? `No ${only}s.` : 'No findings: every file parses and every reference resolves.'),
  ];
}

function inspector() {
  const checks = [
    ['error', 'YAML syntax errors and duplicate keys, with line and column'],
    ['error', 'include: entries that do not exist'],
    ['error', 'run of an undeclared program; run without a literal name'],
    ['error', 'unknown step keyword or DSL function'],
    ['error', 'unbalanced quotes or brackets in steps, expressions and ${…} templates'],
    ['error', 'collection, singleton or view type not declared under types:'],
    ['error', 'unknown permission set; unknown fragment in use:'],
    ['warning', 'base: of a type that is not declared (the engine ignores it)'],
    ['hint', 'programs, fragments and permission sets nothing refers to; files the manifest does not include'],
  ];
  return [
    h('header', { class: 'insp-head' }, h('h2', null, 'What is checked'), h('span', { class: 'kindline' }, 'static, in the browser')),
    section('Checks', h('ul', { class: 'refs' }, checks.map(([severity, text]) => h('li', null, h('span', { class: `sev ${severity}` }, severity), h('span', null, text))))),
    section('Severity', h('ul', { class: 'plain' },
      h('li', null, h('b', null, 'error'), ' — the engine rejects it or it cannot work.'),
      h('li', null, h('b', null, 'warning'), ' — the engine silently ignores it.'),
      h('li', null, h('b', null, 'hint'), ' — possibly intentional.'))),
    section('DSL vocabulary', h('p', { class: 'note' }, `${vocab.steps.size} steps and ${vocab.functions.size} functions, from the ${vocab.source}.`),
      h('p', { class: 'note' }, 'These checks are lexical. The engine is the authority: every save loads the whole model with the real engine first.')),
  ];
}

export const problemsView = { id: 'problems', title: 'Problems', main, inspector };
