using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using OrderTrackerBot.Application.Abstractions;

namespace OrderTrackerBot.Infrastructure.WhatsApp;

// Minimal shape of Meta's Cloud API webhook payload — only what the bot needs (inbound messages and failed deliveries).
public class WhatsAppWebhookPayload
{
    [JsonPropertyName("entry")] public List<Entry> Entries { get; set; } = new();

    public class Entry
    {
        [JsonPropertyName("changes")] public List<Change> Changes { get; set; } = new();
    }

    public class Change
    {
        [JsonPropertyName("value")] public ChangeValue? Value { get; set; }
    }

    public class ChangeValue
    {
        [JsonPropertyName("messages")] public List<InboundMessage>? Messages { get; set; }
        [JsonPropertyName("statuses")] public List<DeliveryStatus>? Statuses { get; set; }
    }

    /// <summary>What happened to a message the bot sent: "sent", "delivered", "read" or "failed" (then with <see cref="Errors"/>).</summary>
    public class DeliveryStatus
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("recipient_id")] public string? RecipientId { get; set; }
        [JsonPropertyName("errors")] public List<DeliveryError>? Errors { get; set; }
    }

    public class DeliveryError
    {
        [JsonPropertyName("code")] public int? Code { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("error_data")] public DeliveryErrorData? Data { get; set; }
    }

    public class DeliveryErrorData
    {
        [JsonPropertyName("details")] public string? Details { get; set; }
    }

    public class InboundMessage
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("from")] public string? From { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        /// <summary>When the buyer/seller sent it (unix seconds, as a string). Differs from arrival time when the phone was offline.</summary>
        [JsonPropertyName("timestamp")] public string? Timestamp { get; set; }
        [JsonPropertyName("text")] public InboundText? Text { get; set; }
        [JsonPropertyName("interactive")] public InboundInteractive? Interactive { get; set; }
        [JsonPropertyName("image")] public InboundMedia? Image { get; set; }
        [JsonPropertyName("audio")] public InboundMedia? Audio { get; set; }
        [JsonPropertyName("document")] public InboundMedia? Document { get; set; }
        /// <summary>Set when the seller replied to (quoted) an earlier message: that message's id.</summary>
        [JsonPropertyName("context")] public InboundContext? Context { get; set; }
    }

    public class InboundContext
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
    }

    public class InboundMedia
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("mime_type")] public string? MimeType { get; set; }
        [JsonPropertyName("caption")] public string? Caption { get; set; }
        [JsonPropertyName("filename")] public string? FileName { get; set; }
    }

    public class InboundInteractive
    {
        [JsonPropertyName("button_reply")] public InboundButtonReply? ButtonReply { get; set; }
        [JsonPropertyName("list_reply")] public InboundListReply? ListReply { get; set; }
        [JsonPropertyName("nfm_reply")] public InboundFlowReply? FlowReply { get; set; }
    }

    public class InboundFlowReply
    {
        [JsonPropertyName("response_json")] public string? ResponseJson { get; set; }
    }

    public class InboundListReply
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
    }

    public class InboundButtonReply
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }

        /// <summary>The label the bot sent: a button shown with an added icon carries it in its id.</summary>
        public string? Label => Id?.StartsWith(TapIcons.LabelIdPrefix, StringComparison.Ordinal) == true ? Id[TapIcons.LabelIdPrefix.Length..] : Title;
    }

    public class InboundText
    {
        [JsonPropertyName("body")] public string? Body { get; set; }
    }

    /// <summary>Messages Meta accepted but could not deliver, with its reason ("131047 Re-engagement message: ...").</summary>
    public IEnumerable<(string? Recipient, string? MessageId, string Reason)> ExtractFailedDeliveries()
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var status in change.Value?.Statuses ?? Enumerable.Empty<DeliveryStatus>())
        {
            if (!string.Equals(status.Status, "failed", StringComparison.OrdinalIgnoreCase)) continue;
            var reasons = (status.Errors ?? new()).Select(e =>
                string.Join(": ", new[] { $"{e.Code} {e.Title ?? e.Message}".Trim(), e.Data?.Details }.Where(p => !string.IsNullOrWhiteSpace(p))));
            var reason = string.Join("; ", reasons.Where(r => r.Length > 0));
            yield return (status.RecipientId, status.Id, reason.Length > 0 ? reason : "no reason given");
        }
    }

    /// <summary>Every (from, text) pair for a "text" message found in this payload.</summary>
    /// <summary>Send time (unix seconds) per message id, for messages that carry one.</summary>
    public Dictionary<string, long> SentAtById()
    {
        var map = new Dictionary<string, long>();
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
            if (message.Id is not null && long.TryParse(message.Timestamp, out var ts) && ts > 0) map[message.Id] = ts;
        return map;
    }

    public IEnumerable<(string From, string Text, string? MessageId)> ExtractTextMessages()
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
        {
            if (message.Type == "text" && message.From is not null && message.Text?.Body is not null)
                yield return (message.From, message.Text.Body, message.Id);
            else if (message.Type == "interactive" && message.From is not null && message.Interactive?.ButtonReply?.Title is not null)
                yield return (message.From, PromptTapId.TryDecode(message.Interactive.ButtonReply.Id, out _, out var tapped) ? tapped : message.Interactive.ButtonReply.Label!, message.Id);
            else if (message.Type == "interactive" && message.From is not null && message.Interactive?.ListReply?.Id is not null)
                yield return (message.From, PromptTapId.TryDecode(message.Interactive.ListReply.Id, out _, out var row) ? row : message.Interactive.ListReply.Id, message.Id);
        }
    }

    /// <summary>Submitted WhatsApp Flow forms: the JSON payload the form's "complete" action produced.</summary>
    public IEnumerable<(string From, string ResponseJson, string? MessageId)> ExtractFlowSubmissions()
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
        {
            if (message.Type == "interactive" && message.From is not null && message.Interactive?.FlowReply?.ResponseJson is not null)
                yield return (message.From, message.Interactive.FlowReply.ResponseJson, message.Id);
        }
    }

    /// <summary>Screenshots (Instagram/TikTok order DMs, payment receipts) — read with AI vision.</summary>
    public IEnumerable<(string From, string MediaId, string? Caption, string? MessageId)> ExtractImageMessages()
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
        {
            if (message.Type == "image" && message.From is not null && message.Image?.Id is not null)
                yield return (message.From, message.Image.Id, message.Image.Caption, message.Id);
        }
    }

    /// <summary>Voice notes (and other audio) — transcribed and handled like typed text.</summary>
    public IEnumerable<(string From, string MediaId, string? MessageId)> ExtractAudioMessages()
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
        {
            if (message.Type == "audio" && message.From is not null && message.Audio?.Id is not null)
                yield return (message.From, message.Audio.Id, message.Id);
        }
    }

    /// <summary>True when the message is a tapped reply button or list row, not typed text.</summary>
    public bool IsTap(string messageId) =>
        Entries.SelectMany(e => e.Changes).SelectMany(c => c.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
            .Any(m => m.Id == messageId && m.Type == "interactive" && (m.Interactive?.ButtonReply ?? (object?)m.Interactive?.ListReply) is not null);

    /// <summary>For a tap on a scoped button or list row: the id of the prompt it belongs to; null for anything else.</summary>
    public string? TapPromptIdOf(string messageId)
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
            if (message.Id == messageId && message.Type == "interactive"
                && PromptTapId.TryDecode(message.Interactive?.ButtonReply?.Id ?? message.Interactive?.ListReply?.Id, out var promptId, out _))
                return promptId;
        return null;
    }

    /// <summary>The id of the earlier message this message replies to (WhatsApp "Reply"), or null.</summary>
    public string? ReplyToIdOf(string messageId)
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
            if (message.Id == messageId) return message.Context?.Id;
        return null;
    }

    /// <summary>Files (an .xlsx to import customers/products from an old system).</summary>
    public IEnumerable<(string From, string MediaId, string? FileName, string? MimeType, string? MessageId)> ExtractDocumentMessages()
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
        {
            if (message.Type == "document" && message.From is not null && message.Document?.Id is not null)
                yield return (message.From, message.Document.Id, message.Document.FileName, message.Document.MimeType, message.Id);
        }
    }

    private static readonly HashSet<string> UnsupportedMediaTypes = new() { "video", "sticker", "location", "contacts" };

    /// <summary>Voice notes, screenshots and other media the bot can't read yet — the seller still deserves a reply.</summary>
    public IEnumerable<(string From, string Type, string? MessageId)> ExtractUnsupportedMessages()
    {
        foreach (var entry in Entries)
        foreach (var change in entry.Changes)
        foreach (var message in change.Value?.Messages ?? Enumerable.Empty<InboundMessage>())
        {
            if (message.From is not null && message.Type is not null && UnsupportedMediaTypes.Contains(message.Type))
                yield return (message.From, message.Type, message.Id);
        }
    }
}

public static class WhatsAppSignatureValidator
{
    /// <summary>Verifies the X-Hub-Signature-256 header Meta sends with every webhook POST.</summary>
    public static bool IsValid(string appSecret, byte[] requestBody, string? signatureHeader)
    {
        if (string.IsNullOrEmpty(appSecret)) return true; // not configured — skip (dev-only)
        if (string.IsNullOrEmpty(signatureHeader) || !signatureHeader.StartsWith("sha256=")) return false;

        var expectedHex = signatureHeader["sha256=".Length..];
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(appSecret));
        var computed = hmac.ComputeHash(requestBody);
        var computedHex = Convert.ToHexString(computed).ToLowerInvariant();

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(computedHex), Encoding.UTF8.GetBytes(expectedHex));
    }

    /// <summary>
    /// Whether a webhook POST may be handled. The unsigned local dev loop (no AppSecret) is allowed only in Development;
    /// anywhere else a missing secret refuses every call instead of accepting unsigned posts.
    /// </summary>
    public static bool IsAllowed(string appSecret, bool isDevelopment, byte[] requestBody, string? signatureHeader) =>
        string.IsNullOrEmpty(appSecret) ? isDevelopment : IsValid(appSecret, requestBody, signatureHeader);
}
