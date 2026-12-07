// Data layer: feeds describe WHAT to sync, drivers decide WHEN. Views only see snapshots.
//
//   Feed   { key, load(): Promise<snapshot>, refresh(snapshot): Promise<snapshot | null> }
//          load() reads the full state; refresh() reads changes since `snapshot` and returns the next snapshot, or
//          null when nothing changed. Snapshots are plain immutable objects.
//   Driver { attach(feed, onSnapshot, intervalMs) -> detach(), poke(key), detachAll() }
//
// PollingDriver calls refresh() on a timer. When Graph change notifications / delta land in the simulator, a
// DeltaDriver (refresh() via @odata.deltaLink) or a PushDriver (refresh() when a notification arrives) can replace
// it without touching feeds or views; ChatMessagesFeed already reads only changes ($filter on lastModifiedDateTime).
import { config } from './config.js';
import { sortMessages, newestMessage } from './api.js';
import { parseTime } from './dom.js';

export class PollingDriver {
  constructor({ hiddenMs = config.poll.hiddenMs } = {}) {
    this.hiddenMs = hiddenMs;
    this.subs = new Map();
    this.onVisible = () => {
      if (!document.hidden) for (const key of this.subs.keys()) this.poke(key);
    };
    document.addEventListener('visibilitychange', this.onVisible);
  }

  attach(feed, onSnapshot, intervalMs) {
    this.detach(feed.key);
    const sub = { feed, onSnapshot, intervalMs, timer: null, snapshot: null, busy: false, again: false, stopped: false };
    this.subs.set(feed.key, sub);
    this.run(sub);
    return () => this.detach(feed.key, sub);
  }

  snapshot(key) {
    return this.subs.get(key)?.snapshot ?? null;
  }

  /** Replaces a feed's snapshot (e.g. after merging a message the view just sent). */
  setSnapshot(key, snapshot) {
    const sub = this.subs.get(key);
    if (sub && snapshot) sub.snapshot = snapshot;
  }

  async run(sub) {
    if (sub.stopped) return;
    if (sub.busy) {
      sub.again = true;
      return;
    }
    clearTimeout(sub.timer);
    sub.busy = true;
    try {
      const next = sub.snapshot ? await sub.feed.refresh(sub.snapshot) : await sub.feed.load();
      if (!sub.stopped && next) {
        sub.snapshot = next;
        sub.onSnapshot(next, null);
      }
    } catch (error) {
      if (!sub.stopped) sub.onSnapshot(null, error);
    } finally {
      sub.busy = false;
      if (!sub.stopped) {
        if (sub.again) {
          sub.again = false;
          queueMicrotask(() => this.run(sub));
        } else {
          sub.timer = setTimeout(() => this.run(sub), document.hidden ? Math.max(this.hiddenMs, sub.intervalMs) : sub.intervalMs);
        }
      }
    }
  }

  /** Refresh now (e.g. right after sending), instead of waiting for the next tick. */
  poke(key) {
    const sub = this.subs.get(key);
    if (sub) this.run(sub);
  }

  detach(key, only) {
    const sub = this.subs.get(key);
    if (!sub || (only && sub !== only)) return;
    sub.stopped = true;
    clearTimeout(sub.timer);
    this.subs.delete(key);
  }

  detachAll() {
    for (const key of [...this.subs.keys()]) this.detach(key);
  }
}

function changedSignature(list) {
  return list.map((m) => `${m.id}@${m.lastModifiedDateTime || ''}/${m.deletedDateTime || ''}`).join(',');
}

/** The signed-in user's chats with members and a last-message preview, newest activity first. */
export class ChatListFeed {
  constructor(api) {
    this.api = api;
    this.key = 'chats';
  }

  load() {
    return this.refresh(null);
  }

  async refresh(previous) {
    const before = new Map((previous?.chats || []).map((c) => [c.id, c]));
    const chats = await this.api.chats(before);
    const activity = (c) => Math.max(parseTime(c.preview?.createdDateTime), parseTime(c.lastUpdatedDateTime), parseTime(c.createdDateTime));
    chats.sort((a, b) => activity(b) - activity(a));
    const signature = chats.map((c) => `${c.id}|${c.lastUpdatedDateTime}|${c.preview?.id || ''}|${c.topic || ''}|${(c.members || []).length}`).join(';');
    if (previous && previous.signature === signature) return null;
    return { chats, signature };
  }
}

/** Messages of one chat. load(): newest pages; refresh(): only messages modified since the watermark. */
export class ChatMessagesFeed {
  constructor(api, chatId) {
    this.api = api;
    this.chatId = chatId;
    this.key = `chat:${chatId}`;
  }

  async load() {
    return this.snapshotOf(await this.api.chatMessages(this.chatId));
  }

  snapshotOf(messages) {
    const watermark = Math.max(0, ...messages.map((m) => parseTime(m.lastModifiedDateTime || m.createdDateTime)));
    return { messages, watermark, signature: changedSignature(messages) };
  }

  async refresh(previous) {
    let changes = null;
    if (previous.watermark) {
      // One second of overlap: the simulator's timestamps have second precision. Merging by id makes this idempotent.
      changes = await this.api.chatMessagesSince(this.chatId, new Date(previous.watermark - 1000).toISOString());
    }
    const merged = new Map(previous.messages.map((m) => [m.id, m]));
    if (changes === null) {
      merged.clear();
      for (const m of await this.api.chatMessages(this.chatId)) merged.set(m.id, m);
    } else {
      for (const m of changes) merged.set(m.id, m);
    }
    const next = this.snapshotOf(sortMessages([...merged.values()]));
    return next.signature === previous.signature ? null : next;
  }

  /** Lets the view merge a message it just sent without waiting for the next refresh. */
  static withMessage(snapshot, message, feed) {
    const merged = new Map((snapshot?.messages || []).map((m) => [m.id, m]));
    merged.set(message.id, message);
    return feed.snapshotOf(sortMessages([...merged.values()]));
  }
}

/** Root posts of one channel with their replies. */
export class ChannelFeed {
  constructor(api, teamId, channelId) {
    this.api = api;
    this.teamId = teamId;
    this.channelId = channelId;
    this.key = `channel:${teamId}:${channelId}`;
  }

  load() {
    return this.refresh(null);
  }

  async refresh(previous) {
    const posts = await this.api.channelPosts(this.teamId, this.channelId);
    const signature = posts.map((p) => `${changedSignature([p])}[${changedSignature(p.replies)}]`).join(',');
    if (previous && previous.signature === signature) return null;
    return { posts, signature, newest: newestMessage(posts.flatMap((p) => [p, ...p.replies])) };
  }
}

/** Presence of a changing set of people (the view calls track()). */
export class PresenceFeed {
  constructor(api) {
    this.api = api;
    this.key = 'presence';
    this.ids = new Set();
  }

  track(ids) {
    let added = false;
    for (const id of ids) {
      if (id && !this.ids.has(id)) {
        this.ids.add(id);
        added = true;
      }
    }
    return added;
  }

  load() {
    return this.refresh(null);
  }

  async refresh(previous) {
    const list = await this.api.presences([...this.ids]);
    const byId = Object.fromEntries(list.filter((p) => p?.id).map((p) => [p.id, p.availability || 'PresenceUnknown']));
    const signature = Object.entries(byId).sort().map(([k, v]) => `${k}=${v}`).join(',');
    if (previous && previous.signature === signature) return null;
    return { byId, signature };
  }
}
