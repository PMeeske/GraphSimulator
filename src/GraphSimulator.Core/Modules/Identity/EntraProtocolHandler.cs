using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Identity;

/// <summary>
/// Microsoft Entra ID (login.microsoftonline.com) and Azure IMDS managed identity endpoints:
/// OpenID discovery, JWKS, MSAL instance discovery/user realm, <c>/authorize</c> (auto sign-in), device code,
/// and the token endpoint for <c>client_credentials</c>, <c>password</c>, <c>refresh_token</c>, <c>device_code</c>,
/// <c>authorization_code</c> (+PKCE) and on-behalf-of (<c>jwt-bearer</c>).
/// </summary>
/// <remarks>
/// All directory state comes from the Graph store, so Entra and Graph agree: <c>/applications</c> (client secrets in the
/// hidden <c>_secrets</c> field), <c>/servicePrincipals</c> (resource <c>servicePrincipalNames</c>,
/// <c>oauth2PermissionScopes</c>, <c>appRoles</c>; <c>appRoleAssignments</c> children), <c>/oauth2PermissionGrants</c>
/// (delegated consent) and <c>/users</c> (hidden <c>_password</c>). Missing delegated consent is granted on the fly when
/// <c>identity.autoConsent</c> is true, otherwise <c>AADSTS65001</c> is returned.
/// </remarks>
public sealed class EntraProtocolHandler(SimulationEngine engine, SigningKeys keys) : IProtocolHandler
{
    private const string Authority = "https://login.microsoftonline.com";
    private static readonly HashSet<string> OidcScopes = new(StringComparer.OrdinalIgnoreCase) { "openid", "profile", "offline_access", "email" };

    public string Name => "entra";

    public int Priority => 50;

    private JsonObject Settings => engine.Model.Section("identity") ?? [];

    private string TenantId => engine.Model.Tenant.Id;

    public bool CanHandle(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return engine.Model.FindService(request.Uri) is { } service &&
               string.Equals(service.Protocol, Name, StringComparison.OrdinalIgnoreCase);
    }

