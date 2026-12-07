using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.Http.Json;
using System.Text.Json;
using GraphSimulator.Agent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions.Authentication;
using OpenAI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

// Copilot-style mail agent: Microsoft Agent Framework + Microsoft Graph SDK, every request through Dev Proxy.
//   - sign-in:  login.microsoftonline.com  -> simulated Entra ID (GraphSimulatorPlugin)
//   - tools:    graph.microsoft.com        -> simulated, stateful Graph (GraphSimulatorPlugin)
//   - model:    api.openai.com             -> rewritten by devproxyrc.json to the local OpenAI-compatible endpoint
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
var ct = cancellation.Token;
var options = AgentOptions.FromEnvironment(args);

using var authHttp = new HttpClient(options.CreateProxiedHandler());
var accessToken = options.AccessToken ?? await SignInAsync(authHttp, options, ct);

using var graphHttp = GraphClientFactory.Create(GraphClientFactory.CreateDefaultHandlers(), finalHandler: options.CreateProxiedHandler());
using var graph = new GraphServiceClient(graphHttp, new BaseBearerTokenAuthenticationProvider(new StaticTokenProvider(accessToken)));

// Chat Completions (not Responses): it is the API local OpenAI-compatible servers implement.
using var modelHttp = new HttpClient(options.CreateProxiedHandler()) { Timeout = TimeSpan.FromMinutes(5) };
var openAI = new OpenAIClient(new ApiKeyCredential(options.ApiKey), new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(modelHttp) });
AIAgent agent = openAI.GetChatClient(options.Model)
    .AsAIAgent(new ChatClientAgentOptions
    {
        Name = "MailAgent",
        Description = "Reads, drafts and (with approval) sends Microsoft 365 mail through Microsoft Graph.",
        ChatOptions = new ChatOptions
        {
            Instructions =
                "You are a Microsoft 365 mail assistant. Use the mail tools to look things up and act; never invent messages, ids or " +
                "addresses. Create drafts rather than sending unless the user explicitly asks to send.",
            Temperature = 0,
            Tools = new MailTools(graph).AsTools(),
        },
    })
    .AsBuilder()
    .Use(TraceToolCallAsync)
    .Build();

Console.WriteLine($"user> {options.Prompt}");
var session = await agent.CreateSessionAsync(ct);
try
{
    var response = await agent.RunAsync(options.Prompt, session, cancellationToken: ct);

    // Human in the loop: an approval-gated tool call ends the run with ToolApprovalRequestContent instead of an answer.
    // Answer every request in the same session until the agent produces a final response.
    while (response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().ToList() is { Count: > 0 } requests)
    {
        List<AIContent> decisions = [];
        foreach (var request in requests)
        {
            decisions.Add(request.CreateResponse(await DecideAsync(request, options.ApprovalMode, ct)));
        }

        response = await agent.RunAsync(new ChatMessage(ChatRole.User, decisions), session, cancellationToken: ct);
    }

    Console.WriteLine($"agent> {response.Text}");
    return 0;
}
catch (Exception ex) when (ex is ClientResultException or HttpRequestException)
{
    // Typically: the local model server isn't running, or the model isn't pulled (see README "Agent sample").
    Console.Error.WriteLine($"model call failed: {ex.Message}");
    return 2;
}

static async Task<bool> DecideAsync(ToolApprovalRequestContent request, ApprovalMode mode, CancellationToken cancellationToken)
{
    var call = request.ToolCall as FunctionCallContent;
    var arguments = string.Join(", ", (call?.Arguments ?? new Dictionary<string, object?>()).Select(a => $"{a.Key}={a.Value}"));
    Console.Write($"approve> {call?.Name}({arguments})? [y/N] ");
    bool approved;
    switch (mode)
    {
        case ApprovalMode.Always:
            approved = true;
            Console.WriteLine("(GRAPHSIM_AGENT_APPROVE=always)");
            break;
        case ApprovalMode.Ask when !Console.IsInputRedirected:
            approved = (await Console.In.ReadLineAsync(cancellationToken))?.Trim().ToLowerInvariant() is "y" or "yes";
            break;
        default:
            approved = false;
            Console.WriteLine(mode == ApprovalMode.Never ? "(GRAPHSIM_AGENT_APPROVE=never)" : "(no interactive console)");
            break;
    }

    Console.WriteLine($"   {(approved ? "approved" : "rejected")}");
    return approved;
}

// Function-calling middleware: prints each tool call the model makes and a short view of its result.
static async ValueTask<object?> TraceToolCallAsync(
    AIAgent agent,
    FunctionInvocationContext context,
    Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
    CancellationToken cancellationToken)
{
    var arguments = string.Join(", ", context.Arguments.Select(a => $"{a.Key}={a.Value}"));
    Console.WriteLine($"tool> {context.Function.Name}({arguments})");
    var result = await next(context, cancellationToken);
    var text = JsonSerializer.Serialize(result, CompactJson.Options);
    Console.WriteLine($"   <- {(text.Length > 240 ? text[..240] + "…" : text)}");
    return result;
}

static async Task<string> SignInAsync(HttpClient http, AgentOptions options, CancellationToken cancellationToken)
{
    // Resource-owner password flow against the *simulated* tenant only. Real tenants: use MSAL / Azure.Identity.
    var password = options.Password ?? throw new InvalidOperationException(
        "Set GRAPHSIM_PASSWORD (the seeded user's password, see packs/seed.yaml) or GRAPHSIM_ACCESS_TOKEN.");
    using var form = new FormUrlEncodedContent(new Dictionary<string, string>
    {
        ["client_id"] = options.ClientId,
        ["grant_type"] = "password",
        ["username"] = options.Username,
        ["password"] = password,
        ["scope"] = "https://graph.microsoft.com/User.Read https://graph.microsoft.com/Mail.ReadWrite https://graph.microsoft.com/Mail.Send",
    });
    using var response = await http.PostAsync(new Uri($"{options.Authority}/oauth2/v2.0/token"), form, cancellationToken);
    var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
    if (!response.IsSuccessStatusCode || !body.TryGetProperty("access_token", out var token))
    {
        throw new InvalidOperationException($"Sign-in failed ({(int)response.StatusCode}): {body}");
    }

    Console.WriteLine($"signed in as {options.Username} (scopes: {(body.TryGetProperty("scope", out var scope) ? scope.GetString() : "?")})");
    return token.GetString()!;
}

/// <summary>Bearer token for graph.microsoft.com only (Kiota refuses to send it to other hosts).</summary>
internal sealed class StaticTokenProvider(string token) : IAccessTokenProvider
{
    public AllowedHostsValidator AllowedHostsValidator { get; } = new(["graph.microsoft.com"]);

    public Task<string> GetAuthorizationTokenAsync(Uri uri, Dictionary<string, object>? additionalAuthenticationContext = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(AllowedHostsValidator.IsUrlHostValid(uri) ? token : string.Empty);
}

/// <summary>The framework's JSON settings, on one line for the tool trace.</summary>
internal static class CompactJson
{
    public static JsonSerializerOptions Options { get; } = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };
}
