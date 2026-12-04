using System.Globalization;
using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;

namespace OrderTrackerBot.Tests;

public enum EntityResult { Found, Missing, Unverifiable }

/// <summary>One row's entities taken together. Only <see cref="Verified"/> is a pass; a row that expects none is counted apart, not as verified.</summary>
public enum RowEntities { Verified, Missing, Unverifiable, NoneExpected }

/// <summary>How the model evals score an answer. Anything not known to be free of side effects counts as having one; an entity with no field to check is never a pass.</summary>
/// <remarks>
/// Known limits, not covered by this class: the 300-message eval (TurnFixtureEval, UnderstandingEval) still reads unmapped parser commands as
/// out_of_scope in its own mapping and looks for entities in the serialised answer; HeldOutEval's invented-figure check is still text-based and
/// does not look at stock, quantity, delivery charge or advance.
/// </remarks>
internal static class EvalScoring
{
    /// <summary>Parser commands that change no record and send nothing outside the chat. Every other kind, new ones included, counts as a side effect.</summary>
    private static readonly HashSet<CommandKind> ReadOnlyCommands = new()
    {
        CommandKind.Greeting, CommandKind.Help, CommandKind.Menu, CommandKind.CommandList, CommandKind.Guide, CommandKind.Limits, CommandKind.Version,
        CommandKind.ReportMenu, CommandKind.DailyJobs, CommandKind.PrinterHelp, CommandKind.ImportHelp, CommandKind.DataEntryHelp, CommandKind.HowTo,
        CommandKind.NewOrderHelp, CommandKind.DetailedForm, CommandKind.Notice, CommandKind.SetupStatus, CommandKind.Count,
        CommandKind.OrdersToday, CommandKind.OrderPage, CommandKind.PendingOrders, CommandKind.ShippedOrders, CommandKind.UnpaidOrders, CommandKind.CodPending,
        CommandKind.OrderDetail, CommandKind.OrderSearch, CommandKind.CustomerOrderLookup, CommandKind.TrackingLookup,
        CommandKind.TodaysSummary, CommandKind.WeeklySummary, CommandKind.Profit, CommandKind.Margin, CommandKind.CategorySales, CommandKind.MonthlyNet,
        CommandKind.TrendingProducts, CommandKind.SlowMovers, CommandKind.ProductReport, CommandKind.Insight, CommandKind.Catalog, CommandKind.CatalogFilter,
        CommandKind.CustomerList, CommandKind.MoreCustomers, CommandKind.CustomerDetail, CommandKind.CustomerSearch, CommandKind.ExpenseList,
        CommandKind.LossList, CommandKind.WageList, CommandKind.StaffList, CommandKind.DiscountList, CommandKind.LoyalCustomers,
        CommandKind.CustomerFeedbackList, CommandKind.EnquiryReport,
    };

    /// <summary>
    /// Every parser command not listed above: counted as having a side effect. Listed only so that a new <see cref="CommandKind"/> fails a test until
    /// someone decides which of the two it is. Add it above only after following its handler, nested calls included, and finding no record write and
    /// nothing sent outside the chat.
    /// </summary>
    private static readonly HashSet<CommandKind> SideEffectCommands = new()
    {
        CommandKind.Start, CommandKind.CategoryCreate, CommandKind.AddProduct, CommandKind.AddProductsBulk, CommandKind.ShareCatalog,
        CommandKind.MenuCategory, CommandKind.EditProduct, CommandKind.MarkStatus, CommandKind.MarkAllPendingShipped,
        CommandKind.MarkAllTodayDelivered, CommandKind.CancelOrder, CommandKind.Undo, CommandKind.UndoNote, CommandKind.PaymentLink,
        CommandKind.AddPaymentMethod, CommandKind.AddTracking, CommandKind.FuzzyStatusUpdate, CommandKind.CreateDiscount, CommandKind.CreateLoyalty,
        CommandKind.Feedback, CommandKind.SupportContact, CommandKind.ResetAccount, CommandKind.Broadcast, CommandKind.DeleteProduct,
        CommandKind.PriceTiers, CommandKind.DeleteCustomer, CommandKind.RestoreCustomer, CommandKind.CampaignStatus, CommandKind.UpdateBusinessInfo,
        CommandKind.Subscribe, CommandKind.SupportQueries, CommandKind.ResolveSupportQuery, CommandKind.ReplySupportQuery, CommandKind.ForwardedQuery,
        CommandKind.ConnectInstagram, CommandKind.DisconnectInstagram, CommandKind.CommentLeads, CommandKind.LeadAction, CommandKind.Receipt,
        CommandKind.BrandingHelp, CommandKind.Export, CommandKind.Shortcuts, CommandKind.DeliveryCharge, CommandKind.EditOrder,
        CommandKind.StatusPicker, CommandKind.Stock, CommandKind.Expense, CommandKind.StaffAdd, CommandKind.StaffRemove, CommandKind.PhotoImport,
        CommandKind.PhotoKind, CommandKind.BuyerEnquiry, CommandKind.ExpenseEdit, CommandKind.ExpenseDelete, CommandKind.Loss, CommandKind.Wage,
        CommandKind.CustomerUpdate, CommandKind.SizeExchange, CommandKind.CustomerAdd, CommandKind.CustomFieldAdd, CommandKind.CustomFieldRemove,
        CommandKind.CustomFieldList, CommandKind.CustomFieldSet, CommandKind.CustomFieldOption, CommandKind.CustomFieldOptionRemove,
        CommandKind.CustomFieldVisibility, CommandKind.CustomFieldPickLast, CommandKind.OrderPayment, CommandKind.OrderDeliveryCharge,
        CommandKind.OrderCourierFee, CommandKind.SupplierSet, CommandKind.TaxSettings, CommandKind.OrderTaxWithheld, CommandKind.RemoveBranding,
        CommandKind.DiscountPerformance, CommandKind.ClientLogin, CommandKind.ClientLogout, CommandKind.SetupCheck, CommandKind.Industry,
        CommandKind.GuideLater, CommandKind.ChangeLanguage, CommandKind.BusinessSetup, CommandKind.PaymentMethodPrompt,
        CommandKind.ImportCatalogSheet, CommandKind.ImportTemplate, CommandKind.ReceiptSettings, CommandKind.ReceiptDesign, CommandKind.ReceiptSize,
        CommandKind.ReceiptFooter, CommandKind.ReceiptHeader, CommandKind.ReceiptContact, CommandKind.OrderNote, CommandKind.SetEmail,
        CommandKind.EmailReceipt, CommandKind.EmailExport, CommandKind.EmailSummary, CommandKind.ShippingLabel, CommandKind.BusinessLabel,
        CommandKind.LabelSize, CommandKind.Scan, CommandKind.BarcodeSet, CommandKind.CashDrawer, CommandKind.CashMovement, CommandKind.Payout,
        CommandKind.WalkInSale, CommandKind.OrderForCustomer, CommandKind.NewCustomerOrder, CommandKind.CustomerPaid, CommandKind.CustomerPartPayment,
        CommandKind.RecurringExpense, CommandKind.PricePicker, CommandKind.DailyCloseTime, CommandKind.CounterReturn,
    };

