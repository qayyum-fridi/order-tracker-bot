using System.Collections.Concurrent;

namespace OrderTrackerBot.Application.Abstractions;

/// <summary>
/// The newest interactive message (buttons or list) sent to each seller. A tap on a button of an older message carries that older message's
/// id as its WhatsApp <c>context.id</c>; it must not answer the prompt the seller is looking at now ("Yes" on an old customer prompt must not
/// save the order on screen). In memory: after a restart nothing is known, so taps are accepted as before.
/// </summary>
public sealed class PromptTracker
{
    private readonly ConcurrentDictionary<string, string> _latest = new();

    private static string Key(string phone) => phone.Trim().TrimStart('+');

    public void Record(string phone, string messageId)
    {
        if (!string.IsNullOrWhiteSpace(phone) && !string.IsNullOrWhiteSpace(messageId)) _latest[Key(phone)] = messageId;
    }

    /// <summary>True when the tap names a message id and that is not the newest interactive message sent to this seller.</summary>
    public bool IsStale(string phone, string? contextId) =>
        !string.IsNullOrWhiteSpace(contextId) && _latest.TryGetValue(Key(phone), out var latest) && latest != contextId;
}
