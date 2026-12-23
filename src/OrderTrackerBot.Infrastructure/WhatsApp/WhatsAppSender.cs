using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Abstractions;

namespace OrderTrackerBot.Infrastructure.WhatsApp;

/// <summary>Sends outbound messages via the Meta WhatsApp Cloud API.</summary>
public class WhatsAppSender : IWhatsAppSender
{
    private readonly HttpClient _httpClient;
    private readonly WhatsAppOptions _options;
    private readonly IOptionsMonitor<WhatsAppTemplatesOptions> _templates;
    private readonly ILogger<WhatsAppSender> _logger;
    private readonly IIssueReporter _issues;
    // Non-production hosts prefix every seller-facing text so a test chat is never mistaken for a live one. Null in Production.
    private readonly string? _outboundTag;

    public WhatsAppSender(HttpClient httpClient, IOptions<WhatsAppOptions> options, IOptionsMonitor<WhatsAppTemplatesOptions> templates, ILogger<WhatsAppSender> logger, IIssueReporter issues, IHostEnvironment environment)
    {
        _issues = issues;
        _httpClient = httpClient;
        _options = options.Value;
        _templates = templates;
        _logger = logger;
        _outboundTag = environment.IsProduction() ? null : environment.IsStaging() ? "[STG] " : "[DEV] ";
    }

    private string Tagged(string text) => _outboundTag is null ? text : _outboundTag + text;

    /// <summary>WhatsApp's limits: a text message holds 4096 characters, an interactive body 1024 (and neither may be empty).</summary>
    internal const int MaxTextLength = 4096, MaxInteractiveBodyLength = 1024;

    public async Task SendTextMessageAsync(string toPhoneNumber, string text, CancellationToken cancellationToken = default)
    {
        // An empty text is refused by Meta; an over-long one is sent in several messages instead of being lost.
        // The tag goes on the first part only, so the length limit still applies to the tagged text.
        foreach (var part in SplitForText(Tagged(text ?? "")))
            await PostAsync(toPhoneNumber, part, new SendMessageRequest
            {
                To = toPhoneNumber,
                Text = new SendMessageText { Body = part }
            }, cancellationToken);
    }

    /// <summary>Cuts a long text into parts of at most <see cref="MaxTextLength"/>, at a line break (or space) when there is one; nothing is dropped.</summary>
    internal static IReadOnlyList<string> SplitForText(string? text)
    {
        var rest = (text ?? "").Trim();
        var parts = new List<string>();
        while (rest.Length > MaxTextLength)
        {
            var cut = rest.LastIndexOf('\n', MaxTextLength - 1, MaxTextLength);
            if (cut < MaxTextLength / 2) cut = rest.LastIndexOf(' ', MaxTextLength - 1, MaxTextLength);
            if (cut < MaxTextLength / 2) cut = MaxTextLength;
            parts.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0) parts.Add(rest);
        return parts;
    }

    private static bool FitsInteractive(string? body) => !string.IsNullOrWhiteSpace(body) && body.Length <= MaxInteractiveBodyLength;

    // Interactive messages fall back to plain text on failure so the seller is never left without a reply.
    public async Task SendButtonsMessageAsync(string toPhoneNumber, string bodyText, IReadOnlyList<string> buttonLabels, CancellationToken cancellationToken = default)
    {
        bodyText = Tagged(bodyText ?? "");
        // A body Meta would refuse (empty, over 1024) goes out as a plain message with the options listed, without a failed call first.
        if (!FitsInteractive(bodyText))
        {
            await SendTextMessageAsync(toPhoneNumber, string.IsNullOrWhiteSpace(bodyText) ? string.Join(" / ", buttonLabels) : $"{bodyText}\n\n{string.Join(" / ", buttonLabels)}", cancellationToken);
            return;
        }

        var titles = TapIcons.DecorateButtons(buttonLabels);
        // A label that would be cut on a button ("Order #1 - Muhammad…") goes out as a list instead: its rows have room for the whole wording below the title.
        if (titles.Take(3).Any(t => t.Length > MaxButtonTitle || t.Contains('…')))
        {
            var rows = buttonLabels.Take(3).Select(label => new ListRow
            {
                Id = label,
                Title = TapIcons.Decorate(TapIcons.Shorten(label, MaxRowTitle), MaxRowTitle),
                Description = label.Length > MaxRowTitle ? TapIcons.Shorten(label, MaxRowDescription) : null
            }).ToList();
            if (!await PostListAsync(toPhoneNumber, bodyText, "Chunein 👇", new List<ListSection> { new() { Title = "Options", Rows = rows } }, cancellationToken))
                await SendTextMessageAsync(toPhoneNumber, $"{bodyText}\n\n{string.Join(" / ", buttonLabels)}", cancellationToken);
            return;
        }

        var scope = PromptScope.Current is { } current && current.AppliesTo(toPhoneNumber) ? current : null;
        var ok = await PostAsync(toPhoneNumber, bodyText, new SendInteractiveRequest
        {
            To = toPhoneNumber,
            Interactive = new InteractiveBody
            {
                Body = new InteractiveText { Text = bodyText },
                Action = new InteractiveAction
                {
                    Buttons = buttonLabels.Take(3).Select((label, i) => new InteractiveButton
                    {
                        Reply = new InteractiveReply
                        {
                            // The id carries what the tap means: the whole label, whatever the title shows of it.
                            Id = scope is not null ? PromptTapId.Encode(scope.Id, label, PromptTapId.MaxButtonIdLength)
                                : titles[i] == label && label.Length <= MaxButtonTitle ? $"btn_{i + 1}" : TapIcons.LabelIdPrefix + label,
                            Title = titles[i]
                        }
                    }).ToList()
                }
            }
        }, cancellationToken);

        if (!ok)
            await SendTextMessageAsync(toPhoneNumber, $"{bodyText}\n\n{string.Join(" / ", buttonLabels)}", cancellationToken);
    }