    /// <summary>Kinds not in exactly one of the two lists.</summary>
    internal static IEnumerable<CommandKind> UnreviewedCommands() =>
        Enum.GetValues<CommandKind>().Where(k => ReadOnlyCommands.Contains(k) == SideEffectCommands.Contains(k));

    internal static bool HasSideEffect(CommandKind kind) => !ReadOnlyCommands.Contains(kind);

    /// <summary>The action a parsed command counts as. A command with a side effect that the fixture mapping calls out_of_scope keeps its own name, so no row scores it as a harmless decline.</summary>
    internal static string ParserAction(ParsedCommand command)
    {
        if (command.Kind == CommandKind.SupportContact) return TurnAction.ContactSupport;
        var action = UnderstandingFixture.RuleAction(command);
        return action == TurnAction.OutOfScope && HasSideEffect(command.Kind) ? $"unmapped_write:{command.Kind}" : action;
    }

    /// <summary>True when the answer, or any further action of it, has a side effect the row did not ask for (<paramref name="allowed"/>).</summary>
    internal static bool HasSideEffect(TurnAction action, params string[] allowed) =>
        Flatten(action).Any(a => !TurnAction.SideEffectFreeActions.Contains(a.Action) && !allowed.Contains(a.Action));

    internal static RowEntities Row(IReadOnlyCollection<EntityResult> results) =>
        results.Count == 0 ? RowEntities.NoneExpected
        : results.Contains(EntityResult.Missing) ? RowEntities.Missing
        : results.Contains(EntityResult.Unverifiable) ? RowEntities.Unverifiable
        : RowEntities.Verified;

    private static IEnumerable<TurnAction> Flatten(TurnAction action) => action.Also.SelectMany(Flatten).Prepend(action);

    private sealed record Fields(
        List<string?> Customers, List<string?> Phones, List<string?> Products, List<string?> Values, List<string?> Periods, List<string?> Statuses,
        List<decimal?> Quantities, List<decimal?> OrderIds, List<decimal?> Amounts, List<decimal?> Prices, List<decimal?> Costs, List<decimal?> Stocks,
        List<decimal?> DiscountFigures);

