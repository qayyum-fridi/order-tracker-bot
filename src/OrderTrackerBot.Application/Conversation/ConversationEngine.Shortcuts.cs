using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// Quick-action buttons: three tappable shortcuts that follow a finished reply, so sellers never have to remember command words.
// Only when nothing is pending (state Idle), the turn replied, and the reply didn't already carry its own buttons/list.
// Button labels are real commands — a tapped button arrives as that text.
public partial class ConversationEngine
{
    // Guide is always the first button (the way back to the illustrated and step-by-step guides); Menu is the last, so every command is one tap away.
    private static string[] ShortcutLabels(string language) => Lang.Normalize(language) switch
    {
        Lang.UrduScript => new[] { "📋 روزانہ", MessageTemplates.Get("shortcuts.009"), MenuLabel(language) },
        Lang.English => new[] { "📋 Rozana", MessageTemplates.Get("shortcuts.010"), MenuLabel(language) },
        _ => new[] { "📋 Rozana", MessageTemplates.Get("shortcuts.011"), MenuLabel(language) }
    };

    private static string MenuLabel(string language) => Lang.Normalize(language) == Lang.UrduScript ? "📋 مینو" : "📋 Menu";

    private async Task TrySendShortcutBarAsync(string phone, CancellationToken ct)
    {
        if (!_features.ShortcutButtons) return;
        if (_turnSeller is not { OnboardingComplete: true, Session: { } session } seller || _turnCtx is not { } ctx) return;
        if (session.State != ConversationState.Idle || ctx.ShortcutsOff || _turn.Sent == 0 || _turn.Interactive) return;

        // The bar follows a finished reply and answers no question: its taps stay plain, so it never replaces an open prompt.
        if (PromptScope.Current is { } scope) scope.Suppressed = true;

        var urdu = Lang.Normalize(seller.PreferredLanguage) == Lang.UrduScript;
        if (_nextActions is { Count: > 0 } next)
        {
            // What the seller most likely wants after this very action (each label is a runnable command); the generic bar comes back on the next plain reply.
            // At most two follow-ups, then Menu, so the full command list is never more than a tap away.
            await _sender.SendButtonsMessageAsync(phone, urdu ? MessageTemplates.Get("shortcuts.001") : MessageTemplates.Get("shortcuts.002"), next.Take(2).Append(MenuLabel(seller.PreferredLanguage)).ToList(), ct);
            await PersistAsync(session, ctx, ct);
            return;
        }
        var body = ctx.ShortcutIntroShown
            ? (urdu ? MessageTemplates.Get("shortcuts.005") : MessageTemplates.Get("shortcuts.006"))
            : urdu
                ? MessageTemplates.Get("shortcuts.007")
                : MessageTemplates.Get("shortcuts.008");
        await _sender.SendButtonsMessageAsync(phone, body, ShortcutLabels(seller.PreferredLanguage), ct);

        ctx.ShortcutIntroShown = true;
        await PersistAsync(session, ctx, ct); // also saves the bar's message-log row
    }

    private async Task HandleShortcutsToggleAsync(Seller seller, SessionContextData ctx, string value, CancellationToken ct)
    {
        ctx.ShortcutsOff = value == "off";
        await ReplyAsync(seller, ctx.ShortcutsOff
            ? MessageTemplates.Get("shortcuts.003")
            : MessageTemplates.Get("shortcuts.004"), ct);
    }

    /// <summary>
    /// Offers up to two follow-up commands (plus Menu) as buttons after this turn's reply. A button title is at most 20 characters, so a longer
    /// command is dropped rather than cut (a cut command would not run); an empty result keeps the generic bar.
    /// </summary>
    private void SuggestNext(params string[] commands) =>
        // "menu" is left out: the bar appends its own Menu button, so it would show twice.
        _nextActions = commands
            .Where(c => c.Length <= 20 && !string.Equals(c, "menu", StringComparison.OrdinalIgnoreCase))
            .Select(c => (Text: c, Parsed: CommandParser.TryParse(c)))
            .Where(x => x.Parsed is { } parsed && !IsOutOfMvp(parsed) && !IsFeatureOff(parsed.Kind))
            .DistinctBy(x => SuggestionKey(x.Parsed!))
            .Take(2)
            .Select(x => x.Text)
            .ToList();

    /// <summary>"order for Ali" and "Ali ka order" open the same buyer's order: they are one suggestion, so one button.</summary>
    internal static string SuggestionKey(ParsedCommand parsed)
    {
        var target = (parsed.Text ?? string.Empty).Trim().ToLowerInvariant();
        return parsed.Kind is CommandKind.OrderForCustomer or CommandKind.CustomerOrderLookup
            ? "customer-order:" + target
            : parsed.Kind + ":" + target;
    }
}
