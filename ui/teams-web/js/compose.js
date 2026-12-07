// Message composer with @mentions. The draft is plain text; picked mentions are tracked separately and turned into
// the Graph shape on send: body.content gets <at id="N">Name</at> and `mentions` gets one entry per occurrence:
//   { id: N, mentionText: Name, mentioned: { user: { id, displayName, userIdentityType: 'aadUser' } } }
import { h, avatar, svgIcon } from './dom.js';

const ESCAPES = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };
export function escapeHtml(text) {
  return String(text).replace(/[&<>"']/g, (c) => ESCAPES[c]);
}

/**
 * Builds a chatMessage create payload from a plain-text draft and the people picked via @mention.
 * Every "@Display Name" occurrence of a picked person becomes a mention; anything else is escaped text.
 */
export function buildMessage(text, picked = [], { subject } = {}) {
  const candidates = [...new Map(picked.filter((p) => p?.id && p?.displayName).map((p) => [p.id, p])).values()]
    .sort((a, b) => b.displayName.length - a.displayName.length); // longest name wins ("Alex W" vs "Alex Wilber")
  const mentions = [];
  let html = '';
  let plain = '';
  for (let i = 0; i < text.length;) {
    if (text[i] === '@') {
      const person = candidates.find((p) => text.startsWith(`@${p.displayName}`, i));
      if (person) {
        const id = mentions.length;
        mentions.push({
          id,
          mentionText: person.displayName,
          // Bots (installed Teams apps) are mentioned as applications; the channel delivers those to the bot.
          mentioned: person.kind === 'bot'
            ? { application: { id: person.id, displayName: person.displayName, applicationIdentityType: 'bot' } }
            : { user: { id: person.id, displayName: person.displayName, userIdentityType: 'aadUser' } },
        });
        html += `<at id="${id}">${escapeHtml(person.displayName)}</at>`;
        plain += person.displayName;
        i += person.displayName.length + 1;
        continue;
      }
    }
    const ch = text[i];
    html += ch === '\n' ? '<br>' : escapeHtml(ch);
    plain += ch;
    i += 1;
  }
  const payload = { body: { contentType: 'html', content: html } };
  if (mentions.length) payload.mentions = mentions;
  if (subject && subject.trim()) payload.subject = subject.trim();
  return { payload, plain };
}

/** Finds an active "@query" right before the caret: start of text or whitespace before '@', no line break. */
export function activeMentionQuery(text, caret) {
  const before = text.slice(0, caret);
  const at = before.lastIndexOf('@');
  if (at < 0) return null;
  if (at > 0 && !/\s/.test(before[at - 1])) return null;
  const query = before.slice(at + 1);
  if (query.length > 40 || /[\n\r]/.test(query) || /\s{2,}/.test(query)) return null;
  return { start: at, query };
}

export class Composer {
  /**
   * @param {object} options
   * @param {string} options.placeholder
   * @param {() => Array<{id:string, displayName:string, mail?:string}>} options.candidates  people to @mention
   * @param {(payload: object) => Promise<void>} options.onSend  receives the Graph create payload
   * @param {boolean} [options.withSubject]  channel posts: optional subject line
   * @param {string} [options.testId]
   */
  constructor({ placeholder, candidates, onSend, withSubject = false, testId = 'composer', compact = false }) {
    this.candidates = candidates;
    this.onSend = onSend;
    this.picked = [];
    this.matches = [];
    this.selected = 0;
    this.mention = null;
    this.busy = false;

    this.subject = withSubject ? h('input', { class: 'composer-subject', type: 'text', placeholder: 'Add a subject (optional)', maxlength: '200', 'aria-label': 'Subject' }) : null;
    this.input = h('textarea', {
      class: 'composer-input', rows: compact ? '1' : '2', placeholder, 'aria-label': placeholder,
      dataset: { testid: `${testId}-input` },
    });
    this.popup = h('ul', { class: 'mention-popup', role: 'listbox', hidden: true, dataset: { testid: `${testId}-mentions` } });
    this.error = h('div', { class: 'composer-error', role: 'alert', hidden: true });
    this.sendButton = h('button', { class: 'composer-send', type: 'button', title: 'Send (Enter)', 'aria-label': 'Send', dataset: { testid: `${testId}-send` }, onclick: () => this.send() }, svgIcon('send'));
    this.el = h('div', { class: `composer${compact ? ' compact' : ''}`, dataset: { testid: testId } },
      this.popup, this.subject, h('div', { class: 'composer-row' }, this.input, this.sendButton), this.error);

    this.input.addEventListener('input', () => this.updateMention());
    this.input.addEventListener('click', () => this.updateMention());
    this.input.addEventListener('keydown', (e) => this.keydown(e));
    this.input.addEventListener('blur', () => setTimeout(() => this.closePopup(), 150));
  }

  focus() {
    this.input.focus();
  }

  keydown(event) {
    if (!this.popup.hidden && this.matches.length) {
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault();
        const step = event.key === 'ArrowDown' ? 1 : -1;
        this.selected = (this.selected + step + this.matches.length) % this.matches.length;
        this.renderPopup();
        return;
      }
      if (event.key === 'Enter' || event.key === 'Tab') {
        event.preventDefault();
        this.pick(this.matches[this.selected]);
        return;
      }
      if (event.key === 'Escape') {
        event.preventDefault();
        this.closePopup();
        return;
      }
    }
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      this.send();
    }
  }

  updateMention() {
    const found = activeMentionQuery(this.input.value, this.input.selectionStart ?? this.input.value.length);
    if (!found) return this.closePopup();
    const q = found.query.toLowerCase();
    this.mention = found;
    this.matches = (this.candidates() || [])
      .filter((p) => p?.id && p.displayName)
      .filter((p) => !q || p.displayName.toLowerCase().includes(q) || (p.mail || '').toLowerCase().startsWith(q))
      .slice(0, 6);
    this.selected = 0;
    if (!this.matches.length) return this.closePopup();
    this.renderPopup();
  }

  renderPopup() {
    this.popup.replaceChildren(...this.matches.map((person, i) => h('li', {
      class: `mention-option${i === this.selected ? ' selected' : ''}`, role: 'option',
      'aria-selected': i === this.selected ? 'true' : 'false', dataset: { userId: person.id },
      onmousedown: (e) => { e.preventDefault(); this.pick(person); },
    }, avatar(person, { size: 24, square: person.kind === 'bot' }), h('span', { class: 'mention-name' }, person.displayName),
    person.kind === 'bot' ? h('span', { class: 'mention-mail' }, 'Bot') : person.mail ? h('span', { class: 'mention-mail' }, person.mail) : null)));
    this.popup.hidden = false;
  }

  closePopup() {
    this.popup.hidden = true;
    this.matches = [];
    this.mention = null;
  }

  pick(person) {
    if (!person || !this.mention) return;
    const value = this.input.value;
    const caret = this.input.selectionStart ?? value.length;
    const insert = `@${person.displayName} `;
    this.input.value = value.slice(0, this.mention.start) + insert + value.slice(caret);
    const pos = this.mention.start + insert.length;
    this.input.setSelectionRange(pos, pos);
    if (!this.picked.some((p) => p.id === person.id)) this.picked.push({ id: person.id, displayName: person.displayName, kind: person.kind });
    this.closePopup();
    this.input.focus();
  }

  async send() {
    const text = this.input.value.replace(/\s+$/, '');
    if (!text.trim() || this.busy) return;
    const { payload } = buildMessage(text, this.picked, { subject: this.subject?.value });
    this.busy = true;
    this.sendButton.disabled = true;
    this.error.hidden = true;
    try {
      await this.onSend(payload);
      this.input.value = '';
      if (this.subject) this.subject.value = '';
      this.picked = [];
    } catch (error) {
      this.error.textContent = `Could not send: ${error.message || error}`;
      this.error.hidden = false;
    } finally {
      this.busy = false;
      this.sendButton.disabled = false;
      this.input.focus();
    }
  }
}
