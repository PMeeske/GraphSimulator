// Minimal Microsoft Graph client over the gateway: /graph.microsoft.com/v1.0/... with the signed-in user's token.
import { config } from './config.js';

export class GraphError extends Error {
  constructor(status, code, message, body) {
    super(message || `HTTP ${status}`);
    this.status = status;
    this.code = code || '';
    this.body = body;
  }
}

/** Path segment encoding for ids such as 19:abc@thread.v2. */
export const seg = (id) => encodeURIComponent(String(id));

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export class Graph {
  constructor(auth) {
    this.auth = auth;
  }

  /** Maps a Graph path or an absolute https://<host>/... URL (e.g. @odata.nextLink) onto the gateway. */
  local(url) {
    if (/^https:\/\//i.test(url)) {
      const u = new URL(url);
      return `/${u.host}${u.pathname}${u.search}`;
    }
    if (url.startsWith(`/${config.graphHost}/`)) return url;
    return `/${config.graphHost}/${config.graphVersion}${url.startsWith('/') ? '' : '/'}${url}`;
  }

  async request(method, url, { body, headers = {} } = {}, attempt = 0) {
    const token = await this.auth.getAccessToken();
    const init = { method, headers: { Accept: 'application/json', ...headers }, cache: 'no-store' };
    if (token) init.headers.Authorization = `Bearer ${token}`;
    if (body !== undefined) {
      init.headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(body);
    }
    const response = await fetch(this.local(url), init);
    if (response.status === 401 && token && attempt === 0) {
      if (await this.auth.refresh()) return this.request(method, url, { body, headers }, attempt + 1);
    }
    if ((response.status === 429 || response.status === 503) && attempt < 2) {
      const wait = Math.min(Number(response.headers.get('Retry-After')) || 2, 10);
      await sleep(wait * 1000);
      return this.request(method, url, { body, headers }, attempt + 1);
    }
    const text = await response.text();
    let data = null;
    if (text) {
      try {
        data = JSON.parse(text);
      } catch {
        data = text;
      }
    }
    if (!response.ok) {
      if (response.status === 401) this.auth.expire();
      throw new GraphError(response.status, data?.error?.code, data?.error?.message || response.statusText, data);
    }
    return data;
  }

  get(url, options) {
    return this.request('GET', url, options);
  }

  post(url, body, options = {}) {
    return this.request('POST', url, { ...options, body });
  }

  /** Follows @odata.nextLink up to maxPages and returns all items. */
  async getAll(url, maxPages = 5) {
    const items = [];
    let next = url;
    for (let page = 0; next && page < maxPages; page += 1) {
      const data = await this.get(next);
      items.push(...(Array.isArray(data?.value) ? data.value : []));
      next = data?.['@odata.nextLink'];
    }
    return items;
  }
}
