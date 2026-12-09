// Teams web client shell: sign-in, chat list, conversations, teams/channels, presence. Data comes from feeds driven
// by the PollingDriver (see sync.js); rendering is keyed and incremental so polling never disturbs typing or scroll.
import { config } from './config.js';
import { Auth } from './auth.js';
import { Graph } from './graph.js';
import { TeamsApi, newestMessage } from './api.js';
import { PollingDriver, ChatListFeed, ChatMessagesFeed, ChannelFeed, PresenceFeed } from './sync.js';
import { h, fill, svgIcon, avatar, presenceDot, setPresenceClass, formatTime, formatFull, parseTime, reconcile, PRESENCE_LABEL } from './dom.js';
import { renderBody, plainText } from './sanitize.js';
import { Composer, buildMessage } from './compose.js';
import { openNewChat } from './newchat.js';
import { renderSignIn } from './signin.js';

const STATUSES = [
  ['Available', 'Available'], ['Busy', 'Busy'], ['DoNotDisturb', 'DoNotDisturb'],
  ['BeRightBack', 'BeRightBack'], ['Away', 'Away'], ['Offline', 'OffWork'],
];
const REACTIONS = { like: '👍', heart: '❤️', laugh: '😆', surprised: '😮', sad: '😢', angry: '😡' };
const hashOf = (...parts) => `#/${parts.map(encodeURIComponent).join('/')}`;

class App {
  constructor(root) {
    this.root = root;
    this.auth = new Auth();
    this.graph = new Graph(this.auth);
    this.api = new TeamsApi(this.graph);
    this.driver = null;
    this.users = new Map();
    this.presence = new Map();
    this.chats = [];
    this.teams = [];
    this.channels = new Map();
    this.teamMembers = new Map();
    this.bots = new Map(); // 'chat:<id>' / 'team:<id>' -> installed bots (mention targets)
    this.collapsedTeams = new Set();
    this.expanded = new Set();
    this.errors = new Map();
    this.current = null;
    this.view = null;
    this.feed = null;
    this.signingOut = false;
    this.auth.addEventListener('signedout', () => {
      if (!this.signingOut) this.toSignIn('Your session ended. Please sign in again.');
    });
  }

  async start() {
    this.root.classList.remove('boot');
    let error = null;
    try {
      await this.auth.completeRedirect();
    } catch (e) {
      error = e.message;
    }
    if (!this.auth.isSignedIn) return this.toSignIn(error);
    try {
      await this.boot();
    } catch (e) {
      this.auth.expire();
      this.toSignIn(`Could not load your profile: ${e.message}`);
    }
    return undefined;
  }

  toSignIn(error) {
    this.driver?.detachAll();
    this.driver = null;
    document.title = `Sign in | ${config.appName}`;
    document.body.dataset.state = 'signin';
    renderSignIn(this.root, { auth: this.auth, error });
  }

  async signOut() {
    this.signingOut = true;
    this.driver?.detachAll();
    await this.auth.signOut();
    location.replace('/');
  }

  // ------------------------------------------------------------------ boot & shell
  async boot() {
    this.me = await this.api.me();
    this.account = { ...this.auth.account, id: this.me.id };
    this.readKey = `teamsweb.read.${this.me.id}`;
    try {
      this.read = JSON.parse(localStorage.getItem(this.readKey) || '{}');
    } catch {
      this.read = {};
    }
    try {
      for (const user of await this.api.users()) this.users.set(user.id, user);
    } catch (e) {
      this.pendingToast = `People directory unavailable (${e.status || ''} ${e.message}).`;
    }
    this.users.set(this.me.id, { ...this.users.get(this.me.id), ...this.me });
    this.buildShell();
    if (this.pendingToast) this.toast(this.pendingToast);
    document.body.dataset.state = 'app';

    this.driver = new PollingDriver();
    this.presenceFeed = new PresenceFeed(this.api);
    this.presenceFeed.track([this.me.id]);
    this.driver.attach(new ChatListFeed(this.api), (s, e) => this.onChats(s, e), config.poll.chatListMs);
    this.driver.attach(this.presenceFeed, (s, e) => this.onPresence(s, e), config.poll.presenceMs);
    window.addEventListener('hashchange', () => this.route());
    document.addEventListener('visibilitychange', () => {
      if (!document.hidden && this.current?.type === 'chat' && this.feed) {
        const newest = newestMessage(this.driver.snapshot(this.feed.key)?.messages);
        if (newest) this.markRead(this.current.id, newest);
      }
    });
    document.addEventListener('click', (e) => {
      if (!this.el.menu.hidden && !this.el.menu.contains(e.target) && !this.el.meButton.contains(e.target)) this.el.menu.hidden = true;
    });
    this.route();
  }

