using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Safety;
using OrderTrackerBot.Application.Time;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

public partial class ConversationEngine
{
    private async Task HandleCancelOrderRequestAsync(Seller seller, ConversationSession session, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.SellerId == seller.Id && o.Id == cmd.Number, ct);
        if (order is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.028", cmd.Number), ct);
            return;
        }

        // Stage 7: the gateway checks ownership and risk, and binds the YES to this confirmation (see HandleCancelConfirmationAsync).
        var decision = await new SafetyGateway(_db).AuthorizeAsync(seller, seller.WhatsAppPhoneNumber, TurnAction.CancelOrder, order.Id, null,
            _clock.GetUtcNow().UtcDateTime, ct);
        if (decision.Decision != SafetyDecision.RequireConfirmation)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.028", cmd.Number), ct);
            return;
        }
        ctx.ConfirmationId = decision.ConfirmationId;
        ctx.CancelOrderId = order.Id;
        ctx.CancelReasked = false;
        SetState(session, ConversationState.AwaitingCancelConfirmation);
        await AskYesNoAsync(seller,
            MessageTemplates.Get("commands2.001", order.Id, order.Customer?.Name, Formatters.ItemsSummary(order)), ct);
    }

    private async Task HandleCancelConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        // "ok" or an unrelated line is not a silent NO: the question is asked once more. A no, a command or a second unclear reply closes it.
        var text = message.Trim();
        if (!ctx.CancelReasked && ctx.CancelOrderId is { } waitingId
            && !CommandParser.IsAffirmative(text) && !CommandParser.IsNegative(text) && !CancelWords.Contains(text) && !StopPhrase.IsMatch(text)
            && (CommandParser.IsAcknowledgement(text) || CommandParser.TryParse(text) is null))
        {
            ctx.CancelReasked = true;
            await AskYesNoAsync(seller, MessageTemplates.Get("commands2.cancel.reask", waitingId), ct);
            return;
        }
        ctx.CancelReasked = false;
        SetState(session, ConversationState.Idle);
        if (ctx.ConfirmationId is { } confirmationId)
        {
            ctx.ConfirmationId = null;
            ctx.CancelOrderId = null;
            await HandleGatewayCancelAsync(seller, ctx, confirmationId, message, ct);
            return;
        }
        if (!CommandParser.IsAffirmative(message))
        {
            ctx.CancelOrderId = null;
            await ReplyAsync(seller, MessageTemplates.Get("commands2.002"), ct);
            return;
        }

        var order = await _db.Orders.Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == ctx.CancelOrderId && o.SellerId == seller.Id, ct);
        ctx.CancelOrderId = null;
        if (order is null) return;
        await ApplyCancelAsync(seller, ctx, order, ct);
    }

    /// <summary>Stage 7: a YES only cancels the order the question was asked under, and only if the gateway still allows it.</summary>
    private async Task HandleGatewayCancelAsync(Seller seller, SessionContextData ctx, string confirmationId, string message, CancellationToken ct)
    {
        var gateway = new SafetyGateway(_db);
        if (!CommandParser.IsAffirmative(message))
        {
            await gateway.RejectAsync(confirmationId, ct);
            await ReplyAsync(seller, MessageTemplates.Get("commands2.002"), ct);
            return;
        }

        var result = await gateway.ReauthorizeAsync(seller, seller.WhatsAppPhoneNumber, confirmationId, _clock.GetUtcNow().UtcDateTime, ct);
        if (result.Decision != SafetyDecision.Allow)
        {
            await ReplyGatewayRefusalAsync(seller, result.Decision, ct);
            return;
        }
        var order = await _db.Orders.Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == result.OrderId && o.SellerId == seller.Id, ct);
        if (order is null) return;
        await ApplyCancelAsync(seller, ctx, order, ct);
    }

    private async Task ApplyCancelAsync(Seller seller, SessionContextData ctx, Order order, CancellationToken ct)
    {
        RememberOrder(ctx, order.Id);
        var stockBefore = StockFootprint(order);

        _db.ActionLogs.Add(new ActionLog
        {
            SellerId = seller.Id,
            ActionType = ActionType.OrderCancelled,
            OrderId = order.Id,
            PayloadJson = JsonSerializer.Serialize(new { PreviousStatus = order.Status.ToString() })
        });
        order.Status = OrderStatus.Cancelled;
        order.CancelledAt = DateTime.UtcNow;
        await RecordCorrectionAsync(seller, order, ct);
        await ApplyStockChangeAsync(seller, stockBefore, StockFootprint(order), ct);
        await ReplyAsync(seller, MessageTemplates.Get("commands2.003", order.Id), ct);
    }

    /// <summary>The reply for a YES the gateway did not allow: an expired or changed order says so; anything else is the usual "not done".</summary>
    private async Task ReplyGatewayRefusalAsync(Seller seller, SafetyDecision decision, CancellationToken ct)
    {
        var key = decision switch
        {
            SafetyDecision.Expired => "guided.gateway.expired",
            SafetyDecision.Stale => "guided.gateway.stale",
            _ => "commands2.005",
        };
        await ReplyAsync(seller, MessageTemplates.Get(key), ct);
    }

    /// <summary>"sab aaj wale delivered": the shipped orders of today (seller's day), listed for YES before anything changes.</summary>
    private async Task HandleMarkAllTodayDeliveredAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        var dayStart = SellerClock.StartOfLocalDayUtc(seller.TimeZoneId, DateTime.UtcNow);
        var ids = await _db.Orders.Where(o => o.SellerId == seller.Id && o.Status == OrderStatus.Shipped && o.ShippedAt >= dayStart)
            .OrderBy(o => o.Id).Select(o => o.Id).ToListAsync(ct);
        if (ids.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("bulk.delivered.002"), ct);
            return;
        }
        ctx.BulkStatusOrderIds = ids;
        ctx.BulkStatusAskedAt = _clock.GetUtcNow().UtcDateTime;
        ctx.BulkStatusTarget = "delivered";
        SetState(session, ConversationState.AwaitingBulkStatusConfirmation);
        await AskYesNoAsync(seller, MessageTemplates.Get("bulk.delivered.001", ids.Count, string.Join(", #", ids)), ct);
    }

    /// <summary>On YES: each of today\'s shipped orders becomes delivered. One log entry lets a single "undo" put them all back.</summary>
    private async Task MarkTodayShippedDeliveredAsync(Seller seller, List<int> ids, CancellationToken ct)
    {
        var orders = await _db.Orders.Where(o => ids.Contains(o.Id) && o.SellerId == seller.Id && o.Status == OrderStatus.Shipped).ToListAsync(ct);
        if (orders.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("bulk.delivered.002"), ct);
            return;
        }
        _db.ActionLogs.Add(new ActionLog
        {
            SellerId = seller.Id,
            ActionType = ActionType.OrderStatusChanged,
            OrderId = null,
            PayloadJson = JsonSerializer.Serialize(new { BulkPrevious = orders.Select(o => new { o.Id, Status = o.Status.ToString() }) })
        });
        var now = DateTime.UtcNow;
        foreach (var order in orders)
        {
            order.Status = OrderStatus.Delivered;
            order.DeliveredAt = now;
        }
        await _db.SaveChangesAsync(ct);
        await ReplyAsync(seller, MessageTemplates.Get("bulk.delivered.003", orders.Count), ct);
    }

    private async Task HandleMarkAllPendingShippedAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        var ids = await _db.Orders.Where(o => o.SellerId == seller.Id && o.Status == OrderStatus.Pending)
            .Select(o => o.Id).ToListAsync(ct);

        if (ids.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.008"), ct);
            return;
        }

        ctx.BulkStatusOrderIds = ids;
        ctx.BulkStatusAskedAt = _clock.GetUtcNow().UtcDateTime;
        SetState(session, ConversationState.AwaitingBulkStatusConfirmation);
        await AskYesNoAsync(seller,
            MessageTemplates.Get("commands2.004", ids.Count, string.Join(", #", ids)), ct);
    }

    /// <summary>"Sara ke sab orders delivered": her open orders (not yet at that status) are listed for YES; the YES step moves them.</summary>
    private async Task AskCustomerBulkStatusAsync(Seller seller, ConversationSession session, SessionContextData ctx, string customerName, string status, CancellationToken ct)
    {
        var customer = await _db.Customers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.SellerId == seller.Id && c.DeletedAt == null && c.Name.ToLower() == customerName.ToLower(), ct);
        if (customer is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("bulk.customer.nobuyer", customerName), ct);
            return;
        }
        var target = status == "delivered" ? OrderStatus.Delivered : OrderStatus.Shipped;
        var ids = await _db.Orders.AsNoTracking()
            .Where(o => o.SellerId == seller.Id && o.CustomerId == customer.Id && o.Status != target
                && (o.Status == OrderStatus.Pending || o.Status == OrderStatus.Shipped))
            .OrderBy(o => o.Id).Select(o => o.Id).ToListAsync(ct);
        if (ids.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("bulk.customer.none", customer.Name), ct);
            return;
        }
        ctx.BulkStatusOrderIds = ids;
        ctx.BulkStatusAskedAt = _clock.GetUtcNow().UtcDateTime;
        ctx.BulkStatusTarget = "customer:" + status;
        SetState(session, ConversationState.AwaitingBulkStatusConfirmation);
        await AskYesNoAsync(seller, MessageTemplates.Get("bulk.customer.ask", customer.Name, status, string.Join(", #", ids)), ct);
    }

    /// <summary>The YES step of a customer-wide status: each listed order moves to the status; cancelled and returned orders are left alone.</summary>
    private async Task ApplyCustomerBulkStatusAsync(Seller seller, ConversationSession session, SessionContextData ctx, List<int> ids, string status, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && ids.Contains(o.Id)).OrderBy(o => o.Id).ToListAsync(ct);
        await RunStatusBatchAsync(seller, session, ctx, async () =>
        {
            var changed = 0;
            foreach (var order in orders.Where(o => o.Status is not (OrderStatus.Cancelled or OrderStatus.Returned)))
            {
                await ApplyStatusChangeAsync(seller, session, ctx, order, status, ct);
                changed++;
            }
            await ReplyAsync(seller, MessageTemplates.Get("bulk.customer.done", changed, status), ct);
        }, ct);
    }

    private async Task HandleBulkStatusConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        SetState(session, ConversationState.Idle);
        var ids = ctx.BulkStatusOrderIds ?? new List<int>();
        ctx.BulkStatusOrderIds = null;
        var target = ctx.BulkStatusTarget;
        ctx.BulkStatusTarget = null;
        var asked = ctx.BulkStatusAskedAt;
        ctx.BulkStatusAskedAt = null;

        if (!CommandParser.IsAffirmative(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.005"), ct);
            return;
        }
        if (!DraftConfirmation.IsFresh(asked, _clock.GetUtcNow().UtcDateTime))
        {
            await ReplyAsync(seller, MessageTemplates.Get("bulk.expired"), ct);
            return;
        }

        if (target is "customer:delivered" or "customer:shipped")
        {
            await ApplyCustomerBulkStatusAsync(seller, session, ctx, ids, target["customer:".Length..], ct);
            return;
        }
        if (target == "delivered")
        {
            await MarkTodayShippedDeliveredAsync(seller, ids, ct);
            return;
        }
        // A bulk-ship question left open from before the MVP cut.
        if (IsOutOfMvp(CommandKind.MarkAllPendingShipped))
        {
            await ReplyAsync(seller, MessageTemplates.Get("mvp.001"), ct);
            return;
        }

        var orders = await _db.Orders.Where(o => ids.Contains(o.Id) && o.SellerId == seller.Id).ToListAsync(ct);
        // Only orders that are still pending: one delivered, cancelled or returned since the list was shown is left as it is.
        var changed = 0;
        foreach (var order in orders.Where(o => o.Status == OrderStatus.Pending))
        {
            var stockBefore = StockFootprint(order);
            order.Status = OrderStatus.Shipped;
            order.ShippedAt = DateTime.UtcNow;
            await ApplyStockChangeAsync(seller, stockBefore, StockFootprint(order), ct);
            changed++;
        }

        await ReplyAsync(seller, MessageTemplates.Get("commands2.006", changed), ct);
    }

    /// <summary>Undoes everything the last voice note did, newest first (the range is recorded by HandleAudioMessageAsync).</summary>
    private async Task HandleUndoNoteAsync(Seller seller, CancellationToken ct)
    {
        var ctx = SessionContextData.FromJson(seller.Session!.ContextJson);
        var start = ctx.LastVoiceNoteStartLogId;
        var end = ctx.LastVoiceNoteEndLogId;
        var logs = end > start
            ? await _db.ActionLogs.Where(a => a.SellerId == seller.Id && !a.Undone && a.Id > start && a.Id <= end)
                .OrderByDescending(a => a.Id).ToListAsync(ct)
            : new List<ActionLog>();
        if (logs.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("voice-undo.001"), ct);
            return;
        }

        var undone = await HoldRepliesAsync(async () =>
        {
            foreach (var log in logs) await HandleUndoAsync(seller, ct, log);
        });

        // The range is used once: a second "undo note" must not undo the same work again.
        var latest = SessionContextData.FromJson(seller.Session!.ContextJson);
        latest.LastVoiceNoteEndLogId = start;
        if (latest.LastVoiceNoteHash is { } undoneHash) latest.ProcessedVoiceHashes?.Remove(undoneHash);
        await PersistAsync(seller.Session!, latest, ct);
        await ReplyAsync(seller, JoinReplies(undone.Append(MessageTemplates.Get("voice-undo.002", logs.Count))), ct);
    }

    private async Task HandleUndoAsync(Seller seller, CancellationToken ct, ActionLog? target = null)
    {
        var last = target ?? await _db.ActionLogs
            .Where(a => a.SellerId == seller.Id && !a.Undone)
            .OrderByDescending(a => a.Id)
            .FirstOrDefaultAsync(ct);

        if (last is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.007"), ct);
            return;
        }

        last.Undone = true;
        // Undoing an expense that was saved without asking is a correction: the confirmation comes back.
        if (last.ActionType == ActionType.ExpenseAdded && _turnCtx?.AutoExpenseLogId == last.Id)
        {
            await RetractAutoExpenseAsync(seller, ct);
            _turnCtx.AutoExpenseLogId = null;
        }

        switch (last.ActionType)
        {
            case ActionType.OrderCreated when last.OrderId is not null:
            {
                var order = await _db.Orders.Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == last.OrderId && o.SellerId == seller.Id, ct);
                if (order is null) return;
                if (_turnCtx?.AutoPriceUse is { } autoPrice && autoPrice.OrderId == order.Id)
                {
                    await RetractPriceAnswerAsync(seller, autoPrice.Arm, ct); // undoing an order priced without asking is a correction
                    _turnCtx.AutoPriceUse = null;
                }
                var stockBefore = StockFootprint(order);
                order.Status = OrderStatus.Cancelled;
                order.CancelledAt = DateTime.UtcNow;
                await ApplyStockChangeAsync(seller, stockBefore, StockFootprint(order), ct);
                await ReplyAsync(seller, MessageTemplates.Get("commands2.008", order.Id), ct);
                return;
            }
            case ActionType.OrderStatusChanged or ActionType.OrderCancelled when last.OrderId is not null:
            {
                var order = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
                    .FirstOrDefaultAsync(o => o.Id == last.OrderId, ct);
                if (order is null) return;

                using var doc = JsonDocument.Parse(last.PayloadJson);
                if (doc.RootElement.TryGetProperty("PreviousStatus", out var prevStatusEl))
                {
                    var stockBefore = StockFootprint(order);
                    order.Status = Enum.Parse<OrderStatus>(prevStatusEl.GetString()!);
                    await ApplyStockChangeAsync(seller, stockBefore, StockFootprint(order), ct);
                    await ReplyAsync(seller, MessageTemplates.Get("commands2.009", order.Id, order.Customer?.Name, Formatters.ItemsSummary(order), Formatters.Status(order.Status)), ct);
                }
                else if (doc.RootElement.TryGetProperty("PreviousPaymentStatus", out var prevPayEl))
                {
                    order.PaymentStatus = Enum.Parse<PaymentStatus>(prevPayEl.GetString()!);
                    if (order.PaymentStatus == PaymentStatus.Unpaid) order.PaidAt = null;
                    if (doc.RootElement.TryGetProperty("PreviousAmountPaid", out var prevAmountEl)) order.AmountPaid = prevAmountEl.GetDecimal();
                    await ReplyAsync(seller, MessageTemplates.Get("commands2.010", order.Id, order.PaymentStatus), ct);
                }
                return;
            }
            case ActionType.OrderStatusChanged when last.OrderId is null:
            {
                // A bulk "delivered" of today: every order goes back to the status it had.
                using var bulk = JsonDocument.Parse(last.PayloadJson);
                if (!bulk.RootElement.TryGetProperty("BulkPrevious", out var previous)) return;
                foreach (var item in previous.EnumerateArray())
                {
                    var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == item.GetProperty("Id").GetInt32() && o.SellerId == seller.Id, ct);
                    if (order is null) continue;
                    order.Status = Enum.Parse<OrderStatus>(item.GetProperty("Status").GetString()!);
                    order.DeliveredAt = null;
                }
                await _db.SaveChangesAsync(ct);
                await ReplyAsync(seller, MessageTemplates.Get("bulk.delivered.004"), ct);
                return;
            }
            case ActionType.OrderEdited:
                await UndoOrderEditAsync(seller, last, ct);
                return;
            case ActionType.CustomerUpdated:
                await UndoCustomerUpdateAsync(seller, last, ct);
                return;
            case ActionType.ExpenseAdded:
                await UndoExpenseAsync(seller, last, ct);
                return;
            case ActionType.ExpenseChanged:
                await UndoExpenseChangeAsync(seller, last, ct);
                return;
            case ActionType.CounterReturned:
                await UndoCounterReturnAsync(seller, last, ct);
                return;
            case ActionType.SupplierChanged:
                await UndoSupplierChangeAsync(seller, last, ct);
                return;
            case ActionType.LossLogged:
                await UndoLossAsync(seller, last, ct);
                return;
            case ActionType.WageLogged:
                await UndoWageAsync(seller, last, ct);
                return;
            case ActionType.DataImported:
                await UndoDataImportAsync(seller, last, ct);
                return;
            case ActionType.CustomFieldChanged:
                await UndoCustomFieldChangeAsync(seller, last, ct);
                return;
            case ActionType.CustomFieldRemoved:
                await UndoCustomFieldRemovedAsync(seller, last, ct);
                return;
            case ActionType.ProductPriceChanged:
            {
                using var doc = JsonDocument.Parse(last.PayloadJson);
                var productId = doc.RootElement.GetProperty("ProductId").GetInt32();
                var oldPrice = doc.RootElement.GetProperty("OldPrice").GetDecimal();
                var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == productId, ct);
                if (product is null) return;
                product.Price = oldPrice;
                await ReplyAsync(seller, MessageTemplates.Get("commands2.011", product.Name, Formatters.Money(oldPrice)), ct);
                return;
            }
            default:
                await ReplyAsync(seller, MessageTemplates.Get("commands2.012"), ct);
                return;
        }
    }

    private async Task HandlePaymentLinkAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        Order? order = cmd.Number is int n
            ? await _db.Orders.FirstOrDefaultAsync(o => o.SellerId == seller.Id && o.Id == n, ct)
            : await _db.Orders.Where(o => o.SellerId == seller.Id && o.PaymentStatus == PaymentStatus.Unpaid && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
                .OrderByDescending(o => o.CreatedAt).FirstOrDefaultAsync(ct);

        if (order is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.013"), ct);
            return;
        }

        // Safepay is saved as a merchant ID only; no hosted checkout exists yet, so it is never
        // shown to the buyer as a payment number. Only JazzCash / Easypaisa / Bank are listed.
        var methods = (await _db.PaymentMethods.Where(p => p.SellerId == seller.Id).ToListAsync(ct))
            .Where(m => m.Type != SellerPaymentMethodType.Safepay)
            .ToList();
        if (methods.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.014"), ct);
            return;
        }

        var lines = methods.Select(m => $"{PaymentMethodName(m.Type)}: {m.AccountNumberOrId}");
        await ReplyAsync(seller,
            MessageTemplates.Get("commands2.016", order.Id, Formatters.Money(OrderMoney.Balance(order) is > 0 and var due ? due : order.Total), (order.AmountPaid > 0 && order.PaymentStatus != PaymentStatus.Paid ? $" (baqi; {Formatters.Money(order.AmountPaid)} advance mila)" : ""), string.Join("\n", lines), seller.BusinessName, order.Id), ct);
    }

    private static string PaymentMethodName(SellerPaymentMethodType type) => type switch
    {
        SellerPaymentMethodType.JazzCash => "JazzCash",
        SellerPaymentMethodType.Easypaisa => "Easypaisa",
        SellerPaymentMethodType.Bank => "Bank",
        _ => type.ToString()
    };

    private async Task HandleAddPaymentMethodAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var type = Enum.Parse<SellerPaymentMethodType>(cmd.Text!, ignoreCase: true);

        if (type == SellerPaymentMethodType.Safepay && cmd.Text2 is null)
        {
            await ReplyAsync(seller,
                MessageTemplates.Get("commands2.017"), ct);
            return;
        }

        if (cmd.Text2 is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.018", cmd.Text, cmd.Text), ct);
            return;
        }

        var existing = await _db.PaymentMethods.FirstOrDefaultAsync(p => p.SellerId == seller.Id && p.Type == type, ct);
        if (existing is not null) existing.AccountNumberOrId = cmd.Text2;
        else _db.PaymentMethods.Add(new SellerPaymentMethod { SellerId = seller.Id, Type = type, AccountNumberOrId = cmd.Text2 });

        var count = await _db.PaymentMethods.CountAsync(p => p.SellerId == seller.Id, ct) + (existing is null ? 1 : 0);
        var others = new[] { "JazzCash", "Easypaisa", "Bank" }.Where(n => !n.Equals(type.ToString(), StringComparison.OrdinalIgnoreCase));
        await ReplyAsync(seller,
            type == SellerPaymentMethodType.Safepay
                ? MessageTemplates.Get("commands2.044")
                : count == 1
                    ? MessageTemplates.Get("commands2.045", PaymentMethodName(type), string.Join(", ", others))
                    : MessageTemplates.Get("commands2.046", PaymentMethodName(type), count), ct);
    }

    private async Task HandleAddTrackingAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var order = await _db.Orders.Where(o => o.SellerId == seller.Id && o.Status == OrderStatus.Shipped && o.TrackingNumber == null)
            .OrderByDescending(o => o.ShippedAt).FirstOrDefaultAsync(ct);

        if (order is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.019"), ct);
            return;
        }

        order.TrackingCourier = cmd.Text;
        order.TrackingNumber = cmd.Text2;
        await ReplyAsync(seller, MessageTemplates.Get("commands2.020", order.TrackingCourier, order.TrackingNumber), ct);
    }

    private async Task HandleTrackingLookupAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var order = await FindLatestOrderByCustomerNameAsync(seller, cmd.Text!, ct);
        if (order is null || order.TrackingNumber is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.021", cmd.Text), ct);
            return;
        }

        await ReplyAsync(seller,
            MessageTemplates.Get("commands2.022", order.Customer?.Name, order.Id, order.TrackingCourier, order.TrackingNumber, Formatters.Status(order.Status)), ct);
    }

    private async Task HandleCustomerOrderLookupAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var order = await FindLatestOrderByCustomerNameAsync(seller, cmd.Text!, ct);
        if (order is null)
        {
            // Nothing found: say what to type next, with a way back to the menu.
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("commands2.lookup.none", cmd.Text), new[] { "📋 Menu" }, ct);
            return;
        }

        await ReplyAsync(seller,
            MessageTemplates.Get("commands2.024", order.Customer?.Name, Formatters.ItemsSummary(order), Formatters.Money(order.Total), Formatters.Status(order.Status), $"{SellerClock.ToLocal(seller.TimeZoneId, order.CreatedAt):dd MMM yyyy, hh:mm tt}", order.Customer?.Phone, order.Customer?.Address), ct);
    }

    private async Task HandleFuzzyStatusUpdateAsync(Seller seller, ConversationSession session, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        var order = await FindLatestOrderByCustomerNameAsync(seller, cmd.Text!, ct);
        if (order is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.023", cmd.Text), ct);
            return;
        }

        var keyword = cmd.Text2!.StartsWith("deliver") ? "delivered" : cmd.Text2.StartsWith("ship") ? "shipped"
            : cmd.Text2 == "return" ? "returned" : "pending";
        await ApplyStatusChangeAsync(seller, session, ctx, order, keyword, ct);
    }

    private Task<Order?> FindLatestOrderByCustomerNameAsync(Seller seller, string name, CancellationToken ct) =>
        _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && o.Customer!.Name.ToLower() == name.ToLower())
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync(ct)!;

    private static readonly Regex DiscountSpec = new(
        @"^(?<code>\S+)\s*,\s*(?:(?<percent>\d+(?:\.\d+)?)\s*(?:percent|%|pc)|Rs\.?\s*(?<flat>\d+(?:\.\d+)?)(?:\s*flat)?|(?<flat>\d+(?:\.\d+)?)\s*(?:rs|rupees?|flat))\s*(?:,\s*category\s+(?<cat>[^,]+?))?\s*(?:,\s*(?<exp>.+?))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DiscountCodeOnly = new(@"^[A-Za-z0-9_-]{3,20}$", RegexOptions.Compiled);

    // Guided flow: "add discount" -> code -> value. Accepts a full spec at any step, and lets cancel words / commands out.
    private async Task HandleDiscountDetailsAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var trimmed = message.Trim();
        var command = CommandParser.TryParse(trimmed);
        var isCancel = CancelWords.Contains(trimmed);
        // Under the MVP cut no discount is created here (a state left from before the cut): a command still runs, anything else gets the cut reply.
        var cut = IsOutOfMvp(CommandKind.CreateDiscount);
        if (isCancel || (command is not null && (cut || command.Kind is not (CommandKind.AddProduct or CommandKind.AddProductsBulk))))
        {
            ctx.PendingDiscountCode = null;
            SetState(session, ConversationState.Idle);
            if (isCancel)
            {
                await ReplyAsync(seller, MessageTemplates.Get("commands2.025"), ct);
                return;
            }
            await ExecuteCommandAsync(seller, session, ctx, command!, ct);
            return;
        }
        if (cut)
        {
            ctx.PendingDiscountCode = null;
            SetState(session, ConversationState.Idle);
            await ReplyAsync(seller, MessageTemplates.Get("mvp.001"), ct);
            return;
        }

        var spec = CommandParser.NormalizeDiscountSpec(ctx.PendingDiscountCode is null ? trimmed : $"{ctx.PendingDiscountCode}, {trimmed}");
        if (DiscountSpec.IsMatch(spec))
        {
            ctx.PendingDiscountCode = null;
            SetState(session, ConversationState.Idle);
            await HandleCreateDiscountAsync(seller, new ParsedCommand { Kind = CommandKind.CreateDiscount, Text = spec }, ct);
            return;
        }

        if (ctx.PendingDiscountCode is null && DiscountCodeOnly.IsMatch(trimmed))
        {
            ctx.PendingDiscountCode = trimmed.ToUpperInvariant();
            await ReplyAsync(seller,
                MessageTemplates.Get("commands2.026", ctx.PendingDiscountCode), ct);
            return;
        }

        await ReplyAsync(seller,
            ctx.PendingDiscountCode is null
                ? MessageTemplates.Get("commands2.047")
                : MessageTemplates.Get("commands2.048", ctx.PendingDiscountCode), ct);
    }

    private async Task HandleCreateDiscountAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var match = DiscountSpec.Match(CommandParser.NormalizeDiscountSpec(cmd.Text!));
        if (!match.Success)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.027"), ct);
            return;
        }

        var isPercent = match.Groups["percent"].Success;
        var value = decimal.Parse(isPercent ? match.Groups["percent"].Value : match.Groups["flat"].Value);
        DateTime? expiresAt = null;
        if (match.Groups["exp"].Success)
        {
            if (!ReportPeriods.TryParseExpiry(match.Groups["exp"].Value, DateTime.UtcNow, seller.TimeZoneId, out var expiry))
            {
                await ReplyAsync(seller, MessageTemplates.Get("commands2.028"), ct);
                return;
            }
            expiresAt = expiry;
        }

        if (isPercent && value is <= 0 or > 100)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.029"), ct);
            return;
        }
        if (!isPercent && value <= 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.030"), ct);
            return;
        }

        var category = match.Groups["cat"].Success ? match.Groups["cat"].Value.Trim() : null;
        if (category is not null && !isPercent)
        {
            await ReplyAsync(seller, MessageTemplates.Get("discount-sale.001"), ct);
            return;
        }

        var code = match.Groups["code"].Value.ToUpperInvariant();
        if (await _db.Discounts.AnyAsync(d => d.SellerId == seller.Id && d.Code == code, ct))
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.031", code), ct);
            return;
        }
        _db.Discounts.Add(new Discount
        {
            SellerId = seller.Id,
            Code = code,
            Type = isPercent ? DiscountType.Percent : DiscountType.Flat,
            Value = value,
            ExpiresAt = expiresAt,
            Category = category
        });

        string reply;
        if (category is not null)
        {
            reply = expiresAt is null
                ? MessageTemplates.Get("discount-sale.002", code, $"{value}%", category)
                : MessageTemplates.Get("discount-sale.003", code, $"{value}%", category, (expiresAt.Value - DateTime.UtcNow).Days, $"{expiresAt:dd MMM}");
        }
        else
        {
            var valueText = isPercent ? $"{value}% off" : $"{Formatters.Money(value)} flat off";
            reply = expiresAt is null
                ? MessageTemplates.Get("commands2.049", code, valueText)
                : MessageTemplates.Get("commands2.050", code, valueText, (expiresAt.Value - DateTime.UtcNow).Days, $"{expiresAt:dd MMM}");
        }
        await ReplyAsync(seller, reply, ct);
    }

    private async Task StartResetAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        SetState(session, ConversationState.AwaitingResetConfirmation);
        ctx.ResetAskedAt = _clock.GetUtcNow().UtcDateTime;
        ctx.ResetGenerationId = Guid.NewGuid().ToString("N");
        await AskYesNoAsync(seller,
            MessageTemplates.Get("commands2.032"), ct);
    }

    private async Task HandleResetConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var asked = ctx.ResetAskedAt;
        var generation = ctx.ResetGenerationId;
        ctx.ResetAskedAt = null;
        ctx.ResetGenerationId = null;
        SetState(session, ConversationState.Idle);

        if (!CommandParser.IsAffirmative(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.033"), ct);
            return;
        }
        if (!ResetConfirmation.IsValid(asked, generation, _clock.GetUtcNow().UtcDateTime))
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.034"), ct);
            return;
        }

        // Claim before wiping. The claim commits on its own, so a crash after it leaves the account untouched and the seller can ask again.
        if (!await ResetConfirmation.TryClaimAsync(_db, session.Id, generation!, ct))
        {
            // Another instance won the claim and has already moved the session on. Put back exactly what this turn loaded, so the
            // save at the end of the turn writes nothing over the winner's state (onboarding) or context.
            ctx.ResetAskedAt = asked;
            ctx.ResetGenerationId = generation;
            SetState(session, ConversationState.AwaitingResetConfirmation);
            await ReplyAsync(seller, MessageTemplates.Get("commands2.035"), ct);
            return;
        }

        // The wipe is one SaveChanges, so it either fully applies or leaves the data as it was.
        await SellerAccountReset.ResetAsync(_db, seller, ct, _features.UnplacedCaptureSalt);
        ctx.ResetToEmpty(); // the end-of-turn save writes this object back, so it must be emptied too, not only the stored JSON
        session.ContextJson = null; // the session context (catalog page, stock cart, feature memory) starts empty too
        await _db.SaveChangesAsync(ct); // persist before telling the seller it worked
        await ReplyAsync(seller, MessageTemplates.Get("commands2.036"), ct);
        await StartOnboardingAsync(seller, session, ct);
    }

    private async Task HandleCustomerFeedbackListAsync(Seller seller, CancellationToken ct)
    {
        var items = await _db.CustomerFeedbacks
            .Where(f => f.SellerId == seller.Id)
            .OrderByDescending(f => f.CreatedAt)
            .Take(10)
            .ToListAsync(ct);

        if (items.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.037"), ct);
            return;
        }

        static string Emoji(string? s) => s switch { "positive" => " 😊", "negative" => " 😞", "neutral" => " 😐", _ => "" };
        var lines = items.Select((f, i) =>
            $"{i + 1}. {f.CustomerName ?? "Customer"}{(f.OrderId is null ? "" : $" (#{f.OrderId})")} - \"{f.Text}\"{Emoji(f.Sentiment)}");
        var positive = items.Count(f => f.Sentiment == "positive");
        var negative = items.Count(f => f.Sentiment == "negative");
        var overall = positive + negative == 0 ? "" : positive >= negative
            ? MessageTemplates.Get("commands2.051")
            : MessageTemplates.Get("commands2.052");
        await ReplyAsync(seller, MessageTemplates.Get("commands2.038", string.Join("\n", lines), overall), ct);
    }

    private async Task HandleDiscountListAsync(Seller seller, ConversationSession session, CancellationToken ct)
    {
        var discounts = await _db.Discounts
            .Where(d => d.SellerId == seller.Id && d.IsActive && (d.ExpiresAt == null || d.ExpiresAt > DateTime.UtcNow))
            .ToListAsync(ct);

        if (discounts.Count == 0)
        {
            SetState(session, ConversationState.AwaitingDiscountDetails);
            await ReplyAsync(seller, MessageTemplates.Get("commands2.039", HowToText("discount")), ct);
            return;
        }

        var lines = discounts.Select((d, i) =>
        {
            var value = d.Type == DiscountType.Percent ? $"{d.Value}%" : Formatters.Money(d.Value) + " flat";
            var expiry = d.ExpiresAt is null ? "no expiry" : $"expires {d.ExpiresAt:dd MMM}";
            return $"{i + 1}. {d.Code} - {value} - {expiry}";
        });
        await ReplyAsync(seller, MessageTemplates.Get("commands2.040", string.Join("\n", lines)), ct);
    }

    private async Task HandleCreateLoyaltyAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        _db.LoyaltyRules.Add(new LoyaltyRule { SellerId = seller.Id, OrderThreshold = cmd.Number!.Value, DiscountPercent = cmd.Amount!.Value });
        await ReplyAsync(seller,
            MessageTemplates.Get("commands2.041", cmd.Number, cmd.Amount), ct);
    }

    private async Task HandleLoyalCustomersAsync(Seller seller, CancellationToken ct)
    {
        // Aggregated client-side: Sqlite (dev/docker provider) can't SUM a decimal column in SQL.
        var rows = await _db.Orders
            .Where(o => o.SellerId == seller.Id && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Customer!.DeletedAt == null)
            .Select(o => new { o.CustomerId, o.Customer!.Name, o.Total })
            .ToListAsync(ct);
        var top = rows
            .GroupBy(o => new { o.CustomerId, o.Name })
            .Select(g => new { g.Key.Name, Orders = g.Count(), Total = g.Sum(o => o.Total) })
            .OrderByDescending(g => g.Orders).ThenByDescending(g => g.Total)
            .Take(5)
            .ToList();

        if (top.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.042"), ct);
            return;
        }

        var lines = top.Select((c, i) => $"{i + 1}. {c.Name} - {c.Orders} orders - {Formatters.Money(c.Total)}");
        var reply = MessageTemplates.Get("commands2.054", string.Join("\n", lines));
        if (top.Count > 0 && _features.Discounts)
            reply += $"\n\n🌟 Tip: {top[0].Name} ko discount code bhej kar retain karein — \"create discount\" try karein.";
        await ReplyAsync(seller, reply, ct);
    }

    private async Task HandleFeedbackAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        _db.MerchantFeedbacks.Add(new MerchantFeedback { SellerId = seller.Id, Text = cmd.Text! });
        await ReplyAsync(seller, MessageTemplates.Get("commands2.043"), ct);
        await _founderAlerts.NotifyAsync(seller.Id, $"[{seller.BusinessName}] {cmd.Text}", ct);
    }
}
