using OrderTrackerBot.Application.Formatting;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// Voice notes are read by an AI, so anything that changes money or is hard to reverse waits for a YES before it runs,
// and a multi-step sequence stops as soon as a step that must open edit mode does not.
public partial class ConversationEngine
{
    /// <summary>
    /// Splits the note into steps that run now and steps that change money or an order and wait for a YES. An edit chain ("edit order N",
    /// its edit lines, "done") waits as one piece. Only for a finished seller who is idle: mid-flow answers ("yes", "1") and an edit session
    /// the seller opened themselves run straight away.
    /// </summary>
    private static (List<string> Safe, List<string> Risky) SplitVoiceSteps(Seller seller, IReadOnlyList<string> steps)
    {
        var safe = new List<string>();
        var risky = new List<string>();
        if (!seller.OnboardingComplete || seller.Session!.State != ConversationState.Idle)
        {
            safe.AddRange(steps);
            return (safe, risky);
        }

        var inEdit = false;
        foreach (var step in steps)
        {
            var command = CommandParser.TryParse(step);
            if (command?.Kind == CommandKind.EditOrder) { inEdit = true; risky.Add(step); continue; }
            if (inEdit && CommandParser.TryParseOrderEdit(step, out var change))
            {
                risky.Add(step);
                inEdit = change.Kind != "done";
                continue;
            }
            // Leaving edit mode: a later risky command is judged on its own, not hidden inside the edit chain.
            inEdit = false;
            (command is not null && ActionRisk.RiskyCommands.Contains(command.Kind) ? risky : safe).Add(step);
        }
        return (safe, risky);
    }

    internal const string NoButtonLabel = "❌ Nahi";

    /// <summary>
    /// The "yes" button for waiting steps. It names the one fact worth reading (the amount, the order number, how many entries), so tapping it means having seen it:
    /// a button that always says the same thing gets tapped without looking. Falls back to a plain label when the fact does not fit a button (20 characters).
    /// </summary>
    internal static string YesButtonLabel(IReadOnlyList<string> steps)
    {
        const string plain = "✅ Haan, karo";
        string label;
        if (steps.Count > 1) label = $"✅ {steps.Count} kaam karo";
        else if (steps.Count == 1 && steps[0].Contains('\n')) label = $"✅ {steps[0].Split('\n').Length} products";
        else if (steps.Count == 1 && CommandParser.TryParse(steps[0]) is { } command)
            label = command.Kind switch
            {
                CommandKind.Expense when command.Amount is { } a => $"✅ Rs.{a:0.##} likho",
                CommandKind.Wage when command.Amount is { } a => $"✅ Rs.{a:0.##} dein",
                CommandKind.CancelOrder when command.Number is { } n => $"✅ Order #{n} cancel",
                CommandKind.AddProduct => "✅ Product save",
                CommandKind.CustomerAdd => "✅ Customer save",
                _ => plain,
            };
        else label = plain;
        // Any other single step that names one amount (a price change, an advance): the button shows it, so the tap means having read it.
        if (label == plain && steps.Count == 1 && !steps[0].Contains('\n') && System.Text.RegularExpressions.Regex.Matches(steps[0], @"(?<![\d.])\d{3,9}(?![\d.])") is { Count: 1 } onlyAmount)
            label = $"✅ Rs.{onlyAmount[0].Value} karo";
        return label.Length <= 20 ? label : plain;
    }

