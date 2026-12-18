namespace OrderTrackerBot.Domain.Entities;

/// <summary>
/// One HTTP attempt to the AI provider while a message was handled (a retry is its own row). Joins to <see cref="PipelineTrace"/> by
/// <see cref="TraceId"/>. Model, time, tokens and an estimated price only: no prompt, no answer, no phone number.
/// </summary>
public class AiCallLog
{
    public int Id { get; set; }
    public string TraceId { get; set; } = "";
    /// <summary>The seller the message came from, once the engine had loaded them. Null for a call made before that.</summary>
    public int? SellerId { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>The API path, e.g. "chat/completions", "audio/transcriptions", "embeddings", "audio/speech".</summary>
    public string Endpoint { get; set; } = "";
    public string? Model { get; set; }
    public int Ms { get; set; }
    /// <summary>The HTTP status, or 0 when no answer came back (timeout, dropped connection).</summary>
    public int StatusCode { get; set; }
    /// <summary>Input tokens the provider reported. Null when the answer carried no usage (failed call, speech output): unknown, not zero.</summary>
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    /// <summary>Tokens × the configured rate for the model. An estimate, not the billed amount. Null when tokens or the model's rate are unknown.</summary>
    public decimal? EstimatedUsd { get; set; }
    /// <summary>The WhatsApp media id of the picture this call read. Null for text and voice calls.</summary>
    public string? MediaId { get; set; }
    /// <summary>What a picture call did: "read:&lt;kind&gt;", "analyze" or "understand". Null for text and voice calls.</summary>
    public string? Kind { get; set; }
}
