using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Identity;

/// <summary>
/// Microsoft Entra ID simulation: issues RS256 tokens from directory state in the Graph store and validates
/// simulator-signed tokens cryptographically for every simulated resource (Graph, ARM, Work IQ, Key Vault, ...).
/// </summary>
public sealed class IdentityModule : ISimulationModule, IDisposable
{
    public string Name => "identity";

    public SigningKeys Keys { get; } = new();

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var model = engine.Model;
        engine.TokenValidator = new SignedTokenValidator(
            Keys,
            acceptUnsigned: GraphJson.AsBool(model.Setting("auth.acceptUnsignedTokens")) ?? true,
            validateLifetime: GraphJson.AsBool(model.Setting("auth.validateLifetime")) ?? true,
            validateAudience: GraphJson.AsBool(model.Setting("auth.validateAudience")) ?? true);
        engine.AddHandler(new EntraProtocolHandler(engine, Keys));
        engine.SetFeature(Keys);

        // permissionnames('delegated' | 'application') — every permission the model's permission sets accept for
        // users (self/other) or apps; the seed publishes them as the Microsoft Graph service principal's
        // oauth2PermissionScopes / appRoles, so the token endpoint and the API agree by construction.
        engine.Functions.Register("permissionnames", (_, a) =>
        {
            var application = string.Equals(GraphJson.ToText(a.ElementAtOrDefault(0)), "application", StringComparison.OrdinalIgnoreCase);
            var names = engine.Model.Permissions.Values
                .SelectMany(p => p.Rules.Values)
                .SelectMany(byPrincipal => byPrincipal.Where(r => application ? r.Key == "app" : r.Key != "app").SelectMany(r => r.Value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase);
            return new System.Text.Json.Nodes.JsonArray([.. names.Select(n => (System.Text.Json.Nodes.JsonNode?)n)]);
        });
    }

    public void Dispose() => Keys.Dispose();
}
