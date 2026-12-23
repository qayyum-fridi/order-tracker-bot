using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// Double taps and taps on old buttons. WhatsApp cannot disable a button that was already sent, so every button and list row carries the id of
// the turn that sent it (PromptScope). A tap is checked here, under the sender's lock, before any handler sees its text:
//   navigation ("Menu", "orders next", ...)      always runs
//   an order command ("Mark #12 shipped")        runs once per row, while its message is the newest one with such commands
//   an answer ("Yes", "✅ Save", "2", ...)        runs only while its message is the open question, and closes that question
public partial class ConversationEngine
{
    private enum TapKind { Navigation, Command, Answer }

    private const int RememberedTaps = 20;

    private static readonly HashSet<string> NavigationLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "menu", "مینو", "rozana", "روزانہ", "naya order", "new order", "نیا آرڈر", "catalog", "catalog dekhein", "reports", "help", "guide",
        "orders next", "orders prev", "catalog next", "catalog prev", "catalog reset", "catalog latest", "catalog az",
        "add product", "edit order", "business setup", "change language",
    };

    private static readonly Regex ReceiptTap = new(@"^receipt \d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<CommandKind> NavigationKinds = new()
    {
        CommandKind.Menu, CommandKind.MenuCategory, CommandKind.Help, CommandKind.HowTo, CommandKind.NewOrderHelp, CommandKind.Guide, CommandKind.ReportMenu,
        CommandKind.OrdersToday, CommandKind.OrderPage, CommandKind.PendingOrders, CommandKind.UnpaidOrders, CommandKind.CodPending, CommandKind.OrderDetail,
        CommandKind.TodaysSummary, CommandKind.WeeklySummary, CommandKind.MonthlyNet, CommandKind.Profit, CommandKind.Margin, CommandKind.CategorySales,
        CommandKind.TrendingProducts, CommandKind.SlowMovers, CommandKind.Catalog, CommandKind.CatalogFilter,
        CommandKind.CustomerList, CommandKind.CustomerDetail, CommandKind.MoreCustomers, CommandKind.LoyalCustomers, CommandKind.CustomerFeedbackList,
        CommandKind.DiscountList, CommandKind.DiscountPerformance, CommandKind.ExpenseList, CommandKind.LossList, CommandKind.WageList,
        CommandKind.EnquiryReport, CommandKind.TrackingLookup,
    };

    private static TapKind ClassifyTap(string value)
    {
        var words = ButtonWords(value);
        if (NavigationLabels.Contains(words) || ReceiptTap.IsMatch(words)) return TapKind.Navigation;
        return CommandParser.TryParse(value) switch
        {
            null => TapKind.Answer,
            { } command when NavigationKinds.Contains(command.Kind) => TapKind.Navigation,
            _ => TapKind.Command,
        };
    }

    /// <summary>
    /// Handles one inbound message of <paramref name="phone"/> with its buttons scoped. <paramref name="tapPromptId"/> is set when the message is a tap on a
    /// scoped button or row; a tap that no longer applies is answered here and <paramref name="handle"/> is not called. Callers hold the sender's lock.
    /// </summary>
    public async Task RunTurnAsync(string phone, string? text, string? tapPromptId, Func<Task> handle, CancellationToken ct, bool isTap = false)
    {
        _tapText = isTap || tapPromptId is not null ? text : null;
        var seller = await _db.Sellers.Include(s => s.Session).FirstOrDefaultAsync(s => s.WhatsAppPhoneNumber == phone, ct);
        if (tapPromptId is not null && text is not null && seller is null or { Status: SellerStatus.Active }
            && !await TryAcceptTapAsync(phone, seller, text, tapPromptId, ct))
            return;

        if (tapPromptId is not null && seller?.Session is { } tapped && SessionContextData.IsReadable(tapped.ContextJson)
            && SessionContextData.FromJson(tapped.ContextJson) is { PendingPicturePromptId: { } asking } waiting && asking != tapPromptId)
        {
            ForgetPictures(waiting);
            await PersistAsync(tapped, waiting, ct);
        }

        var openCtx = seller?.Session is { } opened ? SessionContextData.FromJson(opened.ContextJson) : null;
        var before = openCtx is null ? null : QuestionKey(seller!.Session!.State, openCtx);
        var pictureBefore = openCtx is null ? null : PictureWaitKey(openCtx);
        var scope = PromptScope.Begin(phone);
        _turn.Scope = scope;
        try
        {
            await handle();
        }
        finally
        {
            _tapText = null;
            _turn.Scope = null;
            PromptScope.End();
        }

        seller ??= await _db.Sellers.Include(s => s.Session).FirstOrDefaultAsync(s => s.WhatsAppPhoneNumber == phone, ct);
        if (seller?.Session is not { } session || !SessionContextData.IsReadable(session.ContextJson)) return;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        var after = QuestionKey(session.State, ctx);
        // Another message came in between: the same button after it is no double tap any more.
        if (tapPromptId is null && ctx.LastTapAt is not null)
        {
            ctx.LastTapAt = null;
            session.ContextJson = ctx.ToJson();
            await _db.SaveChangesAsync(ct);
        }
        if (PictureWaitKey(ctx) is { } pictureAfter && pictureAfter != pictureBefore)
        {
            ctx.PendingPicturePromptId = scope.Id;
            session.ContextJson = ctx.ToJson();
            await _db.SaveChangesAsync(ct);
        }
        if (scope.SentAnswers)
        {
            ctx.ActivePromptId = scope.Id;
            ctx.ActivePromptQuestion = after;
        }
        // The turn moved on to another question without buttons for it (a plain-text question): older buttons must not answer it.
        else if (ctx.ActivePromptId is not null && before != after)
        {
            ctx.ActivePromptId = null;
            ctx.ActivePromptQuestion = null;
        }
        else if (!scope.SentCommands) return;
        if (scope.SentCommands) ctx.CommandPromptId = scope.Id;
        session.ContextJson = ctx.ToJson();
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>The tapped button or row of this turn as the webhook delivered it; null when the seller typed.</summary>
    private string? _tapText;
    /// <summary>The same tap as the engine reads it (translated label restored), set while its own message is handled.</summary>
    private string? _tappedMessage;

    /// <summary>
    /// The message is the tap itself, not text the seller typed: buttons carry fixed wording, so it is matched by code and never sent to a model.
    /// Text that a tap releases (a held request after "Yes") is the seller's own words and is still read normally.
    /// </summary>
    private bool IsTapped(string message) => _tappedMessage is not null && message.Trim() == _tappedMessage;

    private static readonly TimeSpan DoubleTapWindow = TimeSpan.FromSeconds(30);

    /// <summary>True when the tap may run. An answer is consumed, and that is saved, before the handler runs: a second tap finds it closed.</summary>
    private async Task<bool> TryAcceptTapAsync(string phone, Seller? seller, string text, string promptId, CancellationToken ct)
    {
        if (seller is not null) _translator.Seller = seller;
        var value = _translator.RestoreButtonLabel(text.Trim());
        // Before any staleness check: an old Menu or paging button in the chat keeps working.
        var kind = ClassifyTap(value);
        if (kind == TapKind.Navigation) return true;

        if (seller?.Session is { } session)
        {
            if (!SessionContextData.IsReadable(session.ContextJson)) return true;
            var ctx = SessionContextData.FromJson(session.ContextJson);
            var tap = $"{promptId}|{value}";
            if (ctx.ResolvedTaps?.Contains(tap) == true)
            {
                // A double tap: already done, nothing to say. Later, or after other taps, the seller may mean what is open now, so they are told.
                if (ctx.ResolvedTaps[^1] != tap || ctx.LastTapAt is not { } at || _clock.GetUtcNow().UtcDateTime - at > DoubleTapWindow)
                    await RefuseTapAsync(phone, text, "order-notes.already", ct);
                return false;
            }

            var current = kind == TapKind.Command
                ? promptId == ctx.CommandPromptId || promptId == ctx.ActivePromptId
                : promptId == ctx.ActivePromptId && ctx.ActivePromptQuestion == QuestionKey(session.State, ctx);
            if (current)
            {
                if (kind == TapKind.Answer)
                {
                    ctx.ActivePromptId = null;
                    ctx.ActivePromptQuestion = null;
                }
                (ctx.ResolvedTaps ??= new()).Add(tap);
                ctx.LastTapAt = _clock.GetUtcNow().UtcDateTime;
                if (ctx.ResolvedTaps.Count > RememberedTaps) ctx.ResolvedTaps.RemoveAt(0);
                session.ContextJson = ctx.ToJson();
                await _db.SaveChangesAsync(ct);
                return true;
            }

            if (ctx.ResolvedTaps?.Any(t => t.StartsWith(promptId + "|", StringComparison.Ordinal)) == true)
            {
                await RefuseTapAsync(phone, text, "order-notes.already", ct);
                return false;
            }
        }

        await RefuseTapAsync(phone, text, "order-notes.stale", ct);
        return false;
    }

    private async Task RefuseTapAsync(string phone, string text, string messageKey, CancellationToken ct)
    {
        _db.MessageLogs.Add(new MessageLog { Phone = phone, Direction = "inbound", RawText = text });
        await _sender.SendTextMessageAsync(phone, MessageTemplates.Get(messageKey), ct);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A tap normally arrives as the label the engine wrote; one that arrives as its displayed title ("✅ Yes", "🔹 Silk Suit Rs.8500") is put back
    /// to that label, for the labels matched by exact text.
    /// </summary>
    private static string UndecorateTap(Seller seller, string rawMessage)
    {
        var match = DecoratedTitle.Match((rawMessage ?? "").Trim());
        if (!match.Success) return rawMessage ?? "";
        var label = match.Groups["label"].Value;
        if (YesNoButtons.Contains(label)) return label;
        return seller.Session is { } session && SessionContextData.FromJson(session.ContextJson).ProductSuggestions?.Any(s => s.Title == label) == true
            ? label : rawMessage!;
    }

    private static readonly Regex DecoratedTitle = new(@"^(?:✅|❌|🔹|📦|🛍️)\s+(?<label>.+)$", RegexOptions.Compiled);

    /// <summary>What the bot is waiting on. When this changes, buttons sent for the earlier question no longer answer anything.</summary>
    private static string QuestionKey(ConversationState state, SessionContextData ctx) =>
        $"{(int)state}|{(ctx.PendingProductJson is null ? 0 : 1)}|{ctx.StatusRegression}|{ctx.ConfirmationId}|{ctx.PendingShopName}";
}
