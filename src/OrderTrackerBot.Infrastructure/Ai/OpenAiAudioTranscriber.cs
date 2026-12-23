using OrderTrackerBot.Application.Conversation;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Abstractions;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>
/// OpenAI audio transcription for seller voice notes (ported from PR #9). Returns null on any failure so the seller gets
/// the "send it as text" reply. The prompt nudges the model towards the seller's register (Roman Urdu/English, digits for phones).
/// </summary>
public class OpenAiAudioTranscriber : IAudioTranscriber
{
    private readonly HttpClient _httpClient;
    private readonly OpenAiOptions _options;
    private readonly ILogger<OpenAiAudioTranscriber> _logger;

    public OpenAiAudioTranscriber(HttpClient httpClient, IOptions<OpenAiOptions> options, ILogger<OpenAiAudioTranscriber> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.ApiKey);

    // The speech model reads at most ~224 tokens of prompt; the style hint comes first, names fill what is left.
    private const int MaxPromptChars = 600;

    /// <summary>
    /// Commerce words a seller says on almost every note, spelled in Roman Urdu and Urdu script so the model writes them the same way the
    /// bot reads them. They are a spelling hint only: nothing is decided from them.
    /// </summary>
    internal const string CommerceTerms =
        "Common terms: udhaar (ادھار), advance (ایڈوانس), baqi (باقی), cancel (کینسل), delivery (ڈیلیوری), rupay (روپے), paid (پیڈ), shipped (شپڈ).";

    /// <summary>The style hint, then the commerce terms, then as many seller names as fit (the names are the part that varies per seller).</summary>
    internal static string BuildPrompt(string stylePrompt, IReadOnlyList<string>? vocabulary)
    {
        var prompt = WithCommerceTerms(stylePrompt);
        if (vocabulary is null || vocabulary.Count == 0) return prompt;

        var names = new List<string>();
        var length = prompt.Length + " Names: ".Length;
        foreach (var name in vocabulary.Select(v => v?.Trim()).Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (length + name!.Length + 2 > MaxPromptChars) break;
            names.Add(name);
            length += name.Length + 2;
        }
        return names.Count == 0 ? prompt : $"{prompt} Names: {string.Join(", ", names)}.";
    }

    /// <summary>The style hint with the commerce terms appended once (not twice if the configured hint already has them).</summary>
    internal static string WithCommerceTerms(string? stylePrompt)
    {
        var style = (stylePrompt ?? "").Trim();
        var text = style.Contains("udhaar", StringComparison.OrdinalIgnoreCase) ? style : $"{style} {CommerceTerms}".Trim();
        return AddShopTerms(text);
    }

    /// <summary>The seller's trade words (SellerIndustry.VoiceTerms), as many as fit under the prompt cap; cut at a comma, never mid-word.</summary>
    internal static string AddShopTerms(string text)
    {
        var terms = SellerIndustry.VoiceTerms;
        var room = MaxPromptChars - text.Length - 1;
        if (terms.Length == 0 || room <= 0) return text;
        if (terms.Length > room)
        {
            var cut = terms[..room];
            var comma = cut.LastIndexOf(',');
            if (comma <= 0) return text;
            terms = cut[..comma];
        }
        return $"{text} {terms}";
    }

