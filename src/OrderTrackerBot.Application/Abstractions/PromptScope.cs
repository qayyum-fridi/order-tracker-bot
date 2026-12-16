using System.Security.Cryptography;

namespace OrderTrackerBot.Application.Abstractions;

/// <summary>
/// The id stamped on every button and list row sent to one seller while one of their messages is handled. A tap comes back as
/// <c>p:&lt;promptId&gt;:&lt;value&gt;</c>, so the engine can tell which question it answers (ConversationEngine.TapGuard.cs).
/// Messages sent outside a scope (scheduled jobs, notices) carry plain ids and are handled like typed text.
/// </summary>
public sealed class PromptScope
{
    private static readonly AsyncLocal<PromptScope?> Ambient = new();

    public static PromptScope? Current => Ambient.Value;

    private PromptScope(string phone) => Phone = phone;

    public string Phone { get; }
    public string Id { get; } = RandomNumberGenerator.GetHexString(8, lowercase: true);

    /// <summary>Set while a message is sent whose taps are never tied to a question (the shortcut bar): its ids stay plain.</summary>
    public bool Suppressed { get; set; }

    /// <summary>A message with at least one option that answers a question was sent in this scope.</summary>
    public bool SentAnswers { get; set; }

    /// <summary>A message with at least one order command ("Mark #12 shipped") was sent in this scope.</summary>
    public bool SentCommands { get; set; }

    public bool AppliesTo(string phone) => !Suppressed && phone == Phone;

    public static PromptScope Begin(string phone) => Ambient.Value = new PromptScope(phone);

    public static void End() => Ambient.Value = null;
}

/// <summary>The wire format of a scoped button or list row id.</summary>
public static class PromptTapId
{
    public const int MaxButtonIdLength = 256;
    /// <summary>Meta allows less for a list row id than for a button id.</summary>
    public const int MaxRowIdLength = 200;

    private const string Prefix = "p:";
    private const int IdLength = 8;
    private const int ValueStart = 11; // "p:" + 8 + ":"

    public static string Encode(string promptId, string value, int maxLength)
    {
        var room = maxLength - ValueStart;
        if (value.Length > room)
            value = value[..(char.IsHighSurrogate(value[room - 1]) ? room - 1 : room)];
        return $"{Prefix}{promptId}:{value}";
    }

    public static bool TryDecode(string? id, out string promptId, out string value)
    {
        promptId = value = "";
        if (id is null || id.Length <= ValueStart || !id.StartsWith(Prefix, StringComparison.Ordinal) || id[ValueStart - 1] != ':') return false;
        var candidate = id.Substring(Prefix.Length, IdLength);
        if (!candidate.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        promptId = candidate;
        value = id[ValueStart..];
        return true;
    }
}
