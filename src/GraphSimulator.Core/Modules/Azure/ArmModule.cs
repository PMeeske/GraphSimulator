namespace GraphSimulator.Core.Modules.Azure;

/// <summary>Azure Resource Manager simulation driven by the <c>azure:</c> model section.</summary>
public sealed class ArmModule : ISimulationModule
{
    public string Name => "azure";

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var catalog = new ArmCatalog(engine.Model.Section("azure") ?? []);
        var handler = new ArmProtocolHandler(engine, catalog);
        engine.AddHandler(handler);
        engine.AddValidator(e => catalog.Validate(e.Programs));
        engine.AddSeeder((_, cancellationToken) => handler.SeedAsync(cancellationToken));
        engine.SetFeature(catalog);

        // Data-plane services (Key Vault, Storage, ...) authorize in DSL with the same RBAC engine:
        //   armresource('Microsoft.KeyVault/vaults', 'kv-contoso')  → the ARM resource (or null)
        //   armallowed(scopeId, 'Microsoft.KeyVault/vaults/secrets/getSecret/action', true) → bool
        engine.Functions.Register("armresource", (_, a) =>
            handler.FindByName(Serialization.GraphJson.ToText(a.ElementAtOrDefault(0)), Serialization.GraphJson.ToText(a.ElementAtOrDefault(1)))?.DeepClone());
        //   armresources('Microsoft.BotService/botServices') → every resource of the type (copies)
        engine.Functions.Register("armresources", (_, a) =>
            new System.Text.Json.Nodes.JsonArray([.. handler.FindByType(Serialization.GraphJson.ToText(a.ElementAtOrDefault(0))).Select(r => (System.Text.Json.Nodes.JsonNode?)r.DeepClone())]));
        engine.Functions.Register("armallowed", (c, a) =>
            c.Host is { } host && handler.IsAllowed(host.Operation.Caller, Serialization.GraphJson.ToText(a.ElementAtOrDefault(1)),
                Serialization.GraphJson.ToText(a.ElementAtOrDefault(0)), Serialization.GraphJson.IsTruthy(a.ElementAtOrDefault(2))));
    }
}