    // gpt-transcribe / gpt-live-transcribe take the seller's names as separate keyword hints and the expected languages;
    // whisper-1 only has the free-text prompt.
    private static bool UsesHintsFor(string model) => model.Contains("transcribe", StringComparison.OrdinalIgnoreCase)
                              && model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase)
                              && !model.StartsWith("gpt-4o", StringComparison.OrdinalIgnoreCase);

    internal static int RetryDelayMs = 700;
    private const int MaxKeywords = 50;
    private const int MaxKeywordChars = 40;

    /// <summary>A name over the keyword limit is cut at its last word that fits (the first words are what gets spoken) instead of being dropped.</summary>
    internal static string? FitKeyword(string? name)
    {
        var text = name?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length <= MaxKeywordChars) return text;
        var cut = text[..MaxKeywordChars];
        var space = cut.LastIndexOf(' ');
        return (space > 0 ? cut[..space] : cut).Trim();
    }

    private MultipartFormDataContent BuildForm(string model, byte[] audio, string extension, IReadOnlyList<string>? vocabulary, bool withHints, string? onlyLanguage = null)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(model), "model" },
            { new ByteArrayContent(audio), "file", $"voice.{extension}" }
        };

        var hinted = UsesHintsFor(model) && withHints;
        var prompt = hinted ? WithCommerceTerms(_options.TranscriptionPrompt) : BuildPrompt(_options.TranscriptionPrompt, vocabulary);
        if (!string.IsNullOrWhiteSpace(prompt)) form.Add(new StringContent(prompt), "prompt");

        if (onlyLanguage is not null) form.Add(new StringContent(onlyLanguage), "language");
        if (hinted)
        {
            foreach (var keyword in (vocabulary ?? Array.Empty<string>()).Select(v => FitKeyword(v)).Where(v => !string.IsNullOrEmpty(v))
                         .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxKeywords))
                form.Add(new StringContent(keyword!), "keywords[]");
            foreach (var language in _options.TranscriptionLanguages.Where(l => !string.IsNullOrWhiteSpace(l)))
                form.Add(new StringContent(language.Trim()), "languages[]");
        }
        return form;
    }

    public Task<string?> TranscribeAsync(byte[] audio, string mimeType, IReadOnlyList<string>? vocabulary, CancellationToken cancellationToken = default) =>
        TranscribeWithAsync(_options.TranscriptionModel, audio, mimeType, vocabulary, cancellationToken);

    /// <summary>Null (no call made) unless <c>OpenAi:TranscriptionSecondModel</c> is set and differs from the first model.</summary>
    public Task<string?> TranscribeSecondOpinionAsync(byte[] audio, string mimeType, IReadOnlyList<string>? vocabulary, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(_options.TranscriptionSecondModel) || string.Equals(_options.TranscriptionSecondModel, _options.TranscriptionModel, StringComparison.OrdinalIgnoreCase)
            ? Task.FromResult<string?>(null)
            : TranscribeWithAsync(_options.TranscriptionSecondModel.Trim(), audio, mimeType, vocabulary, cancellationToken);

    private async Task<string?> TranscribeWithAsync(string model, byte[] audio, string mimeType, IReadOnlyList<string>? vocabulary, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            _logger.LogWarning("Voice note transcription skipped: OpenAi:ApiKey is not set, so every voice note gets the 'not understood' reply");
            return null;
        }

        try
        {
            // WhatsApp voice notes are "audio/ogg; codecs=opus"; OpenAI infers the format from the file extension.
            var extension = mimeType.Contains("ogg") ? "ogg" : mimeType.Contains("mpeg") ? "mp3" : mimeType.Contains("mp4") || mimeType.Contains("aac") ? "m4a" : "ogg";

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var response = await SendAsync(model, BuildForm(model, audio, extension, vocabulary, withHints: true), cancellationToken);
            _logger.LogInformation("Transcription: HTTP {Status} after {Ms} ms (with hints)", (int)response.StatusCode, clock.ElapsedMilliseconds);
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && UsesHintsFor(model))
            {
                // The keyword/language fields are new; if the API rejects them the voice note is still worth transcribing without hints.
                _logger.LogWarning("Transcription with keyword/language hints was rejected ({Body}); retrying without hints",
                    await response.Content.ReadAsStringAsync(cancellationToken));
                response.Dispose();
                clock.Restart();
                response = await SendAsync(model, BuildForm(model, audio, extension, vocabulary, withHints: false), cancellationToken);
                _logger.LogInformation("Transcription: HTTP {Status} after {Ms} ms (retry without hints)", (int)response.StatusCode, clock.ElapsedMilliseconds);
            }

            // A busy or failing speech service (429 / 5xx) usually answers the second try: one retry, so a seller's note is not lost to a blip.
            if ((int)response.StatusCode is 429 or >= 500)
            {
                _logger.LogWarning("Transcription answered HTTP {Status}; retrying once", (int)response.StatusCode);
                response.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(RetryDelayMs), cancellationToken);
                response = await SendAsync(model, BuildForm(model, audio, extension, vocabulary, withHints: true), cancellationToken);
                _logger.LogInformation("Transcription: HTTP {Status} after retry", (int)response.StatusCode);
            }

            using (response)
            {
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<TranscriptionResult>(cancellationToken: cancellationToken);
                var text = string.IsNullOrWhiteSpace(result?.Text) ? null : result.Text.Trim();
                return text is not null && HasHindiLetters(text) ? await InUrduAsync(audio, extension, vocabulary, cancellationToken) ?? text : text;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Voice note transcription failed");
            return null;
        }
    }

    internal static bool HasHindiLetters(string text) => text.Any(c => c is >= '\u0900' and <= '\u097F');

    /// <summary>The same note once more with the language fixed to Urdu; null (the first transcript stays) when that fails or is Hindi script again.</summary>
    private async Task<string?> InUrduAsync(byte[] audio, string extension, IReadOnlyList<string>? vocabulary, CancellationToken cancellationToken)
    {
        var model = _options.TranscriptionUrduModel?.Trim();
        if (string.IsNullOrEmpty(model)) return null;
        try
        {
            using var response = await SendAsync(model, BuildForm(model, audio, extension, vocabulary, withHints: false, onlyLanguage: "ur"), cancellationToken);
            _logger.LogInformation("Transcription: Hindi script, asked again in Urdu: HTTP {Status}", (int)response.StatusCode);
            if (!response.IsSuccessStatusCode) return null;
            var text = (await response.Content.ReadFromJsonAsync<TranscriptionResult>(cancellationToken: cancellationToken))?.Text?.Trim();
            return string.IsNullOrEmpty(text) || HasHindiLetters(text) ? null : text;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Transcription in Urdu failed; the first transcript is used");
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string model, MultipartFormDataContent form, CancellationToken cancellationToken)
    {
        using (form)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl.TrimEnd('/')}/audio/transcriptions") { Content = form };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.ApiKey);
            request.Options.Set(AiUsageHandler.ModelKey, model);
            return await _httpClient.SendAsync(request, cancellationToken);
        }
    }

    private sealed class TranscriptionResult
    {
        [JsonPropertyName("text")] public string? Text { get; set; }
    }
}
