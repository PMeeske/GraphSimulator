// Agent chat: talk to the published Copilot Studio agents that are shared with you. A stand-in for the chat surface of
// Microsoft 365 Copilot / Teams, against GraphSimulator: sign-in, the list of agents, one conversation per agent, what
// the agent did for each answer (its tools: cloud flows, connector operations, MCP tools), and "Connect" when a tool
// needs your own connection.
import { config } from './config.js';
import { Auth } from './auth.js';
import { CopilotApi } from './api.js';
import { h, fill, icon, avatar, formatTime } from './dom.js';
import { renderMarkdown } from './markdown.js';

const root = document.getElementById('app');
const auth = new Auth();
const api = new CopilotApi(auth);

const state = {
  loading: false,
  loadError: null,
  environments: [],
  agents: [],
  selectedId: null,
  chats: new Map(), // agent id -> { conversationId, items, busy, startedAt }
};

function setState(name) {
  document.body.dataset.state = name;
  root.classList.remove('boot'); // the loading placeholder was centred; the app fills the window
}

// ------------------------------------------------------------------------------------------------ sign-in
async function gatewayInfo() {
  try {
    const response = await fetch('/_gateway/info', { cache: 'no-store' });
    return response.ok ? await response.json() : null;
  } catch {
    return null;
  }
}

async function renderSignIn(error) {
  setState('signin');
  const busy = (button) => {
    for (const b of root.querySelectorAll('button')) b.disabled = true;
    button.classList.add('busy');
  };
  const people = [...config.personas].sort((a, b) => a.displayName.localeCompare(b.displayName));
  const footer = h('p', { class: 'signin-footer muted' });
  fill(root, h('div', { class: 'signin' },
    h('div', { class: 'signin-card' },
      h('div', { class: 'signin-brand' }, h('span', { class: 'brand-mark', 'aria-hidden': 'true' }, icon('send')), h('h1', {}, `Sign in to ${config.appName}`)),
      h('p', { class: 'muted' }, 'Simulated Microsoft 365 tenant (Contoso). Choose who you want to be; each browser tab can be a different person.'),
      h('div', { class: 'signin-error', role: 'alert', hidden: !error }, error || ''),
      h('ul', { class: 'persona-list', dataset: { testid: 'persona-list' } }, people.map((user) => h('li', {},
        h('button', {
          class: 'persona', type: 'button', dataset: { testid: 'persona', upn: user.userPrincipalName },
          onclick: (e) => { busy(e.currentTarget); auth.signIn(user.userPrincipalName); },
        },
        avatar(user, { size: 40 }),
        h('span', { class: 'persona-text' },
          h('span', { class: 'persona-name' }, user.displayName),
          h('span', { class: 'persona-sub' }, [user.jobTitle, user.userPrincipalName].filter(Boolean).join(' · '))))))),
      h('button', { class: 'link-button', type: 'button', dataset: { testid: 'signin-other' }, onclick: (e) => { busy(e.currentTarget); auth.signIn(null); } },
        'Use another account (simulator sign-in page)'),
      footer,
      h('p', { class: 'signin-legal muted', dataset: { testid: 'legal' } }, 'A test client of GraphSimulator for a simulated tenant. Not a Microsoft product; not affiliated with or endorsed by Microsoft.'))));
  const info = await gatewayInfo();
  footer.textContent = `Seeded personas. Sign-in: authorization code + PKCE, client ${config.clientId}.${info?.upstream ? ` Gateway → ${info.upstream}.` : ''}`;
}

// ------------------------------------------------------------------------------------------------ data
async function loadAgents() {
  state.loading = true;
  state.loadError = null;
  renderSidebar();
  try {
    state.environments = await api.environments();
    const lists = await Promise.all(state.environments.map((env) => api.agents(env).catch((error) => {
      console.warn(`agents of ${env.displayName}: ${error.message}`);
      return [];
    })));
    state.agents = lists.flat();
    if (!state.agents.some((a) => a.id === state.selectedId)) state.selectedId = state.agents[0]?.id || null;
  } catch (error) {
    state.loadError = error.message;
    state.agents = [];
    state.selectedId = null;
  }
  state.loading = false;
  renderSidebar();
  renderMain();
}

function selectedAgent() {
  return state.agents.find((a) => a.id === state.selectedId) || null;
}

function chatOf(agent) {
  if (!state.chats.has(agent.id)) state.chats.set(agent.id, { conversationId: null, items: [], busy: false, startedAt: 0 });
  return state.chats.get(agent.id);
}

function explain(error) {
  if (error.status === 403) return `You do not have access (${error.message})`;
  if (error.status === 404) return `Not found: ${error.message}`;
  if (error.status === 502 || error.status === 504) return `The service did not answer (${error.message}).`;
  return error.message || String(error);
}

