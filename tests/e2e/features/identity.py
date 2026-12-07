"""Entra ID (login.microsoftonline.com) end to end: discovery, every grant real clients use, consent, app registration
lifecycle driven through Graph, and token validation by the resource servers."""
import time

from harness import GRAPH, LOGIN, PUBLIC_CLIENT, AGENT_APP, TENANT, USERS, jwt_claims, seed_app_secret

NAME = "identity"
TITLE = "Entra ID: discovery, grants, consent, app registrations, token validation"

GRAPH_APP_ID = "00000003-0000-0000-c000-000000000000"


def run(ctx):
    t = ctx.transport
    megan_id = USERS["megan"][0]

    # ------------------------------------------------------------------ discovery
    oidc = t.request("GET", f"https://login.microsoftonline.com/{TENANT}/v2.0/.well-known/openid-configuration")
    ctx.expect(oidc, 200, "OIDC v2 discovery: issuer, token/authorize/device endpoints for the tenant",
               lambda r: r.get("issuer") == f"https://login.microsoftonline.com/{TENANT}/v2.0"
               and r.get("token_endpoint") == f"{LOGIN}/token" and r.get("device_authorization_endpoint") == f"{LOGIN}/devicecode")
    jwks = t.request("GET", oidc.get("jwks_uri") or f"https://login.microsoftonline.com/{TENANT}/discovery/v2.0/keys")
    kids = {k.get("kid") for k in jwks.get("keys") or []}
    ctx.expect(jwks, 200, "JWKS publishes RSA signing keys", lambda r: kids and all(k.get("kty") == "RSA" and k.get("n") for k in r.get("keys")))
    ctx.expect(t.request("GET", "https://login.microsoftonline.com/common/discovery/instance?api-version=1.1&authorization_endpoint="
                         "https://login.microsoftonline.com/common/oauth2/v2.0/authorize"), 200,
               "MSAL instance discovery (common)", lambda r: r.get("tenant_discovery_endpoint", "").endswith("/v2.0/.well-known/openid-configuration"))
    ctx.expect(t.request("GET", "https://login.microsoftonline.com/common/userrealm/megan@contoso.com?api-version=1.0"), 200,
               "user realm: managed account", lambda r: r.get("account_type") == "Managed")
    ctx.expect(t.request("GET", "https://login.microsoftonline.com/not-a-tenant.example/v2.0/.well-known/openid-configuration"), 400,
               "unknown tenant -> 400 AADSTS90002", lambda r: "90002" in r.text)

    # ------------------------------------------------------------------ ROPC (delegated)
    r = ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "password", "username": "megan@contoso.com", "password": ctx.password,
                           "scope": "https://graph.microsoft.com/User.Read https://graph.microsoft.com/Mail.Read offline_access openid profile"})
    claims = jwt_claims(r.get("access_token", ""))
    ctx.expect(r, 200, "ROPC: Bearer token, refresh token, id_token", lambda r: r.get("token_type") == "Bearer" and r.get("refresh_token")
               and r.get("id_token") and int(r.get("expires_in", 0)) > 0)
    ctx.check("ROPC token: RS256 signed by a published key, aud Graph, tid/oid/upn, scp contains the requested scopes",
              claims.get("aud") in (GRAPH_APP_ID, "https://graph.microsoft.com") and claims.get("tid") == TENANT
              and claims.get("oid") == megan_id and claims.get("upn", claims.get("preferred_username")) == "megan@contoso.com"
              and {"User.Read", "Mail.Read"} <= set(claims.get("scp", "").split())
              and jwt_header(r.get("access_token", "")).get("kid") in kids, claims)
    granted = r.get("scope", "").split()
    ctx.check("token response scope: qualified like the request, OIDC scopes listed, offline_access omitted (as Entra)",
              {"https://graph.microsoft.com/User.Read", "https://graph.microsoft.com/Mail.Read", "openid", "profile"} <= set(granted)
              and "offline_access" not in granted, r.get("scope"))
    short = ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "password", "username": "megan@contoso.com", "password": ctx.password,
                               "scope": "User.Read openid"})
    ctx.expect(short, 200, "short Graph scopes are echoed short (scope=User.Read -> 'openid User.Read ...')",
               lambda r: "User.Read" in r.get("scope", "").split() and not any(s.startswith("https://") for s in r.get("scope", "").split()))
    id_claims = jwt_claims(r.get("id_token", ""))
    ctx.check("id_token: aud = client, iss = v2 issuer", id_claims.get("aud") == PUBLIC_CLIENT
              and id_claims.get("iss") == f"https://login.microsoftonline.com/{TENANT}/v2.0", id_claims)
    refresh = r.get("refresh_token")

    bad = ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "password", "username": "megan@contoso.com", "password": "wrong-password",
                             "scope": "https://graph.microsoft.com/User.Read"})
    ctx.expect(bad, 400, "ROPC wrong password -> invalid_grant AADSTS50126", lambda r: r.get("error") == "invalid_grant" and 50126 in (r.get("error_codes") or []))
    unknown = ctx.token_request({"client_id": "00000000-0000-0000-0000-00000000dead", "grant_type": "password", "username": "megan@contoso.com",
                                 "password": ctx.password, "scope": "https://graph.microsoft.com/User.Read"})
    ctx.expect(unknown, (400, 401), "unknown client -> AADSTS700016", lambda r: 700016 in (r.get("error_codes") or []))

    # ------------------------------------------------------------------ refresh token
    rr = ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "refresh_token", "refresh_token": refresh})
    ctx.expect(rr, 200, "refresh without scope keeps the granted scopes (Graph)",
               lambda r: {"User.Read", "Mail.Read"} <= set(jwt_claims(r.get("access_token", "")).get("scp", "").split())
               and jwt_claims(r.get("access_token", "")).get("aud") in (GRAPH_APP_ID, "https://graph.microsoft.com"))
    ctx.expect(ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "refresh_token", "refresh_token": "not-a-refresh-token",
                                  "scope": "https://graph.microsoft.com/User.Read"}), 400, "garbage refresh token -> invalid_grant",
               lambda r: r.get("error") == "invalid_grant")

    # ------------------------------------------------------------------ auth code + PKCE (what Thunderbird / SPAs / MSAL do)
    verifier, challenge = ctx.pkce()
    params = {"client_id": PUBLIC_CLIENT, "response_type": "code", "redirect_uri": "http://localhost:49152", "login_hint": "adele@contoso.com",
              "scope": "https://graph.microsoft.com/Mail.ReadWrite https://graph.microsoft.com/Mail.Send offline_access",
              "state": "st-1", "code_challenge": challenge, "code_challenge_method": "S256"}
    resp, location, query = ctx.authorize(params)
    ctx.check("authorize (login_hint, loopback redirect with any port) -> 302 with code and state",
              resp.status == 302 and location.startswith("http://localhost:49152") and query.get("code") and query.get("state") == "st-1", repr(resp))
    code = query.get("code")
    wrong = ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "authorization_code", "code": code, "redirect_uri": params["redirect_uri"],
                               "code_verifier": "wrong-verifier-wrong-verifier-wrong-verifier-123"})
    ctx.expect(wrong, 400, "code redeemed with a wrong PKCE verifier -> invalid_grant", lambda r: r.get("error") == "invalid_grant")
    # The previous failure consumed the code (one-time use), like Entra; get a fresh one.
    _, _, query = ctx.authorize(params)
    code = query.get("code")
    # No `scope` on redemption (optional in v2; Thunderbird omits it): the token carries the authorized scopes.
    good = ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "authorization_code", "code": code,
                              "redirect_uri": params["redirect_uri"], "code_verifier": verifier})
    scp = set(jwt_claims(good.get("access_token", "")).get("scp", "").split())
    ctx.check("its scope string covers what Thunderbird requires (qualified Graph scopes)",
              {"https://graph.microsoft.com/Mail.ReadWrite", "https://graph.microsoft.com/Mail.Send"} <= set(good.get("scope", "").split()), good.get("scope"))
    ctx.expect(good, 200, "code redeemed WITHOUT scope -> token for the authorized Graph scopes (regression: Thunderbird sync 403)",
               lambda r: {"Mail.ReadWrite", "Mail.Send"} <= scp and jwt_claims(r.get("access_token")).get("upn", jwt_claims(r.get("access_token")).get("preferred_username")) == "adele@contoso.com")
    ctx.expect(ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "authorization_code", "code": code,
                                  "redirect_uri": params["redirect_uri"], "code_verifier": verifier}), 400, "code reuse -> invalid_grant (one-time)")
    adele = ctx.transport.request("GET", f"{GRAPH}/me/mailFolders/delta()", {"Authorization": f"Bearer {good.get('access_token')}", "Accept": "application/json"})
    ctx.expect(adele, 200, "that token reads Adele's mail folders via delta (what Thunderbird calls first)",
               lambda r: any(f.get("displayName") == "Inbox" for f in r.value))
    _, _, query = ctx.authorize(dict(params, redirect_uri="http://localhost:50000"))
    ctx.expect(ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "authorization_code", "code": query.get("code"),
                                  "redirect_uri": "http://localhost:50001", "code_verifier": verifier}), 400,
               "code redeemed with a different redirect_uri -> invalid_grant")
    resp, location, _ = ctx.authorize(dict(params, redirect_uri="https://attacker.example/cb"))
    ctx.check("authorize with an unregistered redirect_uri -> 400 AADSTS50011, no redirect", resp.status == 400 and not location and "50011" in resp.text, repr(resp))

    # ------------------------------------------------------------------ device code (Azure CLI style)
    dc = t.request("POST", f"{LOGIN}/devicecode", {"Content-Type": "application/x-www-form-urlencoded", "Accept": "application/json"},
                   f"client_id=04b07795-8ddb-461a-bbee-02f9e1bf7b46&scope=https%3A%2F%2Fmanagement.azure.com%2F.default%20offline_access".encode())
    ctx.expect(dc, 200, "device code: user_code, device_code, verification_uri", lambda r: r.get("user_code") and r.get("device_code")
               and r.get("verification_uri") == "https://microsoft.com/devicelogin")
    token = None
    for _ in range(10):
        poll = ctx.token_request({"client_id": "04b07795-8ddb-461a-bbee-02f9e1bf7b46", "grant_type": "urn:ietf:params:oauth:grant-type:device_code",
                                  "device_code": dc.get("device_code", "")})
        if poll.status == 200:
            token = poll.get("access_token")
            break
        if poll.get("error") != "authorization_pending":
            break
        time.sleep(1)
    ctx.check("device code polled to a management.azure.com token", jwt_claims(token or "").get("aud", "").rstrip("/") in
              ("https://management.azure.com", "https://management.core.windows.net", "797f4846-ba00-4fd7-ba43-dac1f8f63013"), jwt_claims(token or ""))

    # ------------------------------------------------------------------ client credentials (app-only)
    cc = ctx.token_request({"client_id": AGENT_APP, "client_secret": seed_app_secret(AGENT_APP), "grant_type": "client_credentials",
                            "scope": "https://graph.microsoft.com/.default"})
    roles = set(jwt_claims(cc.get("access_token", "")).get("roles") or [])
    ctx.expect(cc, 200, "client credentials: app token with the assigned app roles, no scp",
               lambda r: {"Mail.Read", "User.Read.All"} <= roles and not jwt_claims(r.get("access_token")).get("scp"))
    ctx.expect(ctx.token_request({"client_id": AGENT_APP, "client_secret": "nope", "grant_type": "client_credentials",
                                  "scope": "https://graph.microsoft.com/.default"}), 401, "wrong client secret -> 401 AADSTS7000215",
               lambda r: 7000215 in (r.get("error_codes") or []))
    ctx.expect(ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "client_credentials", "scope": "https://graph.microsoft.com/.default"}),
               (400, 401), "client credentials without a secret -> AADSTS7000218", lambda r: 7000218 in (r.get("error_codes") or []))
    app = ctx.app()
    ctx.expect(app.get(f"/users/{megan_id}/messages?$top=1&$select=subject"), 200, "app token (Mail.Read role) reads Megan's mail")
    ctx.expect(app.post(f"/users/{megan_id}/sendMail", {"message": {"subject": "x", "toRecipients": [{"emailAddress": {"address": "adele@contoso.com"}}]}}),
               403, "app token without Mail.Send cannot send mail")
    ctx.expect(app.get("/me"), (400, 403), "/me with an app-only token is rejected")

    # ------------------------------------------------------------------ token validation at the resource
    def graph_with(token):
        return t.request("GET", f"{GRAPH}/me", {"Authorization": f"Bearer {token}", "Accept": "application/json"})

    ctx.expect(graph_with("not.a.jwt"), 401, "garbage bearer -> 401 InvalidAuthenticationToken",
               lambda r: r.error.get("code") == "InvalidAuthenticationToken")
    ctx.expect(graph_with(token or ""), 401, "management token presented to Graph -> 401 (audience validated)")

    # ------------------------------------------------------------------ app registration lifecycle through Graph
    admin = ctx.user("megan", ["Application.ReadWrite.All", "AppRoleAssignment.ReadWrite.All", "DelegatedPermissionGrant.ReadWrite.All"])
    created = ctx.expect(admin.post("/applications", {"displayName": f"e2e daemon {ctx.marker}", "signInAudience": "AzureADMyOrg"}), 201,
                         "Graph: create an app registration", lambda r: r.get("appId") and r.get("id"))
    app_id, object_id = created.get("appId"), created.get("id")
    sp = admin.get(f"/servicePrincipals(appId='{app_id}')")
    ctx.expect(sp, 200, "its service principal exists (created with the app)", lambda r: r.get("appId") == app_id)
    pwd = ctx.expect(admin.post(f"/applications/{object_id}/addPassword", {"passwordCredential": {"displayName": "e2e"}}), 200,
                     "addPassword returns the secret once (secretText) and a keyId", lambda r: r.get("secretText") and r.get("keyId"))
    secret = pwd.get("secretText")
    listed = admin.get(f"/applications/{object_id}?$select=passwordCredentials")
    ctx.expect(listed, 200, "the app lists the credential (hint only, never the secret)",
               lambda r: any(c.get("keyId") == pwd.get("keyId") and not c.get("secretText") for c in r.get("passwordCredentials") or []))
    first = ctx.token_request({"client_id": app_id, "client_secret": secret, "grant_type": "client_credentials", "scope": "https://graph.microsoft.com/.default"})
    ctx.expect(first, 200, "the new secret works: app token with no roles yet", lambda r: not jwt_claims(r.get("access_token")).get("roles"))
    probe = lambda tok: t.request("GET", f"{GRAPH}/users?$top=1", {"Authorization": f"Bearer {tok}", "Accept": "application/json"})  # noqa: E731
    ctx.expect(probe(first.get("access_token", "")), 403, "without an app role the app cannot list users")
    graph_sp = admin.get(f"/servicePrincipals(appId='{GRAPH_APP_ID}')?$select=id,appRoles")
    role = next((x for x in graph_sp.get("appRoles") or [] if x.get("value") == "User.Read.All"), {})
    ctx.expect(admin.post(f"/servicePrincipals/{sp.get('id')}/appRoleAssignments",
                          {"principalId": sp.get("id"), "resourceId": graph_sp.get("id"), "appRoleId": role.get("id")}), 201,
               "admin grants User.Read.All (appRoleAssignment)", lambda r: r.get("resourceDisplayName") == "Microsoft Graph")
    second = ctx.token_request({"client_id": app_id, "client_secret": secret, "grant_type": "client_credentials", "scope": "https://graph.microsoft.com/.default"})
    ctx.check("new token carries the role", "User.Read.All" in (jwt_claims(second.get("access_token", "")).get("roles") or []), second)
    ctx.expect(probe(second.get("access_token", "")), 200, "with the role the app lists users")
    ctx.expect(admin.post(f"/applications/{object_id}/removePassword", {"keyId": pwd.get("keyId")}), 204, "removePassword")
    ctx.expect(ctx.token_request({"client_id": app_id, "client_secret": secret, "grant_type": "client_credentials",
                                  "scope": "https://graph.microsoft.com/.default"}), 401, "the removed secret no longer works")

    # ------------------------------------------------------------------ delegated consent is per client and per scope
    public = ctx.expect(admin.post("/applications", {"displayName": f"e2e public {ctx.marker}", "isFallbackPublicClient": True,
                                                     "publicClient": {"redirectUris": ["http://localhost"]}}), 201, "Graph: create a public client")
    pub_id = public.get("appId")
    narrow = ctx.token_request({"client_id": pub_id, "grant_type": "password", "username": "alex@contoso.com", "password": ctx.password,
                                "scope": "https://graph.microsoft.com/User.Read"})
    ctx.expect(narrow, 200, "fresh client: token with only User.Read (auto-consent of what was asked)",
               lambda r: jwt_claims(r.get("access_token")).get("scp") == "User.Read")
    grants = admin.get(f"/oauth2PermissionGrants?$filter=clientId eq '{admin.get(f'/servicePrincipals(appId={chr(39)}{pub_id}{chr(39)})').get('id')}'")
    ctx.expect(grants, 200, "the consent is recorded as an oauth2PermissionGrant for Alex", lambda r: any(
        g.get("principalId") == USERS["alex"][0] and g.get("scope") == "User.Read" for g in r.value))
    with_narrow = lambda path: t.request("GET", f"{GRAPH}{path}", {"Authorization": f"Bearer {narrow.get('access_token')}", "Accept": "application/json"})  # noqa: E731
    ctx.expect(with_narrow("/me"), 200, "User.Read token reads /me", lambda r: r.get("userPrincipalName") == "alex@contoso.com")
    ctx.expect(with_narrow("/me/messages"), 403, "User.Read token cannot read mail (403 ErrorAccessDenied / Authorization_RequestDenied)")


def jwt_header(token):
    import base64
    import json
    try:
        part = token.split(".")[0]
        return json.loads(base64.urlsafe_b64decode(part + "=" * (-len(part) % 4)))
    except (IndexError, ValueError):
        return {}
