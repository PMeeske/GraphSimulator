// Sign-in screen: pick a simulated persona (authorize with login_hint) or use the simulator's own sign-in page.
import { config } from './config.js';
import { h, avatar } from './dom.js';

// Before sign-in there is no token, and the simulator refuses a read without one (401, like Graph), so the people
// offered here are the seeded personas the page knows. Anyone else signs in through "Use another account".
function loadPersonas() {
  return [...config.personas].sort((a, b) => a.displayName.localeCompare(b.displayName));
}

async function gatewayInfo() {
  try {
    const response = await fetch('/_gateway/info', { cache: 'no-store' });
    return response.ok ? await response.json() : null;
  } catch {
    return null;
  }
}

export async function renderSignIn(root, { auth, error }) {
  const list = h('ul', { class: 'persona-list', dataset: { testid: 'persona-list' } }, h('li', { class: 'muted' }, 'Loading people…'));
  const footer = h('p', { class: 'signin-footer muted' });
  const errorBox = h('div', { class: 'signin-error', role: 'alert', hidden: !error }, error || '');
  const busy = (button) => {
    for (const b of root.querySelectorAll('button')) b.disabled = true;
    button.classList.add('busy');
  };
  root.replaceChildren(h('div', { class: 'signin' },
    h('div', { class: 'signin-card' },
      h('div', { class: 'signin-brand' }, h('span', { class: 'brand-mark', 'aria-hidden': 'true' }, '#'), h('h1', {}, `Sign in to ${config.appName}`)),
      h('p', { class: 'muted' }, 'Simulated Microsoft 365 tenant (Contoso). Choose who you want to be — each browser tab can be a different person.'),
      errorBox,
      list,
      h('button', {
        class: 'link-button', type: 'button', dataset: { testid: 'signin-other' },
        onclick: (e) => { busy(e.currentTarget); auth.signIn(null); },
      }, 'Use another account (simulator sign-in page)'),
      footer,
      h('p', { class: 'signin-legal muted', dataset: { testid: 'legal' } }, 'A test client of GraphSimulator for a simulated tenant. Not a Microsoft product; not affiliated with or endorsed by Microsoft.'))));

  const users = loadPersonas();
  const info = await gatewayInfo();
  list.replaceChildren(...users.map((user) => h('li', {},
    h('button', {
      class: 'persona', type: 'button', dataset: { testid: 'persona', upn: user.userPrincipalName || user.mail },
      onclick: (e) => { busy(e.currentTarget); auth.signIn(user.userPrincipalName || user.mail); },
    },
    avatar(user, { size: 40 }),
    h('span', { class: 'persona-text' },
      h('span', { class: 'persona-name' }, user.displayName),
      h('span', { class: 'persona-sub' }, [user.jobTitle, user.userPrincipalName || user.mail].filter(Boolean).join(' · ')))))));
  footer.textContent = `Seeded personas. Sign-in: authorization code + PKCE, client ${config.clientId}.`
    + (info?.upstream ? ` Gateway → ${info.upstream}.` : '');
}