    /// <summary>Parks steps until the seller answers YES or NO; the echo of what was heard is shown with the question.</summary>
    private async Task ParkVoiceStepsAsync(string fromPhoneNumber, Seller seller, IReadOnlyList<string> steps, string heard, CancellationToken ct, string? transcript = null)
    {
        var touched = await DescribeTouchedOrdersAsync(seller, steps, transcript, ct);
        if (touched.Length > 0) heard += "\n\n" + touched;
        var session = seller.Session!;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingVoiceSteps = steps.ToList();
        ctx.PendingVoiceFromPicture = false;
        ctx.PendingVoiceParkedAt = DateTime.UtcNow;
        ctx.PendingVoiceSentAt = _sentAtUtc;
        ctx.PendingVoiceLogId = await NewestActionLogIdAsync(seller.Id, ct);
        ctx.PendingVoiceYesLabel = YesButtonLabel(ctx.PendingVoiceSteps);
        SetState(session, ConversationState.AwaitingVoiceConfirmation);
        await _sender.SendButtonsMessageAsync(fromPhoneNumber, MessageTemplates.Get("media.002", heard) + "\n\n" + MessageTemplates.Get("disclaimer.001"), new[] { ctx.PendingVoiceYesLabel, NoButtonLabel }, ct);
        await PersistAsync(session, ctx, ct);
    }