async function send(agent, text) {
  const chat = chatOf(agent);
  if (chat.busy || !text.trim()) return;
  chat.items.push({ kind: 'user', text: text.trim(), at: new Date() });
  chat.busy = true;
  chat.startedAt = Date.now();
  renderConversation();
  try {
    if (!chat.conversationId) {
      const started = await api.start(agent);
      chat.conversationId = started.conversationId;
      addActivities(chat, started.activities, agent, text);
    }
    const turn = await api.turn(agent, chat.conversationId, text.trim());
    addActivities(chat, turn.activities, agent, text.trim());
  } catch (error) {
    chat.items.push({ kind: 'notice', tone: 'error', text: explain(error) });
    if (error.status === 404 && error.code === 'ConversationNotFound') chat.conversationId = null;
  }
  chat.busy = false;
  renderConversation();
}

/** One turn's activities: plan steps (events) belong to the message that follows them. */
function addActivities(chat, activities, agent, asked) {
  let steps = [];
  for (const activity of activities || []) {
    if (activity.type === 'event' && activity.name === 'DynamicPlanStepFinished') {
      steps.push(activity.value || {});
    } else if (activity.type === 'message') {
      const data = activity.channelData || {};
      chat.items.push({ kind: 'agent', text: activity.text || '', steps, model: data.model || null, finish: data.finish || null, at: new Date(activity.timestamp || Date.now()) });
      steps = [];
      if (data.connectionRequired) {
        chat.items.push({
          kind: 'connect', connector: data.connectionRequired, api: data.connectionApi || null,
          environmentId: data.environmentId || agent.environment.id, status: 'needed', asked,
        });
      }
    }
  }
}

async function connect(agent, item) {
  item.status = 'connecting';
  item.error = null;
  renderConversation();
  try {
    await api.connect(item.environmentId, item.api);
    item.status = 'connected';
  } catch (error) {
    item.status = 'failed';
    item.error = explain(error);
  }
  renderConversation();
}

// ------------------------------------------------------------------------------------------------ shell
let sidebarEl;
let mainEl;
let conversationEl;
let composerEl;
let ticker = null;

function renderShell() {
  setState('app');
  sidebarEl = h('aside', { class: 'sidebar' });
  mainEl = h('main', { class: 'main' });
  fill(root, h('div', { class: 'shell' }, sidebarEl, mainEl));
  renderSidebar();
  renderMain();
}

function renderSidebar() {
  if (!sidebarEl) return;
  const account = auth.account || {};
  const groups = state.environments.filter((env) => state.agents.some((a) => a.environment.id === env.id));
  let list;
  if (state.loading) {
    list = h('p', { class: 'muted pad', dataset: { testid: 'agents-loading' } }, 'Looking for agents…');
  } else if (state.loadError) {
    list = h('p', { class: 'notice error pad', role: 'alert' }, state.loadError);
  } else if (!state.agents.length) {
    list = h('div', { class: 'pad', dataset: { testid: 'empty-agents' } },
      h('p', { class: 'empty-title' }, 'No agent is shared with you yet'),
      h('p', { class: 'muted' }, 'Agents appear here once their owner has published them and shared them with you.'));
  } else {
    list = groups.map((env) => h('section', {},
      groups.length > 1 || state.environments.length > 1 ? h('h3', { class: 'group' }, env.displayName) : null,
      h('ul', { class: 'agent-list' }, state.agents.filter((a) => a.environment.id === env.id).map((agent) => h('li', {},
        h('button', {
          class: `agent-item${agent.id === state.selectedId ? ' selected' : ''}`, type: 'button',
          dataset: { testid: 'agent-item', schema: agent.schema }, 'aria-current': agent.id === state.selectedId ? 'true' : null,
          onclick: () => { state.selectedId = agent.id; renderSidebar(); renderMain(); },
        },
        avatar(agent, { size: 32, square: true, image: agent.icon }),
        h('span', { class: 'agent-text' },
          h('span', { class: 'agent-name' }, agent.name),
          h('span', { class: 'agent-sub' }, agent.owner ? `by ${agent.owner}` : agent.environment.displayName))))))));
  }
  fill(sidebarEl,
    h('div', { class: 'brand' }, h('span', { class: 'brand-mark', 'aria-hidden': 'true' }, icon('send')),
      h('div', {}, h('div', { class: 'brand-name' }, config.appName), h('div', { class: 'brand-sub' }, 'GraphSimulator · simulated tenant'))),
    h('div', { class: 'side-head' }, h('h2', {}, 'Agents'),
      h('button', { class: 'icon-button', type: 'button', title: 'Look for agents again', 'aria-label': 'Look for agents again', dataset: { testid: 'refresh-agents' }, onclick: () => loadAgents() }, icon('refresh'))),
    h('div', { class: 'side-list' }, list),
    h('div', { class: 'me' }, avatar({ id: account.id, displayName: account.name }, { size: 32 }),
      h('span', { class: 'me-text' }, h('span', { class: 'me-name', dataset: { testid: 'me-name' } }, account.name || ''), h('span', { class: 'me-sub' }, account.upn || '')),
      h('button', { class: 'link-button', type: 'button', dataset: { testid: 'signout' }, onclick: async () => { await auth.signOut(); location.assign('/'); } }, 'Sign out')));
}