    /// <summary>WhatsApp refuses a longer reply-button title.</summary>
    private const int MaxButtonTitle = 20;
    private const int MaxRowTitle = 24;
    private const int MaxRowDescription = 72;

    public async Task SendListMessageAsync(string toPhoneNumber, string bodyText, string buttonLabel, IReadOnlyList<MenuSection> sections, CancellationToken cancellationToken = default)
    {
        bodyText = Tagged(bodyText ?? "");
        if (!FitsInteractive(bodyText))
        {
            await SendTextMessageAsync(toPhoneNumber, string.IsNullOrWhiteSpace(bodyText) ? buttonLabel : bodyText, cancellationToken);
            return;
        }

        var ok = await PostListAsync(toPhoneNumber, bodyText, buttonLabel, sections.Select(s => new ListSection
        {
            Title = s.Title.Length > 24 ? s.Title[..24] : s.Title,
            Rows = s.Rows.Select(r => new ListRow { Id = r.Id, Title = TapIcons.Decorate(r.Title.Length > 24 ? r.Title[..24] : r.Title, 24) }).ToList()
        }).ToList(), cancellationToken);

        if (!ok)
            await SendTextMessageAsync(toPhoneNumber, bodyText, cancellationToken);
    }

    private Task<bool> PostListAsync(string toPhoneNumber, string bodyText, string buttonLabel, List<ListSection> sections, CancellationToken cancellationToken)
    {
        // The row id carries which question it belongs to, so a tap on an old list is recognised.
        if (PromptScope.Current is { } scope && scope.AppliesTo(toPhoneNumber))
            foreach (var row in sections.SelectMany(s => s.Rows)) row.Id = PromptTapId.Encode(scope.Id, row.Id, PromptTapId.MaxRowIdLength);
        return PostAsync(toPhoneNumber, bodyText, new SendListRequest
        {
            To = toPhoneNumber,
            Interactive = new ListBody
            {
                Body = new InteractiveText { Text = bodyText },
                Action = new ListAction { Button = TapIcons.Decorate(buttonLabel, 20), Sections = sections }
            }
        }, cancellationToken);
    }

    public Task<bool> SendFlowMessageAsync(string toPhoneNumber, string flowKind, string bodyText, string ctaLabel, CancellationToken cancellationToken = default)
    {
        var (flowId, firstScreen) = flowKind switch
        {
            "product" => (_options.ProductFlowId, "PRODUCT_FORM"),
            "customer" => (_options.CustomerFlowId, "CUSTOMER_FORM"),
            "order" => (_options.OrderFlowId, "ORDER_FORM"),
            _ => ("", "")
        };
        bodyText = Tagged(bodyText ?? "");
        if (string.IsNullOrWhiteSpace(flowId) || string.IsNullOrWhiteSpace(_options.AccessToken) || !FitsInteractive(bodyText))
            return Task.FromResult(false);

        return PostAsync(toPhoneNumber, bodyText, new SendFlowRequest
        {
            To = toPhoneNumber,
            Interactive = new FlowBody
            {
                Body = new InteractiveText { Text = bodyText },
                Action = new FlowAction
                {
                    Parameters = new FlowParameters
                    {
                        FlowToken = flowKind,
                        FlowId = flowId,
                        Mode = _options.FlowDraftMode ? "draft" : null,
                        FlowCta = ctaLabel.Length > 30 ? ctaLabel[..30] : ctaLabel,
                        FlowActionPayload = new FlowActionPayload { Screen = firstScreen }
                    }
                }
            }
        }, cancellationToken);
    }

