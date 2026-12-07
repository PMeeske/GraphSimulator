using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Serialization;
using MimeKit;
using MimeKit.Text;

namespace GraphSimulator.Core.Modules.Mail;

/// <summary>
/// MIME primitives for Outlook mail, used by the DSL in <c>packs/graph/mail.yaml</c>:
/// <list type="bullet">
/// <item><c>mimeparse(text)</c> — RFC 5322 message (raw, or base64 as Graph's <c>text/plain</c> uploads send it) →
/// Graph message JSON, keeping the original in hidden <c>_mime</c> and attachments in hidden <c>_mimeAttachments</c>.</item>
/// <item><c>mimeformat(message, attachments)</c> — Graph message JSON (+ fileAttachment list) → RFC 5322 text with CRLF line
/// ends, which is what <c>GET /messages/{id}/$value</c> returns for messages that never had MIME.</item>
/// </list>
/// Business rules (where MIME is accepted, what is kept on send) stay in the DSL; this module only converts.
/// </summary>
public sealed class MailModule : ISimulationModule
{
    public string Name => "mail";

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Functions
            .Register("mimeparse", (_, a) => Parse(GraphJson.ToText(a.ElementAtOrDefault(0))))
            .Register("mimeformat", (_, a) => Format(a.ElementAtOrDefault(0) as JsonObject ?? [], a.ElementAtOrDefault(1) as JsonArray ?? []))
            .Register("base64decode", (_, a) => Encoding.UTF8.GetString(Convert.FromBase64String(GraphJson.ToText(a.ElementAtOrDefault(0)).Trim())));
    }

    /// <summary>Parses raw or base64-encoded MIME into a Graph message (see class remarks). Malformed input yields null.</summary>
    public static JsonObject? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var bytes = LooksLikeBase64(text) ? Convert.FromBase64String(text.Trim()) : Encoding.UTF8.GetBytes(text);
        MimeMessage message;
        try
        {
            using var stream = new MemoryStream(bytes);
            message = MimeMessage.Load(stream);
        }
        catch (FormatException)
        {
            return null;
        }

        var html = message.HtmlBody;
        var plain = message.TextBody;
        var result = new JsonObject
        {
            ["subject"] = message.Subject ?? string.Empty,
            ["body"] = html is not null
                ? new JsonObject { ["contentType"] = "html", ["content"] = html }
                : new JsonObject { ["contentType"] = "text", ["content"] = plain ?? string.Empty },
            ["toRecipients"] = Recipients(message.To),
            ["ccRecipients"] = Recipients(message.Cc),
            ["bccRecipients"] = Recipients(message.Bcc),
            ["replyTo"] = Recipients(message.ReplyTo),
            ["importance"] = message.Importance switch
            {
                MessageImportance.High => "high",
                MessageImportance.Low => "low",
                _ => "normal",
            },
            ["_mime"] = Encoding.UTF8.GetString(bytes),
        };

        if (message.From.Mailboxes.FirstOrDefault() is { } from)
        {
            result["from"] = Recipient(from);
            result["sender"] = Recipient(message.Sender ?? from);
        }

        if (!string.IsNullOrEmpty(message.MessageId))
        {
            result["internetMessageId"] = $"<{message.MessageId}>";
        }

        var attachments = new JsonArray();
        foreach (var part in message.BodyParts.OfType<MimePart>().Where(p => p.IsAttachment || (p.ContentId is not null && p is not TextPart)))
        {
            using var content = new MemoryStream();
            part.Content?.DecodeTo(content);
            attachments.Add(new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.fileAttachment",
                ["name"] = part.FileName ?? part.ContentType.Name ?? "attachment",
                ["contentType"] = part.ContentType.MimeType,
                ["contentBytes"] = Convert.ToBase64String(content.ToArray()),
                ["isInline"] = !part.IsAttachment,
                ["contentId"] = part.ContentId,
                ["size"] = content.Length,
            });
        }

        if (attachments.Count > 0)
        {
            result["_mimeAttachments"] = attachments;
        }

        return result;
    }

    /// <summary>Renders a Graph message (and its file attachments) as RFC 5322 text with CRLF line ends.</summary>
    public static string Format(JsonObject item, JsonArray attachments)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(attachments);
        var message = new MimeMessage();
        AddAddresses(message.From, item["from"] is { } from ? new JsonArray(from.DeepClone()) : null);
        if (item["sender"]?["emailAddress"]?["address"] is not null &&
            !string.Equals(GraphJson.AsString(item["sender"]?["emailAddress"]?["address"]), GraphJson.AsString(item["from"]?["emailAddress"]?["address"]), StringComparison.OrdinalIgnoreCase))
        {
            message.Sender = Mailbox(item["sender"]);
        }

        AddAddresses(message.To, item["toRecipients"] as JsonArray);
        AddAddresses(message.Cc, item["ccRecipients"] as JsonArray);
        AddAddresses(message.ReplyTo, item["replyTo"] as JsonArray);
        if (GraphJson.AsBool(item["isDraft"]) == true)
        {
            AddAddresses(message.Bcc, item["bccRecipients"] as JsonArray);
        }

        message.Subject = GraphJson.AsString(item["subject"]) ?? string.Empty;
        var date = GraphJson.AsString(item["sentDateTime"]) ?? GraphJson.AsString(item["receivedDateTime"]) ?? GraphJson.AsString(item["createdDateTime"]);
        if (date is not null && DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            message.Date = parsed;
        }

        if (GraphJson.AsString(item["internetMessageId"]) is { Length: > 2 } messageId)
        {
            message.MessageId = messageId.Trim('<', '>');
        }

        message.Importance = GraphJson.AsString(item["importance"]) switch
        {
            "high" => MessageImportance.High,
            "low" => MessageImportance.Low,
            _ => MessageImportance.Normal,
        };

        var isHtml = string.Equals(GraphJson.AsString(item["body"]?["contentType"]), "html", StringComparison.OrdinalIgnoreCase);
        MimeEntity body = new TextPart(isHtml ? TextFormat.Html : TextFormat.Plain) { Text = GraphJson.AsString(item["body"]?["content"]) ?? string.Empty };
        var files = attachments.OfType<JsonObject>().Where(a => a["contentBytes"] is not null).ToList();
        if (files.Count > 0)
        {
            var mixed = new Multipart("mixed") { body };
            foreach (var file in files)
            {
                var part = new MimePart(GraphJson.AsString(file["contentType"]) ?? "application/octet-stream")
                {
                    Content = new MimeContent(new MemoryStream(Convert.FromBase64String(GraphJson.ToText(file["contentBytes"])))),
                    ContentDisposition = new ContentDisposition(GraphJson.AsBool(file["isInline"]) == true ? ContentDisposition.Inline : ContentDisposition.Attachment),
                    ContentTransferEncoding = ContentEncoding.Base64,
                    FileName = GraphJson.AsString(file["name"]) ?? "attachment",
                };
                if (GraphJson.AsString(file["contentId"]) is { Length: > 0 } contentId)
                {
                    part.ContentId = contentId;
                }

                mixed.Add(part);
            }

            body = mixed;
        }

        message.Body = body;
        using var stream = new MemoryStream();
        message.WriteTo(new FormatOptions { NewLineFormat = NewLineFormat.Dos }, stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool LooksLikeBase64(string text)
    {
        var head = text.AsSpan(0, Math.Min(text.Length, 256)).Trim();
        foreach (var c in head)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '\r' or '\n'))
            {
                return false;
            }
        }

        return true;
    }

    private static JsonArray Recipients(InternetAddressList list) =>
        [.. list.Mailboxes.Select(m => (JsonNode?)Recipient(m))];

    private static JsonObject Recipient(MailboxAddress mailbox) => new()
    {
        ["emailAddress"] = new JsonObject
        {
            ["name"] = string.IsNullOrEmpty(mailbox.Name) ? mailbox.Address : mailbox.Name,
            ["address"] = mailbox.Address,
        },
    };

    private static void AddAddresses(InternetAddressList target, JsonArray? recipients)
    {
        foreach (var recipient in recipients ?? [])
        {
            if (Mailbox(recipient) is { } mailbox)
            {
                target.Add(mailbox);
            }
        }
    }

    private static MailboxAddress? Mailbox(JsonNode? recipient)
    {
        var address = GraphJson.AsString(recipient?["emailAddress"]?["address"]);
        return string.IsNullOrEmpty(address) ? null : new MailboxAddress(GraphJson.AsString(recipient?["emailAddress"]?["name"]) ?? address, address);
    }
}
