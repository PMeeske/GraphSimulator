// The services behind the agent chat, all through the gateway (same origin: /<host>/<path>).
//   api.powerplatform.com                      GET /environmentmanagement/environments      the environments I can use
//   <org>.crm.dynamics.com                     GET /api/data/v9.2/bots                      the agents in an environment
//   <env>.environment.api.powerplatform.com    Copilot Studio conversations (discovery, start, turn; server-sent events)
//   api.powerapps.com, *.consent.azure-apim.net "Connect": my own connection for a connector a tool needs
import { config } from './config.js';

export class ApiError extends Error {
  constructor(status, code, message) {
    super(message || `HTTP ${status}`);
    this.status = status;
    this.code = code;
  }
}

/** https://host/path -> /host/path (the gateway forwards it). */
export function throughGateway(url) {
  const parsed = new URL(url);
  return `/${parsed.host}${parsed.pathname}${parsed.search}`;
}

/** The environment's own host, as the Agents SDK computes it (PowerPlatformEnvironment.getEnvironmentEndpoint, production cloud). */
export function environmentHost(environmentId) {
  const key = environmentId.toLowerCase().replaceAll('-', '');
  return `${key.slice(0, -2)}.${key.slice(-2)}.environment.api.powerplatform.com`;
}

/** Server-sent events of a conversation response: [{ event, data }]. */
export function parseEvents(text) {
  const out = [];
  for (const block of text.split(/\r?\n\r?\n/)) {
    let event = null;
    const data = [];
    for (const line of block.split(/\r?\n/)) {
      if (line.startsWith('event:')) event = line.slice(6).trim();
      else if (line.startsWith('data:')) data.push(line.slice(5).trim());
    }
    if (!event) continue;
    let value = data.join('\n');
    try {
      value = JSON.parse(value);
    } catch { /* plain text such as "end" */ }
    out.push({ event, data: value });
  }
  return out;
}

async function errorOf(response) {
  let code = null;
  let message = `HTTP ${response.status}`;
  try {
    const body = await response.json();
    const error = body?.error || body;
    code = error?.code || null;
    message = error?.message || message;
  } catch { /* no JSON body */ }
  return new ApiError(response.status, code, message);
}

export class CopilotApi {
  constructor(auth) {
    this.auth = auth;
  }

  async call(scope, url, { method = 'GET', body, accept = 'application/json' } = {}) {
    const token = await this.auth.tokenFor(scope);
    const headers = { Authorization: `Bearer ${token}`, Accept: accept };
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    return fetch(url.startsWith('/') ? url : throughGateway(url), {
      method, headers, body: body === undefined ? undefined : JSON.stringify(body), cache: 'no-store',
    });
  }

  async json(scope, url, options) {
    const response = await this.call(scope, url, options);
    if (!response.ok) throw await errorOf(response);
    return response.status === 204 ? null : response.json();
  }

  /** The environments this person can use that have Dataverse (agents live there). */
  async environments() {
    const data = await this.json(config.resources.powerPlatform,
      `https://${config.powerPlatformHost}/environmentmanagement/environments?api-version=${config.environmentsApiVersion}`);
    return (data.value || []).filter((env) => env.url).map((env) => ({
      id: env.id, displayName: env.displayName || env.id, type: env.type, url: env.url.replace(/\/+$/, ''),
    }));
  }

  /**
   * The published agents of one environment that this person may talk to. Dataverse lists the agents; the agent's
   * discovery endpoint says whether this person may use it (403 otherwise), and hands out the conversation URLs.
   */
  async agents(environment) {
    const scope = `${environment.url}/user_impersonation`;
    const base = `${environment.url}/api/data/v9.2`;
    const bots = await this.json(scope, `${base}/bots?$select=botid,name,schemaname,publishedon,iconbase64,_ownerid_value&$filter=statecode eq 0`);
    const owners = new Map();
    try {
      const users = await this.json(scope, `${base}/systemusers?$select=systemuserid,fullname`);
      for (const user of users.value || []) owners.set(user.systemuserid, user.fullname);
    } catch { /* the owner's name is a nicety */ }
    const host = environmentHost(environment.id);
    const out = [];
    for (const bot of (bots.value || []).filter((b) => b.publishedon)) {
      const response = await this.call(config.resources.powerPlatform,
        `https://${host}/copilotstudio/agents/${encodeURIComponent(bot.schemaname)}/conversation-endpoints?api-version=${config.conversationApiVersion}`);
      if (!response.ok) continue; // not shared with this person, or not published here
      out.push({
        id: bot.botid, name: bot.name, schema: bot.schemaname, icon: bot.iconbase64 || null, owner: owners.get(bot._ownerid_value) || null,
        environment, endpoints: await response.json(),
      });
    }
    return out.sort((a, b) => a.name.localeCompare(b.name));
  }

  async conversation(response) {
    if (!response.ok) throw await errorOf(response);
    const events = parseEvents(await response.text());
    return {
      conversationId: response.headers.get('x-ms-conversationid'),
      activities: events.filter((e) => e.event === 'activity').map((e) => e.data),
    };
  }

  async start(agent) {
    return this.conversation(await this.call(config.resources.powerPlatform, agent.endpoints.createConversation,
      { method: 'POST', body: { emitStartConversationEvent: true }, accept: 'text/event-stream' }));
  }

  async turn(agent, conversationId, text) {
    const activity = { type: 'message', id: crypto.randomUUID(), text, conversation: { id: conversationId } };
    return this.conversation(await this.call(config.resources.powerPlatform, agent.endpoints.executeTurn.replace('{conversationId}', conversationId),
      { method: 'POST', body: { activity }, accept: 'text/event-stream' }));
  }

  /**
   * What the connection manager does when a person connects a connector: create the connection in the environment,
   * ask for its consent link and sign it in with the person's own token.
   */
  async connect(environmentId, apiName) {
    const name = `${apiName.replace(/_/g, '-')}-${crypto.randomUUID()}`;
    const filter = `$filter=${encodeURIComponent(`environment eq '${environmentId}'`)}`;
    const base = `https://${config.powerAppsHost}/providers/Microsoft.PowerApps/apis/${encodeURIComponent(apiName)}/connections/${name}`;
    await this.json(config.resources.powerApps, `${base}?api-version=2016-11-01&${filter}`,
      { method: 'PUT', body: { properties: { environment: { name: environmentId }, connectionParameters: {} } } });
    const link = await this.json(config.resources.powerApps, `${base}/getConsentLink?api-version=2020-06-01&${filter}`,
      { method: 'POST', body: { redirectUrl: `https://global.consent.azure-apim.net/redirect/${apiName.replace(/^shared_/, '')}` } });
    if (!link?.firstPartyLoginUri) throw new ApiError(0, 'NoConsentLink', 'This connector cannot be signed in from here.');
    const token = await this.auth.tokenFor(config.resources.apiHub);
    const response = await this.call(config.resources.apiHub, link.firstPartyLoginUri, { method: 'POST', body: { AccessToken: token } });
    if (!response.ok) throw await errorOf(response);
    return name;
  }
}
