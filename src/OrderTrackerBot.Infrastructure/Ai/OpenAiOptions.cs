namespace OrderTrackerBot.Infrastructure.Ai;

public enum OpenAiKeyState { Configured, Missing, Placeholder }

public class OpenAiOptions
{
    public const string SectionName = "OpenAi";

    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = "";

    private static readonly System.Text.RegularExpressions.Regex PlaceholderKey = new(
        @"your|change[-_ ]?me|placeholder|example|dummy|<|>|\.\.\.|\*{3}|x{4,}|\$\{", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Whether <see cref="ApiKey"/> looks like a real key: set, and not a template value. OpenAI's own keys start with "sk-"; another BaseUrl may use any form.</summary>
    public OpenAiKeyState KeyState
    {
        get
        {
            var key = ApiKey?.Trim() ?? "";
            if (key.Length == 0) return OpenAiKeyState.Missing;
            var openAi = BaseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase);
            return PlaceholderKey.IsMatch(key) || openAi && (!key.StartsWith("sk-", StringComparison.Ordinal) || key.Length < 20)
                ? OpenAiKeyState.Placeholder : OpenAiKeyState.Configured;
        }
    }
    /// <summary>Cheap, fast model is enough — this is the whole per-message cost driver (see spec's ~$1-2/month target).</summary>
    public string Model { get; set; } = "gpt-5.4-mini";
    /// <summary>Stronger model for understanding a voice transcript in context (Urdu meaning, not sounds); one call per voice note.</summary>
    public string VoiceModel { get; set; } = "gpt-5.4-mini";

    /// <summary>Model for reading a menu / price list photo: names in Urdu script need a model that reads them well (gpt-4o-mini garbled them).</summary>
    public string ProductReadModel { get; set; } = "gpt-5.4-mini";
    /// <summary>Embedding model for matching a new sentence to taught phrases by meaning (Features:SemanticLearning).</summary>
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";
    /// <summary>Faster model for SHORT voice transcripts (a yes / no / number / simple command, up to <see cref="VoiceFastMaxWords"/> words); empty = always <see cref="VoiceModel"/>.</summary>
    public string VoiceFastModel { get; set; } = "gpt-5.4-mini";
    public int VoiceFastMaxWords { get; set; } = 8;
    /// <summary>Text-to-speech model for spoken replies (Features:SpokenReplies). Empty = spoken replies unavailable. OpenAI shuts gpt-4o-mini-tts and tts-1 down on 2027-01-06 with no drop-in model for this endpoint.</summary>
    public string SpeechModel { get; set; } = "";
    /// <summary>Voice used for spoken replies.</summary>
    public string SpeechVoice { get; set; } = "alloy";
    /// <summary>Speech-to-text model for voice notes. whisper-1 / gpt-4o-transcribe are being shut down on 2027-02-26; gpt-transcribe replaces them.</summary>
    public string TranscriptionModel { get; set; } = "gpt-transcribe";
    /// <summary>
    /// A different speech model asked once for a second transcript when the first one has a number word the bot cannot read. Empty = off (no extra cost).
    /// Set it to another model than <see cref="TranscriptionModel"/>, e.g. whisper-1 until it is shut down.
    /// </summary>
    public string TranscriptionSecondModel { get; set; } = "";
    /// <summary>
    /// Asked once, with the language fixed to Urdu, when a transcript comes back in Hindi (Devanagari) letters: gpt-transcribe does that for some Urdu
    /// notes whatever hints it gets, and neither the seller nor the amount check can read it. Empty = off. gpt-4o-transcribe is shut down on 2027-02-26.
    /// </summary>
    public string TranscriptionUrduModel { get; set; } = "";
    /// <summary>ISO 639 language hints sent to gpt-transcribe (the seller speaks Urdu mixed with English). Ignored by whisper-1.</summary>
    public List<string> TranscriptionLanguages { get; set; } = new() { "ur", "en" };
    /// <summary>Style hint for transcription: the language mix and formats sellers use (names, quantities, phone digits).</summary>
    /// <summary>
    /// USD per 1M tokens, by model name, for the estimated cost in AiCallLogs. A model without a rate is logged with tokens but no cost.
    /// Estimates for the report, not billed amounts: check them against the provider's price page.
    /// </summary>
    public Dictionary<string, AiTokenRate> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Estimated USD all sellers together may spend on AI in a rolling hour / 24 hours. At the cap no further call is made until older
    /// spend ages out (typed commands keep working). 0 = no cap. See <see cref="AiSpendGuard"/>.
    /// </summary>
    public decimal ShopUsdPerHour { get; set; }
    public decimal ShopUsdPerDay { get; set; }
    /// <summary>What a successful call counts toward the shop caps when it cannot be priced (no usage reported, or a model without a rate).</summary>
    public decimal UnpricedCallUsd { get; set; } = 0.015m;

    public string TranscriptionPrompt { get; set; } =
        "Pakistani seller order bot. Roman Urdu aur English. Ayesha, 2 lawn suit, 03001234567, Gulberg Lahore, delivery 250, advance 500. mark 3 shipped. orders today.";
}

/// <summary>USD per 1M input and per 1M output tokens for one model.</summary>
public class AiTokenRate
{
    public decimal InputPerMillion { get; set; }
    public decimal OutputPerMillion { get; set; }
    /// <summary>USD per 1M input tokens OpenAI served from its prompt cache (part of the input count). Null = charged like other input.</summary>
    public decimal? CachedInputPerMillion { get; set; }
    /// <summary>USD per minute of audio, for speech models billed by duration (gpt-transcribe). 0 = not billed by duration.</summary>
    public decimal AudioUsdPerMinute { get; set; }
}
