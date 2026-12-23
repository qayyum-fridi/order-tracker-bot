using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// "chaar hazaar ka advance" with no order named: the model asks which order, and the amount is kept so the answer ("#1032", "Ayesha")
// applies it. The answer is turned into the existing "order 1032 advance 4000" command, so its own confirmation card and checks run.
public partial class ConversationEngine
{
    private static readonly Regex AdvanceWord = new(@"(?<![\p{L}\p{N}])(?:advance|adv|ایڈوانس)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OrderNumberReply = new(@"^\s*(?:order\s*)?#?(?<id>\d{1,9})\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The amount said with "advance" once taken-back amounts ("paanch hazaar nahi, chaar hazaar") are left out; null unless it is exactly one.</summary>
    internal static decimal? SaidAdvanceAmount(string message)
    {
        if (!AdvanceWord.IsMatch(message)) return null;
        var left = SpokenNumbers.Amounts(message).Except(SpokenNumbers.RetractedAmounts(message)).Except(SpokenNumbers.NegatedAmounts(message)).ToList();
        return left.Count == 1 ? left[0] : null;
    }

    /// <summary>
    /// The model asked "which order?" for an advance: the amount is kept (<see cref="SessionContextData.PendingAdvance"/>) and the recent unpaid orders are
    /// offered as taps. True when the question was sent (the caller sends nothing else).
    /// </summary>
    private async Task<bool> TryParkAdvanceAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (session.State != ConversationState.Idle || SaidAdvanceAmount(message) is not { } amount) return false;
        ctx.PendingAdvance = new PendingAdvanceData { Amount = amount, At = _clock.GetUtcNow().UtcDateTime };
        var orders = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && o.PaymentStatus != PaymentStatus.Paid && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).Take(GuidedChoiceLimit).ToListAsync(ct);
        var question = MessageTemplates.Get("order-notes.advance.which", Formatters.Money(amount));
        var withPhone = OrdersNeedPhone(orders);
        var options = orders.Select(o => new ChoiceOption(OrderChoiceLabel(o, withPhone), "#" + o.Id)).ToList();
        await SendChoicesAsync(seller.WhatsAppPhoneNumber, question, options, ct);
        return true;
    }

    /// <summary>
    /// The reply to "how much did Sara pay?" as the model read it: an amount with no order of its own is the payment of the order that was asked about.
    /// Any other reading closes the question. The payment still waits for its own YES.
    /// </summary>
    private TurnAction AnswerPaymentAsk(ConversationSession session, SessionContextData ctx, TurnAction action, string message)
    {
        if (ctx.PaymentAsk is not { } ask) return action;
        ctx.PaymentAsk = null;
        if (session.State != ConversationState.Idle || _clock.GetUtcNow().UtcDateTime - ask.At > PickQuestionExpiry) return action;
        var amount = action.Action switch
        {
            TurnAction.RecordPayment when SaidOrderId(action, message) is null && !SaidName(action.CustomerName, message) => action.Amount,
            TurnAction.ProvideField when BareAmount.Match(action.Value ?? "") is { Success: true } said
                && decimal.TryParse(said.Groups["n"].Value.Replace(",", ""), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var value) => value,
            _ => null,
        };
        if (amount is not > 0 && !(action.Action == TurnAction.RecordPayment && (action.PaidInFull || action.PaidHalf) && !SaidName(action.CustomerName, message))) return action;
        var payment = new TurnAction { Action = TurnAction.RecordPayment, OrderId = ask.OrderId, OrderRefVerified = true, Amount = amount, PaidInFull = action.PaidInFull, PaidHalf = action.PaidHalf };
        payment.Also.AddRange(action.Also);
        return payment;
    }

    /// <summary>
    /// The next message after that question. An order number ("#1032") or a customer's name (their newest unpaid order) becomes
    /// "order 1032 advance 4000"; anything else drops the kept amount and is read as usual. The amount is used once, within the pick-question limit.
    /// </summary>
    private async Task<string?> TakePendingAdvanceAsync(Seller seller, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (ctx.PendingAdvance is not { } pending) return null;
        ctx.PendingAdvance = null;
        if (_clock.GetUtcNow().UtcDateTime - pending.At > PickQuestionExpiry || message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 4) return null;

        var amount = pending.Amount.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        if (OrderNumberReply.Match(message) is { Success: true } byNumber && int.TryParse(byNumber.Groups["id"].Value, out var id))
            return await _db.Orders.AnyAsync(o => o.Id == id && o.SellerId == seller.Id, ct) ? $"order {id} advance {amount}" : null;

        var name = Regex.Replace(message.Trim(), @"\s+(?:ka|ke|ki)(?:\s+order)?$", "", RegexOptions.IgnoreCase);
        var customers = await CustomersNamedAsync(seller, name, ct);
        if (customers.Count != 1) return null;
        var order = await _db.Orders.Where(o => o.SellerId == seller.Id && o.CustomerId == customers[0].Id
                && o.PaymentStatus != PaymentStatus.Paid && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct);
        return order is null ? null : $"order {order.Id} advance {amount}";
    }
}