    public async ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var segments = request.Uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        var result = await RouteAsync(request, segments, cancellationToken).ConfigureAwait(false);
        return result
            .WithHeader("Cache-Control", "no-store, no-cache")
            .WithHeader("x-ms-request-id", Guid.NewGuid().ToString())
            .WithHeader("x-ms-ests-server", "GraphSimulator");
    }

    // The token endpoint may create consent grants (entity hooks are DSL programs) and is awaited; the rest is synchronous.
    private ValueTask<GraphResult> RouteAsync(SimRequest request, string[] s, CancellationToken cancellationToken) => s switch
    {
        [var tenant, "oauth2", "v2.0", "token"] when request.Method == "POST" && IsKnownTenant(tenant) => TokenAsync(request, v2: true, cancellationToken),
        [var tenant, "oauth2", "token"] when request.Method == "POST" && IsKnownTenant(tenant) => TokenAsync(request, v2: false, cancellationToken),
        _ => new(Route(request, s)),
    };

    private GraphResult Route(SimRequest request, string[] s)
    {
        if (s is ["metadata", "identity", "oauth2", "token"])
        {
            return ManagedIdentityToken(request);
        }

        if (s.Length < 2)
        {
            return OAuthError(HttpStatusCode.NotFound, "invalid_request", 90002, "Endpoint not found.");
        }

        if (s is [_, "userrealm", var userName])
        {
            return UserRealm(userName);
        }

        if (!IsKnownTenant(s[0]))
        {
            return OAuthError(HttpStatusCode.BadRequest, "invalid_tenant", 90002, $"Tenant '{s[0]}' not found. Check to make sure you have the correct tenant ID and are signing into the correct cloud.");
        }

        return s[1..] switch
        {
            ["discovery", "instance"] => InstanceDiscovery(request),
            ["v2.0", ".well-known", "openid-configuration"] => OpenIdConfiguration(v2: true),
            [".well-known", "openid-configuration"] => OpenIdConfiguration(v2: false),
            ["discovery", "v2.0", "keys"] or ["discovery", "keys"] => GraphResult.Ok(keys.Jwks()),
            ["oauth2", "v2.0", "devicecode"] or ["oauth2", "devicecode"] when request.Method == "POST" => DeviceCode(request),
            ["oauth2", "v2.0", "authorize"] or ["oauth2", "authorize"] => Authorize(request),
            ["oauth2", "v2.0", "logout"] or ["oauth2", "logout"] => Logout(request),
            _ => OAuthError(HttpStatusCode.NotFound, "invalid_request", 900561, $"The endpoint '{request.Uri.AbsolutePath}' is not simulated."),
        };
    }

    // ------------------------------------------------------------------ discovery

    private bool IsKnownTenant(string segment) =>
        segment is "common" or "organizations" or "consumers" ||
        string.Equals(segment, TenantId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(segment, engine.Model.Tenant.Domain, StringComparison.OrdinalIgnoreCase) ||
        // e.g. botframework.com: the authority multi-tenant bots get connector tokens from (tokens are issued by
        // the simulated tenant).
        (Settings["tenantAliases"] as JsonArray ?? []).Any(a => string.Equals(GraphJson.AsString(a), segment, StringComparison.OrdinalIgnoreCase));

    private GraphResult OpenIdConfiguration(bool v2)
    {
        var tenantBase = $"{Authority}/{TenantId}";
        var oauth = v2 ? $"{tenantBase}/oauth2/v2.0" : $"{tenantBase}/oauth2";
        return GraphResult.Ok(new JsonObject
        {
            ["token_endpoint"] = $"{oauth}/token",
            ["token_endpoint_auth_methods_supported"] = new JsonArray("client_secret_post", "private_key_jwt", "client_secret_basic"),
            ["jwks_uri"] = v2 ? $"{tenantBase}/discovery/v2.0/keys" : $"{tenantBase}/discovery/keys",
            ["response_modes_supported"] = new JsonArray("query", "fragment", "form_post"),
            ["subject_types_supported"] = new JsonArray("pairwise"),
            ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
            ["response_types_supported"] = new JsonArray("code", "id_token", "code id_token", "id_token token"),
            ["scopes_supported"] = new JsonArray("openid", "profile", "email", "offline_access"),
            ["issuer"] = v2 ? $"{tenantBase}/v2.0" : $"https://sts.windows.net/{TenantId}/",
            ["request_uri_parameter_supported"] = false,
            ["userinfo_endpoint"] = "https://graph.microsoft.com/oidc/userinfo",
            ["authorization_endpoint"] = $"{oauth}/authorize",
            ["device_authorization_endpoint"] = $"{oauth}/devicecode",
            ["http_logout_supported"] = true,
            ["frontchannel_logout_supported"] = true,
            ["end_session_endpoint"] = $"{oauth}/logout",
            ["claims_supported"] = new JsonArray("sub", "iss", "aud", "exp", "iat", "auth_time", "nonce", "name", "oid", "tid", "preferred_username", "email"),
            ["tenant_region_scope"] = "EU",
            ["cloud_instance_name"] = "microsoftonline.com",
            ["cloud_graph_host_name"] = "graph.windows.net",
            ["msgraph_host"] = "graph.microsoft.com",
            ["rbac_url"] = "https://pas.windows.net",
        });
    }

    private static GraphResult InstanceDiscovery(SimRequest request)
    {
        var authorizeEndpoint = Query(request)["authorization_endpoint"] ?? $"{Authority}/common/oauth2/v2.0/authorize";
        var tenant = new Uri(authorizeEndpoint).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "common";
        return GraphResult.Ok(new JsonObject
        {
            ["tenant_discovery_endpoint"] = $"{Authority}/{tenant}/v2.0/.well-known/openid-configuration",
            ["api-version"] = "1.1",
            ["metadata"] = new JsonArray(new JsonObject
            {
                ["preferred_network"] = "login.microsoftonline.com",
                ["preferred_cache"] = "login.windows.net",
                ["aliases"] = new JsonArray("login.microsoftonline.com", "login.windows.net", "login.microsoft.com", "sts.windows.net"),
            }),
        });
    }

    private GraphResult UserRealm(string userName) => GraphResult.Ok(new JsonObject
    {
        ["ver"] = "1.0",
        ["account_type"] = FindUser(userName) is null ? "Unknown" : "Managed",
        ["domain_name"] = engine.Model.Tenant.Domain,
        ["cloud_instance_name"] = "microsoftonline.com",
        ["cloud_audience_urn"] = "urn:federation:MicrosoftOnline",
    });

    // ------------------------------------------------------------------ token endpoint

    private ValueTask<GraphResult> TokenAsync(SimRequest request, bool v2, CancellationToken cancellationToken)
    {
        var form = Form(request.Body);
        var grant = form.GetValueOrDefault("grant_type") ?? string.Empty;
        // A code, device code or refresh token redeemed without `scope` (optional there) yields the scopes it was granted for.
        if (grant is "authorization_code" or "refresh_token" or "urn:ietf:params:oauth:grant-type:device_code" && !RequestsResource(form) &&
            GrantedScope(grant, form) is { } granted)
        {
            form["scope"] = granted;
        }

        return (
            from client in AuthenticateClient(request, form, confidentialRequired: grant == "client_credentials")
            from target in ResolveResource(form, v2)
            from response in grant switch
            {
                "client_credentials" => AppToken(client, target, v2).AsAsync(),
                "password" => PasswordGrant(client, form, target, v2, cancellationToken),
                "refresh_token" => Redeem("refreshTokens", form.GetValueOrDefault("refresh_token"), 70008, "The provided refresh token has expired or is invalid.")
                    .Bind(record => DelegatedToken(client, UserById(GraphJson.ToText(record["userId"])), target, v2, form, cancellationToken)),
                "urn:ietf:params:oauth:grant-type:device_code" => DeviceCodeGrant(client, form, target, v2, cancellationToken),
                "authorization_code" => AuthorizationCodeGrant(client, form, target, v2, cancellationToken),
                "urn:ietf:params:oauth:grant-type:jwt-bearer" => OnBehalfOf(client, form, target, v2, cancellationToken),
                _ => Result.Halt<GraphResult>(OAuthError(HttpStatusCode.BadRequest, "unsupported_grant_type", 70003, $"The app requested an unsupported grant type '{grant}'.")).AsAsync(),
            }
            select response).Collapse();
    }

    private static bool RequestsResource(Dictionary<string, string> form) =>
        form.ContainsKey("resource") ||
        (form.GetValueOrDefault("scope") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(s => !OidcScopes.Contains(s));

    /// <summary>The scope string stored with an authorization code or refresh token (read without redeeming it).</summary>
    private string? GrantedScope(string grant, Dictionary<string, string> form)
    {
        var (kind, token) = grant switch
        {
            "authorization_code" => ("authCodes", form.GetValueOrDefault("code")),
            "refresh_token" => ("refreshTokens", form.GetValueOrDefault("refresh_token")),
            _ => ("deviceCodes", form.GetValueOrDefault("device_code")),
        };
        return token is null ? null : GraphJson.AsString(engine.Store.Get(StorePath(kind), token)?["scope"]);
    }

    /// <summary>The granted scopes as a v2 scope string (resource-qualified, plus the OIDC scopes).</summary>
    private static string ScopeString(ResourceTarget target)
    {
        var uri = target.ResourceUri.TrimEnd('/');
        var shortGraph = !target.Qualified && uri.Equals("https://graph.microsoft.com", StringComparison.OrdinalIgnoreCase);
        return string.Join(' ', (target.IsDefault ? [$"{uri}/.default"] : target.Scopes.Select(s => shortGraph ? s : $"{uri}/{s}"))
            .Concat(target.OidcScopes));
    }

    private sealed record Client(JsonObject Application, JsonObject? ServicePrincipal, string AppId, bool Confidential);

    private sealed record ResourceTarget(JsonObject ServicePrincipal, string ResourceUri, IReadOnlyList<string> Scopes, bool IsDefault, IReadOnlyList<string> OidcScopes)
    {
        public bool Qualified { get; init; }
    }

    private Result<Client> AuthenticateClient(SimRequest request, Dictionary<string, string> form, bool confidentialRequired)
    {
        var clientId = form.GetValueOrDefault("client_id");
        var secret = form.GetValueOrDefault("client_secret");
        if (request.Header("Authorization") is { } basic && basic.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(basic[6..].Trim())).Split(':', 2);
            clientId ??= Uri.UnescapeDataString(decoded[0]);
            secret ??= decoded.Length > 1 ? Uri.UnescapeDataString(decoded[1]) : null;
        }

        if (string.IsNullOrEmpty(clientId))
        {
            return Result.Halt<Client>(OAuthError(HttpStatusCode.BadRequest, "invalid_request", 900144, "The request body must contain the following parameter: 'client_id'."));
        }

        var application = Query("/applications").FirstOrDefault(a => Eq(a["appId"], clientId));
        var servicePrincipal = Query("/servicePrincipals").FirstOrDefault(sp => Eq(sp["appId"], clientId));
        if (application is null && servicePrincipal is null)
        {
            return Result.Halt<Client>(OAuthError(HttpStatusCode.BadRequest, "unauthorized_client", 700016,
                $"Application with identifier '{clientId}' was not found in the directory '{engine.Model.Tenant.DisplayName}'."));
        }

        var secrets = (application?["_secrets"] as JsonArray ?? servicePrincipal?["_secrets"] as JsonArray ?? []).Select(GraphJson.ToText).ToList();
        var hasAssertion = form.GetValueOrDefault("client_assertion_type") == "urn:ietf:params:oauth:client-assertion-type:jwt-bearer" &&
                           form.ContainsKey("client_assertion");
        if (secret is not null && !secrets.Contains(secret, StringComparer.Ordinal))
        {
            return Result.Halt<Client>(OAuthError(HttpStatusCode.Unauthorized, "invalid_client", 7000215,
                "Invalid client secret provided. Ensure the secret being sent in the request is the client secret value, not the client secret ID."));
        }

        var confidential = secret is not null || hasAssertion;
        var isPublic = GraphJson.AsBool(application?["isFallbackPublicClient"]) == true;
        if (!confidential && (confidentialRequired || !isPublic))
        {
            return Result.Halt<Client>(OAuthError(HttpStatusCode.Unauthorized, "invalid_client", 7000218,
                "The request body must contain the following parameter: 'client_assertion' or 'client_secret'."));
        }

        return Result.Ok(new Client(application ?? servicePrincipal!, servicePrincipal, clientId, confidential));
    }

    private Result<ResourceTarget> ResolveResource(Dictionary<string, string> form, bool v2)
    {
        var raw = (form.GetValueOrDefault("scope") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var oidc = raw.Where(OidcScopes.Contains).ToList();
        string? resourceUri = null;
        var scopes = new List<string>();
        var isDefault = false;

        if (!v2 || raw.All(OidcScopes.Contains))
        {
            resourceUri = form.GetValueOrDefault("resource");
            isDefault = true;
        }

        foreach (var scope in raw.Where(s => !OidcScopes.Contains(s)))
        {
            string uri;
            string value;
            if (scope.EndsWith("/.default", StringComparison.OrdinalIgnoreCase))
            {
                (uri, value) = (scope[..^"/.default".Length], ".default");
            }
            else if (scope.LastIndexOf('/') is var slash and > 0 && scope.Contains("://", StringComparison.Ordinal))
            {
                (uri, value) = (scope[..slash], scope[(slash + 1)..]);
            }
            else
            {
                (uri, value) = ("https://graph.microsoft.com", scope);
            }

            if (resourceUri is not null && !SameResource(resourceUri, uri))
            {
                return Result.Halt<ResourceTarget>(OAuthError(HttpStatusCode.BadRequest, "invalid_scope", 28000,
                    "Provided value for the input parameter scope is not valid because it contains more than one resource."));
            }

            resourceUri = uri;
            if (value == ".default")
            {
                isDefault = true;
            }
            else
            {
                scopes.Add(value);
            }
        }

        resourceUri ??= "https://graph.microsoft.com";
        var resource = Query("/servicePrincipals").FirstOrDefault(sp =>
            Eq(sp["appId"], resourceUri) || (sp["servicePrincipalNames"] as JsonArray ?? []).Any(n => SameResource(GraphJson.ToText(n), resourceUri)));
        if (resource is null)
        {
            return Result.Halt<ResourceTarget>(OAuthError(HttpStatusCode.BadRequest, "invalid_resource", 500011,
                $"The resource principal named {resourceUri} was not found in the tenant named {engine.Model.Tenant.DisplayName}."));
        }

        var known = (resource["oauth2PermissionScopes"] as JsonArray ?? []).Select(p => GraphJson.ToText(p?["value"])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = scopes.Where(s => !known.Contains(s)).ToList();
        if (unknown.Count > 0)
        {
            return Result.Halt<ResourceTarget>(OAuthError(HttpStatusCode.BadRequest, "invalid_scope", 70011,
                $"The provided value for the input parameter 'scope' is not valid. The scope {string.Join(" ", unknown)} is not valid."));
        }

        // Entra echoes Graph scopes in the form they were requested (`User.Read` vs `https://graph.microsoft.com/User.Read`).
        var qualified = raw.Any(s => !OidcScopes.Contains(s) && s.Contains("://", StringComparison.Ordinal));
        return Result.Ok(new ResourceTarget(resource, PrimaryName(resource, resourceUri), scopes, isDefault, oidc) { Qualified = qualified });
    }

    private Result<GraphResult> AppToken(Client client, ResourceTarget target, bool v2)
    {
        if (!target.IsDefault)
        {
            return Result.Halt<GraphResult>(OAuthError(HttpStatusCode.BadRequest, "invalid_scope", 1002012,
                "The provided value for scope is not valid. Client credential flows must have a scope value with /.default suffixed to the resource identifier (application ID URI)."));
        }

        var principal = client.ServicePrincipal;
        var roles = principal is null ? [] : AppRoles(GraphJson.ToText(principal["id"]), target.ServicePrincipal);
        var claims = BaseClaims(target, client, delegated: false);
        claims["oid"] = principal?["id"]?.DeepClone();
        claims["sub"] = principal?["id"]?.DeepClone();
        if (roles.Count > 0)
        {
            claims["roles"] = new JsonArray([.. roles.Select(r => (JsonNode?)r)]);
        }

        return Result.Ok(TokenResponse(claims, target, string.Empty, refresh: null, idToken: null));
    }

    private ValueTask<Result<GraphResult>> PasswordGrant(Client client, Dictionary<string, string> form, ResourceTarget target, bool v2, CancellationToken cancellationToken)
    {
        var user = FindUser(form.GetValueOrDefault("username") ?? string.Empty);
        var validate = GraphJson.AsBool(Settings["validatePasswords"]) ?? true;
        if (user is null || (validate && !string.Equals(GraphJson.AsString(user["_password"]), form.GetValueOrDefault("password"), StringComparison.Ordinal)))
        {
            return Result.Halt<GraphResult>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", 50126,
                "Error validating credentials due to invalid username or password.")).AsAsync();
        }

        return DelegatedToken(client, user, target, v2, form, cancellationToken);
    }

    private ValueTask<Result<GraphResult>> DeviceCodeGrant(Client client, Dictionary<string, string> form, ResourceTarget target, bool v2, CancellationToken cancellationToken)
    {
        var code = form.GetValueOrDefault("device_code") ?? string.Empty;
        var record = engine.Store.Get(StorePath("deviceCodes"), code);
        if (record is null)
        {
            return Result.Halt<GraphResult>(OAuthError(HttpStatusCode.BadRequest, "expired_token", 70019, "Verification code expired.")).AsAsync();
        }

        var pending = (int)(GraphJson.AsNumber(record["pendingPolls"]) ?? 0);
        if (pending > 0)
        {
            record["pendingPolls"] = pending - 1;
            return Result.Halt<GraphResult>(OAuthError(HttpStatusCode.BadRequest, "authorization_pending", 70016,
                "OAuth 2.0 device flow error. Authorization is pending. Continue polling.")).AsAsync();
        }

        engine.Store.Remove(StorePath("deviceCodes"), code);
        return DelegatedToken(client, UserById(GraphJson.ToText(record["userId"])), target, v2, form, cancellationToken);
    }

    private ValueTask<Result<GraphResult>> AuthorizationCodeGrant(Client client, Dictionary<string, string> form, ResourceTarget target, bool v2, CancellationToken cancellationToken) =>
        from record in Redeem("authCodes", form.GetValueOrDefault("code"), 70008, "The provided authorization code or refresh token has expired.")
        from bound in VerifyCodeBinding(record, client, form.GetValueOrDefault("redirect_uri"))
        from verified in VerifyPkce(record, form.GetValueOrDefault("code_verifier"))
        from response in DelegatedToken(client, UserById(GraphJson.ToText(record["userId"])), target, v2, form, cancellationToken, GraphJson.AsString(record["nonce"]))
        select response;

    private ValueTask<Result<GraphResult>> OnBehalfOf(Client client, Dictionary<string, string> form, ResourceTarget target, bool v2, CancellationToken cancellationToken)
    {
        var assertion = form.GetValueOrDefault("assertion") ?? string.Empty;
        if (!engine.TokenValidator.TryValidate(assertion, new ServiceDefinition { Name = "obo" }, engine.Now, out var caller, out var error) || caller.ObjectId is null || caller.IsAppOnly)
        {
            return Result.Halt<GraphResult>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", 50013, $"Assertion failed signature validation or is not a user token. {error}".Trim())).AsAsync();
        }

        return DelegatedToken(client, UserById(caller.ObjectId), target, v2, form, cancellationToken);
    }

    private ValueTask<Result<GraphResult>> DelegatedToken(
        Client client, JsonObject? user, ResourceTarget target, bool v2, Dictionary<string, string> form, CancellationToken cancellationToken, string? nonce = null)
    {
        if (user is null)
        {
            return Result.Halt<GraphResult>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", 50034, "The user account does not exist in the directory.")).AsAsync();
        }

        if (GraphJson.AsBool(user["accountEnabled"]) == false)
        {
            return Result.Halt<GraphResult>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", 50057, "The user account is disabled.")).AsAsync();
        }

        return from scopes in ConsentAsync(client, user, target, cancellationToken)
               let claims = UserClaims(BaseClaims(target, client, delegated: true), user, scopes, DirectoryRoleTemplateIds(user))
               let refresh = Issue("refreshTokens", new JsonObject { ["userId"] = user["id"]?.DeepClone(), ["clientId"] = client.AppId, ["scope"] = ScopeString(target) })
               let idToken = target.OidcScopes.Contains("openid", StringComparer.OrdinalIgnoreCase) ? IdToken(client, user, nonce) : null
               select TokenResponse(claims, target, string.Join(' ', scopes), refresh, idToken);
    }

    /// <summary>Delegated consent from oauth2PermissionGrants; auto-consents missing scopes when enabled (runs the grant's hooks).</summary>
    private async ValueTask<Result<IReadOnlyList<string>>> ConsentAsync(Client client, JsonObject user, ResourceTarget target, CancellationToken cancellationToken)
    {
        if (client.ServicePrincipal is null)
        {
            return Result.Halt<IReadOnlyList<string>>(OAuthError(HttpStatusCode.BadRequest, "invalid_client", 700016, $"No service principal for client '{client.AppId}'."));
        }

        var clientSpId = GraphJson.ToText(client.ServicePrincipal["id"]);
        var resourceSpId = GraphJson.ToText(target.ServicePrincipal["id"]);
        var userId = GraphJson.ToText(user["id"]);
        var grants = Query("/oauth2PermissionGrants")
            .Where(g => Eq(g["clientId"], clientSpId) && Eq(g["resourceId"], resourceSpId) &&
                        (Eq(g["consentType"], "AllPrincipals") || Eq(g["principalId"], userId)))
            .ToList();
        var granted = grants.SelectMany(g => GraphJson.ToText(g["scope"]).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = target.Scopes.Where(s => !granted.Contains(s)).ToList();
        if (missing.Count > 0)
        {
            if (!(GraphJson.AsBool(Settings["autoConsent"]) ?? true))
            {
                return Result.Halt<IReadOnlyList<string>>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", 65001,
                    $"The user or administrator has not consented to use the application with ID '{client.AppId}'. Send an interactive authorization request for this user and resource."));
            }

            var operation = GraphOperation(cancellationToken);
            var created = await engine.Resolver.CreateAtAsync(operation, "/oauth2PermissionGrants", new JsonObject
            {
                ["clientId"] = clientSpId,
                ["consentType"] = "Principal",
                ["principalId"] = userId,
                ["resourceId"] = resourceSpId,
                ["scope"] = string.Join(' ', missing),
            }, trusted: true).ConfigureAwait(false);
            if (created.Halted is { } failure)
            {
                return Result.Halt<IReadOnlyList<string>>(failure);
            }

            granted.UnionWith(missing);
        }

        return Result.Ok<IReadOnlyList<string>>([.. granted.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    private List<string> AppRoles(string principalId, JsonObject resource)
    {
        var resourceId = GraphJson.ToText(resource["id"]);
        var roleIds = Query($"/servicePrincipals/{principalId}/appRoleAssignments")
            .Where(a => Eq(a["resourceId"], resourceId))
            .Select(a => GraphJson.ToText(a["appRoleId"]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. (resource["appRoles"] as JsonArray ?? [])
            .Where(r => roleIds.Contains(GraphJson.ToText(r?["id"])))
            .Select(r => GraphJson.ToText(r?["value"]))
            .Order(StringComparer.Ordinal)];
    }

    private JsonObject BaseClaims(ResourceTarget target, Client client, bool delegated)
    {
        var now = engine.Now.ToUnixTimeSeconds();
        var lifetime = (long)(GraphJson.AsNumber(Settings["tokenLifetimeSeconds"]) ?? 3600);
        var v2Token = (GraphJson.AsNumber(target.ServicePrincipal["accessTokenVersion"]) ?? 1) >= 2;
        var claims = new JsonObject
        {
            ["aud"] = v2Token ? GraphJson.ToText(target.ServicePrincipal["appId"]) : target.ResourceUri,
            ["iss"] = v2Token ? $"{Authority}/{TenantId}/v2.0" : $"https://sts.windows.net/{TenantId}/",
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + lifetime,
            ["app_displayname"] = client.Application["displayName"]?.DeepClone(),
            ["idtyp"] = delegated ? "user" : "app",
            ["tid"] = TenantId,
            ["uti"] = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
            ["ver"] = v2Token ? "2.0" : "1.0",
        };
        claims[v2Token ? "azp" : "appid"] = client.AppId;
        claims[v2Token ? "azpacr" : "appidacr"] = client.Confidential ? "1" : "0";
        return claims;
    }

    private const string DefaultUserRoleTemplateId = "b79fbf4d-3ef9-4689-8143-76b194e85509";
    private const string GuestUserRoleTemplateId = "10dae51f-b6af-4016-8d66-8c2a99b929b3";

    /// <summary>
    /// The `wids` claim: role template ids of the user's tenant-wide (directoryScopeId "/") Entra role assignments, held
    /// directly or through a role-assignable group, after the implicit member (or guest) user role, as Entra emits it.
    /// Reads the Graph RBAC store (/roleManagement/directory/roleAssignments); a model without it yields only the user role.
    /// </summary>
    private IReadOnlyList<string> DirectoryRoleTemplateIds(JsonObject user)
    {
        var userId = GraphJson.ToText(user["id"]);
        var principals = Query($"/users/{userId}/memberOf").Select(g => GraphJson.ToText(g["id"]))
            .Append(userId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assigned = Query("/roleManagement/directory/roleAssignments")
            .Where(a => principals.Contains(GraphJson.ToText(a["principalId"])) &&
                        (a["directoryScopeId"] is null || Eq(a["directoryScopeId"], "/")))
            .Select(a => GraphJson.ToText(a["roleDefinitionId"]))
            .Select(id => GraphJson.AsString(Query($"/roleManagement/directory/roleDefinitions/{id}").FirstOrDefault()?["templateId"]) ?? id);
        var implicitRole = Eq(user["userType"], "Guest") ? GuestUserRoleTemplateId : DefaultUserRoleTemplateId;
        return [.. assigned.Prepend(implicitRole).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static JsonObject UserClaims(JsonObject claims, JsonObject user, IReadOnlyList<string> scopes, IReadOnlyList<string> wids)
    {
        claims["wids"] = new JsonArray([.. wids.Select(w => (JsonNode?)w)]);
        var upn = user["userPrincipalName"]?.DeepClone();
        claims["oid"] = user["id"]?.DeepClone();
        claims["sub"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes($"{GraphJson.ToText(user["id"])}|{GraphJson.ToText(claims["appid"] ?? claims["azp"])}")));
        claims["name"] = user["displayName"]?.DeepClone();
        claims["upn"] = upn;
        claims["unique_name"] = upn?.DeepClone();
        claims["preferred_username"] = upn?.DeepClone();
        claims["scp"] = string.Join(' ', scopes);
        return claims;
    }

    private string IdToken(Client client, JsonObject user, string? nonce)
    {
        var now = engine.Now.ToUnixTimeSeconds();
        var claims = new JsonObject
        {
            ["aud"] = client.AppId,
            ["iss"] = $"{Authority}/{TenantId}/v2.0",
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + 3600,
            ["name"] = user["displayName"]?.DeepClone(),
            ["oid"] = user["id"]?.DeepClone(),
            ["preferred_username"] = user["userPrincipalName"]?.DeepClone(),
            ["sub"] = user["id"]?.DeepClone(),
            ["tid"] = TenantId,
            ["ver"] = "2.0",
        };
        if (nonce is not null)
        {
            claims["nonce"] = nonce;
        }

        return keys.Sign(claims);
    }

    private GraphResult TokenResponse(JsonObject claims, ResourceTarget target, string scopes, string? refresh, string? idToken)
    {
        var lifetime = (long)(GraphJson.AsNumber(claims["exp"]) ?? 0) - (long)(GraphJson.AsNumber(claims["iat"]) ?? 0);
        // Like Entra's token response: OIDC scopes (never offline_access), then the resource's granted scopes; Graph scopes
        // stay short only when they were requested short, every other resource's scopes are qualified with its URI.
        var isGraph = target.ResourceUri.Equals("https://graph.microsoft.com", StringComparison.OrdinalIgnoreCase);
        var oidc = target.OidcScopes.Where(s => !s.Equals("offline_access", StringComparison.OrdinalIgnoreCase));
        var scopeText = scopes.Length == 0
            ? $"{target.ResourceUri}/.default"
            : string.Join(' ', oidc.Concat(scopes.Split(' ').Select(s => isGraph && !target.Qualified ? s : $"{target.ResourceUri}/{s}")));
        var body = new JsonObject
        {
            ["token_type"] = "Bearer",
            ["scope"] = scopeText,
            ["expires_in"] = lifetime,
            ["ext_expires_in"] = lifetime,
            ["access_token"] = keys.Sign(claims),
        };
        if (refresh is not null)
        {
            body["refresh_token"] = refresh;
        }

        if (idToken is not null)
        {
            body["id_token"] = idToken;
        }

        return GraphResult.Ok(body);
    }

    // ------------------------------------------------------------------ device code & authorize

    private GraphResult DeviceCode(SimRequest request)
    {
        var form = Form(request.Body);
        var user = FindUser(GraphJson.AsString(Settings["signInUser"]) ?? string.Empty);
        if (user is null)
        {
            return OAuthError(HttpStatusCode.BadRequest, "invalid_request", 50034, "identity.signInUser is not a directory user.");
        }

        var userCode = new string(RandomNumberGenerator.GetItems<char>("ABCDEFGHJKLMNPQRSTUVWXYZ23456789", 9));
        var deviceCode = Issue("deviceCodes", new JsonObject
        {
            ["userId"] = user["id"]?.DeepClone(),
            ["clientId"] = form.GetValueOrDefault("client_id"),
            ["scope"] = form.GetValueOrDefault("scope"),
            ["pendingPolls"] = GraphJson.AsNumber(Settings["deviceCodePendingPolls"]) ?? 0,
        });
        return GraphResult.Ok(new JsonObject
        {
            ["user_code"] = userCode,
            ["device_code"] = deviceCode,
            ["verification_uri"] = "https://microsoft.com/devicelogin",
            ["expires_in"] = 900,
            ["interval"] = 1,
            ["message"] = $"To sign in, use a web browser to open the page https://microsoft.com/devicelogin and enter the code {userCode} to authenticate. (Simulator: approved automatically as {GraphJson.ToText(user["userPrincipalName"])}.)",
        });
    }

    private GraphResult Authorize(SimRequest request)
    {
        var query = Query(request);
        var redirect = query.GetValueOrDefault("redirect_uri");
        if (string.IsNullOrEmpty(redirect) || !Uri.TryCreate(redirect, UriKind.Absolute, out _))
        {
            return OAuthError(HttpStatusCode.BadRequest, "invalid_request", 900971, "No reply address provided.");
        }

        // Like Entra: the client must exist and the reply address must be registered on it, otherwise the error is
        // shown here and nothing (in particular no code) is sent to the requested address.
        var clientId = query.GetValueOrDefault("client_id") ?? string.Empty;
        if (FindApplication(clientId) is not { } application)
        {
            return OAuthError(HttpStatusCode.BadRequest, "unauthorized_client", 700016,
                $"Application with identifier '{clientId}' was not found in the directory '{engine.Model.Tenant.DisplayName}'.");
        }

        if (!IsRegisteredRedirect(application, redirect))
        {
            return OAuthError(HttpStatusCode.BadRequest, "invalid_request", 50011,
                $"The redirect URI '{redirect}' specified in the request does not match the redirect URIs configured for the application '{clientId}'. " +
                "Make sure the redirect URI sent in the request matches one added to your application in the Azure portal.");
        }

        var hint = query.GetValueOrDefault("login_hint");
        var prompt = query.GetValueOrDefault("prompt");
        if (string.IsNullOrEmpty(hint) && prompt != "none" &&
            ((GraphJson.AsBool(Settings["accountPicker"]) ?? false) || prompt == "select_account"))
        {
            return AccountPicker(query);
        }

        var user = FindUser(hint ?? GraphJson.AsString(Settings["signInUser"]) ?? string.Empty);
        if (user is null)
        {
            return Redirect(redirect, query, new Dictionary<string, string> { ["error"] = "login_required", ["error_description"] = "AADSTS50058: No signed-in user." });
        }

        var code = Issue("authCodes", new JsonObject
        {
            ["userId"] = user["id"]?.DeepClone(),
            ["clientId"] = query.GetValueOrDefault("client_id"),
            ["codeChallenge"] = query.GetValueOrDefault("code_challenge"),
            ["codeChallengeMethod"] = query.GetValueOrDefault("code_challenge_method") ?? "plain",
            ["nonce"] = query.GetValueOrDefault("nonce"),
            ["redirectUri"] = redirect,
            ["scope"] = query.GetValueOrDefault("scope"),
        });
        return Redirect(redirect, query, new Dictionary<string, string> { ["code"] = code });
    }

    /// <summary>
    /// Sign-in page of the simulated tenant: pick a persona (no password — the tenant is simulated). Each choice re-enters
    /// <c>/authorize</c> with <c>login_hint</c> through a <b>relative</b> link, so the page also works behind gateways that
    /// re-host <c>login.microsoftonline.com</c> under a path prefix.
    /// </summary>
    private GraphResult AccountPicker(Dictionary<string, string> query)
    {
        var baseQuery = string.Join('&', query.Where(p => p.Key is not ("login_hint" or "prompt"))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        var client = Query("/applications").FirstOrDefault(a => Eq(a["appId"], query.GetValueOrDefault("client_id") ?? string.Empty));
        var html = new StringBuilder()
            .Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\">")
            .Append("<title>Sign in to your account</title><style>")
            .Append("body{font-family:'Segoe UI',system-ui,sans-serif;background:#f2f2f2;margin:0;display:flex;justify-content:center}")
            .Append("main{background:#fff;margin-top:8vh;padding:36px 44px;width:440px;box-shadow:0 2px 6px rgba(0,0,0,.2)}")
            .Append("h1{font-size:24px;font-weight:600;margin:12px 0 4px}p{color:#555;margin:0 0 16px}")
            .Append("a.p{display:flex;gap:12px;align-items:center;padding:10px 8px;color:#1b1b1b;text-decoration:none;border-top:1px solid #eee}")
            .Append("a.p:hover{background:#f3f2f1}.i{width:36px;height:36px;border-radius:50%;background:#0f6cbd;color:#fff;display:grid;place-items:center;font-weight:600}")
            .Append("small{color:#666;display:block}.t{font-size:13px;color:#605e5c}</style></head><body><main>")
            .Append("<div class=\"t\">").Append(WebUtility.HtmlEncode(engine.Model.Tenant.DisplayName)).Append(" (simulated tenant)</div>")
            .Append("<h1>Pick an account</h1><p>")
            .Append(client is null ? "Sign in" : $"to continue to {WebUtility.HtmlEncode(GraphJson.ToText(client["displayName"]))}")
            .Append("</p>");
        foreach (var user in Query("/users").Where(u => GraphJson.AsBool(u["accountEnabled"]) != false && u["userPrincipalName"] is not null)
                     .OrderBy(u => GraphJson.ToText(u["displayName"]), StringComparer.OrdinalIgnoreCase))
        {
            var name = GraphJson.ToText(user["displayName"]);
            var upn = GraphJson.ToText(user["userPrincipalName"]);
            var initials = string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => char.ToUpperInvariant(w[0])));
            html.Append("<a class=\"p\" href=\"?").Append(WebUtility.HtmlEncode($"{baseQuery}&login_hint={Uri.EscapeDataString(upn)}")).Append("\">")
                .Append("<span class=\"i\">").Append(WebUtility.HtmlEncode(initials)).Append("</span><span>")
                .Append(WebUtility.HtmlEncode(name)).Append("<small>").Append(WebUtility.HtmlEncode(upn))
                .Append(user["jobTitle"] is { } title ? $" · {WebUtility.HtmlEncode(GraphJson.ToText(title))}" : string.Empty)
                .Append("</small></span></a>");
        }

        html.Append("</main></body></html>");
        return GraphResult.Content(HttpStatusCode.OK, html.ToString(), "text/html; charset=utf-8");
    }

    private static GraphResult Redirect(string redirect, Dictionary<string, string> query, Dictionary<string, string> values)
    {
        if (query.GetValueOrDefault("state") is { } state)
        {
            values["state"] = state;
        }

        if (query.GetValueOrDefault("response_mode") == "form_post")
        {
            var inputs = string.Concat(values.Select(v => $"<input type=\"hidden\" name=\"{WebUtility.HtmlEncode(v.Key)}\" value=\"{WebUtility.HtmlEncode(v.Value)}\"/>"));
            return GraphResult.Content(HttpStatusCode.OK,
                $"<html><body onload=\"document.forms[0].submit()\"><form method=\"POST\" action=\"{WebUtility.HtmlEncode(redirect)}\">{inputs}</form></body></html>",
                "text/html");
        }

        var separator = redirect.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return GraphResult.Redirect(redirect + separator + string.Join('&', values.Select(v => $"{v.Key}={Uri.EscapeDataString(v.Value)}")));
    }

    /// <summary>An authorization code is redeemable only by the client it was issued to, with the same reply address.</summary>
    private static Result<JsonObject> VerifyCodeBinding(JsonObject record, Client client, string? redirectUri)
    {
        if (!Eq(record["clientId"], client.AppId))
        {
            return Result.Halt<JsonObject>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", 70000,
                "The provided authorization code was issued to a different client."));
        }

        var issuedFor = GraphJson.AsString(record["redirectUri"]);
        return issuedFor is null || string.Equals(issuedFor, redirectUri, StringComparison.Ordinal)
            ? Result.Ok(record)
            : Result.Halt<JsonObject>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", 500112,
                $"The reply address '{redirectUri}' does not match the reply address '{issuedFor}' provided when requesting Authorization code."));
    }

    private JsonObject? FindApplication(string appId) =>
        appId.Length == 0 ? null : Query("/applications").FirstOrDefault(a => Eq(a["appId"], appId));

    /// <summary>
    /// Reply-address matching as Entra does it: scheme, host, path and query must equal a registered URI (web, spa or
    /// publicClient platform); for loopback hosts the port is ignored (RFC 8252 section 7.3, native apps on ephemeral ports).
    /// </summary>
    private static bool IsRegisteredRedirect(JsonObject application, string requested)
    {
        if (!Uri.TryCreate(requested, UriKind.Absolute, out var target))
        {
            return false;
        }

        var registered = new[] { "web", "spa", "publicClient" }
            .SelectMany(platform => application[platform]?["redirectUris"] as JsonArray ?? [])
            .Select(GraphJson.ToText);
        return registered.Any(uri => Uri.TryCreate(uri, UriKind.Absolute, out var allowed) &&
            string.Equals(allowed.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(allowed.Host, target.Host, StringComparison.OrdinalIgnoreCase) &&
            (allowed.IsLoopback || allowed.Port == target.Port) &&
            string.Equals(allowed.AbsolutePath, target.AbsolutePath, StringComparison.Ordinal) &&
            string.Equals(allowed.Query, target.Query, StringComparison.Ordinal));
    }

    /// <summary>
    /// End-session endpoint: redirects to <c>post_logout_redirect_uri</c> only when it is registered on the client
    /// (<c>client_id</c>, else the <c>aud</c> of <c>id_token_hint</c>); otherwise shows the signed-out page.
    /// </summary>
    private GraphResult Logout(SimRequest request)
    {
        var query = Query(request);
        var clientId = query.GetValueOrDefault("client_id");
        if (clientId is null && query.GetValueOrDefault("id_token_hint") is { } hint && hint.Split('.') is [_, var payload, ..] &&
            JwtClaimsReader.TryDecodeSegment(payload, out var claims))
        {
            clientId = GraphJson.AsString(claims["aud"]);
        }

        if (query.GetValueOrDefault("post_logout_redirect_uri") is { Length: > 0 } target &&
            FindApplication(clientId ?? string.Empty) is { } application && IsRegisteredRedirect(application, target))
        {
            return GraphResult.Redirect(query.GetValueOrDefault("state") is { } state
                ? $"{target}{(target.Contains('?', StringComparison.Ordinal) ? '&' : '?')}state={Uri.EscapeDataString(state)}"
                : target);
        }

        return GraphResult.Content(HttpStatusCode.OK,
            "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Sign out</title></head><body><main><h1>You signed out of your account</h1>" +
            "<p>It's a good idea to close all browser windows.</p></main></body></html>",
            "text/html; charset=utf-8");
    }

    private static Result<JsonObject> VerifyPkce(JsonObject record, string? verifier)
    {
        var challenge = GraphJson.AsString(record["codeChallenge"]);
        if (string.IsNullOrEmpty(challenge))
        {
            return Result.Ok(record);
        }

        var computed = GraphJson.AsString(record["codeChallengeMethod"]) == "S256"
            ? Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier ?? string.Empty)))
            : verifier;
        return string.Equals(computed, challenge, StringComparison.Ordinal)
            ? Result.Ok(record)
            : Result.Halt<JsonObject>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", 501481, "The Code_Verifier does not match the code_challenge supplied in the authorization request."));
    }

    // ------------------------------------------------------------------ managed identity (IMDS)

    private GraphResult ManagedIdentityToken(SimRequest request)
    {
        if (!string.Equals(request.Header("Metadata"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return GraphResult.Error(HttpStatusCode.BadRequest, "invalid_request", "Required metadata header not specified");
        }

        var query = Query(request);
        var clientId = query.GetValueOrDefault("client_id") ?? GraphJson.AsString(Settings["managedIdentityClientId"]);
        var principal = Query("/servicePrincipals").FirstOrDefault(sp => Eq(sp["appId"], clientId) && Eq(sp["servicePrincipalType"], "ManagedIdentity"));
        if (principal is null)
        {
            return GraphResult.Error(HttpStatusCode.BadRequest, "invalid_request", "Identity not found");
        }

        var form = new Dictionary<string, string> { ["resource"] = query.GetValueOrDefault("resource") ?? "https://management.azure.com/" };
        return ResolveResource(form, v2: false).Map(target =>
        {
            var client = new Client(principal, principal, clientId!, Confidential: true);
            var claims = BaseClaims(target, client, delegated: false);
            claims["oid"] = principal["id"]?.DeepClone();
            claims["sub"] = principal["id"]?.DeepClone();
            var roles = AppRoles(GraphJson.ToText(principal["id"]), target.ServicePrincipal);
            if (roles.Count > 0)
            {
                claims["roles"] = new JsonArray([.. roles.Select(r => (JsonNode?)r)]);
            }

            var expiresOn = (long)(GraphJson.AsNumber(claims["exp"]) ?? 0);
            return GraphResult.Ok(new JsonObject
            {
                ["access_token"] = keys.Sign(claims),
                ["client_id"] = clientId,
                ["expires_in"] = (expiresOn - engine.Now.ToUnixTimeSeconds()).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["expires_on"] = expiresOn.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["ext_expires_in"] = (expiresOn - engine.Now.ToUnixTimeSeconds()).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["not_before"] = engine.Now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["resource"] = form["resource"],
                ["token_type"] = "Bearer",
            });
        }).Collapse();
    }

    // ------------------------------------------------------------------ helpers

    private OperationContext GraphOperation(CancellationToken cancellationToken = default) =>
        engine.SystemOperation(engine.Model.Services.GetValueOrDefault(GraphJson.AsString(Settings["graphService"]) ?? "graph"), cancellationToken);

    private IReadOnlyList<JsonObject> Query(string path) => engine.Resolver.QueryCollection(GraphOperation(), path);

    private JsonObject? FindUser(string name) =>
        string.IsNullOrEmpty(name) ? null : Query("/users").FirstOrDefault(u => Eq(u["userPrincipalName"], name) || Eq(u["mail"], name) || Eq(u["id"], name));

    private JsonObject? UserById(string id) => FindUser(id);

    private string StorePath(string kind) => $"entra:/_{kind}";

    private string Issue(string kind, JsonObject record)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(48));
        engine.Store.Put(StorePath(kind), token, record);
        return token;
    }

    private Result<JsonObject> Redeem(string kind, string? token, int code, string message)
    {
        var record = token is null ? null : engine.Store.Get(StorePath(kind), token);
        if (record is null)
        {
            return Result.Halt<JsonObject>(OAuthError(HttpStatusCode.BadRequest, "invalid_grant", code, message));
        }

        if (kind != "refreshTokens")
        {
            engine.Store.Remove(StorePath(kind), token!); // one-time use
        }

        return Result.Ok(record);
    }

    // A resource requested through a wildcard name (a Dataverse org URL for `https://*.crm.dynamics.com`) is its own
    // audience; otherwise the token audience is the principal's primary URI.
    private static string PrimaryName(JsonObject servicePrincipal, string requested)
    {
        var names = (servicePrincipal["servicePrincipalNames"] as JsonArray ?? []).Select(GraphJson.ToText).ToList();
        if (names.Any(n => !n.Contains('*', StringComparison.Ordinal) && SameResource(n, requested)))
        {
            return names.FirstOrDefault(n => n.Contains("://", StringComparison.Ordinal) && !n.Contains('*', StringComparison.Ordinal)) ?? requested;
        }

        return names.Any(n => n.Contains('*', StringComparison.Ordinal) && SameResource(n, requested))
            ? requested.TrimEnd('/')
            : names.FirstOrDefault(n => n.Contains("://", StringComparison.Ordinal) && !n.Contains('*', StringComparison.Ordinal)) ?? requested;
    }

    private static bool SameResource(string a, string b) =>
        GraphSimulator.Core.Auth.ClaimsTokenValidator.AudienceMatches(a, b) || GraphSimulator.Core.Auth.ClaimsTokenValidator.AudienceMatches(b, a);

    private static bool Eq(JsonNode? node, string? value) =>
        value is not null && string.Equals(GraphJson.ToText(node), value, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> Form(string? body)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in (body ?? string.Empty).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=', StringComparison.Ordinal);
            var key = WebUtility.UrlDecode(index < 0 ? pair : pair[..index]);
            result[key] = index < 0 ? string.Empty : WebUtility.UrlDecode(pair[(index + 1)..]);
        }

        return result;
    }

    private static Dictionary<string, string> Query(SimRequest request) => Form(request.Uri.Query.TrimStart('?'));

    private static GraphResult OAuthError(HttpStatusCode status, string error, int code, string message)
    {
        var traceId = Guid.NewGuid().ToString();
        var correlationId = Guid.NewGuid().ToString();
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return GraphResult.Json(status, new JsonObject
        {
            ["error"] = error,
            ["error_description"] = $"AADSTS{code}: {message} Trace ID: {traceId} Correlation ID: {correlationId} Timestamp: {timestamp}",
            ["error_codes"] = new JsonArray(code),
            ["timestamp"] = timestamp,
            ["trace_id"] = traceId,
            ["correlation_id"] = correlationId,
            ["error_uri"] = $"{Authority}/error?code={code}",
        });
    }
}