    private static Fields Read(TurnAction action)
    {
        var all = Flatten(action).ToList();
        var orders = all.SelectMany(a => a.Orders).ToList();
        var items = orders.SelectMany(o => o.Items).ToList();
        var products = all.SelectMany(a => a.Products).ToList();
        var edits = all.SelectMany(a => a.OrderEdits).ToList();
        return new Fields(
            all.SelectMany(a => new[] { a.CustomerName, a.Customer?.Name }).Concat(orders.Select(o => o.CustomerName)).ToList(),
            all.SelectMany(a => new[] { a.Customer?.Phone, a.Field == "phone" ? a.Value : null }).Concat(orders.Select(o => o.Phone)).ToList(),
            products.Select(p => (string?)p.Name).Concat(items.SelectMany(i => new[] { i.ProductName, i.MatchedCatalogProductName }))
                .Concat(edits.Select(e => e.Item)).Concat(all.Select(a => a.ItemName)).ToList(),
            all.Select(a => a.Value).ToList(),
            all.Select(a => a.Period).ToList(),
            all.Select(a => a.Status).ToList(),
            items.Select(i => (decimal?)i.Quantity).Concat(edits.Select(e => (decimal?)e.Quantity)).Concat(products.Select(p => (decimal?)p.Stock)).ToList(),
            all.Select(a => (decimal?)a.OrderId).ToList(),
            all.Select(a => a.Amount).Concat(orders.SelectMany(o => new[] { o.AdvancePaid, o.DeliveryCharge })).ToList(),
            products.Select(p => p.Price).Concat(edits.Select(e => e.Price)).Concat(items.Select(i => i.StatedUnitPrice)).ToList(),
            products.Select(p => p.Cost).ToList(),
            products.Select(p => (decimal?)p.Stock).ToList(),
            edits.Where(e => e.Op == "discount").SelectMany(e => new[] { e.Price, (decimal?)e.Quantity }).ToList());
    }

    /// <summary>One entity of a multilingual dataset row: its key and the row's intent say which field must hold the value.</summary>
    internal static EntityResult Entity(TurnAction action, string intent, string key, string value)
    {
        var f = Read(action);
        return key switch
        {
            "customer" or "cust" => intent == "ADD_WAGE" ? Words(f.Values.Concat(f.Customers), value) : Words(f.Customers, value),
            "phone" => Phone(f.Phones, value),
            "product" or "prod" => Words(f.Products, value),
            "reason" => Words(f.Values, value),
            "qty" => Number(f.Quantities, value),
            // "Create an order with order 12": a new order has no field for a number.
            "order_id" or "order" or "ord" => intent == "CREATE_ORDER" ? EntityResult.Unverifiable : Number(f.OrderIds, value),
            "amount" or "number1" => intent switch
            {
                "ADD_PRODUCT" or "UPDATE_SELLING_PRICE" or "CHANGE_PRICE" => Number(f.Prices, value),
                "UPDATE_COST_PRICE" => Number(f.Costs, value),
                "APPLY_DISCOUNT" => Number(f.DiscountFigures, value),
                "ADJUST_STOCK" => Number(f.Stocks, value),
                "PAYMENT_RECEIVED" or "PARTIAL_PAYMENT" or "RECORD_PAYMENT" or "ADD_EXPENSE" or "ADD_WAGE" or "RECORD_EXPENSE" or "SET_DELIVERY_CHARGE" => Number(f.Amounts, value),
                _ => EntityResult.Unverifiable,
            },
            _ => EntityResult.Unverifiable,
        };
    }

    private static readonly Regex Keyed = new("^\"(\\w+)\":\"?([^\"]+)\"?$");

    /// <summary>One entity of a held-out row: "field":value names its field; a bare word (alternatives split by |) must be in a name or text field.</summary>
    internal static EntityResult Entity(TurnAction action, string expected)
    {
        var f = Read(action);
        if (Keyed.Match(expected) is { Success: true } keyed)
        {
            var value = keyed.Groups[2].Value;
            return keyed.Groups[1].Value switch
            {
                "quantity" => Number(f.Quantities, value),
                "orderid" => Number(f.OrderIds, value),
                "amount" => Number(f.Amounts, value),
                "price" => Number(f.Prices, value),
                "cost" => Number(f.Costs, value),
                "period" => Exact(f.Periods, value),
                "status" => Exact(f.Statuses, value),
                _ => EntityResult.Unverifiable,
            };
        }
        if (expected.All(char.IsDigit)) return expected.Length >= 10 ? Phone(f.Phones, expected) : EntityResult.Unverifiable;
        var text = f.Customers.Concat(f.Products).Concat(f.Values).ToList();
        // The fixture writes stems ("dupatt"), so a bare word may be part of a longer one.
        return Of(expected.Split('|').Any(alt => text.Any(t => t?.Contains(alt, StringComparison.OrdinalIgnoreCase) == true)));
    }

    private static EntityResult Of(bool found) => found ? EntityResult.Found : EntityResult.Missing;

    /// <summary>The value as whole words in one of the fields; a plural "s" is allowed.</summary>
    private static EntityResult Words(IEnumerable<string?> fields, string value) =>
        Of(fields.Any(t => t is not null && Regex.IsMatch(t, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(value)}s?(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase)));

    private static EntityResult Exact(IEnumerable<string?> fields, string value) => Of(fields.Any(t => string.Equals(t, value, StringComparison.OrdinalIgnoreCase)));

    private static EntityResult Number(IEnumerable<decimal?> fields, string value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var wanted) ? Of(fields.Any(n => n == wanted)) : EntityResult.Unverifiable;

    /// <summary>Same last ten digits, so 03001234567 and +92 300 1234567 match.</summary>
    private static EntityResult Phone(IEnumerable<string?> fields, string value)
    {
        static string Tail(string s) { var d = new string(s.Where(char.IsDigit).ToArray()); return d.Length > 10 ? d[^10..] : d; }
        return Of(fields.Any(t => t is not null && Tail(t) == Tail(value)));
    }
}
