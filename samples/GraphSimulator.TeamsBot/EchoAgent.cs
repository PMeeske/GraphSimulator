using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Core.Models;

namespace GraphSimulator.TeamsBot;

/// <summary>Echo bot: welcomes on install, echoes messages ("echo: ..."). Mentions of the bot are already removed.</summary>
public sealed class EchoAgent : AgentApplication
{
    public EchoAgent(AgentApplicationOptions options)
        : base(options)
    {
        OnConversationUpdate(ConversationUpdateEvents.MembersAdded, WelcomeAsync);
        OnActivity(ActivityTypes.Message, EchoAsync, rank: RouteRank.Last);
    }

    // Teams sends membersAdded containing the bot itself when the app is installed (personal, group chat, team).
    private static async Task WelcomeAsync(ITurnContext turnContext, ITurnState turnState, CancellationToken cancellationToken)
    {
        foreach (var member in turnContext.Activity.MembersAdded ?? [])
        {
            if (member.Id == turnContext.Activity.Recipient.Id)
            {
                await turnContext.SendActivityAsync("Hi! I echo what you say. In channels and group chats, @mention me.", cancellationToken: cancellationToken);
            }
        }
    }

    // RemoveRecipientMention/NormalizeMentions (defaults) have stripped "<at>Echo Bot</at>", so "@Echo Bot ping" is "ping".
    private static async Task EchoAsync(ITurnContext turnContext, ITurnState turnState, CancellationToken cancellationToken)
    {
        var text = (turnContext.Activity.Text ?? string.Empty).Trim();
        await turnContext.SendActivityAsync(MessageFactory.Text($"echo: {text}"), cancellationToken);
    }
}
