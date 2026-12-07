// Code editor: a textarea over a highlighted mirror, with DSL token colours, step/function/program completion,
// an optional line-number gutter with diagnostic marks, Tab indent, auto-indent and Ctrl/Cmd+Enter to apply.
import { fill, h } from './dom.js';
import { complete, tokenize } from './dsl.js';

const LAG_SIZE = 30000;   // above this the mirror is repainted after a pause instead of on every key

/**
 * codeEditor({ value, gutter, fillPane, programs: () => [names], onApply(text), onInput(text) })
 * → { el, value(), setMarks(Map line → { severity, message }), revealLine(n) }
 */
export function codeEditor({ value, gutter = false, fillPane = false, programs = () => [], onApply, onInput }) {
  const mirror = h('pre', { class: 'code-hl' });
  const area = h('textarea', { class: 'code-in', spellcheck: false, wrap: 'off', autocapitalize: 'off', autocomplete: 'off', value, ariaLabel: 'YAML source' });
  const popup = h('ul', { class: 'complete', hidden: true });
  const numbers = gutter ? h('div', { class: 'code-gutter' }) : null;
  const el = h('div', { class: fillPane ? 'code fill' : 'code' }, numbers, h('div', { class: 'code-body' }, mirror, area, popup));
  let marks = new Map(), target = 0, painted = '', timer = 0;
  let items = [], active = 0, from = 0;

  function paintGutter() {
    if (!numbers) return;
    const count = area.value.split('\n').length;
    const signature = `${count}|${target}|${[...marks.keys()].join()}`;
    if (signature === painted) return;
    painted = signature;
    fill(numbers, Array.from({ length: count }, (_, i) => {
      const mark = marks.get(i + 1);
      return h('div', { class: ['ln', mark?.severity, i + 1 === target && 'target'].filter(Boolean).join(' '), title: mark?.message }, i + 1);
    }));
  }

  function paint() {
    fill(mirror, tokenize(area.value).map(token => (token.kind === 'ws' || token.kind === 'ident' ? token.text : h('span', { class: 't-' + token.kind }, token.text))), '\n');
    if (!fillPane) area.rows = Math.min(Math.max(area.value.split('\n').length, 2), 32);
    paintGutter();
    sync();
  }

  function sync() {
    mirror.scrollTop = area.scrollTop;
    mirror.scrollLeft = area.scrollLeft;
    if (numbers) numbers.scrollTop = area.scrollTop;
    popup.style.setProperty('--sx', `${area.scrollLeft}px`);
    popup.style.setProperty('--sy', `${area.scrollTop}px`);
  }

  function paintPopup() {
    fill(popup, items.map((item, i) => h('li', { class: i === active ? 'on' : null, onMousedown: event => { event.preventDefault(); accept(i); } },
      h('span', { class: 't-' + (item.kind === 'program' ? 'key' : item.kind) }, item.label), h('small', null, item.kind))));
  }

  function suggest() {
    const caret = area.selectionStart;
    ({ items, from } = area.selectionEnd === caret ? complete(area.value, caret, programs()) : { items: [], from: caret });
    active = 0;
    popup.hidden = items.length === 0;
    if (popup.hidden) return;
    const before = area.value.slice(0, from);
    popup.style.setProperty('--row', before.split('\n').length);
    popup.style.setProperty('--col', from - before.lastIndexOf('\n') - 1);
    paintPopup();
  }

  function changed(withSuggestions) {
    clearTimeout(timer);
    if (area.value.length > LAG_SIZE) {
      el.classList.add('lag');
      timer = setTimeout(() => { paint(); el.classList.remove('lag'); }, 180);
    } else paint();
    if (withSuggestions) suggest(); else popup.hidden = true;
    onInput?.(area.value);
  }

  function insert(text, start = area.selectionStart) {
    area.setRangeText(text, start, area.selectionEnd, 'end');
    changed(false);
  }

  function accept(index) {
    insert(items[index].label, from);
    area.focus();
  }

  area.addEventListener('input', () => changed(true));
  area.addEventListener('scroll', sync);
  area.addEventListener('blur', () => { popup.hidden = true; });
  area.addEventListener('keydown', event => {
    const open = !popup.hidden;
    const plain = !event.shiftKey && !event.ctrlKey && !event.metaKey && !event.altKey;
    if ((event.ctrlKey || event.metaKey) && event.key === 'Enter') onApply?.(area.value);
    else if (open && (event.key === 'ArrowDown' || event.key === 'ArrowUp')) {
      active = (active + (event.key === 'ArrowDown' ? 1 : items.length - 1)) % items.length;
      paintPopup();
    } else if (open && plain && (event.key === 'Tab' || event.key === 'Enter')) accept(active);
    else if (open && event.key === 'Escape') { popup.hidden = true; event.stopPropagation(); }
    else if (plain && event.key === 'Tab') insert('  ');
    else if (plain && event.key === 'Enter') {
      const lineStart = area.value.lastIndexOf('\n', area.selectionStart - 1) + 1;
      const indent = /^ */.exec(area.value.slice(lineStart))[0].length;
      insert('\n' + ' '.repeat(Math.min(indent, area.selectionStart - lineStart)));
    } else return;
    event.preventDefault();
  });

  paint();
  return {
    el,
    value: () => area.value,
    setMarks(next) { marks = next; paintGutter(); },
    /** Scrolls to a 1-based line, marks it in the gutter and puts the caret there. */
    revealLine(line) {
      const lines = area.value.split('\n');
      const start = lines.slice(0, line - 1).reduce((sum, text) => sum + text.length + 1, 0);
      target = line;
      paintGutter();
      area.focus({ preventScroll: true });
      area.setSelectionRange(start, start + (lines[line - 1]?.length ?? 0));
      area.scrollTop = Math.max(0, (line - 6) * parseFloat(getComputedStyle(area).lineHeight));
      sync();
    },
  };
}
