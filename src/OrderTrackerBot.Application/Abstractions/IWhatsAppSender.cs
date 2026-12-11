namespace OrderTrackerBot.Application.Abstractions;

/// <summary>A tappable list row. <paramref name="Id"/> is sent back as the seller's message text, so use a valid typed command.</summary>
public sealed record MenuRow(string Id, string Title);

public sealed record MenuSection(string Title, IReadOnlyList<MenuRow> Rows);

/// <summary>Ids of the Meta-approved templates in <c>whatsapp-templates.json</c>.</summary>
public static class WhatsAppTemplateKeys
{
    public const string Broadcast = "broadcast";
    public const string Weekly = "weekly";
}

public interface IWhatsAppSender
{
    /// <summary>Sends a list message (max 10 rows total); the tapped row's Id arrives as a normal text message.</summary>
    Task SendListMessageAsync(string toPhoneNumber, string bodyText, string buttonLabel, IReadOnlyList<MenuSection> sections, CancellationToken cancellationToken = default);

    Task SendTextMessageAsync(string toPhoneNumber, string text, CancellationToken cancellationToken = default);

    /// <summary>
    /// Shows the "typing…" bubble to the seller while their voice note is being read. Best effort: never throws, and senders that
    /// cannot show it (or wrappers that do not forward it) simply do nothing.
    /// </summary>
    Task SendTypingIndicatorAsync(string inboundMessageId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Opens a WhatsApp Flow (in-chat form). <paramref name="flowKind"/> is "product", "customer" or "order" and comes back
    /// as the flow_token on submit. Returns false when that form's Flow id isn't configured or Meta rejected it.
    /// </summary>
    Task<bool> SendFlowMessageAsync(string toPhoneNumber, string flowKind, string bodyText, string ctaLabel, CancellationToken cancellationToken = default);

    /// <summary>Sends up to 3 quick-reply buttons; a tapped button arrives as a normal text message with the button's label.</summary>
    Task SendButtonsMessageAsync(string toPhoneNumber, string bodyText, IReadOnlyList<string> buttonLabels, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a Meta-approved template (the only way to message a seller or customer outside the 24h window).
    /// <paramref name="templateKey"/> picks the entry in whatsapp-templates.json. Returns false when that template is not configured or Meta rejected it.
    /// </summary>
    Task<bool> SendTemplateMessageAsync(string toPhoneNumber, IReadOnlyList<string> bodyParameters, string templateKey = WhatsAppTemplateKeys.Broadcast, CancellationToken cancellationToken = default);

    /// <summary>Uploads and sends a file (e.g. a PDF receipt) as a WhatsApp document. Returns false when Meta rejected it.</summary>
    Task<bool> SendDocumentAsync(string toPhoneNumber, byte[] content, string fileName, string mimeType, string? caption, CancellationToken cancellationToken = default);

    /// <summary>Uploads Ogg/Opus audio and sends it as a voice note the seller can play. False when Meta rejected it; a sender that cannot do it keeps this default.</summary>
    Task<bool> SendVoiceNoteAsync(string toPhoneNumber, byte[] audio, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>Downloads media (screenshots) a seller sent, by the media id in the webhook.</summary>
public interface IWhatsAppMediaClient
{
    /// <summary>Returns null when media download isn't configured or failed.</summary>
    Task<(byte[] Bytes, string MimeType)?> DownloadAsync(string mediaId, CancellationToken cancellationToken = default);
}

/// <summary>Speech-to-text for seller voice notes.</summary>
public interface IAudioTranscriber
{
    /// <summary>False when no transcription service is configured (voice notes then get the "send text" reply).</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Returns null when transcription failed or produced no text. <paramref name="vocabulary"/> (the seller's customer, product and shop names)
    /// is passed to the speech model as a hint so names are heard correctly; null/empty = no hint.
    /// </summary>
    Task<string?> TranscribeAsync(byte[] audio, string mimeType, IReadOnlyList<string>? vocabulary, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same audio read by a second speech model, asked only when the first transcript holds a number word that cannot be read.
    /// Null when no second model is configured or it failed; the first transcript is then used as before.
    /// </summary>
    Task<string?> TranscribeSecondOpinionAsync(byte[] audio, string mimeType, IReadOnlyList<string>? vocabulary, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}
