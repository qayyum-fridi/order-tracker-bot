using System.Diagnostics;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Domain.Entities;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// One HTTP attempt to the AI provider. <paramref name="StatusCode"/> 0 = no answer (timeout, dropped connection). Tokens are null when
/// the answer carried no usage; <paramref name="EstimatedUsd"/> is null when tokens or the model's configured rate are unknown.
/// </summary>
public sealed record AiApiCall(
    string Endpoint, string? Model, int Ms, int StatusCode, int? PromptTokens, int? CompletionTokens, decimal? EstimatedUsd,
    string? MediaId = null, string? Kind = null);

/// <summary>
/// Stage 9. What one message did while it was handled: AI calls and time, questions asked back, the chosen action, the last stage and the
/// failure type. The engine fills it in; the worker writes it as one <see cref="PipelineTrace"/> row. It never holds message text or phone numbers.
/// </summary>
public sealed class ConversationTrace
{
    private static readonly AsyncLocal<ConversationTrace?> Ambient = new();
    private static readonly AsyncLocal<string?> AmbientAiKind = new();

    /// <summary>
    /// The picture call the current HTTP attempt belongs to: "read:&lt;kind&gt;", "analyze" or "understand". Null for a text or voice call.
    /// Set by the call site with <see cref="TagAiKind"/>, read by the AI HTTP handler.
    /// </summary>
    public static string? CurrentAiKind => AmbientAiKind.Value;

    /// <summary>Marks the AI calls made inside the scope as a picture call of this kind. Dispose to clear it.</summary>
    public static IDisposable TagAiKind(string kind) => new KindScope(kind);

    private sealed class KindScope : IDisposable
    {
        private readonly string? _previous;
        public KindScope(string kind) { _previous = AmbientAiKind.Value; AmbientAiKind.Value = kind; }
        public void Dispose() => AmbientAiKind.Value = _previous;
    }

    /// <summary>
    /// The trace of the message being handled on this async flow, set by the worker. The AI HTTP handler records every attempt here, so
    /// calls made deep inside voice, picture or text handling are counted without passing the trace down. Null outside a message.
    /// </summary>
    public static ConversationTrace? Current
    {
        get => Ambient.Value;
        set => Ambient.Value = value;
    }

    private readonly Stopwatch _total = Stopwatch.StartNew();
    private readonly List<AiApiCall> _apiCalls = new();
    private string? _selectedAction;
    private string? _stage;
    private string? _failureReason;

    public string TraceId { get; } = Guid.NewGuid().ToString("N");
    /// <summary>Logical AI steps on the message route (router, turn interpreter, message analysis). Every HTTP attempt is in <see cref="ApiCalls"/>.</summary>
    public int AiCalls { get; private set; }
    public int AiMs { get; private set; }
    public int ClarificationCount { get; private set; }
    public int? SellerId { get; private set; }
    /// <summary>The WhatsApp media id of the picture this message is reading. The last picture downloaded for the message wins.</summary>
    public string? MediaId { get; private set; }

    public void SetMedia(string mediaId) => MediaId = mediaId.Length > 128 ? mediaId[..128] : mediaId;

    /// <summary>Every HTTP attempt to the AI provider during this message, retries and failures included.</summary>
    public IReadOnlyList<AiApiCall> ApiCalls { get { lock (_apiCalls) return _apiCalls.ToList(); } }

    public void RecordApiCall(AiApiCall call) { lock (_apiCalls) _apiCalls.Add(call); }

    /// <summary>The first seller loaded for the message owns its AI calls.</summary>
    public void ForSeller(int sellerId) => SellerId ??= sellerId;

    /// <summary>One row per HTTP attempt, for the per-model and per-seller cost report.</summary>
    public IReadOnlyList<AiCallLog> ToAiCallRows(DateTime now) => ApiCalls.Select(c => new AiCallLog
    {
        TraceId = TraceId, SellerId = SellerId, CreatedAt = now, Endpoint = c.Endpoint, Model = c.Model, Ms = c.Ms, StatusCode = c.StatusCode,
        PromptTokens = c.PromptTokens, CompletionTokens = c.CompletionTokens, EstimatedUsd = c.EstimatedUsd,
        MediaId = c.MediaId, Kind = c.Kind,
    }).ToList();

    /// <summary>Stage 9 phase 1 (voice): the planned steps and the conflicts ActionPlanner found. Action names, entity keys and effects only.</summary>
    public IReadOnlyList<PlannedStep> PlannedSteps { get; private set; } = Array.Empty<PlannedStep>();
    public IReadOnlyList<PlanConflict> DetectedConflicts { get; private set; } = Array.Empty<PlanConflict>();

    public void RecordPlan(IReadOnlyList<PlannedStep> steps, IReadOnlyList<PlanConflict> conflicts)
    {
        PlannedSteps = steps;
        DetectedConflicts = conflicts;
    }

    /// <summary>Runs one AI call on the message route and records its count and time.</summary>
    public async Task<T> AiAsync<T>(Func<Task<T>> call)
    {
        AiCalls++;
        var started = Stopwatch.GetTimestamp();
        try { return await call(); }
        finally { AiMs += (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
    }

    public void AskedBack() => ClarificationCount++;

    /// <summary>The first action chosen wins (a typed command is chosen before any model action).</summary>
    public void SelectAction(string action) => _selectedAction ??= action;

    public void ReachedStage(ConversationPipelineStage stage) => _stage = stage.ToString();

    public void Failed(Exception ex) => _failureReason = ex.GetType().Name;

    public string Outcome => _failureReason is not null ? "Failed" : _stage switch
    {
        "Execute" or "RecordOutcome" => "Executed",
        "SafetyValidation" => "Refused",
        _ => ClarificationCount > 0 || _stage is "Ambiguous" or "MissingFields" ? "Clarified" : "Replied",
    };

    /// <summary>The row for this message. Written by the worker in its own scope, so a failed write cannot change the message's own work.</summary>
    public PipelineTrace ToRow(DateTime now) => new()
    {
        TraceId = TraceId, CreatedAt = now, TotalMs = (int)_total.ElapsedMilliseconds, AiCalls = AiCalls, AiMs = AiMs,
        ClarificationCount = ClarificationCount, SelectedAction = _selectedAction, Stage = _stage, Outcome = Outcome, FailureReason = _failureReason,
    };
}