function renderMain() {
  if (!mainEl) return;
  const agent = selectedAgent();
  if (!agent) {
    conversationEl = null;
    fill(mainEl, h('div', { class: 'blank' },
      h('h1', {}, state.loading ? 'Looking for agents…' : 'No agent selected'),
      state.loading ? null : h('p', { class: 'muted' }, 'Pick an agent on the left. If the list is empty, ask the owner of an agent to share it with you.')));
    return;
  }
  conversationEl = h('div', { class: 'conversation', dataset: { testid: 'conversation' }, 'aria-live': 'polite' });
  const input = h('textarea', {
    class: 'composer-input', rows: '1', placeholder: `Message ${agent.name}`, 'aria-label': `Message ${agent.name}`, dataset: { testid: 'composer-input' },
    oninput: (e) => { e.currentTarget.style.setProperty('height', 'auto'); e.currentTarget.style.setProperty('height', `${Math.min(e.currentTarget.scrollHeight, 160)}px`); },
    onkeydown: (e) => {
      if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
        e.preventDefault();
        submit();
      }
    },
  });
  const submit = () => {
    const text = input.value;
    if (!text.trim() || chatOf(agent).busy) return;
    input.value = '';
    input.style.setProperty('height', 'auto');
    send(agent, text);
  };
  composerEl = h('form', { class: 'composer', onsubmit: (e) => { e.preventDefault(); submit(); } }, input,
    h('button', { class: 'send', type: 'submit', title: 'Send', 'aria-label': 'Send', dataset: { testid: 'send' } }, icon('send')));
  fill(mainEl,
    h('header', { class: 'chat-head' }, avatar(agent, { size: 36, square: true, image: agent.icon }),
      h('div', { class: 'chat-title' }, h('h1', { dataset: { testid: 'agent-title' } }, agent.name),
        h('div', { class: 'muted' }, [agent.owner ? `by ${agent.owner}` : null, agent.environment.displayName, 'Copilot Studio agent'].filter(Boolean).join(' · '))),
      h('button', {
        class: 'ghost-button', type: 'button', dataset: { testid: 'new-chat' },
        onclick: () => { if (!chatOf(agent).busy) { state.chats.delete(agent.id); renderConversation(); } },
      }, icon('plus'), 'New chat')),
    conversationEl,
    h('div', { class: 'composer-wrap' }, composerEl,
      h('p', { class: 'fineprint muted' }, 'Answers come from the agent’s own tools. Which tool it uses is decided by the language model configured in the simulator.')));
  renderConversation();
  input.focus();
}

