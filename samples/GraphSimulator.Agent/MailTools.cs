using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Graph;
using Microsoft.Graph.Models;

namespace GraphSimulator.Agent;

/// <summary>Mail tools the model can call. Every call is a real Microsoft Graph SDK request (answered by the simulator).</summary>
internal sealed class MailTools(GraphServiceClient graph)
{
    /// <summary>
    /// The agent's tools. Reading and drafting run freely; <c>send_mail</c> has an external side effect, so it is wrapped in
    /// <see cref="ApprovalRequiredAIFunction"/>: the agent pauses with a <see cref="ToolApprovalRequestContent"/> and only
    /// sends after a human approves that exact call.
    /// </summary>
    public IList<AITool> AsTools() =>
    [
        AIFunctionFactory.Create(WhoAmIAsync, "whoami"),
        AIFunctionFactory.Create(ListMessagesAsync, "list_messages"),
        AIFunctionFactory.Create(ReadMessageAsync, "read_message"),
        AIFunctionFactory.Create(CreateDraftAsync, "create_draft"),
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create(SendMailAsync, "send_mail")),
    ];

    [Description("Returns the signed-in user's name and email address.")]
    public async Task<Person> WhoAmIAsync(CancellationToken cancellationToken = default)
    {
        var me = await graph.Me.GetAsync(r => r.QueryParameters.Select = ["displayName", "mail"], cancellationToken);
        return new Person(me?.DisplayName, me?.Mail);
    }

    [Description("Lists the signed-in user's most recent email messages, newest first.")]
    public async Task<IReadOnlyList<MessageSummary>> ListMessagesAsync(
        [Description("How many messages to return (1-25).")] int top = 5,
        CancellationToken cancellationToken = default)
    {
        var page = await graph.Me.Messages.GetAsync(r =>
        {
            r.QueryParameters.Top = Math.Clamp(top, 1, 25);
            r.QueryParameters.Select = ["id", "subject", "from", "receivedDateTime", "isRead"];
            r.QueryParameters.Orderby = ["receivedDateTime desc"];
        }, cancellationToken);
        return [.. (page?.Value ?? []).Select(m => new MessageSummary(
            m.Id, m.Subject, m.From?.EmailAddress?.Address, m.From?.EmailAddress?.Name, m.ReceivedDateTime, m.IsRead))];
    }

    [Description("Reads one email message, including its body.")]
    public async Task<MessageDetail?> ReadMessageAsync(
        [Description("The message id returned by list_messages.")] string id,
        CancellationToken cancellationToken = default)
    {
        var m = await graph.Me.Messages[id].GetAsync(r => r.QueryParameters.Select = ["id", "subject", "from", "body", "receivedDateTime"], cancellationToken);
        return m is null ? null : new MessageDetail(m.Id, m.Subject, m.From?.EmailAddress?.Address, m.Body?.Content);
    }

    [Description("Creates a draft email in the user's mailbox (it is not sent).")]
    public async Task<DraftResult> CreateDraftAsync(
        [Description("Recipient email address.")] string to,
        [Description("Subject line.")] string subject,
        [Description("Plain-text body.")] string body,
        CancellationToken cancellationToken = default)
    {
        var draft = await graph.Me.Messages.PostAsync(Compose(to, subject, body), cancellationToken: cancellationToken);
        return new DraftResult(draft?.Id, draft?.Subject, to, draft?.IsDraft);
    }

    [Description("Sends an email from the signed-in user. The user must approve each send.")]
    public async Task<string> SendMailAsync(
        [Description("Recipient email address.")] string to,
        [Description("Subject line.")] string subject,
        [Description("Plain-text body.")] string body,
        CancellationToken cancellationToken = default)
    {
        await graph.Me.SendMail.PostAsync(
            new Microsoft.Graph.Me.SendMail.SendMailPostRequestBody { Message = Compose(to, subject, body), SaveToSentItems = true },
            cancellationToken: cancellationToken);
        return $"Sent '{subject}' to {to}.";
    }

    private static Message Compose(string to, string subject, string body) => new()
    {
        Subject = subject,
        Body = new ItemBody { ContentType = BodyType.Text, Content = body },
        ToRecipients = [new Recipient { EmailAddress = new EmailAddress { Address = to } }],
    };
}

internal sealed record Person(string? DisplayName, string? Mail);

internal sealed record MessageSummary(string? Id, string? Subject, string? From, string? FromName, DateTimeOffset? Received, bool? IsRead);

internal sealed record MessageDetail(string? Id, string? Subject, string? From, string? Body);

internal sealed record DraftResult(string? Id, string? Subject, string To, bool? IsDraft);