    /// <summary>
    /// The orders the parked steps will touch (an id picked from a name or "pichla order" is a known number to the guard, so nothing else checks it),
    /// with the customer and items, so a wrong pick is seen before YES. When the note was Latin script and never said the customer's name, that is said too.
    /// </summary>
    private async Task<string> DescribeTouchedOrdersAsync(Seller seller, IReadOnlyList<string> steps, string? transcript, CancellationToken ct)
    {
        var ids = steps.Select(s => CommandParser.TryParse(s))
            .Where(c => c is { Number: not null, Kind: CommandKind.CancelOrder or CommandKind.EditOrder or CommandKind.OrderDeliveryCharge or CommandKind.OrderCourierFee or CommandKind.MarkStatus })
            .Select(c => c!.Number!.Value).Distinct().Take(3).ToList();
        if (ids.Count == 0) return "";

        var orders = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && ids.Contains(o.Id)).OrderBy(o => o.Id).ToListAsync(ct);
        var latin = !string.IsNullOrWhiteSpace(transcript) && !Regex.IsMatch(transcript, @"\p{IsArabic}");
        var spoken = latin ? SpeechWords(transcript!) : "";
        var lines = new List<string>();
        foreach (var o in orders)
        {
            var name = o.Customer?.Name ?? "-";
            var items = string.Join(", ", o.Items.Take(3).Select(i => $"{Formatters.Isolate(i.ProductNameSnapshot)} x{i.Quantity}"));
            lines.Add(MessageTemplates.Get("voice-confirm.016", o.Id, name, items, o.Total.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)));
            var first = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (latin && first.Length >= 3 && !spoken.Contains($" {first.ToLowerInvariant()} "))
                lines.Add(MessageTemplates.Get("voice-confirm.017", o.Id, name));
        }
        return string.Join("\n", lines);
    }

    private static bool IsOrderDraftState(ConversationState state) =>
        state is ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingOrderMissingFields;

    /// <summary>
    /// Runs the voice steps that waited for an order draft, once the seller's answer to that draft has returned the session to Idle.
    /// Only when the message just handled was answering a draft, so an unrelated later message never replays them.
    /// </summary>
    /// <summary>
    /// The open order draft was put on hold by an unrelated message. The voice steps waiting for it stay parked: they run when the draft is
    /// answered (or expire), and the seller is shown what is waiting.
    /// </summary>
    private async Task HoldParkedVoiceStepsAsync(string fromPhoneNumber, CancellationToken ct)
    {
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        var session = seller.Session!;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        if (ctx.PendingVoiceContinue is not { Count: > 0 } waiting) return;

        await _sender.SendTextMessageAsync(fromPhoneNumber,
            MessageTemplates.Get("voice-confirm.004", string.Join("  →  ", waiting.Select(s => $"\"{s}\""))), ct);
    }

    private async Task ResumeVoiceContinueAsync(string fromPhoneNumber, bool answeredDraft, CancellationToken ct)
    {
        if (!answeredDraft) return;
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        var session = seller.Session!;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        if (ctx.PendingVoiceContinue is not { Count: > 0 } rest || session.State != ConversationState.Idle) return;

        // Steps parked long ago belong to an old note: a draft answered much later must not replay them.
        var stale = ctx.PendingVoiceContinueAt is null || DateTime.UtcNow - ctx.PendingVoiceContinueAt.Value > VoiceContinueWindow;
        var restSentAt = ctx.PendingVoiceContinueSentAt;
        ctx.PendingVoiceContinue = null;
        ctx.PendingVoiceContinueAt = null;
        ctx.PendingVoiceContinueSentAt = null;
        await PersistAsync(session, ctx, ct);
        if (stale)
        {
            await _sender.SendTextMessageAsync(fromPhoneNumber,
                MessageTemplates.Get("voice-confirm.010", string.Join("  →  ", rest.Select(s => $"\"{s}\""))), ct);
            return;
        }
        await RunVoiceStepsAsync(fromPhoneNumber, rest, restSentAt, ct);
    }

    /// <summary>A parked YES is valid for this long; after that the seller must say the instruction again.</summary>
    private static readonly TimeSpan VoiceConfirmWindow = TimeSpan.FromHours(2);
    private static readonly TimeSpan VoiceContinueWindow = TimeSpan.FromMinutes(10);

    private async Task<int> NewestActionLogIdAsync(int sellerId, CancellationToken ct) =>
        await _db.ActionLogs.Where(l => l.SellerId == sellerId).MaxAsync(l => (int?)l.Id, ct) ?? 0;

    /// <summary>Runs the steps one after another as separate typed messages; stops (and says so) if "edit order" did not open edit mode.</summary>
    /// <summary>Each step keeps <paramref name="sentAtUtc"/> (the voice note's send time) so the records it makes are stamped with it.</summary>
    private static bool IsDatedExpenseStep(string step) => CommandParser.TryParse(step) is { Kind: CommandKind.Expense, Text2: not null };

    /// <summary>A ledger page's expense rows: each is booked as usual, but the seller gets one reply listing them, not one message per row.</summary>
    private async Task RunLedgerBatchAsync(Seller seller, string fromPhoneNumber, IReadOnlyList<string> steps, DateTime? sentAtUtc, CancellationToken ct)
    {
        var replies = _batchReplies = new List<string>();
        try { await RunVoiceStepsAsync(fromPhoneNumber, steps, sentAtUtc, ct); }
        finally { _batchReplies = null; }

        var saved = replies.Where(r => r.StartsWith("✅", StringComparison.Ordinal)).Select(r => r.Split('\n')[0]).ToList();
        var others = replies.Where(r => !r.StartsWith("✅", StringComparison.Ordinal)).Distinct().ToList();
        var text = saved.Count > 0 ? MessageTemplates.Get("expenses.019", saved.Count, string.Join("\n", saved)) : "";
        if (others.Count > 0) text += (text.Length > 0 ? "\n\n" : "") + string.Join("\n", others);
        if (text.Length > 0) await ReplyAsync(seller, text, ct);
    }

    private async Task RunVoiceStepsAsync(string fromPhoneNumber, IReadOnlyList<string> steps, DateTime? sentAtUtc, CancellationToken ct)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            await HandleIncomingMessageAsync(fromPhoneNumber, steps[i], ct, sentAtUtc);
            if (i == steps.Count - 1) return;

            // An order draft is answered by the seller (Save / Edit / Cancel) before the next order is started: the rest waits here.
            var session = (await LoadOrCreateSellerAsync(fromPhoneNumber, ct)).Session!;
            if (IsOrderDraftState(session.State))
            {
                var ctx = SessionContextData.FromJson(session.ContextJson);
                ctx.PendingVoiceContinue = steps.Skip(i + 1).ToList();
                ctx.PendingVoiceContinueAt = DateTime.UtcNow;
                ctx.PendingVoiceContinueSentAt = sentAtUtc;
                await PersistAsync(session, ctx, ct);
                return;
            }

            if (CommandParser.TryParse(steps[i])?.Kind != CommandKind.EditOrder) continue;

            var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
            if (seller.Session!.State == ConversationState.AwaitingOrderEdit) continue;

            await _sender.SendTextMessageAsync(fromPhoneNumber,
                MessageTemplates.Get("voice-confirm.001"), ct);
            await _db.SaveChangesAsync(ct);
            return;
        }
    }

    /// <summary>
    /// The YES/NO for steps parked by <see cref="ShouldConfirmVoiceSteps"/>. YES runs them, NO drops them, anything else drops them and is
    /// handled as a normal message (returns false). Runs before the normal pipeline so the steps are never replayed inside a half-saved turn.
    /// </summary>
    private async Task<bool> TryHandleVoiceConfirmationAsync(string fromPhoneNumber, string rawMessage, CancellationToken ct)
    {
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        var session = seller.Session!;
        if (session.State != ConversationState.AwaitingVoiceConfirmation) return false;

        var ctx = SessionContextData.FromJson(session.ContextJson);
        var steps = ctx.PendingVoiceSteps;
        var parkedAt = ctx.PendingVoiceParkedAt;
        var parkedLogId = ctx.PendingVoiceLogId;
        var parkedSentAt = ctx.PendingVoiceSentAt;
        var yesLabel = ctx.PendingVoiceYesLabel;
        var fromPicture = ctx.PendingVoiceFromPicture;
        ctx.PendingVoiceYesLabel = null;
        ctx.PendingVoiceFromPicture = false;
        if (fromPicture) ForgetPictures(ctx);
        ctx.PendingVoiceSteps = null;
        ctx.PendingVoiceParkedAt = null;
        ctx.PendingVoiceSentAt = null;
        SetState(session, ConversationState.Idle);
        await PersistAsync(session, ctx, ct);

        // A tapped button comes back as its (possibly translated) label: map it to the label that was sent, then compare.
        var message = _translator.RestoreButtonLabel((rawMessage ?? "").Trim()).Trim();
        var tappedYes = yesLabel is not null && string.Equals(message, yesLabel, StringComparison.OrdinalIgnoreCase);
        var tappedNo = string.Equals(message, NoButtonLabel, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(message, LedgerCancelLabel, StringComparison.OrdinalIgnoreCase);
        if (steps is { Count: > 0 } && (tappedYes || CommandParser.IsAffirmative(message)))
        {
            // The YES approves what was read out, against the orders as they were then. If time passed or anything changed meanwhile, drop it.
            var timedOut = parkedAt is null || DateTime.UtcNow - parkedAt.Value > VoiceConfirmWindow;
            var superseded = !timedOut && parkedLogId != await NewestActionLogIdAsync(seller.Id, ct);
            if (timedOut || superseded)
            {
                // Timed out: nothing newer happened, say it expired. Superseded: a newer action was started, and the wording matches what was waiting (a scan is never an "order").
                var key = (timedOut, fromPicture) switch
                {
                    (true, true) => "photo.expired",
                    (true, false) => "voice-confirm.expired",
                    (false, true) => "photo.superseded",
                    _ => "voice-confirm.002",
                };
                await _sender.SendTextMessageAsync(fromPhoneNumber, MessageTemplates.Get(key), ct);
                await _db.SaveChangesAsync(ct);
                return true;
            }

            if (fromPicture && steps.Count == 1 && CommandParser.TryParse(steps[0])?.Kind == CommandKind.Expense)
                await RecordExpenseConfirmAsync(seller, yes: true, ct);
            if (fromPicture && steps.Count > 1 && steps.All(IsDatedExpenseStep))
                await RunLedgerBatchAsync(seller, fromPhoneNumber, steps, parkedSentAt, ct);
            else
                await RunVoiceStepsAsync(fromPhoneNumber, steps, parkedSentAt, ct);
            return true;
        }

        if (fromPicture && steps is { Count: 1 } && CommandParser.TryParse(steps[0])?.Kind == CommandKind.Expense && (tappedNo || CommandParser.IsNegative(message)))
            await RecordExpenseConfirmAsync(seller, yes: false, ct);

        if (tappedNo || CommandParser.IsNegative(message) || message.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            await _sender.SendTextMessageAsync(fromPhoneNumber, MessageTemplates.Get("voice-confirm.003"), ct);
            await _db.SaveChangesAsync(ct);
            return true;
        }

        return false;
    }
}
