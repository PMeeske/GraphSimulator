// Teams operations over Microsoft Graph v1.0. Each method issues the request real Microsoft Graph documents; where the
// simulator differs, the fallback is explicit and reported once via `gaps` (see console and the About dialog).
import { seg } from './graph.js';
import { parseTime } from './dom.js';

const MEMBER_TYPE = '#microsoft.graph.aadUserConversationMember';

/** Orders messages oldest -> newest: createdDateTime, then id (Teams message ids are increasing numbers). */
export function compareMessages(a, b) {
  const t = parseTime(a.createdDateTime) - parseTime(b.createdDateTime);
  if (t) return t;
  const x = String(a.id || '');
  const y = String(b.id || '');
  return x.length - y.length || (x < y ? -1 : x > y ? 1 : 0);
}

export function sortMessages(list) {
  return [...list].sort(compareMessages);
}

export function newestMessage(list) {
  return (list || []).reduce((best, m) => (!best || compareMessages(m, best) > 0 ? m : best), null);
}

export function memberBind(userId) {
  return {
    '@odata.type': MEMBER_TYPE,
    roles: ['owner'],
    'user@odata.bind': `https://graph.microsoft.com/v1.0/users('${userId}')`,
  };
}

export class TeamsApi {
  constructor(graph) {
    this.graph = graph;
    this.caps = { filterSince: null, presenceBulk: null, preferredPresence: null, markRead: null };
    this.gaps = new Map();
  }

  gap(key, text) {
    if (!this.gaps.has(key)) {
      this.gaps.set(key, text);
      console.info(`[teams-web] simulator gap, using a workaround: ${text}`);
    }
  }

  // ---------------------------------------------------------------- people
  me() {
    return this.graph.get('/me?$select=id,displayName,mail,userPrincipalName,jobTitle');
  }

  users() {
    return this.graph.getAll('/users?$select=id,displayName,mail,userPrincipalName,jobTitle,department&$top=999', 5);
  }

  async presences(ids) {
    const unique = [...new Set(ids.filter(Boolean))];
    if (!unique.length) return [];
    if (this.caps.presenceBulk !== false) {
      try {
        const result = await this.graph.post('/communications/getPresencesByUserId', { ids: unique });
        this.caps.presenceBulk = true;
        return result?.value || [];
      } catch (error) {
        if (![400, 404, 405, 501].includes(error.status)) throw error;
        this.caps.presenceBulk = false;
        this.gap('presenceBulk', `POST /communications/getPresencesByUserId -> ${error.status}; reading /users/{id}/presence one by one`);
      }
    }
    const results = await Promise.all(unique.map((id) => this.graph.get(`/users/${seg(id)}/presence`).catch(() => null)));
    return results.filter(Boolean).map((p, i) => ({ id: p.id || unique[i], ...p }));
  }

  /** Real Graph: POST /me/presence/setUserPreferredPresence. Simulator: POST /me/setPresence. */
  async setMyPresence(availability, activity) {
    if (this.caps.preferredPresence !== false) {
      try {
        await this.graph.post('/me/presence/setUserPreferredPresence', { availability, activity, expirationDuration: 'PT8H' });
        this.caps.preferredPresence = true;
        return;
      } catch (error) {
        if (![404, 405, 501].includes(error.status)) throw error;
        this.caps.preferredPresence = false;
        this.gap('setPresence', `POST /me/presence/setUserPreferredPresence -> ${error.status}; using the simulator's POST /me/setPresence`);
      }
    }
    await this.graph.post('/me/setPresence', { availability, activity });
  }

  // ---------------------------------------------------------------- chats
  /** GET /me/chats with members and lastMessagePreview expanded; fills in what the server did not expand. */
  async chats(previous = new Map()) {
    const chats = await this.graph.getAll('/me/chats?$expand=members,lastMessagePreview&$top=50', 4);
    return Promise.all(chats.map(async (chat) => {
      const old = previous.get(chat.id);
      const unchanged = old && old.lastUpdatedDateTime === chat.lastUpdatedDateTime;
      let { members } = chat;
      if (!Array.isArray(members)) {
        this.gap('expandMembers', 'GET /me/chats?$expand=members ignored; reading /chats/{id}/members per chat');
        members = unchanged && old.members ? old.members : await this.chatMembers(chat.id);
      }
      let preview = chat.lastMessagePreview;
      if (preview === undefined) {
        this.gap('expandPreview', 'GET /me/chats?$expand=lastMessagePreview ignored; reading the newest message per changed chat');
        preview = unchanged && 'preview' in old ? old.preview : await this.latestChatMessage(chat.id, chat.lastUpdatedDateTime);
      }
      return { ...chat, members, preview: preview || null };
    }));
  }

  chatMembers(chatId) {
    return this.graph.getAll(`/chats/${seg(chatId)}/members`, 3);
  }

  async latestChatMessage(chatId, lastUpdatedIso) {
    // The simulator's createdDateTime has second precision and ties keep insertion order even under "desc", so
    // "$top=1 desc" can miss the newest message. Read everything modified in the chat's last active second instead.
    const last = Date.parse(lastUpdatedIso || '');
    if (last) {
      const recent = await this.chatMessagesSince(chatId, new Date(last - 1000).toISOString());
      if (recent?.length) return newestMessage(recent);
    }
    const page = await this.graph.get(`/chats/${seg(chatId)}/messages?$top=50&$orderby=createdDateTime desc`);
    return newestMessage(page?.value);
  }

