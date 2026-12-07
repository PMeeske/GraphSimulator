// Sign-in with the OAuth 2.0 authorization code flow + PKCE against the simulated Entra ID, through the gateway
// (same origin). Like MSAL.js for SPAs: tokens live in sessionStorage, so each browser tab can be a different persona.
import { config } from './config.js';

const SESSION_KEY = 'teamsweb.session';
const PENDING_KEY = 'teamsweb.pkce';

function base64Url(bytes) {
  let binary = '';
  for (const b of new Uint8Array(bytes)) binary += String.fromCharCode(b);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function randomString(size = 32) {
  return base64Url(crypto.getRandomValues(new Uint8Array(size)));
}

export async function pkceChallenge(verifier) {
  return base64Url(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier)));
}

export function decodeJwt(token) {
  try {
    const part = String(token).split('.')[1].replace(/-/g, '+').replace(/_/g, '/');
    const json = decodeURIComponent([...atob(part)].map((c) => `%${c.charCodeAt(0).toString(16).padStart(2, '0')}`).join(''));
    return JSON.parse(json);
  } catch {
    return {};
  }
}

export class Auth extends EventTarget {
  constructor(storage = sessionStorage) {
    super();
    this.storage = storage;
    this.session = this.load();
    this.refreshing = null;
  }

  load() {
    try {
      return JSON.parse(this.storage.getItem(SESSION_KEY) || 'null');
    } catch {
      return null;
    }
  }

  get isSignedIn() {
    return Boolean(this.session?.accessToken);
  }

  get account() {
    return this.session?.account || null;
  }

  get redirectUri() {
    return `${location.origin}${config.redirectPath}`;
  }

  endpoint(name) {
    return `/${config.loginHost}/${config.tenantId}/oauth2/v2.0/${name}`;
  }

  /** Starts the authorize redirect. loginHint selects the persona; without it the simulator's sign-in page decides. */
  async signIn(loginHint) {
    const verifier = randomString(48);
    const state = randomString(16);
    const nonce = randomString(16);
    this.storage.setItem(PENDING_KEY, JSON.stringify({ verifier, state, nonce, loginHint: loginHint || null }));
    const params = new URLSearchParams({
      client_id: config.clientId,
      response_type: 'code',
      response_mode: 'query',
      redirect_uri: this.redirectUri,
      scope: config.scopes.join(' '),
      code_challenge: await pkceChallenge(verifier),
      code_challenge_method: 'S256',
      state,
      nonce,
    });
    if (loginHint) params.set('login_hint', loginHint);
    else params.set('prompt', 'select_account');
    location.assign(`${this.endpoint('authorize')}?${params}`);
  }

  /** Handles /auth/callback?code=...&state=... ; returns true when a sign-in completed. */
  async completeRedirect() {
    if (location.pathname !== config.redirectPath) return false;
    const query = new URLSearchParams(location.search);
    history.replaceState(null, '', '/'); // drop the code from the address bar and history
    const pending = JSON.parse(this.storage.getItem(PENDING_KEY) || 'null');
    this.storage.removeItem(PENDING_KEY);
    if (query.get('error')) throw new Error(`${query.get('error')}: ${query.get('error_description') || ''}`);
    if (!pending || !query.get('state') || query.get('state') !== pending.state) {
      throw new Error('Sign-in response did not match the request (state mismatch). Please try again.');
    }
    const tokens = await this.tokenRequest({
      grant_type: 'authorization_code',
      code: query.get('code') || '',
      redirect_uri: this.redirectUri,
      code_verifier: pending.verifier,
      scope: config.scopes.join(' '),
    });
    const idClaims = tokens.id_token ? decodeJwt(tokens.id_token) : {};
    if (pending.nonce && idClaims.nonce && idClaims.nonce !== pending.nonce) throw new Error('id_token nonce mismatch.');
    this.store(tokens);
    return true;
  }

  async tokenRequest(params) {
    const response = await fetch(this.endpoint('token'), {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded', Accept: 'application/json' },
      body: new URLSearchParams({ client_id: config.clientId, ...params }),
      cache: 'no-store',
    });
    const data = await response.json().catch(() => ({}));
    if (!response.ok || !data.access_token) {
      throw new Error(data.error_description || data.error || `Token request failed (${response.status}).`);
    }
    return data;
  }

  store(tokens) {
    const claims = decodeJwt(tokens.access_token);
    const idClaims = tokens.id_token ? decodeJwt(tokens.id_token) : {};
    this.session = {
      accessToken: tokens.access_token,
      refreshToken: tokens.refresh_token || this.session?.refreshToken || null,
      expiresAt: Date.now() + (Number(tokens.expires_in) || 3600) * 1000,
      scope: tokens.scope || claims.scp || '',
      account: {
        id: claims.oid || idClaims.oid,
        name: claims.name || idClaims.name,
        upn: claims.upn || claims.preferred_username || idClaims.preferred_username,
        tenantId: claims.tid || idClaims.tid,
      },
    };
    this.storage.setItem(SESSION_KEY, JSON.stringify(this.session));
  }

  async getAccessToken() {
    if (!this.session) return null;
    if (Date.now() > this.session.expiresAt - 120_000) await this.refresh();
    return this.session?.accessToken || null;
  }

  /** Refresh-token grant (single flight). Ends the session if it fails. */
  async refresh() {
    if (!this.session?.refreshToken) {
      this.expire();
      return null;
    }
    this.refreshing ||= this.tokenRequest({
      grant_type: 'refresh_token',
      refresh_token: this.session.refreshToken,
      scope: config.scopes.join(' '),
    }).then((tokens) => {
      this.store(tokens);
      return tokens.access_token;
    }).catch(() => {
      this.expire();
      return null;
    }).finally(() => {
      this.refreshing = null;
    });
    return this.refreshing;
  }

  expire() {
    const had = Boolean(this.session);
    this.session = null;
    this.storage.removeItem(SESSION_KEY);
    if (had) this.dispatchEvent(new Event('signedout'));
  }

  async signOut() {
    this.expire();
    // Best effort: end the Entra session. The post-logout address is registered on the client, so Entra redirects back
    // to it (a background fetch simply follows that redirect to our own origin).
    const params = new URLSearchParams({ client_id: config.clientId, post_logout_redirect_uri: `${location.origin}/` });
    await fetch(`${this.endpoint('logout')}?${params}`, { cache: 'no-store' }).catch(() => {});
  }
}
