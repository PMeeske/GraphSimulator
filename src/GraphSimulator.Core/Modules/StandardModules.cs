using GraphSimulator.Core.Modules.Agents;
using GraphSimulator.Core.Modules.Azure;
using GraphSimulator.Core.Modules.Copilot;
using GraphSimulator.Core.Modules.CopilotStudio;
using GraphSimulator.Core.Modules.Flows;
using GraphSimulator.Core.Modules.Http;
using GraphSimulator.Core.Modules.Identity;
using GraphSimulator.Core.Modules.Mail;
using GraphSimulator.Core.Modules.Teams;

namespace GraphSimulator.Core.Modules;

/// <summary>The modules that make up the full simulator (Graph/OData is built into the engine).</summary>
public static class StandardModules
{
    public static ISimulationModule[] Create() =>
    [
        new IdentityModule(),
        new OutboundHttpModule(),
        new MailModule(),
        new ArmModule(),
        new CopilotModule(),
        new FlowModule(),
        new CopilotStudioModule(),
        new AgentsModule(),
        new TeamsModule(),
        new AgentRuntimeModule(),
    ];

    /// <summary>Loads a manifest, registers all standard modules, validates the model and seeds the store.</summary>
    public static ValueTask<SimulationEngine> LoadAsync(string manifestPath, TimeProvider? clock = null, CancellationToken cancellationToken = default) =>
        SimulationEngine.LoadAsync(manifestPath, Create(), clock, cancellationToken);
}