  async chatMessages(chatId) {
    return sortMessages(await this.graph.getAll(`/chats/${seg(chatId)}/messages?$top=50&$orderby=createdDateTime desc`, 4));
  }

  /** Messages created or changed after `sinceIso` (documented $filter on lastModifiedDateTime); null if unsupported. */
  async chatMessagesSince(chatId, sinceIso) {
    if (this.caps.filterSince === false) return null;
    const filter = encodeURIComponent(`lastModifiedDateTime gt ${sinceIso}`);
    try {
      const items = await this.graph.getAll(`/chats/${seg(chatId)}/messages?$top=50&$orderby=lastModifiedDateTime desc&$filter=${filter}`, 4);
      this.caps.filterSince = true;
      return items;
    } catch (error) {
      if (![400, 501].includes(error.status)) throw error;
      this.caps.filterSince = false;
      this.gap('filterSince', `$filter=lastModifiedDateTime gt ... -> ${error.status}; re-reading whole conversations`);
      return null;
    }
  }

  sendChatMessage(chatId, payload) {
    return this.graph.post(`/chats/${seg(chatId)}/messages`, payload);
  }

  /** POST /chats. A oneOnOne chat with the same two people returns the existing chat. */
  createChat({ chatType, topic, memberIds }) {
    const body = { chatType, members: memberIds.map(memberBind) };
    if (topic && chatType === 'group') body.topic = topic;
    return this.graph.post('/chats', body);
  }

  async markChatRead(chatId, account) {
    if (this.caps.markRead === false || !account?.id) return;
    try {
      await this.graph.post(`/chats/${seg(chatId)}/markChatReadForUser`, { user: { id: account.id, tenantId: account.tenantId } });
      this.caps.markRead = true;
    } catch (error) {
      if (![400, 404, 405, 501].includes(error.status)) throw error;
      this.caps.markRead = false;
      this.gap('markRead', `POST /chats/{id}/markChatReadForUser -> ${error.status}; unread state is kept in this browser only`);
    }
  }

  // ---------------------------------------------------------------- teams & channels
  joinedTeams() {
    return this.graph.getAll('/me/joinedTeams', 3);
  }

  channels(teamId) {
    return this.graph.getAll(`/teams/${seg(teamId)}/channels`, 3);
  }

  teamMembers(teamId) {
    return this.graph.getAll(`/teams/${seg(teamId)}/members`, 5);
  }

  /**
   * Root posts of a channel (oldest -> newest), each with `replies` (oldest -> newest).
   * Real Graph lists root messages only and inlines replies with $expand=replies; the simulator returns replies
   * as flat items with replyToId (and ignores $expand), so both shapes are folded into one.
   */
  async channelPosts(teamId, channelId) {
    const items = await this.graph.getAll(`/teams/${seg(teamId)}/channels/${seg(channelId)}/messages?$top=50&$expand=replies`, 4);
    const roots = [];
    const flatReplies = new Map();
    for (const message of items) {
      if (message.replyToId) {
        this.gap('flatReplies', 'GET .../channels/{id}/messages also returns replies (replyToId set) and ignores $expand=replies; grouping them client-side');
        if (!flatReplies.has(message.replyToId)) flatReplies.set(message.replyToId, []);
        flatReplies.get(message.replyToId).push(message);
      } else {
        roots.push(message);
      }
    }
    return sortMessages(roots).map((root) => {
      const replies = new Map((Array.isArray(root.replies) ? root.replies : []).map((r) => [r.id, r]));
      for (const reply of flatReplies.get(root.id) || []) replies.set(reply.id, reply);
      return { ...root, replies: sortMessages([...replies.values()]) };
    });
  }

  /** Bots installed in a chat or team (@mention targets): installedApps whose teamsAppDefinition has a bot. */
  async installedBots(kind, id) {
    const path = kind === 'chat' ? `/chats/${seg(id)}/installedApps` : `/teams/${seg(id)}/installedApps`;
    try {
      const apps = await this.graph.getAll(`${path}?$expand=teamsAppDefinition`, 2);
      return apps.map((app) => app.teamsAppDefinition).filter((d) => d?.bot?.id)
        .map((d) => ({ id: d.bot.id, displayName: d.displayName, kind: 'bot' }));
    } catch (error) {
      if ([401, 403, 404].includes(error.status)) return [];
      throw error;
    }
  }

  replies(teamId, channelId, messageId) {
    return this.graph.getAll(`/teams/${seg(teamId)}/channels/${seg(channelId)}/messages/${seg(messageId)}/replies?$top=50`, 4);
  }

  postChannelMessage(teamId, channelId, payload) {
    return this.graph.post(`/teams/${seg(teamId)}/channels/${seg(channelId)}/messages`, payload);
  }

  replyToPost(teamId, channelId, messageId, payload) {
    return this.graph.post(`/teams/${seg(teamId)}/channels/${seg(channelId)}/messages/${seg(messageId)}/replies`, payload);
  }
}
