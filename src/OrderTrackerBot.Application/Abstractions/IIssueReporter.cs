namespace OrderTrackerBot.Application.Abstractions;

public enum IssueSeverity { Warning, Error }

/// <summary>A stable, searchable code per kind of failure. Never renumber a shipped code — alerts and seller messages quote it.</summary>
public sealed record IssueCode(string Code, string Title, IssueSeverity Severity);

public static class IssueCodes
{
    // 1xxx — handling an inbound WhatsApp message
    public static readonly IssueCode InboundMessageFailed = new("OTB-1001", "Inbound message processing failed", IssueSeverity.Error);
    public static readonly IssueCode ScreenshotFailed = new("OTB-1002", "Screenshot processing failed", IssueSeverity.Error);
    public static readonly IssueCode FlowSubmissionFailed = new("OTB-1003", "WhatsApp Flow submission failed", IssueSeverity.Error);
    public static readonly IssueCode UnsupportedMediaReplyFailed = new("OTB-1004", "Reply to unsupported media failed", IssueSeverity.Warning);

    // 2xxx — WhatsApp Cloud API (outbound)
    public static readonly IssueCode WhatsAppSendRejected = new("OTB-2001", "WhatsApp rejected an outbound message", IssueSeverity.Warning);
    public static readonly IssueCode WhatsAppSendThrew = new("OTB-2002", "WhatsApp send failed (network/exception)", IssueSeverity.Error);
    public static readonly IssueCode WhatsAppTokenRejected = new("OTB-2003", "WhatsApp access token rejected (401/403)", IssueSeverity.Error);

    public static readonly IssueCode WhatsAppDeliveryFailed = new("OTB-2004", "WhatsApp could not deliver a message to the seller", IssueSeverity.Error);

    // 3xxx — OpenAI, 4xxx — Instagram, 5xxx — background jobs
    public static readonly IssueCode OpenAiAnalysisFailed = new("OTB-3001", "OpenAI order analysis failed", IssueSeverity.Error);
    public static readonly IssueCode VoiceTranscriptionFailed = new("OTB-3002", "Voice note could not be transcribed", IssueSeverity.Warning);
    public static readonly IssueCode VoiceNoteFailed = new("OTB-1005", "Voice note processing failed", IssueSeverity.Error);
    public static readonly IssueCode AgentPlanFailed = new("OTB-3003", "Planner step failed; the message was handled the usual way", IssueSeverity.Warning);
    public static readonly IssueCode UnderstandingUnavailable = new("OTB-3004", "The understanding call gave no answer; the seller was told to resend", IssueSeverity.Error);
    public static readonly IssueCode AiSpendNearCap = new("OTB-3005", "Shop-wide AI spend is near its cap", IssueSeverity.Warning);
    public static readonly IssueCode AiSpendCapReached = new("OTB-3006", "Shop-wide AI spend cap reached; AI calls are paused", IssueSeverity.Error);
    public static readonly IssueCode InstagramCommentFailed = new("OTB-4001", "Instagram comment processing failed", IssueSeverity.Error);
    public static readonly IssueCode ScheduledJobFailed = new("OTB-5001", "Scheduled job run failed", IssueSeverity.Error);
    public static readonly IssueCode WebhookMessageInterrupted = new("OTB-5005", "A WhatsApp message was cut off by a restart; the seller was asked to resend", IssueSeverity.Warning);
    public static readonly IssueCode BackupFailed = new("OTB-5002", "Database backup failed", IssueSeverity.Error);
    public static readonly IssueCode DatabaseRestored = new("OTB-5003", "Database was corrupt or missing and was restored from backup", IssueSeverity.Error);
    public static readonly IssueCode DatabaseRestoreFailed = new("OTB-5004", "Database is corrupt and no usable backup could be restored", IssueSeverity.Error);
}

/// <summary>Tells the founder which seller hit which problem. Implementations must never throw.</summary>
public interface IIssueReporter
{
    Task ReportAsync(IssueCode code, string? sellerPhone, string? detail = null, Exception? exception = null, CancellationToken cancellationToken = default);
}