  buildShell() {
    const e = {};
    this.el = e;
    e.badge = h('span', { class: 'badge', hidden: true, dataset: { testid: 'unread-badge' } });
    e.railChat = h('button', { class: 'rail-item', type: 'button', dataset: { testid: 'rail-chat' }, onclick: () => this.navigate(this.lastChatHash || '#/chat') },
      svgIcon('chat'), h('span', {}, 'Chat'), e.badge);
    e.railTeams = h('button', { class: 'rail-item', type: 'button', dataset: { testid: 'rail-teams' }, onclick: () => this.navigate(this.lastTeamsHash || '#/teams') },
      svgIcon('teams'), h('span', {}, 'Teams'));
    e.meButton = h('button', { class: 'me-button', type: 'button', 'aria-haspopup': 'menu', title: `${this.me.displayName} — status and sign out`, dataset: { testid: 'me-button' }, onclick: () => { e.menu.hidden = !e.menu.hidden; } },
      avatar(this.me, { size: 32, presence: this.presence.get(this.me.id) }));
    e.menu = this.buildMenu();
    e.listTitle = h('h2', {}, 'Chat');
    e.listAction = h('button', { class: 'icon-button', type: 'button', title: 'New chat', 'aria-label': 'New chat', dataset: { testid: 'new-chat' }, onclick: () => this.newChat() }, svgIcon('compose'));
    e.list = h('div', { class: 'list', role: 'list', dataset: { testid: 'list' } });
    e.convHeader = h('header', { class: 'conv-header', dataset: { testid: 'conv-header' } });
    e.convBody = h('div', { class: 'conv-body', dataset: { testid: 'conv-body' } });
    e.convCompose = h('div', { class: 'conv-compose' });
    e.toasts = h('div', { class: 'toasts', 'aria-live': 'polite' });
    this.root.replaceChildren(h('div', { class: 'app' },
      h('header', { class: 'topbar' },
        h('div', { class: 'brand' }, h('span', { class: 'brand-mark', 'aria-hidden': 'true' }, '#'), h('span', {}, config.appName), h('span', { class: 'brand-sub' }, 'GraphSimulator')),
        h('div', { class: 'spacer' }),
        h('div', { class: 'me' }, h('span', { class: 'me-name', dataset: { testid: 'me-name' } }, this.me.displayName), e.meButton, e.menu)),
      h('nav', { class: 'rail', 'aria-label': 'App bar' }, e.railChat, e.railTeams),
      h('section', { class: 'listpane' }, h('header', { class: 'list-header' }, e.listTitle, e.listAction), e.list),
      h('main', { class: 'mainpane' }, e.convHeader, e.convBody, e.convCompose),
      e.toasts));
  }

  buildMenu() {
    return h('div', { class: 'menu', role: 'menu', hidden: true, dataset: { testid: 'me-menu' } },
      h('div', { class: 'menu-head' }, avatar(this.me, { size: 40 }),
        h('div', {}, h('div', { class: 'persona-name' }, this.me.displayName), h('div', { class: 'persona-sub' }, this.me.userPrincipalName || this.me.mail || ''))),
      ...STATUSES.map(([availability, activity]) => h('button', {
        class: 'menu-item', type: 'button', role: 'menuitem', dataset: { testid: `status-${availability}` },
        onclick: () => this.setStatus(availability, activity),
      }, presenceDot('', availability), PRESENCE_LABEL[availability])),
      h('hr'),
      h('button', { class: 'menu-item', type: 'button', role: 'menuitem', onclick: () => this.showAbout() }, 'About this client'),
      h('button', { class: 'menu-item', type: 'button', role: 'menuitem', dataset: { testid: 'sign-out' }, onclick: () => this.signOut() }, 'Sign out'));
  }

  // ------------------------------------------------------------------ routing
  navigate(hash) {
    if (location.hash === hash) this.route();
    else location.hash = hash;
  }

