// Sign-in with the simulated Entra ID through the gateway: authorization code + PKCE (public client, no secret).
// The session lives in sessionStorage, so each browser tab can be a different person. Every service gets its own
// access token, redeemed from the refresh token for that service's scope (as MSAL does for a multi-resource app).
import { config } from './config.js';

const SESSION_KEY = 'copilotweb.session';
const PENDING_KEY = 'copilotweb.pkce';

function randomString(bytes) {
  const data = crypto.getRandomValues(new Uint8Array(bytes));
  return base64Url(data);
}

function base64Url(data) {
  let text = '';
  for (const byte of data) text += String.fromCharCode(byte);
  return btoa(text).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

export async function pkceChallenge(verifier) {
  return base64Url(new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier))));
}

export function decodeJwt(token) {
  try {
    const part = token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/');
    const bytes = Uint8Array.from(atob(part + '='.repeat((4 - (part.length % 4)) % 4)), (c) => c.charCodeAt(0));
    return JSON.parse(new TextDecoder().decode(bytes));
  } catch {
    return {};
  }
}

export class Auth extends EventTarget {
  constructor(storage = sessionStorage) {
    super();
    this.storage = storage;
    this.session = this.load();
    this.tokens = new Map(); // scope -> { accessToken, expiresAt }
    this.pending = new Map(); // scope -> promise (single flight)
  }

  load() {
    try {
      return JSON.parse(this.storage.getItem(SESSION_KEY) || 'null');
    } catch {
      return null;
    }
  }

  get isSignedIn() {
    return Boolean(this.session?.refreshToken);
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
    this.storage.setItem(PENDING_KEY, JSON.stringify({ verifier, state, nonce }));
    const params = new URLSearchParams({
      client_id: config.clientId,
      response_type: 'code',
      response_mode: 'query',
      redirect_uri: this.redirectUri,
      scope: config.signInScopes.join(' '),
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
      scope: config.signInScopes.join(' '),
    });
    const idClaims = tokens.id_token ? decodeJwt(tokens.id_token) : {};
    if (pending.nonce && idClaims.nonce && idClaims.nonce !== pending.nonce) throw new Error('id_token nonce mismatch.');
    const claims = decodeJwt(tokens.access_token);
    this.session = {
      refreshToken: tokens.refresh_token || null,
      account: {
        id: claims.oid || idClaims.oid,
        name: claims.name || idClaims.name,
        upn: claims.upn || claims.preferred_username || idClaims.preferred_username,
        tenantId: claims.tid || idClaims.tid,
      },
    };
    this.storage.setItem(SESSION_KEY, JSON.stringify(this.session));
    if (!this.session.refreshToken) throw new Error('Sign-in returned no refresh token (offline_access).');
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
      const error = new Error(data.error_description || data.error || `Token request failed (${response.status}).`);
      error.code = data.error || null;
      throw error;
    }
    return data;
  }

  /** An access token for one service, e.g. tokenFor('https://api.powerplatform.com/CopilotStudio.Copilots.Invoke'). */
  async tokenFor(scope) {
    if (!this.session?.refreshToken) throw new Error('Not signed in.');
    const cached = this.tokens.get(scope);
    if (cached && Date.now() < cached.expiresAt - 120_000) return cached.accessToken;
    if (!this.pending.has(scope)) {
      this.pending.set(scope, this.tokenRequest({
        grant_type: 'refresh_token',
        refresh_token: this.session.refreshToken,
        scope: `${scope} offline_access`,
      }).then((tokens) => {
        if (tokens.refresh_token) {
          this.session.refreshToken = tokens.refresh_token;
          this.storage.setItem(SESSION_KEY, JSON.stringify(this.session));
        }
        this.tokens.set(scope, { accessToken: tokens.access_token, expiresAt: Date.now() + (Number(tokens.expires_in) || 3600) * 1000 });
        return tokens.access_token;
      }).catch((error) => {
        if (error.code === 'invalid_grant') this.expire(); // the refresh token is gone: sign in again
        throw error;
      }).finally(() => {
        this.pending.delete(scope);
      }));
    }
    return this.pending.get(scope);
  }

  expire() {
    const had = Boolean(this.session);
    this.session = null;
    this.tokens.clear();
    this.storage.removeItem(SESSION_KEY);
    if (had) this.dispatchEvent(new Event('signedout'));
  }

  async signOut() {
    this.expire();
    const params = new URLSearchParams({ client_id: config.clientId, post_logout_redirect_uri: `${location.origin}/` });
    await fetch(`${this.endpoint('logout')}?${params}`, { cache: 'no-store' }).catch(() => {});
  }
}
