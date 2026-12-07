// "New chat" dialog: people picker over the directory (GET /users), optional group name, optional first message.
import { h, avatar, svgIcon } from './dom.js';

export function openNewChat({ users, meId, onCreate }) {
  const selected = new Map();
  const people = users.filter((u) => u.id && u.id !== meId);
  const chips = h('span', { class: 'chips' });
  const search = h('input', { class: 'picker-input', type: 'text', placeholder: 'Enter name or email', 'aria-label': 'Add people', dataset: { testid: 'newchat-search' } });
  const results = h('ul', { class: 'picker-results', role: 'listbox', dataset: { testid: 'newchat-results' } });
  const topic = h('input', { class: 'picker-topic', type: 'text', placeholder: 'Group name (optional)', maxlength: '120', hidden: true, dataset: { testid: 'newchat-topic' } });
  const first = h('textarea', { class: 'picker-first', rows: '2', placeholder: 'Type your first message (optional)', dataset: { testid: 'newchat-message' } });
  const error = h('div', { class: 'composer-error', role: 'alert', hidden: true });
  const create = h('button', { class: 'primary', type: 'button', disabled: true, dataset: { testid: 'newchat-create' } }, 'Start chat');
  const close = () => overlay.remove();
  const cancel = h('button', { type: 'button', onclick: close }, 'Cancel');

  function renderChips() {
    chips.replaceChildren(...[...selected.values()].map((u) => h('span', { class: 'chip' }, u.displayName,
      h('button', { type: 'button', class: 'chip-remove', 'aria-label': `Remove ${u.displayName}`, onclick: () => { selected.delete(u.id); update(); } }, svgIcon('close')))));
  }

  function renderResults() {
    const q = search.value.trim().toLowerCase();
    const matches = people
      .filter((u) => !selected.has(u.id))
      .filter((u) => !q || u.displayName.toLowerCase().includes(q) || (u.mail || '').toLowerCase().includes(q) || (u.userPrincipalName || '').toLowerCase().includes(q))
      .slice(0, 8);
    results.replaceChildren(...matches.map((u) => h('li', {},
      h('button', {
        type: 'button', class: 'picker-option', dataset: { userId: u.id, testid: 'newchat-option' },
        onclick: () => { selected.set(u.id, u); search.value = ''; update(); search.focus(); },
      }, avatar(u, { size: 28 }), h('span', { class: 'persona-text' }, h('span', { class: 'persona-name' }, u.displayName),
        h('span', { class: 'persona-sub' }, [u.jobTitle, u.mail].filter(Boolean).join(' · ')))))));
  }

  function update() {
    renderChips();
    renderResults();
    topic.hidden = selected.size < 2;
    create.disabled = selected.size === 0;
  }

  create.addEventListener('click', async () => {
    create.disabled = true;
    error.hidden = true;
    try {
      await onCreate({
        memberIds: [...selected.keys()],
        topic: topic.hidden ? '' : topic.value.trim(),
        firstMessage: first.value.trim(),
      });
      close();
    } catch (e) {
      error.textContent = `Could not create the chat: ${e.message || e}`;
      error.hidden = false;
      create.disabled = false;
    }
  });
  search.addEventListener('input', renderResults);
  search.addEventListener('keydown', (e) => {
    if (e.key === 'Enter') {
      e.preventDefault();
      results.querySelector('button')?.click();
    }
  });

  const dialog = h('div', { class: 'dialog', role: 'dialog', 'aria-modal': 'true', 'aria-label': 'New chat', dataset: { testid: 'newchat' } },
    h('h2', {}, 'New chat'),
    h('label', { class: 'picker-to' }, h('span', { class: 'muted' }, 'To:'), chips, search),
    results, topic, first, error,
    h('div', { class: 'dialog-actions' }, cancel, create));
  const overlay = h('div', { class: 'overlay', onclick: (e) => { if (e.target === overlay) close(); } }, dialog);
  overlay.addEventListener('keydown', (e) => { if (e.key === 'Escape') close(); });
  document.body.append(overlay);
  update();
  search.focus();
}