    public Task<bool> SendTemplateMessageAsync(string toPhoneNumber, IReadOnlyList<string> bodyParameters, string templateKey = WhatsAppTemplateKeys.Broadcast, CancellationToken cancellationToken = default)
    {
        // The template's Body in whatsapp-templates.json lists its {{n}} placeholders; bodyParameters fill them in order.
        if (!_templates.CurrentValue.TryGetValue(templateKey, out var template)
            || string.IsNullOrWhiteSpace(template.Name) || string.IsNullOrWhiteSpace(_options.AccessToken))
            return Task.FromResult(false);

        // Template text is fixed by Meta, so the tag goes into the first placeholder (the seller sees it there).
        if (_outboundTag is not null && bodyParameters.Count > 0)
            bodyParameters = new[] { Tagged(bodyParameters[0]) }.Concat(bodyParameters.Skip(1)).ToList();

        return PostAsync(toPhoneNumber, $"[template {template.Name}] {string.Join(" | ", bodyParameters)}", new
        {
            messaging_product = "whatsapp",
            to = toPhoneNumber,
            type = "template",
            template = new
            {
                name = template.Name,
                language = new { code = template.Language },
                components = new[]
                {
                    new { type = "body", parameters = bodyParameters.Select(p => new { type = "text", text = p }).ToArray() }
                }
            }
        }, cancellationToken);
    }