function pretty(value) {
  const deep = (v) => {
    if (typeof v === 'string' && /^\s*[[{]/.test(v)) {
      try { return deep(JSON.parse(v)); } catch { return v; }
    }
    if (Array.isArray(v)) return v.map(deep);
    if (v && typeof v === 'object') return Object.fromEntries(Object.entries(v).map(([k, x]) => [k, deep(x)]));
    return v;
  };
  const text = JSON.stringify(deep(value), null, 2) ?? '';
  return text.length > 6000 ? `${text.slice(0, 6000)}\n… (${text.length - 6000} more characters)` : text;
}

const KIND_LABEL = { flow: 'cloud flow', connector: 'connector', mcp: 'MCP tool' };

function renderStep(step) {
  const failed = step.state === 'failed';
  const facts = [KIND_LABEL[step.kind] || step.kind];
  if (step.flow?.waitedSeconds) facts.push(`waited ${step.flow.waitedSeconds} s`);
  if (step.flow?.status && step.flow.status !== 'Succeeded') facts.push(step.flow.status);
  // A flow action that passes a tool name on (text) is easier to follow with that name in the summary line.
  const inner = step.kind === 'flow' && typeof step.arguments?.text === 'string' && /^[\w.-]{1,60}$/.test(step.arguments.text) ? step.arguments.text : null;
  return h('details', {
    class: `step${failed ? ' failed' : ''}`, open: Boolean(step.open), dataset: { testid: 'step', tool: step.tool || '', state: step.state || '', kind: step.kind || '' },
    ontoggle: (e) => { step.open = e.currentTarget.open; }, // survives the next render of the conversation
  },
    h('summary', {}, icon('tool'), h('span', { class: 'step-name' }, step.label || step.tool || 'tool'), inner ? h('code', { class: 'step-inner' }, inner) : null,
      h('span', { class: 'step-facts' }, facts.filter(Boolean).join(' · ')), h('span', { class: `step-state ${failed ? 'bad' : 'good'}` }, failed ? 'failed' : 'done')),
    h('div', { class: 'step-body' },
      h('div', { class: 'step-label' }, 'Input'), h('pre', {}, pretty(step.arguments)),
      h('div', { class: 'step-label' }, 'Result'), h('pre', {}, pretty(step.observation))));
}

function renderItem(agent, item) {
  if (item.kind === 'user') {
    return h('div', { class: 'row mine', dataset: { testid: 'message', role: 'user' } }, h('div', { class: 'bubble' }, item.text),
      h('div', { class: 'meta' }, formatTime(item.at)));
  }
  if (item.kind === 'agent') {
    return h('div', { class: 'row theirs', dataset: { testid: 'message', role: 'agent', finish: item.finish || '' } },
      avatar(agent, { size: 28, square: true, image: agent.icon }),
      h('div', { class: 'stack' },
        item.steps.length ? h('div', { class: 'steps', dataset: { testid: 'steps' } }, item.steps.map(renderStep)) : null,
        h('div', { class: 'bubble' }, renderMarkdown(item.text)),
        h('div', { class: 'meta' }, [formatTime(item.at), item.model ? `tool choice by ${item.model}` : null].filter(Boolean).join(' · '))));
  }
  if (item.kind === 'connect') {
    const working = item.status === 'connecting';
    return h('div', { class: 'row theirs' }, h('span', { class: 'avatar-gap' }),
      h('div', { class: `card connect ${item.status}`, dataset: { testid: 'connect-card', status: item.status } },
        h('div', { class: 'card-title' }, icon('link'), item.status === 'connected' ? `Connected to ${item.connector}` : `Connect ${item.connector}`),
        h('p', { class: 'muted' }, item.status === 'connected'
          ? 'The agent now uses your own connection for this tool.'
          : `This agent works with your own ${item.connector}. Connect once; it then acts as you, with your permissions.`),
        item.error ? h('p', { class: 'notice error', role: 'alert' }, item.error) : null,
        item.status === 'connected'
          ? h('button', { class: 'primary', type: 'button', dataset: { testid: 'ask-again' }, disabled: chatOf(agent).busy, onclick: () => send(agent, item.asked) }, 'Ask again')
          : h('button', { class: 'primary', type: 'button', dataset: { testid: 'connect-button' }, disabled: working || !item.api, onclick: () => connect(agent, item) },
            working ? 'Connecting…' : 'Connect')));
  }
  return h('div', { class: `notice ${item.tone || ''}`, role: item.tone === 'error' ? 'alert' : null, dataset: { testid: 'notice' } }, item.text);
}

function renderConversation() {
  const agent = selectedAgent();
  if (!agent || !conversationEl) return;
  const chat = chatOf(agent);
  const children = [];
  if (!chat.items.length) {
    children.push(h('div', { class: 'welcome', dataset: { testid: 'welcome' } }, avatar(agent, { size: 56, square: true, image: agent.icon }),
      h('h2', {}, agent.name),
      h('p', { class: 'muted' }, `Published in ${agent.environment.displayName}${agent.owner ? ` by ${agent.owner}` : ''}. Ask a question to start a conversation.`)));
  }
  for (const item of chat.items) children.push(renderItem(agent, item));
  if (chat.busy) {
    const seconds = h('span', { class: 'elapsed', dataset: { testid: 'elapsed' } }, '');
    children.push(h('div', { class: 'row theirs', dataset: { testid: 'pending' } }, avatar(agent, { size: 28, square: true, image: agent.icon }),
      h('div', { class: 'bubble pending' }, h('span', { class: 'dots', 'aria-hidden': 'true' }, h('i', {}), h('i', {}), h('i', {})), 'Working', seconds)));
    clearInterval(ticker);
    ticker = setInterval(() => {
      const s = Math.floor((Date.now() - chat.startedAt) / 1000);
      seconds.textContent = s >= 2 ? ` · ${s} s` : '';
    }, 500);
  } else {
    clearInterval(ticker);
  }
  fill(conversationEl, h('div', { class: 'column' }, children));
  conversationEl.scrollTop = conversationEl.scrollHeight;
  if (composerEl) {
    composerEl.querySelector('button').disabled = chat.busy;
    composerEl.classList.toggle('busy', chat.busy);
  }
}

// ------------------------------------------------------------------------------------------------ start
async function start() {
  auth.addEventListener('signedout', () => renderSignIn('Your session ended. Please sign in again.'));
  try {
    await auth.completeRedirect();
  } catch (error) {
    return renderSignIn(error.message);
  }
  if (!auth.isSignedIn) return renderSignIn(null);
  renderShell();
  return loadAgents();
}

start();
