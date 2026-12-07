using GraphSimulator.TeamsBot;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.Agents.Storage;

var builder = WebApplication.CreateBuilder(args);

// Every HttpClient from IHttpClientFactory (MSAL's "MSALClientFactory", the Bot Connector client) goes through Dev Proxy
// with TLS pinned to the Dev Proxy root. The OpenID metadata clients in AspNetExtensions use the same handler.
if (DevProxySettings.Current is { } proxy)
{
    builder.Services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(proxy.CreateHandler));
}

builder.Services.AddSingleton<IStorage, MemoryStorage>();

builder.AddAgentApplicationOptions();
builder.AddAgent<EchoAgent>();

// Validate inbound JWTs even in Development (the SDK default only enables validation outside Development).
builder.Services.AddAgentAspNetAuthentication(builder.Configuration);
builder.Services.AddAuthorization();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", () => "GraphSimulator Teams bot sample (Microsoft 365 Agents SDK)");
app.MapPost("/api/messages", (HttpRequest request, HttpResponse response, IAgentHttpAdapter adapter, IAgent agent, CancellationToken cancellationToken) =>
        adapter.ProcessAsync(request, response, agent, cancellationToken))
    .RequireAuthorization();

await app.RunAsync();