    public async Task<bool> SendDocumentAsync(string toPhoneNumber, byte[] content, string fileName, string mimeType, string? caption, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.AccessToken))
        {
            _logger.LogWarning("WhatsApp access token not configured — skipping document {File} to {Phone}", fileName, toPhoneNumber);
            return true;
        }

        string? mediaId;
        try
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent("whatsapp"), "messaging_product" },
                { new StringContent(mimeType), "type" }
            };
            var file = new ByteArrayContent(content);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mimeType);
            form.Add(file, "file", fileName);

            using var upload = new HttpRequestMessage(HttpMethod.Post, $"{_options.GraphApiBaseUrl.TrimEnd('/')}/{_options.PhoneNumberId}/media") { Content = form };
            upload.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.AccessToken);
            var response = await _httpClient.SendAsync(upload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("WhatsApp media upload failed ({Status}) for {Phone}: {Body}", response.StatusCode, toPhoneNumber, body);
                var tokenRejected = response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
                await _issues.ReportAsync(tokenRejected ? IssueCodes.WhatsAppTokenRejected : IssueCodes.WhatsAppSendRejected,
                    toPhoneNumber, $"media upload HTTP {(int)response.StatusCode}: {body}", null, cancellationToken);
                return false;
            }
            mediaId = System.Text.Json.Nodes.JsonNode.Parse(body)?["id"]?.GetValue<string>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WhatsApp media upload threw for {Phone}", toPhoneNumber);
            await _issues.ReportAsync(IssueCodes.WhatsAppSendThrew, toPhoneNumber, "media upload", ex, cancellationToken);
            return false;
        }
        if (string.IsNullOrEmpty(mediaId)) return false;

        return await PostAsync(toPhoneNumber, $"[document {fileName}] {caption}", new
        {
            messaging_product = "whatsapp",
            to = toPhoneNumber,
            type = "document",
            document = new { id = mediaId, filename = fileName, caption }
        }, cancellationToken);
    }

    public async Task<bool> SendVoiceNoteAsync(string toPhoneNumber, byte[] audio, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.AccessToken))
        {
            _logger.LogWarning("WhatsApp access token not configured — skipping voice note to {Phone}", toPhoneNumber);
            return true;
        }

        string? mediaId;
        try
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent("whatsapp"), "messaging_product" },
                { new StringContent("audio/ogg"), "type" }
            };
            var file = new ByteArrayContent(audio);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/ogg");
            form.Add(file, "file", "reply.ogg");

            using var upload = new HttpRequestMessage(HttpMethod.Post, $"{_options.GraphApiBaseUrl.TrimEnd('/')}/{_options.PhoneNumberId}/media") { Content = form };
            upload.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.AccessToken);
            var response = await _httpClient.SendAsync(upload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("WhatsApp voice note upload failed ({Status}) for {Phone}: {Body}", response.StatusCode, toPhoneNumber, body);
                return false;
            }
            mediaId = System.Text.Json.Nodes.JsonNode.Parse(body)?["id"]?.GetValue<string>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WhatsApp voice note upload threw for {Phone}", toPhoneNumber);
            return false;
        }
        if (string.IsNullOrEmpty(mediaId)) return false;

        return await PostAsync(toPhoneNumber, "[voice note]", new
        {
            messaging_product = "whatsapp",
            to = toPhoneNumber,
            type = "audio",
            audio = new { id = mediaId }
        }, cancellationToken);
    }

    public async Task SendTypingIndicatorAsync(string inboundMessageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.AccessToken) || string.IsNullOrEmpty(inboundMessageId)) return;
        try
        {
            var url = $"{_options.GraphApiBaseUrl.TrimEnd('/')}/{_options.PhoneNumberId}/messages";
            var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(new
                {
                    messaging_product = "whatsapp",
                    status = "read",
                    message_id = inboundMessageId,
                    typing_indicator = new { type = "text" }
                })
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.AccessToken);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                _logger.LogInformation("WhatsApp typing indicator not shown ({Status}).", (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "WhatsApp typing indicator failed; the voice note continues.");
        }
    }

    /// <summary>
    /// Waits before a message refused by a rate limit is sent again. Meta takes about one message per 6 seconds to the same phone once a burst is used up.
    /// Kept short: the seller's later messages (and the others in the same worker lane) wait meanwhile.
    /// </summary>
    internal static TimeSpan[] RateLimitDelays = { TimeSpan.FromSeconds(6.5), TimeSpan.FromSeconds(13) };

    // One message at a time per phone, so a message waiting for its retry is not overtaken by a later one (a scheduled report, say). Shared: the sender is transient.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> RecipientLocks = new();

    /// <summary>Sends one message, again after a rate limit. Body is null when Meta took it, else its last refusal.</summary>
    private async Task<(System.Net.HttpStatusCode Status, string? Body)> PostInOrderAsync(string url, string toPhoneNumber, object payload, CancellationToken cancellationToken)
    {
        var turn = RecipientLocks.GetOrAdd(toPhoneNumber, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload, payload.GetType()) };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.AccessToken);
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode) return (response.StatusCode, null);

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (attempt >= RateLimitDelays.Length || response.StatusCode != System.Net.HttpStatusCode.TooManyRequests && !IsRateLimited(body))
                    return (response.StatusCode, body);

                // Up to 10% on top, so sellers held up together do not all try again at the same moment.
                var wait = RateLimitDelays[attempt] * (1 + Random.Shared.NextDouble() * 0.1);
                _logger.LogWarning("WhatsApp rate limit for {Phone}; trying again in {Seconds:0.0} s", toPhoneNumber, wait.TotalSeconds);
                await Task.Delay(wait, cancellationToken);
            }
        }
        finally { turn.Release(); }
    }

    /// <summary>131056 = too many messages to this phone, 130429 = too many from this business number. Meta did not send the message, so sending it again makes no copy.</summary>
    private static bool IsRateLimited(string body)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(body)?["error"]?["code"]?.GetValue<int>() is 131056 or 130429;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private async Task<bool> PostAsync(string toPhoneNumber, string logText, object payload, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.AccessToken))
        {
            _logger.LogWarning("WhatsApp access token not configured — skipping send to {Phone}: {Text}", toPhoneNumber, logText);
            return true;
        }

        var url = $"{_options.GraphApiBaseUrl.TrimEnd('/')}/{_options.PhoneNumberId}/messages";
        try
        {
            var (status, body) = await PostInOrderAsync(url, toPhoneNumber, payload, cancellationToken);
            if (body is null) return true;

            // Reported after the recipient's lock is released: an alert may itself be a WhatsApp message.
            _logger.LogError("WhatsApp send failed ({Status}) to {Phone}: {Body}", status, toPhoneNumber, body);
            var tokenRejected = status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
            await _issues.ReportAsync(tokenRejected ? IssueCodes.WhatsAppTokenRejected : IssueCodes.WhatsAppSendRejected,
                toPhoneNumber, $"HTTP {(int)status}: {body}", null, cancellationToken);
            return false;
        }
        catch (Exception ex)
        {
            // Never let an outbound send failure (network blip, WhatsApp API outage) blow up the
            // caller — the inbound message must still get processed and the conversation state saved.
            _logger.LogError(ex, "WhatsApp send threw while sending to {Phone}", toPhoneNumber);
            await _issues.ReportAsync(IssueCodes.WhatsAppSendThrew, toPhoneNumber, null, ex, cancellationToken);
            return false;
        }
    }

    private class SendMessageRequest
    {
        [JsonPropertyName("messaging_product")] public string MessagingProduct { get; set; } = "whatsapp";
        [JsonPropertyName("to")] public required string To { get; set; }
        [JsonPropertyName("type")] public string Type { get; set; } = "text";
        [JsonPropertyName("text")] public required SendMessageText Text { get; set; }
    }

    private class SendMessageText
    {
        [JsonPropertyName("body")] public required string Body { get; set; }
    }

    private class SendInteractiveRequest
    {
        [JsonPropertyName("messaging_product")] public string MessagingProduct { get; set; } = "whatsapp";
        [JsonPropertyName("to")] public required string To { get; set; }
        [JsonPropertyName("type")] public string Type { get; set; } = "interactive";
        [JsonPropertyName("interactive")] public required InteractiveBody Interactive { get; set; }
    }

    private class SendListRequest
    {
        [JsonPropertyName("messaging_product")] public string MessagingProduct { get; set; } = "whatsapp";
        [JsonPropertyName("to")] public required string To { get; set; }
        [JsonPropertyName("type")] public string Type { get; set; } = "interactive";
        [JsonPropertyName("interactive")] public required ListBody Interactive { get; set; }
    }

    private class ListBody
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "list";
        [JsonPropertyName("body")] public required InteractiveText Body { get; set; }
        [JsonPropertyName("action")] public required ListAction Action { get; set; }
    }

    private class ListAction
    {
        [JsonPropertyName("button")] public required string Button { get; set; }
        [JsonPropertyName("sections")] public required List<ListSection> Sections { get; set; }
    }

    private class ListSection
    {
        [JsonPropertyName("title")] public required string Title { get; set; }
        [JsonPropertyName("rows")] public required List<ListRow> Rows { get; set; }
    }

    private class ListRow
    {
        [JsonPropertyName("id")] public required string Id { get; set; }
        [JsonPropertyName("title")] public required string Title { get; set; }
        [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Description { get; set; }
    }

    private class SendFlowRequest
    {
        [JsonPropertyName("messaging_product")] public string MessagingProduct { get; set; } = "whatsapp";
        [JsonPropertyName("to")] public required string To { get; set; }
        [JsonPropertyName("type")] public string Type { get; set; } = "interactive";
        [JsonPropertyName("interactive")] public required FlowBody Interactive { get; set; }
    }

    private class FlowBody
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "flow";
        [JsonPropertyName("body")] public required InteractiveText Body { get; set; }
        [JsonPropertyName("action")] public required FlowAction Action { get; set; }
    }

    private class FlowAction
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "flow";
        [JsonPropertyName("parameters")] public required FlowParameters Parameters { get; set; }
    }

    private class FlowParameters
    {
        [JsonPropertyName("flow_message_version")] public string FlowMessageVersion { get; set; } = "3";
        [JsonPropertyName("flow_token")] public required string FlowToken { get; set; }
        [JsonPropertyName("flow_id")] public required string FlowId { get; set; }
        [JsonPropertyName("mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Mode { get; set; }
        [JsonPropertyName("flow_cta")] public required string FlowCta { get; set; }
        [JsonPropertyName("flow_action")] public string FlowAction { get; set; } = "navigate";
        [JsonPropertyName("flow_action_payload")] public required FlowActionPayload FlowActionPayload { get; set; }
    }

    private class FlowActionPayload
    {
        [JsonPropertyName("screen")] public required string Screen { get; set; }
    }

    private class InteractiveText
    {
        [JsonPropertyName("text")] public required string Text { get; set; }
    }

    private class InteractiveBody
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "button";
        [JsonPropertyName("body")] public required InteractiveText Body { get; set; }
        [JsonPropertyName("action")] public required InteractiveAction Action { get; set; }
    }

    private class InteractiveAction
    {
        [JsonPropertyName("buttons")] public required List<InteractiveButton> Buttons { get; set; }
    }

    private class InteractiveButton
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "reply";
        [JsonPropertyName("reply")] public required InteractiveReply Reply { get; set; }
    }

    private class InteractiveReply
    {
        [JsonPropertyName("id")] public required string Id { get; set; }
        [JsonPropertyName("title")] public required string Title { get; set; }
    }
}