  route() {
    const parts = location.hash.replace(/^#\/?/, '').split('/').filter(Boolean).map((p) => {
      try {
        return decodeURIComponent(p);
      } catch {
        return '';
      }
    });
    if (parts[0] === 'teams') {
      this.setView('teams');
      if (parts[1] && parts[2]) this.openChannel(parts[1], parts[2]);
      else this.showEmpty('Pick a channel', 'Choose a team channel on the left to read and write posts.');
      return;
    }
    this.setView('chat');
    if (parts[1]) this.openChat(parts[1]);
    // No auto-open of the newest chat: the list's unread hints are the point of landing here.
    else this.showEmpty('Welcome to Teams', 'Pick a chat on the left or start a new one with the pen button.');
  }

  setView(view) {
    if (this.view === view) return;
    this.view = view;
    this.el.railChat.classList.toggle('active', view === 'chat');
    this.el.railTeams.classList.toggle('active', view === 'teams');
    this.el.listTitle.textContent = view === 'chat' ? 'Chat' : 'Teams';
    this.el.listAction.hidden = view !== 'chat';
    this.el.list.replaceChildren();
    if (view === 'chat') this.renderChatList();
    else this.loadTeams();
  }

  showEmpty(title, text) {
    this.closeConversation();
    this.el.convHeader.replaceChildren();
    delete this.el.convHeader.dataset.sig;
    this.el.convCompose.replaceChildren();
    this.el.convBody.replaceChildren(h('div', { class: 'empty-state' }, h('h2', {}, title), h('p', { class: 'muted' }, text)));
    if (this.view === 'chat') this.renderChatList();
    else this.renderTeamList();
  }

  closeConversation() {
    if (this.feed) this.driver?.detach(this.feed.key);
    this.feed = null;
    this.current = null;
    this.composer = null;
    this.replyComposer = null;
  }

  // ------------------------------------------------------------------ chats
  onChats(snapshot, error) {
    if (error) return this.reportError('chats', error);
    this.clearError('chats');
    this.chats = snapshot.chats;
    for (const chat of this.chats) {
      for (const m of chat.members || []) {
        if (m.userId && !this.users.has(m.userId)) this.users.set(m.userId, { id: m.userId, displayName: m.displayName, mail: m.email });
      }
    }
    const partners = this.chats.filter((c) => c.chatType === 'oneOnOne').map((c) => this.otherUser(c)?.id);
    if (this.presenceFeed.track(partners)) this.driver.poke('presence');
    this.renderUnread();
    if (this.view === 'chat') this.renderChatList();
    if (this.current?.type === 'chat') this.renderChatHeader();
    return undefined;
  }

  otherUser(chat) {
    const other = (chat.members || []).find((m) => m.userId && m.userId !== this.me.id);
    if (!other) return null;
    return { ...this.users.get(other.userId), id: other.userId, displayName: other.displayName || this.users.get(other.userId)?.displayName || 'Unknown' };
  }

  chatTitle(chat) {
    if (!chat) return 'Chat';
    if (chat.topic) return chat.topic;
    const names = (chat.members || []).filter((m) => m.userId !== this.me.id)
      .map((m) => m.displayName || this.users.get(m.userId)?.displayName || 'Unknown');
    if (!names.length) return chat.chatType === 'oneOnOne' ? 'Chat' : 'Group chat';
    return names.length > 3 ? `${names.slice(0, 3).join(', ')} +${names.length - 3}` : names.join(', ');
  }

  isUnread(chat) {
    const preview = chat.preview;
    if (!preview || (this.current?.type === 'chat' && this.current.id === chat.id)) return false;
    if (preview.from?.user?.id === this.me.id || preview.deletedDateTime) return false;
    const seen = Math.max(parseTime(chat.viewpoint?.lastMessageReadDateTime), this.read[chat.id] || 0);
    return parseTime(preview.createdDateTime) > seen;
  }

  renderUnread() {
    const count = this.chats.filter((c) => this.isUnread(c)).length;
    this.el.badge.hidden = count === 0;
    this.el.badge.textContent = String(count);
    document.title = `${count ? `(${count}) ` : ''}${config.appName} | ${this.me.displayName}`;
  }

  renderChatList() {
    if (this.view !== 'chat' || !this.el) return;
    const list = this.el.list;
    if (!this.chats.length) {
      list.replaceChildren(h('div', { class: 'empty' }, 'No chats yet. Start one with the pen button.'));
      return;
    }
    reconcile(list, this.chats, (c) => `chat:${c.id}`,
      (c) => [c.lastUpdatedDateTime, c.preview?.id, c.preview?.lastModifiedDateTime, c.topic, (c.members || []).length, this.isUnread(c), this.current?.id === c.id].join('|'),
      (c) => this.chatItem(c));
    this.refreshPresenceDots();
  }

  chatItem(chat) {
    const other = chat.chatType === 'oneOnOne' ? this.otherUser(chat) : null;
    const title = this.chatTitle(chat);
    const preview = chat.preview;
    const fromId = preview?.from?.user?.id;
    let sender = '';
    if (fromId === this.me.id) sender = 'You: ';
    else if (chat.chatType !== 'oneOnOne' && preview?.from?.user?.displayName) sender = `${preview.from.user.displayName.split(' ')[0]}: `;
    const text = preview ? (preview.deletedDateTime ? 'This message has been deleted.' : plainText(preview.body)) : 'No messages yet';
    const unread = this.isUnread(chat);
    const active = this.current?.type === 'chat' && this.current.id === chat.id;
    return h('button', {
      class: `list-item${unread ? ' unread' : ''}${active ? ' active' : ''}`, type: 'button', role: 'listitem',
      dataset: { testid: 'chat-item', chatId: chat.id }, onclick: () => this.navigate(hashOf('chat', chat.id)),
    },
    other ? avatar(other, { size: 36, presence: this.presence.get(other.id) }) : avatar({ id: chat.id, displayName: chat.chatType === 'meeting' ? `Meeting ${title}` : title }, { size: 36 }),
    h('span', { class: 'item-text' },
      h('span', { class: 'item-top' }, h('span', { class: 'item-title', dataset: { testid: 'chat-title' } }, title),
        h('span', { class: 'item-time' }, formatTime(preview?.createdDateTime || chat.lastUpdatedDateTime))),
      h('span', { class: 'item-preview', dataset: { testid: 'chat-preview' } }, sender, text)),
    unread ? h('span', { class: 'unread-dot', title: 'Unread', dataset: { testid: 'unread-dot' } }) : null);
  }

  openChat(chatId) {
    if (this.current?.type === 'chat' && this.current.id === chatId) return;
    this.closeConversation();
    this.current = { type: 'chat', id: chatId };
    this.lastChatHash = hashOf('chat', chatId);
    delete this.el.convHeader.dataset.sig;
    this.renderChatHeader();
    this.messageList = h('div', { class: 'messages', dataset: { testid: 'messages' } });
    this.emptyHint = h('div', { class: 'empty-state small', hidden: true }, h('p', { class: 'muted' }, 'No messages yet. Say hello!'));
    this.el.convBody.replaceChildren(h('div', { class: 'loading' }, 'Loading messages…'));
    this.composer = new Composer({
      placeholder: 'Type a message', testId: 'chat-composer',
      candidates: () => this.chatPeople(chatId),
      onSend: (payload) => this.sendChat(chatId, payload),
    });
    this.el.convCompose.replaceChildren(this.composer.el);
    this.loadBots('chat', chatId);
    this.feed = new ChatMessagesFeed(this.api, chatId);
    this.driver.attach(this.feed, (s, e) => this.onMessages(chatId, s, e), config.poll.conversationMs);
    this.renderChatList();
    this.renderUnread();
    this.composer.focus();
  }

  chatPeople(chatId) {
    const chat = this.chats.find((c) => c.id === chatId);
    const ids = chat ? (chat.members || []).map((m) => m.userId) : [...this.users.keys()];
    return ids.filter((id) => id && id !== this.me.id).map((id) => {
      const member = chat?.members?.find((m) => m.userId === id);
      const user = this.users.get(id) || {};
      return { id, displayName: member?.displayName || user.displayName, mail: user.mail || member?.email };
    }).filter((p) => p.displayName).concat(this.bots.get(`chat:${chatId}`) || []);
  }

  /** Loads the bots installed in a chat/team once per session (mention candidates are synchronous). */
  loadBots(kind, id) {
    const key = `${kind}:${id}`;
    if (this.bots.has(key)) return;
    this.bots.set(key, []);
    this.api.installedBots(kind, id).then((bots) => this.bots.set(key, bots)).catch(() => this.bots.delete(key));
  }

  renderChatHeader() {
    if (this.current?.type !== 'chat') return;
    const chat = this.chats.find((c) => c.id === this.current.id);
    const title = this.chatTitle(chat);
    const other = chat?.chatType === 'oneOnOne' ? this.otherUser(chat) : null;
    let sub = '';
    if (other) sub = [PRESENCE_LABEL[this.presence.get(other.id)], other.jobTitle].filter(Boolean).join(' · ');
    else if (chat) sub = `${(chat.members || []).length} people${chat.chatType === 'meeting' ? ' · Meeting chat' : ''}`;
    const header = this.el.convHeader;
    const sig = [title, sub, other?.id, (chat?.members || []).map((m) => m.userId).join(',')].join('|');
    if (header.dataset.sig === sig) return;
    header.dataset.sig = sig;
    fill(header,
      other ? avatar(other, { size: 32, presence: this.presence.get(other.id) }) : avatar({ id: chat?.id || 'chat', displayName: title }, { size: 32 }),
      h('div', { class: 'conv-title' }, h('h2', { dataset: { testid: 'conv-title' } }, title), h('span', { class: 'conv-sub muted' }, sub)),
      chat && chat.chatType !== 'oneOnOne'
        ? h('div', { class: 'conv-members' }, (chat.members || []).slice(0, 6).map((m) => avatar({ id: m.userId, displayName: m.displayName }, { size: 24 })))
        : null);
    this.refreshPresenceDots();
  }

  onMessages(chatId, snapshot, error) {
    if (this.current?.type !== 'chat' || this.current.id !== chatId) return;
    if (error) {
      this.reportError('messages', error);
      return;
    }
    this.clearError('messages');
    this.renderMessages(snapshot.messages);
    const newest = newestMessage(snapshot.messages);
    if (newest) this.markRead(chatId, newest);
  }

  renderMessages(messages) {
    const body = this.el.convBody;
    if (!this.messageList.isConnected) body.replaceChildren(this.emptyHint, this.messageList);
    const nearBottom = body.scrollHeight - body.scrollTop - body.clientHeight < 150 || !this.messageList.childElementCount;
    this.emptyHint.hidden = messages.length > 0;
    const rows = messages.map((m, i) => ({ m, cont: this.continues(messages[i - 1], m) }));
    reconcile(this.messageList, rows, (r) => r.m.id,
      (r) => [r.m.lastModifiedDateTime, r.m.deletedDateTime, r.cont, (r.m.reactions || []).length].join('|'),
      (r) => this.messageRow(r.m, r.cont));
    if (nearBottom) body.scrollTop = body.scrollHeight;
  }

  continues(previous, message) {
    return Boolean(previous && previous.messageType === 'message' && message.messageType === 'message'
      && previous.from?.user?.id && previous.from.user.id === message.from?.user?.id
      && parseTime(message.createdDateTime) - parseTime(previous.createdDateTime) < 5 * 60_000);
  }

  sender(message) {
    const user = message.from?.user;
    if (user) return { id: user.id, displayName: user.displayName || this.users.get(user.id)?.displayName || 'Unknown user' };
    const app = message.from?.application || message.from?.device;
    return { id: app?.id || 'system', displayName: app?.displayName || 'Teams' };
  }

  messageContent(message) {
    const content = h('div', { class: 'msg-content', dataset: { testid: 'message-content' } });
    if (message.deletedDateTime) {
      content.append(h('em', { class: 'muted' }, 'This message has been deleted.'));
      return content;
    }
    if (message.subject) content.append(h('div', { class: 'msg-subject' }, message.subject));
    content.append(renderBody(message.body, { mentions: message.mentions, meId: this.me.id }));
    return content;
  }

  reactions(message) {
    const counts = new Map();
    for (const r of message.reactions || []) counts.set(r.reactionType, (counts.get(r.reactionType) || 0) + 1);
    if (!counts.size) return null;
    return h('div', { class: 'reactions' }, [...counts].map(([type, n]) => h('span', { class: 'reaction', title: type }, `${REACTIONS[type] || type} ${n}`)));
  }

  mentionsMe(message) {
    return (message.mentions || []).some((m) => m?.mentioned?.user?.id === this.me.id);
  }

  messageRow(message, cont) {
    if (message.messageType && message.messageType !== 'message') {
      return h('div', { class: 'msg system', dataset: { testid: 'message', messageId: message.id } },
        h('span', {}, plainText(message.body) || 'System message'), ' · ',
        h('time', { title: formatFull(message.createdDateTime) }, formatTime(message.createdDateTime)));
    }
    const sender = this.sender(message);
    const mine = sender.id === this.me.id;
    const meta = cont ? null : h('div', { class: 'msg-meta' },
      mine ? null : h('span', { class: 'msg-sender', dataset: { testid: 'message-sender' } }, sender.displayName),
      h('time', { datetime: message.createdDateTime || '', title: formatFull(message.createdDateTime) }, formatTime(message.createdDateTime)),
      message.lastEditedDateTime ? h('span', { class: 'muted' }, 'Edited') : null,
      message.importance && message.importance !== 'normal' ? h('span', { class: 'importance' }, message.importance.toUpperCase()) : null);
    return h('div', {
      class: `msg${mine ? ' mine' : ''}${cont ? ' cont' : ''}${this.mentionsMe(message) ? ' mentions-me' : ''}`,
      dataset: { testid: 'message', messageId: message.id },
    },
    mine ? null : (cont ? h('span', { class: 'avatar-spacer' }) : avatar(sender, { size: 32 })),
    h('div', { class: 'bubble' }, meta, this.messageContent(message), this.reactions(message)));
  }

  markRead(chatId, message) {
    if (document.hidden) return;
    const t = parseTime(message.createdDateTime);
    if ((this.read[chatId] || 0) >= t) return;
    this.read[chatId] = t;
    localStorage.setItem(this.readKey, JSON.stringify(this.read));
    this.api.markChatRead(chatId, this.account).catch(() => {});
    this.renderUnread();
    this.renderChatList();
  }

  async sendChat(chatId, payload) {
    const sent = await this.api.sendChatMessage(chatId, payload);
    if (this.feed?.key === `chat:${chatId}` && sent?.id) {
      const snapshot = ChatMessagesFeed.withMessage(this.driver.snapshot(this.feed.key), sent, this.feed);
      this.driver.setSnapshot(this.feed.key, snapshot);
      if (this.messageList) this.renderMessages(snapshot.messages);
      this.el.convBody.scrollTop = this.el.convBody.scrollHeight;
      this.markRead(chatId, sent);
    }
    this.driver.poke('chats');
  }

  newChat() {
    openNewChat({
      users: [...this.users.values()].sort((a, b) => (a.displayName || '').localeCompare(b.displayName || '')),
      meId: this.me.id,
      onCreate: async ({ memberIds, topic, firstMessage }) => {
        const chatType = memberIds.length === 1 ? 'oneOnOne' : 'group';
        const chat = await this.api.createChat({ chatType, topic, memberIds: [this.me.id, ...memberIds] });
        if (!this.chats.some((c) => c.id === chat.id)) {
          const members = [this.me.id, ...memberIds].map((id) => ({ userId: id, displayName: this.users.get(id)?.displayName }));
          this.chats = [{ ...chat, members, preview: null }, ...this.chats];
        }
        if (firstMessage) await this.api.sendChatMessage(chat.id, buildMessage(firstMessage, []).payload);
        this.driver.poke('chats');
        this.navigate(hashOf('chat', chat.id));
      },
    });
  }

  // ------------------------------------------------------------------ teams & channels
  async loadTeams(force = false) {
    if (this.teamsLoaded && !force) {
      this.renderTeamList();
      return;
    }
    if (!this.teamsLoading) {
      this.el.list.replaceChildren(h('div', { class: 'loading' }, 'Loading teams…'));
      this.teamsLoading = (async () => {
        try {
          this.teams = await this.api.joinedTeams();
          await Promise.all(this.teams.map(async (team) => {
            this.channels.set(team.id, await this.api.channels(team.id).catch((e) => {
              this.reportError(`channels:${team.id}`, e);
              return [];
            }));
          }));
          this.teamsLoaded = true;
        } catch (e) {
          this.reportError('teams', e);
        } finally {
          this.teamsLoading = null;
        }
      })();
    }
    await this.teamsLoading;
    this.renderTeamList();
    if (this.current?.type === 'channel') this.renderChannelHeader();
  }

  sortedChannels(teamId) {
    return [...(this.channels.get(teamId) || [])].sort((a, b) => {
      const general = (c) => (c.isFavoriteByDefault || c.displayName === 'General' ? 0 : 1);
      return general(a) - general(b) || a.displayName.localeCompare(b.displayName);
    });
  }

  renderTeamList() {
    if (this.view !== 'teams' || !this.el) return;
    if (!this.teamsLoaded) return;
    if (!this.teams.length) {
      this.el.list.replaceChildren(h('div', { class: 'empty' }, 'You are not a member of any team yet.'));
      return;
    }
    const activeChannel = this.current?.type === 'channel' ? this.current.channelId : '';
    reconcile(this.el.list, this.teams, (t) => `team:${t.id}`,
      (t) => [t.displayName, this.sortedChannels(t.id).map((c) => c.id + c.displayName).join(','), activeChannel, this.collapsedTeams.has(t.id)].join('|'),
      (t) => this.teamItem(t));
  }

  teamItem(team) {
    const collapsed = this.collapsedTeams.has(team.id);
    const activeChannel = this.current?.type === 'channel' ? this.current.channelId : '';
    return h('div', { class: 'team', role: 'listitem', dataset: { testid: 'team', teamId: team.id } },
      h('button', {
        class: 'team-head', type: 'button', 'aria-expanded': String(!collapsed),
        onclick: () => {
          if (collapsed) this.collapsedTeams.delete(team.id);
          else this.collapsedTeams.add(team.id);
          this.renderTeamList();
        },
      }, avatar({ id: team.id, displayName: team.displayName }, { size: 28, square: true }), h('span', { class: 'item-title' }, team.displayName)),
      collapsed ? null : h('div', { class: 'channels' }, this.sortedChannels(team.id).map((c) => h('button', {
        class: `channel-item${c.id === activeChannel ? ' active' : ''}`, type: 'button',
        dataset: { testid: 'channel-item', channelId: c.id, channelName: c.displayName },
        onclick: () => this.navigate(hashOf('teams', team.id, c.id)),
      }, c.displayName))));
  }

  teamPeople(teamId) {
    const members = this.teamMembers.get(teamId);
    const people = members
      ? members.map((m) => ({ id: m.userId, displayName: m.displayName || this.users.get(m.userId)?.displayName, mail: m.email }))
      : [...this.users.values()].map((u) => ({ id: u.id, displayName: u.displayName, mail: u.mail }));
    return people.filter((p) => p.id && p.id !== this.me.id && p.displayName).concat(this.bots.get(`team:${teamId}`) || []);
  }

  openChannel(teamId, channelId) {
    if (this.current?.type === 'channel' && this.current.teamId === teamId && this.current.channelId === channelId) return;
    this.closeConversation();
    this.current = { type: 'channel', teamId, channelId };
    this.lastTeamsHash = hashOf('teams', teamId, channelId);
    delete this.el.convHeader.dataset.sig;
    this.postsList = h('div', { class: 'posts', dataset: { testid: 'posts' } });
    this.emptyHint = h('div', { class: 'empty-state small', hidden: true }, h('p', { class: 'muted' }, 'No posts yet. Start a conversation.'));
    this.el.convBody.replaceChildren(h('div', { class: 'loading' }, 'Loading posts…'));
    this.composer = new Composer({
      placeholder: 'Start a post', withSubject: true, testId: 'post-composer',
      candidates: () => this.teamPeople(teamId),
      onSend: (payload) => this.postToChannel(teamId, channelId, payload),
    });
    this.el.convCompose.replaceChildren(this.composer.el);
    this.loadBots('team', teamId);
    this.feed = new ChannelFeed(this.api, teamId, channelId);
    this.driver.attach(this.feed, (s, e) => this.onPosts(teamId, channelId, s, e), config.poll.channelMs);
    if (!this.teamMembers.has(teamId)) {
      this.api.teamMembers(teamId).then((members) => {
        this.teamMembers.set(teamId, members);
        for (const m of members) if (m.userId && !this.users.has(m.userId)) this.users.set(m.userId, { id: m.userId, displayName: m.displayName, mail: m.email });
        if (this.presenceFeed.track(members.map((m) => m.userId))) this.driver.poke('presence');
      }).catch(() => {});
    }
    this.renderChannelHeader();
    this.loadTeams();
  }

  renderChannelHeader() {
    if (this.current?.type !== 'channel') return;
    const team = this.teams.find((t) => t.id === this.current.teamId);
    const channel = (this.channels.get(this.current.teamId) || []).find((c) => c.id === this.current.channelId);
    const sig = `${team?.displayName}|${channel?.displayName}`;
    if (this.el.convHeader.dataset.sig === sig) return;
    this.el.convHeader.dataset.sig = sig;
    this.el.convHeader.replaceChildren(
      avatar({ id: team?.id || 'team', displayName: team?.displayName || 'Team' }, { size: 32, square: true }),
      h('div', { class: 'conv-title' }, h('h2', { dataset: { testid: 'conv-title' } }, channel?.displayName || 'Channel'),
        h('span', { class: 'conv-sub muted' }, team?.displayName || '')));
  }

  onPosts(teamId, channelId, snapshot, error) {
    if (this.current?.type !== 'channel' || this.current.teamId !== teamId || this.current.channelId !== channelId) return;
    if (error) {
      this.reportError('posts', error);
      return;
    }
    this.clearError('posts');
    this.renderPosts(snapshot.posts);
  }

  renderPosts(posts) {
    const body = this.el.convBody;
    if (!this.postsList.isConnected) body.replaceChildren(this.emptyHint, this.postsList);
    const nearBottom = body.scrollHeight - body.scrollTop - body.clientHeight < 150 || !this.postsList.childElementCount;
    this.emptyHint.hidden = posts.length > 0;
    reconcile(this.postsList, posts, (p) => p.id,
      (p) => [p.lastModifiedDateTime, p.deletedDateTime, (p.reactions || []).length, this.expanded.has(p.id),
        p.replies.map((r) => `${r.id}@${r.lastModifiedDateTime}/${r.deletedDateTime || ''}`).join(',')].join('|'),
      (p, old) => this.postCard(p, old));
    if (nearBottom) body.scrollTop = body.scrollHeight;
  }

  postCard(post, old) {
    // Stable sub-containers: polling updates them in place, so an open reply box keeps its text and focus.
    const card = old || h('article', { class: 'post', dataset: { testid: 'post', messageId: post.id } },
      h('div', { class: 'post-root' }), h('div', { class: 'post-toggle' }), h('div', { class: 'replies', dataset: { testid: 'replies' } }),
      h('div', { class: 'post-actions' }), h('div', { class: 'reply-slot' }));
    const [rootEl, toggleEl, repliesEl, actionsEl, slot] = card.children;
    const sender = this.sender(post);
    rootEl.replaceChildren(
      avatar(sender, { size: 32 }),
      h('div', { class: 'post-main' },
        h('div', { class: 'msg-meta' }, h('span', { class: 'msg-sender' }, sender.displayName),
          h('time', { datetime: post.createdDateTime || '', title: formatFull(post.createdDateTime) }, formatTime(post.createdDateTime)),
          post.lastEditedDateTime ? h('span', { class: 'muted' }, 'Edited') : null),
        this.messageContent(post), this.reactions(post)));
    card.classList.toggle('mentions-me', this.mentionsMe(post));
    const replies = post.replies || [];
    const expanded = this.expanded.has(post.id) || replies.length <= 3;
    const shown = expanded ? replies : replies.slice(-2);
    fill(toggleEl, replies.length > shown.length
      ? h('button', {
        class: 'link-button', type: 'button',
        onclick: () => {
          this.expanded.add(post.id);
          const snapshot = this.feed && this.driver.snapshot(this.feed.key);
          if (snapshot) this.renderPosts(snapshot.posts);
        },
      }, `${replies.length - shown.length} earlier ${replies.length - shown.length === 1 ? 'reply' : 'replies'}`)
      : null);
    repliesEl.replaceChildren(...shown.map((reply) => {
      const who = this.sender(reply);
      return h('div', { class: `reply${this.mentionsMe(reply) ? ' mentions-me' : ''}`, dataset: { testid: 'reply', messageId: reply.id } },
        avatar(who, { size: 24 }),
        h('div', { class: 'post-main' },
          h('div', { class: 'msg-meta' }, h('span', { class: 'msg-sender' }, who.displayName),
            h('time', { datetime: reply.createdDateTime || '', title: formatFull(reply.createdDateTime) }, formatTime(reply.createdDateTime))),
          this.messageContent(reply), this.reactions(reply)));
    }));
    if (!slot.childElementCount) {
      actionsEl.replaceChildren(h('button', {
        class: 'reply-button', type: 'button', dataset: { testid: 'reply-button' },
        onclick: () => this.openReply(post.id, card),
      }, svgIcon('reply'), 'Reply'));
    }
    return card;
  }

  openReply(postId, card) {
    const { teamId, channelId } = this.current;
    for (const other of this.postsList.querySelectorAll('.reply-slot')) {
      if (other.childElementCount && other.parentElement !== card) this.closeReply(other.parentElement);
    }
    const slot = card.querySelector(':scope > .reply-slot');
    const actions = card.querySelector(':scope > .post-actions');
    const composer = new Composer({
      placeholder: 'Reply', compact: true, testId: 'reply-composer',
      candidates: () => this.teamPeople(teamId),
      onSend: async (payload) => {
        await this.api.replyToPost(teamId, channelId, postId, payload);
        if (this.feed) this.driver.poke(this.feed.key);
      },
    });
    slot.replaceChildren(composer.el, h('button', {
      class: 'link-button', type: 'button', onclick: () => this.closeReply(card),
    }, 'Cancel'));
    actions.replaceChildren();
    composer.focus();
  }

  closeReply(card) {
    const slot = card.querySelector(':scope > .reply-slot');
    slot.replaceChildren();
    card.dataset.sig = ''; // force the actions row to be rebuilt on the next render
    const snapshot = this.feed && this.driver.snapshot(this.feed.key);
    if (snapshot) this.renderPosts(snapshot.posts);
  }

  async postToChannel(teamId, channelId, payload) {
    await this.api.postChannelMessage(teamId, channelId, payload);
    if (this.feed) this.driver.poke(this.feed.key);
    this.el.convBody.scrollTop = this.el.convBody.scrollHeight;
  }

  // ------------------------------------------------------------------ presence
  onPresence(snapshot, error) {
    if (error) return;
    for (const [id, availability] of Object.entries(snapshot.byId)) this.presence.set(id, availability);
    this.refreshPresenceDots();
    if (this.current?.type === 'chat') this.renderChatHeader();
  }

  refreshPresenceDots() {
    for (const dot of this.root.querySelectorAll('.presence[data-user]')) {
      if (dot.dataset.user) setPresenceClass(dot, this.presence.get(dot.dataset.user));
    }
  }

  async setStatus(availability, activity) {
    this.el.menu.hidden = true;
    try {
      await this.api.setMyPresence(availability, activity);
      this.presence.set(this.me.id, availability);
      this.refreshPresenceDots();
      this.driver.poke('presence');
    } catch (e) {
      this.toast(`Could not set status: ${e.message}`);
    }
  }

  // ------------------------------------------------------------------ misc
  toast(text, kind = 'error') {
    const el = h('div', { class: `toast ${kind}`, role: 'status' }, text);
    this.el.toasts.append(el);
    setTimeout(() => el.remove(), 7000);
  }

  reportError(key, error) {
    if (error?.status === 401) return;
    const message = `${error?.status ? `${error.status} ` : ''}${error?.message || error}`;
    if (this.errors.get(key) === message) return;
    this.errors.set(key, message);
    console.warn(`[teams-web] ${key}:`, error);
    this.toast(message);
  }

  clearError(key) {
    this.errors.delete(key);
  }

  async showAbout() {
    this.el.menu.hidden = true;
    let info = null;
    try {
      info = await (await fetch('/_gateway/info', { cache: 'no-store' })).json();
    } catch {
      info = null;
    }
    const gaps = [...this.api.gaps.values()];
    const close = () => overlay.remove();
    const overlay = h('div', { class: 'overlay', onclick: (e) => { if (e.target === overlay) close(); } },
      h('div', { class: 'dialog', role: 'dialog', 'aria-modal': 'true', 'aria-label': 'About' },
        h('h2', {}, 'About this client'),
        h('p', {}, `Signed in as ${this.me.displayName} (${this.me.userPrincipalName || this.me.mail || this.me.id}).`),
        h('p', { class: 'muted' }, `Gateway: ${info?.upstream || 'unknown'}. Client ${config.clientId}, tenant ${config.tenantId}.`),
        h('p', { class: 'muted' }, `Token scopes: ${this.auth.session?.scope || ''}`),
        h('h3', {}, 'Simulator workarounds in use'),
        gaps.length ? h('ul', {}, gaps.map((g) => h('li', {}, g))) : h('p', { class: 'muted' }, 'None so far.'),
        h('div', { class: 'dialog-actions' }, h('button', { type: 'button', class: 'primary', onclick: close }, 'Close'))));
    overlay.addEventListener('keydown', (e) => { if (e.key === 'Escape') close(); });
    document.body.append(overlay);
  }
}

const app = new App(document.getElementById('app'));
app.start();
