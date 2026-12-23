using OrderTrackerBot.Application.Time;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

public partial class ConversationEngine
{
    // One label for the way back to the main menu (rows and the help list). 11 chars, inside the 20 / 24 limits.
    internal const string MainMenuLabel = "⬅️ Main Menu";

    private static readonly MenuRow BackToMenu = new("menu", MainMenuLabel);

    private static readonly IReadOnlyList<MenuSection> HelpSections = new[]
    {
        new MenuSection("Zaroori commands", new[]
        {
            new MenuRow("orders today", "Orders today"),
            new MenuRow("pending orders", "Pending orders"),
            new MenuRow("catalog", "Catalog"),
            new MenuRow("payment link", "Payment link"),
            new MenuRow("menu", MainMenuLabel)
        })
    };

    // Rows hidden from the menu lists. They stay in the code; remove an id here to show it again.
    private static readonly HashSet<string> HiddenMenuRowIds = new()
    {
        "menu shop", "walkin", "new order (detailed)", "add product (detailed)", "add customer (detailed)", "scan cart"
    };

    // Rows hidden when their feature flag is off (Features:Discounts / Loyalty / Payments / Payouts / Drawer / Labels). Typed commands keep working; only the menu lists change.
    private static readonly HashSet<string> DiscountMenuRowIds = new() { "menu discounts", "discount performance", "discount list", "add discount" };
    private static readonly HashSet<string> LoyaltyMenuRowIds = new() { "create loyalty", "loyal customers" };
    private static readonly HashSet<string> PaymentMenuRowIds = new() { "menu payments", "payment link", "add payment" };
    private static readonly HashSet<string> PayoutMenuRowIds = new() { "payout pending" };
    private static readonly HashSet<string> DrawerMenuRowIds = new() { "drawer" };
    private static readonly HashSet<string> LabelMenuRowIds = new() { "label" };

    // Instagram rows, shown only when Features:Instagram is on (see FeatureOptions.Instagram).
    private static readonly HashSet<string> InstagramMenuRowIds = new() { "comment leads", "connect instagram" };

    private bool MenuRowHidden(string id) =>
        HiddenMenuRowIds.Contains(id)
        || (!_features.Discounts && DiscountMenuRowIds.Contains(id))
        || (!_features.Loyalty && LoyaltyMenuRowIds.Contains(id))
        || (!_features.Payments && PaymentMenuRowIds.Contains(id))
        || (!_features.Payouts && PayoutMenuRowIds.Contains(id))
        || (!_features.Drawer && DrawerMenuRowIds.Contains(id))
        || (!_features.Labels && LabelMenuRowIds.Contains(id))
        || IsCutCommandText(id);

    private IReadOnlyList<MenuRow> VisibleRows(IEnumerable<MenuRow> rows) => rows.Where(r => !MenuRowHidden(r.Id)).ToArray();

    private IReadOnlyList<MenuSection> VisibleSections(IEnumerable<MenuSection> sections) =>
        sections.Select(s => new MenuSection(s.Title, VisibleRows(s.Rows))).ToArray();

    private static readonly IReadOnlyList<MenuSection> MainMenuSections = new[]
    {
        new MenuSection("Categories", new[]
        {
            new MenuRow("menu orders", "📦 Orders"),
            new MenuRow("menu reports", "📊 Reports"),
            new MenuRow("menu catalog", "🛍️ Catalog"),
            new MenuRow("menu payments", "💰 Payments"),
            new MenuRow("menu discounts", "🎟️ Discounts"),
            new MenuRow("menu customers", "👥 Customers"),
            new MenuRow("menu shop", "🏪 Counter Sales"),
            new MenuRow("menu settings", "⚙️ Settings"),
            new MenuRow("business setup", "⚙️ Business Setup"),
            new MenuRow("change language", "🌐 Language")
        })
    };

    // Rows that need typed details (add product, add discount, ...) are "how to" commands that show the exact format.
    // Undo is deliberately not tappable: an accidental tap would silently revert the last action.
    // Each category body is the template menu.<category>, filled from the seller's kind of shop (see MenuArgs in ConversationEngine.Menus.cs).
    private static readonly IReadOnlyDictionary<string, (string Title, string BodyKey, MenuRow[] Rows)> MenuCategories =
        new Dictionary<string, (string, string, MenuRow[])>
        {
            ["orders"] = ("📦 Orders", "menu.orders", new[]
            {
                new MenuRow("orders today", "Orders today"), new MenuRow("pending orders", "Pending orders"),
                new MenuRow("unpaid orders", "Unpaid orders"), new MenuRow("cod pending", "COD pending"), new MenuRow("receipt", "Last order receipt (PDF)"), new MenuRow("edit order", "Last order edit"),
                new MenuRow("new order", "New order"), new MenuRow("walkin", "Counter sale (walk-in)"), new MenuRow("label", "Shipping label"), BackToMenu
            }),
            ["reports"] = ("📊 Reports", "menu.reports", new[]
            {
                // The shop's health check sits right under today's summary; discount performance is typed ("discount performance"), discounts being cut from the MVP.
                // Titles in the sellers' own words; the ids stay the commands.
                new MenuRow("today's summary", "Aaj ka hisaab"), new MenuRow("business audit", "Dukaan ki sehat"),
                new MenuRow("trending products", "Sab se zyada bikne wale"),
                new MenuRow("slow movers", "Kam bikne wale"), new MenuRow("loyal customers", "Pakke customers"),
                new MenuRow("customer feedback", "Customers ki raye"), new MenuRow("weekly summary", "Hafte ka hisaab"),
                new MenuRow("monthly net", "Mahine ka net"), new MenuRow("expenses", "Kharche"), BackToMenu
            }),
            ["payments"] = ("💰 Payments", "menu.payments", new[]
            {
                new MenuRow("payment link", "Payment link"), new MenuRow("unpaid orders", "Unpaid orders"),
                new MenuRow("cod pending", "COD pending"), new MenuRow("add payment", "Add payment method"),
                new MenuRow("payout pending", "Courier payouts"), new MenuRow("drawer", "Cash drawer"), BackToMenu
            }),
            ["discounts"] = ("🎟️ Discounts", "menu.discounts", new[]
            {
                new MenuRow("discount list", "Discount list"), new MenuRow("add discount", "Add discount"),
                new MenuRow("create loyalty", "Add loyalty rule"), new MenuRow("loyal customers", "Loyal customers"),
                new MenuRow("campaign status", "Campaign status"), BackToMenu
            }),
            ["customers"] = ("👥 Customers", "menu.customers", new[]
            {
                new MenuRow("customer list", "Customer list"), new MenuRow("support queries", "Support queries"),
                new MenuRow("comment leads", "📷 Comment leads"), new MenuRow("connect instagram", "📷 Connect Instagram"),
                new MenuRow("add customer (detailed)", "Add customer (form)"), BackToMenu
            }),
            ["shop"] = ("🏪 Counter Sales", "menu.shop", new[]
            {
                new MenuRow("walkin", "Counter sale (walk-in)"), new MenuRow("drawer", "Cash drawer"),
                new MenuRow("payout pending", "Courier payouts"), new MenuRow("label", "Labels"),
                new MenuRow("scan cart", "Scanner cart"), new MenuRow("printer", "Printer guide"),
                new MenuRow("receipt settings", "Receipt settings"), new MenuRow("profit", "Profit"),
                new MenuRow("stock", "Stock list"), BackToMenu
            }),
            ["settings"] = ("⚙️ Settings", "menu.settings", new[]
            {
                new MenuRow("update business info", "Business info"), new MenuRow("add payment", "Payment methods"),
                new MenuRow("subscribe", "Plan / subscribe"), new MenuRow("logo", "Receipt logo / banner"), new MenuRow("export", "Export (Excel)"),
                new MenuRow("receipt design", "Receipt design"), new MenuRow("receipt settings", "Receipt settings"), new MenuRow("printer", "Printer guide"), new MenuRow("fields", "🏷️ Custom fields"), BackToMenu
            })
        };

    // An empty catalog answers with the help text and reply buttons instead of a list (WhatsApp allows one or the other on a message).
    private static readonly string[] CatalogMenuButtons = { "📋 Catalog dekhein", "➕ Naya product", "📋 Menu" };

    private async Task HandleMenuCategoryAsync(Seller seller, SessionContextData ctx, string category, CancellationToken ct)
    {
        if (category == "catalog")
        {
            if (await _db.Products.AnyAsync(p => p.SellerId == seller.Id && p.IsActive, ct))
                await HandleCatalogAsync(seller, ctx, null, ct);
            else
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
                    MessageTemplates.Get("menu.catalog.empty", MenuBodyArgs("menu.catalog", Industry(seller))), CatalogMenuButtons, ct);
            return;
        }
        var (title, bodyKey, rows) = MenuCategories[category];
        var body = MessageTemplates.Get(bodyKey, MenuBodyArgs(bodyKey, Industry(seller)));
        // Free sellers never see the plan/subscribe entry; Instagram rows show only while Features:Instagram is on.
        var shown = BillingApplies(seller) ? rows : rows.Where(r => r.Id != "subscribe").ToArray();
        if (!_features.Instagram) shown = shown.Where(r => !InstagramMenuRowIds.Contains(r.Id)).ToArray();
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, body, "Options dekhein",
            new[] { new MenuSection(title, VisibleRows(shown)) }, ct);
    }

    /// <summary>MVP cut (see <c>FeatureOptions.MvpOnly</c>): commands of the features that are off for now. They answer one reply and do not run.</summary>
    private bool IsOutOfMvp(CommandKind kind) => IsOutOfMvpCut(kind) || (!_features.Discounts && kind is
        CommandKind.CreateDiscount or CommandKind.DiscountList or CommandKind.DiscountPerformance);

    /// <summary>
    /// A command whose feature flag is off ("abhi active nahi hai"). Checked for every typed and intent-routed command, not only the menu rows.
    /// </summary>
    private bool IsFeatureOff(CommandKind kind) =>
        (!_features.Discounts && kind is CommandKind.CreateDiscount or CommandKind.DiscountList or CommandKind.DiscountPerformance)
        || (!_features.Loyalty && kind is CommandKind.CreateLoyalty or CommandKind.LoyalCustomers)
        || (!_features.Payments && kind is CommandKind.PaymentLink or CommandKind.AddPaymentMethod or CommandKind.PaymentMethodPrompt);

    private bool IsOutOfMvpCut(CommandKind kind) => _features.MvpOnly && kind is
        CommandKind.CreateLoyalty or CommandKind.LoyalCustomers
        or CommandKind.PaymentLink or CommandKind.AddPaymentMethod
        // Payout (courier COD settlements) is part of the MVP: online COD sellers lose money there.
        or CommandKind.CashDrawer or CommandKind.CashMovement
        or CommandKind.ShippingLabel or CommandKind.BusinessLabel or CommandKind.LabelSize
        or CommandKind.ConnectInstagram or CommandKind.DisconnectInstagram or CommandKind.CommentLeads or CommandKind.LeadAction
        or CommandKind.SupportQueries or CommandKind.ResolveSupportQuery or CommandKind.ReplySupportQuery or CommandKind.ForwardedQuery
        or CommandKind.ImportHelp or CommandKind.ImportTemplate
        or CommandKind.WalkInSale
        or CommandKind.DetailedForm
        or CommandKind.Scan or CommandKind.BarcodeSet
        or CommandKind.PaymentMethodPrompt
        // Cut for safety (docs/confirmation-inventory.md): broadcast messages buyers with no final YES; bulk ship can move a delivered order back.
        or CommandKind.Broadcast or CommandKind.MarkAllPendingShipped;

    /// <summary>
    /// The one MVP-cut check for a parsed command: its kind is off, or it is the how-to that opens an off feature's flow
    /// ("payment add karna hai" -> payment method, loyalty).
    /// </summary>
    private bool IsOutOfMvp(ParsedCommand cmd) =>
        IsOutOfMvp(cmd.Kind) || (_features.MvpOnly && cmd.Kind == CommandKind.HowTo && cmd.Text is "payment" or "loyalty");

    /// <summary>True when this typed text (a menu row id, a quick-bar label, a button) would only answer the MVP-cut reply, so it is not offered.</summary>
    private bool IsCutCommandText(string text) =>
        _features.MvpOnly && CommandParser.TryParse(text) is { } cmd && IsOutOfMvp(cmd);

    private async Task ExecuteCommandAsync(Seller seller, ConversationSession session, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        if (IsBlockedByPlan(seller, cmd.Kind))
        {
            await SendProOnlyAsync(seller, ct);
            return;
        }
        // The detailed forms are cut from the MVP, but the job is not: "naya customer add karna hai" gets the way to say it, never "not available".
        if (_features.MvpOnly && cmd.Kind == CommandKind.DetailedForm && cmd.Text is "customer" or "product" or "order")
        {
            var shop = Industry(seller);
            await ReplyAsync(seller, cmd.Text switch
            {
                "customer" => MessageTemplates.Get("model-first.howto.addcustomer"),
                "product" => MessageTemplates.Get("model-first.howto.addproduct", shop.MainLine, shop.MainName),
                _ => MessageTemplates.Get("model-first.howto.createorder", shop.OrderExample),
            }, ct);
            return;
        }
        // "create loyalty" / "payment add" parse as a how-to for the off feature, so the how-to counts as the feature too.
        if (IsFeatureOff(cmd.Kind) || (_features.MvpOnly && cmd.Kind == CommandKind.HowTo && (cmd.Text == "loyalty" && !_features.Loyalty || cmd.Text == "payment" && !_features.Payments)))
        {
            await ReplyAsync(seller, MessageTemplates.Get("feature.inactive"), ct);
            return;
        }
        if (IsOutOfMvp(cmd))
        {
            await ReplyAsync(seller, MessageTemplates.Get("mvp.001"), ct);
            return;
        }

        switch (cmd.Kind)
        {
            case CommandKind.DeleteProduct:
                await HandleDeleteProductAsync(seller, cmd.Text!, ct);
                return;
            case CommandKind.PriceTiers:
                await HandlePriceTiersAsync(seller, cmd, ct);
                return;
            case CommandKind.DeleteCustomer:
                await HandleDeleteCustomerRequestAsync(seller, session, ctx, cmd, ct);
                return;
            case CommandKind.RestoreCustomer:
                await HandleRestoreCustomerAsync(seller, cmd.Text!, ct);
                return;
            case CommandKind.MoreCustomers:
                // "next" / "aur" with no customer list shown has nothing to continue.
                if (ctx.LastListCustomerIds is null) await ReplyAsync(seller, MessageTemplates.Get("engine.nothingopen"), ct);
                else await HandleCustomerListAsync(seller, ctx, ct, ctx.CustomerListPage + 1);
                return;
            case CommandKind.CampaignStatus:
                await HandleCampaignStatusAsync(seller, ct);
                return;
            case CommandKind.SupportQueries:
                await HandleSupportQueriesListAsync(seller, session, ct);
                return;
            case CommandKind.ResolveSupportQuery:
                await HandleResolveSupportQueryAsync(seller, cmd.Number!.Value, ct);
                return;
            case CommandKind.ReplySupportQuery:
                await HandleReplySupportQueryAsync(seller, cmd, ct);
                return;
            case CommandKind.ForwardedQuery:
                await HandleForwardedQueryAsync(seller, session, ctx, cmd.Text, cmd.Text2!, ct);
                return;
            case CommandKind.ConnectInstagram:
                await HandleConnectInstagramAsync(seller, ct);
                return;
            case CommandKind.DisconnectInstagram:
                await HandleDisconnectInstagramAsync(seller, ct);
                return;
            case CommandKind.CustomerUpdate:
                await HandleCustomerUpdateAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.SizeExchange:
                await HandleSizeExchangeAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.CustomerAdd:
                await HandleCustomerAddAsync(seller, cmd, ct);
                return;
            case CommandKind.Stock:
                await HandleStockAsync(seller, cmd, ct);
                return;
            case CommandKind.Expense:
                await HandleExpenseAsync(seller, cmd, ct);
                return;
            case CommandKind.CounterReturn:
                await HandleCounterReturnAsync(seller, cmd, ct);
                return;
            case CommandKind.ExpenseList:
                if (!_expensePickerOnly) await HandleExpenseListAsync(seller, cmd.Text, ct);
                // "Kharcha likhna" tapped (bare "expenses" reads as this month's list): the next plain "kiraya 3000" is the expense.
                if (cmd.Text is null or "month")
                {
                    // Typing "kiraya 3000" works now; or tap a usual expense and type only the amount.
                    ctx.TapJob = "expense";
                    await SendExpenseCategoriesAsync(seller, ct);
                }
                return;
            case CommandKind.BuyerEnquiry:
                await HandleBuyerEnquiryAsync(seller, cmd.Text ?? "", ct);
                return;
            case CommandKind.EnquiryReport:
                await HandleEnquiryReportAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.ExpenseEdit:
                await HandleExpenseEditAsync(seller, cmd, ct);
                return;
            case CommandKind.ExpenseDelete:
                await HandleExpenseDeleteAsync(seller, cmd, ct);
                return;
            case CommandKind.Loss:
                await HandleLossAsync(seller, cmd, ct);
                return;
            case CommandKind.LossList:
                await HandleLossListAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.WageList:
                await HandleWageListAsync(seller, cmd.Text, ct);
                // "Tankhwah dena" tapped: the next plain "Ali 1500" is the wage paid.
                if (cmd.Text is null)
                {
                    ctx.TapJob = "wage";
                    // Workers paid before are taps (then only the amount); a new one is typed: "Ali 1500".
                    if (!await SendWorkerPickerAsync(seller, ct)) await ReplyAsync(seller, MessageTemplates.Get("tapflow.wage.next"), ct);
                }
                return;
            case CommandKind.StaffAdd:
                await HandleStaffAddAsync(seller, cmd, ct);
                return;
            case CommandKind.PhotoImport:
                await HandlePhotoImportMenuAsync(seller, ct);
                return;
            case CommandKind.PhotoKind:
                await HandlePhotoKindAsync(seller, ctx, cmd.Text!, ct);
                return;
            case CommandKind.StaffList:
                await HandleStaffListAsync(seller, ct);
                return;
            case CommandKind.StaffRemove:
                await HandleStaffRemoveAsync(seller, cmd, ct);
                return;
            case CommandKind.Wage:
                await HandleWageAsync(seller, cmd, ct);
                return;
            case CommandKind.MonthlyNet:
                await HandleMonthlyNetAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.StatusPicker:
                await HandleStatusPickerAsync(seller, ctx, cmd.Number, ct);
                return;
            case CommandKind.OrderDetail:
                await HandleOrderDetailAsync(seller, ctx, cmd.Number!.Value, ct);
                return;
            case CommandKind.OrderPayment:
                await HandleOrderPaymentAsync(seller, ctx, cmd.Number!.Value, cmd.Amount!.Value, ct);
                return;
            case CommandKind.EditOrder:
                await StartOrderEditAsync(seller, session, ctx, cmd.Number, ct);
                return;
            case CommandKind.DeliveryCharge:
                await HandleDeliveryChargeAsync(seller, cmd.Amount, ct);
                return;
            case CommandKind.OrderDeliveryCharge:
                await HandleOrderDeliveryChargeAsync(seller, ctx, cmd.Number!.Value, cmd.Amount ?? 0, ct);
                return;
            case CommandKind.TaxSettings:
                await HandleTaxSettingsAsync(seller, cmd, ct);
                return;
            case CommandKind.OrderCourierFee:
                await HandleOrderCourierFeeAsync(seller, ctx, cmd.Number!.Value, cmd.Amount ?? 0, ct);
                return;
            case CommandKind.SupplierSet:
                await HandleSupplierSetAsync(seller, cmd, ct);
                return;
            case CommandKind.OrderTaxWithheld:
                await HandleOrderTaxWithheldAsync(seller, ctx, cmd.Number!.Value, cmd.Amount ?? 0, ct);
                return;
            case CommandKind.Shortcuts:
                await HandleShortcutsToggleAsync(seller, ctx, cmd.Text!, ct);
                return;
            case CommandKind.Export:
                await HandleExportAsync(seller, cmd.Export!, ct);
                return;
            case CommandKind.ImportHelp:
                await HandleImportHelpAsync(seller, ct);
                return;
            case CommandKind.ImportTemplate:
                await HandleImportTemplateAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.BrandingHelp:
                await HandleBrandingHelpAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.RemoveBranding:
                await HandleRemoveBrandingAsync(seller, cmd.Text!, ct);
                return;
            case CommandKind.Receipt:
                await HandleReceiptAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.ReceiptSettings:
                await HandleReceiptSettingsAsync(seller, ct);
                return;
            case CommandKind.ReceiptDesign:
                await HandleReceiptDesignStartAsync(seller, session, ct);
                break;
            case CommandKind.ReceiptSize:
                await HandleReceiptSizeAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.ReceiptFooter:
                await HandleReceiptFooterAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.ReceiptHeader:
                await HandleReceiptHeaderAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.ReceiptContact:
                await HandleReceiptContactAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.OrderNote:
                await HandleOrderNoteAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.SetEmail:
                await HandleSetEmailAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.EmailReceipt:
                await HandleEmailReceiptAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.EmailExport:
                await HandleEmailExportAsync(seller, cmd.Export!, cmd.Text2, ct);
                return;
            case CommandKind.EmailSummary:
                await HandleEmailSummaryAsync(seller, cmd.Text2, ct);
                return;
            case CommandKind.PrinterHelp:
                await HandlePrinterHelpAsync(seller, ct);
                return;
            case CommandKind.ShippingLabel:
                await HandleShippingLabelAsync(seller, session, ctx, cmd, ct);
                return;
            case CommandKind.BusinessLabel:
                await HandleBusinessLabelAsync(seller, ct);
                return;
            case CommandKind.LabelSize:
                await HandleLabelSizeAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.Scan:
                await HandleScanCommandAsync(seller, session, ctx, cmd.Text, ct);
                return;
            case CommandKind.BarcodeSet:
                await HandleBarcodeSetAsync(seller, session, ctx, cmd.Text!, cmd.Text2, ct);
                return;
            case CommandKind.CashDrawer:
                await HandleCashDrawerAsync(seller, cmd, ct);
                return;
            case CommandKind.CashMovement:
                await HandleCashMovementAsync(seller, cmd, ct);
                return;
            case CommandKind.OrderForCustomer:
                await HandleOrderForCustomerAsync(seller, session, ctx, cmd.Text!, ct);
                return;
            case CommandKind.WalkInSale:
                await HandleWalkInSaleAsync(seller, session, ctx, cmd.Text!, ct);
                return;
            case CommandKind.Payout:
                await HandlePayoutAsync(seller, cmd, ct);
                return;
            case CommandKind.ProductReport:
                await HandleProductReportAsync(seller, cmd.Text!, ct);
                return;
            case CommandKind.DiscountPerformance:
                await HandleDiscountPerformanceAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.CommentLeads:
                await HandleCommentLeadsListAsync(seller, ct);
                return;
            case CommandKind.LeadAction:
                await HandleLeadActionAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.WeeklySummary:
                await SendWeeklySummaryAsync(seller, DateTime.UtcNow, ct);
                return;
            case CommandKind.UpdateBusinessInfo:
                SetState(session, ConversationState.AwaitingBusinessInfo);
                var currentSummary = BusinessInfoSummary(seller);
                await ReplyAsync(seller,
                    (currentSummary.Length > 0 ? $"📋 Abhi ka record: {currentSummary}\n\n" : "") + BusinessInfoPrompt, ct);
                return;
            case CommandKind.Subscribe when !BillingApplies(seller):
                await ReplyAsync(seller, MessageTemplates.Get("commands.001"), ct);
                return;
            case CommandKind.Subscribe:
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("billing.003", PlansText), PlanButtons, ct);
                return;
            case CommandKind.ReportMenu:
                await SendReportMenuAsync(seller, ct);
                return;
            case CommandKind.ChangeLanguage when cmd.Text is not null:
                // The seller named the language ("urdu mein karo"): switch now, no picker.
                seller.PreferredLanguage = Lang.Resolve(cmd.Text);
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, LanguageChosenText(seller.PreferredLanguage, false), AfterLanguageButtons, ct);
                return;
            case CommandKind.ChangeLanguage:
                await StartChangeLanguageAsync(seller, session, ct);
                return;
            case CommandKind.BusinessSetup:
                await HandleBusinessSetupAsync(seller, ct);
                return;
            case CommandKind.PaymentMethodPrompt:
                await StartPaymentMethodInputAsync(seller, session, ct);
                return;
            case CommandKind.Industry:
                await HandleIndustryAsync(seller, cmd.Text, ct);
                break;
            case CommandKind.SetupCheck:
                await HandleSetupCheckAsync(seller, ct);
                break;
            case CommandKind.Version:
                await ReplyAsync(seller, _build.Describe(), ct);
                break;
            case CommandKind.CommandList:
                await HandleCommandListAsync(seller, ct);
                return;
            case CommandKind.SetupStatus:
                await HandleSetupStatusAsync(seller, ct);
                break;
            case CommandKind.Count:
                await HandleCountAsync(seller, cmd.Text, ct);
                break;
            case CommandKind.Limits:
                {
                    // 0 means no limit is set; the numbers come from the live settings, never typed into the text.
                    string Per(int n) => n == 0 ? "koi hadd nahi" : n.ToString();
                    var limiter = _mediaLimiter;
                    await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.031", MaxVoiceSeconds,
                        Per(limiter?.LimitFor(MediaKind.Text) ?? 0), Per(limiter?.LimitFor(MediaKind.Voice) ?? 0), Per(limiter?.LimitFor(MediaKind.Image) ?? 0),
                        MaxPendingPictures, (int)PictureLabelWindow.TotalMinutes) + "\n\n" + MessageTemplates.Get("disclaimer.001"), ct);
                    break;
                }
            case CommandKind.DailyJobs:
                await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("voice-confirm.032", Industry(seller).CostLine, Industry(seller).MainName),
                    GuideChoices.Select(c => new ChoiceOption(c.Label, c.Value)).ToList(), ct);
                break;
            case CommandKind.DataEntryHelp:
                await ReplyAsync(seller, MessageTemplates.Get("entry-help.001", IndustryProfiles.Resolve(seller.BusinessType).SimpleProduct, IndustryProfiles.Resolve(seller.BusinessType).SimpleProductName), ct);
                break;
            case CommandKind.ClientLogout:
                await HandleClientLogoutAsync(seller, ct);
                break;
            case CommandKind.ClientLogin:
                await HandleClientLoginAsync(seller, ct);
                break;
            case CommandKind.Guide:
                if (!string.IsNullOrWhiteSpace(_features.GuideUrl))
                    await ReplyAsync(seller, MessageTemplates.Get("commands.002", _features.GuideUrl), ct);
                await StartGuideAsync(seller, session, ctx, cmd.Text, ct);
                return;
            case CommandKind.GuideLater:
                await ReplyAsync(seller, MessageTemplates.Get("commands.003"), ct);
                return;
            case CommandKind.Notice:
                // The date notice offers a counter sale on an earlier day; with walk-in sales off it only says the date cannot be changed.
                var notice = cmd.Text == "notice.orderdate.001" && IsOutOfMvp(CommandKind.WalkInSale) ? "notice.orderdate.002" : cmd.Text!;
                await ReplyAsync(seller, MessageTemplates.Get(notice), ct);
                return;
            case CommandKind.Greeting:
                // A bare "hi" gets no reply: the stats greeting was sent unprompted. The kind stays so "hi" never reaches the AI path.
                return;
            case CommandKind.Help:
                await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, HelpTextFor(seller), MessageTemplates.Get("help.list.button"), VisibleSections(HelpSections), ct);
                return;
            case CommandKind.Menu:
                await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MenuTextFor(seller), "Menu kholein", VisibleSections(MainMenuSections), ct);
                return;
            case CommandKind.MenuCategory:
                await HandleMenuCategoryAsync(seller, ctx, cmd.Text!, ct);
                return;
            case CommandKind.CustomerList:
                if (cmd.Text is not null) await HandleCustomersByPeriodAsync(seller, ctx, cmd.Text, ct);
                else await HandleCustomerListAsync(seller, ctx, ct);
                return;
            case CommandKind.CustomerDetail:
                await HandleCustomerDetailAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.CustomFieldAdd:
                await HandleCustomFieldAddAsync(seller, cmd, ct);
                return;
            case CommandKind.CustomFieldRemove:
                await HandleCustomFieldRemoveAsync(seller, cmd, ct);
                return;
            case CommandKind.CustomFieldList:
                await HandleCustomFieldListAsync(seller, session, ctx, cmd, ct);
                return;
            case CommandKind.CustomFieldSet:
                await HandleCustomFieldSetAsync(seller, session, ctx, cmd, ct);
                return;
            case CommandKind.CustomFieldOption:
                await HandleCustomFieldOptionAsync(seller, cmd, ct);
                return;
            case CommandKind.CustomFieldOptionRemove:
                await HandleCustomFieldOptionRemoveAsync(seller, cmd, ct);
                return;
            case CommandKind.CustomFieldVisibility:
                await HandleCustomFieldVisibilityAsync(seller, cmd, ct);
                return;
            case CommandKind.CustomFieldPickLast:
                await HandleCustomFieldPickLastAsync(seller, session, ctx, ct);
                return;
            case CommandKind.CustomerSearch:
                await HandleCustomerSearchAsync(seller, cmd.Text!, ct);
                return;
            case CommandKind.OrderSearch:
                await HandleOrderSearchAsync(seller, ctx, cmd.Text!, ct);
                return;
            case CommandKind.OrdersToday:
                await HandleOrdersTodayAsync(seller, ctx, cmd.Text, ct);
                return;
            case CommandKind.OrderPage:
                await HandleOrderPageAsync(seller, session, ctx, cmd.Text!, ct);
                return;
            case CommandKind.PendingOrders:
                await HandlePendingOrdersAsync(seller, ctx, ct);
                return;
            case CommandKind.TodaysSummary:
                await HandleTodaysSummaryAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.CategorySales:
                await HandleCategorySalesAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.CategoryCreate:
                await HandleCreateCategoryAsync(seller, cmd.Text!, ct);
                return;
            case CommandKind.Margin:
                if (cmd.Text2 is { } marginPeriod)
                    await HandleMarginForPeriodAsync(seller, marginPeriod, lowestFirst: cmd.Text == "low", ct);
                else
                    await HandleMarginAsync(seller, ct, lowestFirst: cmd.Text == "low");
                return;
            case CommandKind.Insight:
                await HandleInsightAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.Profit:
                await HandleProfitAsync(seller, cmd.Text, ct);
                return;
            case CommandKind.CatalogFilter:
                await HandleCatalogFilterAsync(seller, cmd.Text!, cmd.Text2, ct);
                return;
            case CommandKind.Catalog:
                await HandleCatalogAsync(seller, ctx, cmd.Text, ct);
                return;
            case CommandKind.AddProduct:
                // The price a seller types after "send the price for X" is joined to what was said about X before (cost, stock, colours, sizes).
                if (cmd.Product is not null && TakeWaitingExtras(ctx, cmd.Product.Name) is { } said)
                    cmd = new ParsedCommand { Kind = cmd.Kind, Text = cmd.Text, Text2 = cmd.Text2, Amount = cmd.Amount, Product = cmd.Product with { Extras = MergeExtras(said, cmd.Product.Extras) } };
                // Show the product back first; it is saved when the seller says YES (TryHandlePendingProductAsync).
                if (_features.ProductConfirmation && cmd.Product is not null)
                {
                    await AskProductConfirmationAsync(seller, ctx, new[] { cmd.Product }, ct);
                    return;
                }
                await HandleAddProductAsync(seller, cmd, ct);
                return;
            case CommandKind.PricePicker:
                await HandlePricePickerAsync(seller, ct);
                return;
            case CommandKind.DailyCloseTime:
                await HandleDailyCloseTimeAsync(seller, ctx, cmd.Number!.Value, ct);
                return;
            case CommandKind.RecurringExpense:
                await HandleRecurringExpenseAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.ShippedOrders:
                await HandleShippedOrdersAsync(seller, ct);
                return;
            case CommandKind.CustomerPartPayment:
                await HandleCustomerPartPaymentAsync(seller, session, ctx, cmd, ct);
                return;
            case CommandKind.CustomerPaid:
                await HandleCustomerPaidAsync(seller, session, ctx, cmd.Text!, ct);
                return;
            case CommandKind.NewCustomerOrder:
                await StartNewCustomerOrderAsync(seller, ctx, ct);
                return;
            case CommandKind.NewOrderHelp:
                await SendNewOrderPickerAsync(seller, ctx, ct);
                return;
            case CommandKind.DetailedForm:
                await HandleDetailedFormRequestAsync(seller, cmd.Text!, ct);
                return;
            case CommandKind.ShareCatalog:
                await HandleShareCatalogAsync(seller, ct);
                return;
            case CommandKind.HowTo:
                if (cmd.Text == "discount") SetState(session, ConversationState.AwaitingDiscountDetails);
                await ReplyAsync(seller, HowToText(cmd.Text!, seller), ct);
                // "Add product" tapped: the next plain "name price" line is the product, dash or not.
                if (cmd.Text == "product")
                {
                    ctx.TapJob = "product";
                    await ReplyAsync(seller, MessageTemplates.Get("tapflow.product.next"), ct);
                }
                return;
            case CommandKind.AddProductsBulk:
                await HandleAddProductsBulkAsync(seller, cmd, ct);
                // Several lines after "Add product" save at once; the next plain line is still a product.
                if (ctx.ProductChain)
                {
                    ctx.TapJob = "product";
                    await ReplyAsync(seller, MessageTemplates.Get("tapflow.product.more"), ct);
                }
                return;
            case CommandKind.ImportCatalogSheet:
                await HandleImportCatalogSheetAsync(seller, cmd, ct);
                return;
            case CommandKind.EditProduct:
                await HandleEditProductAsync(seller, cmd, ct);
                return;
            case CommandKind.MarkStatus:
                await HandleMarkStatusAsync(seller, session, ctx, cmd, ct);
                return;
            case CommandKind.MarkAllPendingShipped:
                await HandleMarkAllPendingShippedAsync(seller, session, ctx, ct);
                return;
            case CommandKind.MarkAllTodayDelivered:
                await HandleMarkAllTodayDeliveredAsync(seller, session, ctx, ct);
                return;
            case CommandKind.CancelOrder:
                await HandleCancelOrderRequestAsync(seller, session, ctx, cmd, ct);
                return;
            case CommandKind.Undo:
                await HandleUndoAsync(seller, ct);
                return;
            case CommandKind.UndoNote:
                await HandleUndoNoteAsync(seller, ct);
                return;
            case CommandKind.PaymentLink:
                await HandlePaymentLinkAsync(seller,
                    new ParsedCommand { Kind = CommandKind.PaymentLink, Number = cmd.Number is { } n ? ResolveListNumber(ctx, n).OrderId : null }, ct);
                return;
            case CommandKind.AddPaymentMethod:
                await HandleAddPaymentMethodAsync(seller, cmd, ct);
                return;
            case CommandKind.UnpaidOrders:
                await HandleUnpaidOrdersAsync(seller, ctx, ct);
                return;
            case CommandKind.CodPending:
                ctx.RuntimeFilterCommand = "cod";
                SetState(session, ConversationState.AwaitingRuntimeFilterChoice);
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("commands.004"), new[] { "All", "3+ days", "7+ days" }, ct);
                return;
            case CommandKind.AddTracking:
                await HandleAddTrackingAsync(seller, cmd, ct);
                return;
            case CommandKind.TrackingLookup:
                await HandleTrackingLookupAsync(seller, cmd, ct);
                return;
            case CommandKind.CustomerOrderLookup:
                await HandleCustomerOrderLookupAsync(seller, cmd, ct);
                return;
            case CommandKind.FuzzyStatusUpdate:
                await HandleFuzzyStatusUpdateAsync(seller, session, ctx, cmd, ct);
                return;
            case CommandKind.CreateDiscount:
                await HandleCreateDiscountAsync(seller, cmd, ct);
                return;
            case CommandKind.DiscountList:
                await HandleDiscountListAsync(seller, session, ct);
                return;
            case CommandKind.CreateLoyalty:
                await HandleCreateLoyaltyAsync(seller, cmd, ct);
                return;
            case CommandKind.LoyalCustomers:
                await HandleLoyalCustomersAsync(seller, ct);
                return;
            case CommandKind.TrendingProducts:
                if (cmd.Text is not null && ReportPeriods.Resolve(cmd.Text, seller.TimeZoneId, DateTime.UtcNow) is { } trendWindow)
                {
                    await SendTrendingProductsAsync(seller, trendWindow.StartUtc, PeriodLabel(seller, cmd.Text), ct, trendWindow.EndUtc);
                    return;
                }
                ctx.RuntimeFilterCommand = "trending";
                SetState(session, ConversationState.AwaitingRuntimeFilterChoice);
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("commands.005"),
                    new[] { MessageTemplates.Get("commands.046"), MessageTemplates.Get("commands.047"), MessageTemplates.Get("commands.048") }, ct);
                return;
            case CommandKind.SlowMovers:
                if (cmd.Text is not null && ReportPeriods.Resolve(cmd.Text, seller.TimeZoneId, DateTime.UtcNow) is { } slowWindow)
                {
                    await SendSlowMoversAsync(seller, Math.Max(1, (int)Math.Ceiling((DateTime.UtcNow - slowWindow.StartUtc).TotalDays)), ct);
                    return;
                }
                ctx.RuntimeFilterCommand = "slow";
                SetState(session, ConversationState.AwaitingRuntimeFilterChoice);
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("commands.006"), new[] { "7 days", "14 days", "30 days" }, ct);
                return;
            case CommandKind.ResetAccount:
                await StartResetAsync(seller, session, ctx, ct);
                return;
            case CommandKind.CustomerFeedbackList:
                await HandleCustomerFeedbackListAsync(seller, ct);
                return;
            case CommandKind.Feedback:
                await HandleFeedbackAsync(seller, cmd, ct);
                return;
            case CommandKind.SupportContact:
                await HandleSupportContactAsync(seller, ctx, cmd, ct);
                return;
            case CommandKind.Broadcast:
                await HandleBroadcastRequestAsync(seller, session, ctx, cmd, ct);
                return;
            default:
                // Hidden commands: the help list cannot show everything, so offer the two most-used next steps as taps.
                SuggestNext("receipt", "orders today");
                await ReplyAsync(seller, MessageTemplates.Get("commands.007"), ct);
                return;
        }
    }

    // "mark 1 shipped" / "payment link 1" mean position 1 of the last numbered list shown; with no list (or a number
    // beyond it) the number is the real order id.
    private static (int OrderId, bool FromList) ResolveListNumber(SessionContextData ctx, int number) =>
        ctx.LastListOrderIds is { Count: > 0 } ids && number >= 1 && number <= ids.Count
            // The notice "1 was your list number" only helps when the number really pointed at another order.
            ? (ids[number - 1], ids[number - 1] != number)
            : (number, false);

    /// <summary>The report window for "today" (null) / "yesterday" / "lastmonth" in the seller's local time.</summary>
    private static (DateTime StartUtc, DateTime EndUtc) ReportRange(Seller seller, string? period)
    {
        var now = DateTime.UtcNow;
        if (period is not (null or "yesterday" or "lastmonth") && ReportPeriods.Resolve(period, seller.TimeZoneId, now) is { } resolved)
            return (resolved.StartUtc, resolved.EndUtc);
        return period switch
        {
            "yesterday" => SellerClock.LocalDayRangeUtc(seller.TimeZoneId, now, -1),
            "lastmonth" => SellerClock.PreviousMonthRangeUtc(seller.TimeZoneId, now),
            _ => (SellerClock.StartOfLocalDayUtc(seller.TimeZoneId, now), DateTime.MaxValue)
        };
    }

    /// <summary>A short name for a period key in the seller's language ("Last quarter", "1 May – 15 May 2026").</summary>
    private static string PeriodLabel(Seller seller, string? key) =>
        ReportPeriods.Describe(key, Lang.Normalize(seller.PreferredLanguage) == Lang.UrduScript);

    private async Task HandleOrdersTodayAsync(Seller seller, SessionContextData ctx, string? period, CancellationToken ct)
    {
        var (start, end) = ReportRange(seller, period);
        var window = period is null or "yesterday" or "lastmonth" ? null : ReportPeriods.Resolve(period, seller.TimeZoneId, DateTime.UtcNow);
        // A day that has not happened yet (tomorrow, the day after) has no orders placed on it: show what is due for delivery then.
        var deliveryDue = window is { IsFuture: true };

        var query = _db.Orders.Include(o => o.Customer).Include(o => o.Items).Where(o => o.SellerId == seller.Id);
        var orders = deliveryDue
            ? await query.Where(o => o.DeliveryDate >= start && o.DeliveryDate < end
                    && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Status != OrderStatus.Delivered)
                .OrderBy(o => o.DeliveryDate).ToListAsync(ct)
            : await query.Where(o => o.CreatedAt >= start && o.CreatedAt < end && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
                .OrderBy(o => o.CreatedAt).ToListAsync(ct);

        // "order 13" names a position in the whole list, so the numbers stay the same on every page.
        ctx.LastListOrderIds = orders.Select(o => o.Id).ToList();
        var paging = OrderPageFor(ctx, CommandKind.OrdersToday, period, orders.Count);
        var page = orders.Skip(paging.Skip).Take(paging.Take).ToList();
        await ReplyOrderPageAsync(seller,
            Formatters.OrdersToday(seller.PreferredLanguage, page, period, window is null ? null : PeriodLabel(seller, period), deliveryDue, paging.Skip + 1, orders.Count, seller.TimeZoneId),
            paging, ct);
    }

    private async Task HandlePendingOrdersAsync(Seller seller, SessionContextData ctx, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && o.Status == OrderStatus.Pending)
            .OrderBy(o => o.CreatedAt)
            .ToListAsync(ct);

        if (orders.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.008"), ct);
            return;
        }

        ctx.LastListOrderIds = orders.Select(o => o.Id).ToList();
        var paging = OrderPageFor(ctx, CommandKind.PendingOrders, null, orders.Count);
        var lines = orders.Skip(paging.Skip).Take(paging.Take).Select((o, i) => Formatters.OrderLine(paging.Skip + i + 1, o, seller.TimeZoneId ?? SellerClock.DefaultTimeZoneId));
        await ReplyOrderPageAsync(seller, MessageTemplates.Get("commands.009", orders.Count, string.Join("\n", lines)), paging, ct);
    }

    private async Task HandleTodaysSummaryAsync(Seller seller, string? period, CancellationToken ct)
    {
        var (text, drawerOpen, spoken) = await BuildTodaysSummaryAsync(seller, period, ct);
        await ReplyAsync(seller, text, ct);
        if (spoken is not null) SpeakInstead(spoken);
        var today = period is null or "today";
        if (today) SuggestNext("orders today", drawerOpen ? "drawer" : "expenses today");
    }

    /// <summary>The summary text (also used by "email summary"); <c>DrawerOpen</c> tells the caller which follow-up button fits.</summary>
    private async Task<(string Text, bool DrawerOpen, string? Spoken)> BuildTodaysSummaryAsync(Seller seller, string? period, CancellationToken ct)
    {
        var (start, end) = ReportRange(seller, period);
        // Today / yesterday are templates, so a Roman Urdu seller reads "Aaj ka hisaab" and the translations still say "Today's".
        var label = period switch { null or "today" => MessageTemplates.Get("day-close.label.today"), "yesterday" => MessageTemplates.Get("day-close.label.yesterday"), "lastmonth" => MessageTemplates.Get("commands.038"), _ => PeriodLabel(seller, period) };
        var salesWhen = period switch { null or "today" => MessageTemplates.Get("day-close.sale.today"), "yesterday" => MessageTemplates.Get("day-close.sale.yesterday"), _ => label.Replace("'s", "").ToLowerInvariant() };
        var orders = await _db.Orders
            .Where(o => o.SellerId == seller.Id && o.CreatedAt >= start && o.CreatedAt < end && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .ToListAsync(ct);

        var delivered = orders.Count(o => o.Status == OrderStatus.Delivered);
        var shipped = orders.Count(o => o.Status == OrderStatus.Shipped);
        var pending = orders.Count(o => o.Status == OrderStatus.Pending);
        var cod = orders.Where(o => o.PaymentMethod == OrderPaymentMethod.Cod).Sum(OrderMoney.Received);
        var prepaid = orders.Where(o => o.PaymentMethod != OrderPaymentMethod.Cod).Sum(OrderMoney.Received);
        var counterReturns = await CounterReturnsInRangeAsync(seller, start, end, ct);
        var totalSales = orders.Sum(o => o.Total) - counterReturns.Amount;
        // Refunds leave the till: a cash refund comes off the COD (cash) total, a bank refund off the prepaid total. "none" moves no money.
        var refunds = await _db.CounterReturns.AsNoTracking()
            .Where(r => r.SellerId == seller.Id && r.CreatedAt >= start && r.CreatedAt < end)
            .Select(r => new { r.Amount, r.RefundMethod }).ToListAsync(ct);
        cod -= refunds.Where(r => r.RefundMethod == "cash").Sum(r => r.Amount);
        prepaid -= refunds.Where(r => r.RefundMethod == "bank").Sum(r => r.Amount);
        var salesTax = orders.Sum(o => SalesTax.Amount(o));
        var withheld = orders.Sum(o => o.TaxWithheld);
        var returned = await _db.Orders.CountAsync(o => o.SellerId == seller.Id && o.Status == OrderStatus.Returned
            && o.ReturnedAt >= start && o.ReturnedAt < end, ct);

        // Today's summary is also "aaj ka hisaab": the day's sales picture adds the top item, the day's expenses and what the cash drawer should hold.
        var today = period is null or "today";
        var (dayExtra, drawerOpen, verdict) = today ? await DayAccountLinesAsync(seller, orders, start, end, ct) : ("", false, MessageTemplates.Get("day-close.ok"));

        var text = MessageTemplates.Get("commands.010", label, seller.BusinessName, orders.Count, delivered, shipped, pending, ((returned > 0 ? $"Returned: {returned}\n" : "") + (counterReturns.Count > 0 ? MessageTemplates.Get("counter-return.007", counterReturns.Count, Formatters.Money(counterReturns.Amount)) : "")), Formatters.Money(cod), Formatters.Money(prepaid), salesWhen, Formatters.Money(totalSales), (salesTax > 0 ? $"Sales tax included: {Formatters.Money(salesTax)}\n" : ""), (withheld > 0 ? $"Tax withheld by courier/gateway: {Formatters.Money(withheld)} → net after withholding {Formatters.Money(totalSales - withheld)}\n" : ""), dayExtra, verdict);
        // Heard after a voice note: just the period's two numbers (no orders: the generic spoken summary of the text is enough).
        var sales = Formatters.Money(totalSales);
        string? spoken = orders.Count == 0 ? null : period switch
        {
            null or "today" => MessageTemplates.Get("spoken.summary.today", orders.Count, sales),
            "yesterday" => MessageTemplates.Get("spoken.summary.yesterday", orders.Count, sales),
            _ => MessageTemplates.Get("spoken.summary.period", label.Replace("'s", ""), orders.Count, sales),
        };
        return (text, drawerOpen, spoken);
    }

    /// <summary>
    /// The extra lines of today's account, all from the same plain database code as the other reports (no AI): the product sold the most (units, from the orders already counted
    /// in the summary), today's expenses, and the cash drawer's expected cash. Saved orders only — a draft that was never confirmed is not an order and is not counted.
    /// </summary>
    private async Task<(string Text, bool DrawerOpen, string Verdict)> DayAccountLinesAsync(Seller seller, List<Order> orders, DateTime start, DateTime end, CancellationToken ct)
    {
        var lines = new List<string>();

        var orderIds = orders.Select(o => o.Id).ToList();
        var items = orderIds.Count == 0 ? new List<OrderItem>() : await _db.OrderItems.AsNoTracking().Where(i => orderIds.Contains(i.OrderId)).ToListAsync(ct);
        var top = items.GroupBy(i => i.ProductNameSnapshot).Select(g => (Name: g.Key, Units: g.Sum(i => i.Quantity)))
            .OrderByDescending(x => x.Units).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (top.Name is not null) lines.Add(MessageTemplates.Get("day-close.top", top.Name, top.Units));

        var expenses = (await LoadExpensesAsync(seller, start, end, ct)).OrderByDescending(x => x.Amount).ToList();
        lines.Add(expenses.Count == 0
            ? MessageTemplates.Get("day-close.expense.none")
            : expenses.Count == 1 ? MessageTemplates.Get("day-close.expense.one", Formatters.Money(expenses[0].Amount), expenses[0].Note ?? expenses[0].Category)
            : MessageTemplates.Get("day-close.expense.many", Formatters.Money(expenses.Sum(x => x.Amount)), expenses.Count, expenses[0].Note ?? expenses[0].Category));

        // The day's real result: product profit less what went out (expenses, wages). Never "all fine" on a day that lost money.
        var spent = expenses.Sum(x => x.Amount);
        var wageTotal = (await LoadWagesAsync(seller, start, end, ct)).Sum(x => x.Amount);
        if (wageTotal > 0) lines.Add(MessageTemplates.Get("day-close.wages", Formatters.Money(wageTotal)));
        var profit = await ComputeProfitAsync(seller, start, end, ct);
        string verdict;
        if (profit.Counted < profit.Orders)
        {
            verdict = MessageTemplates.Get("day-close.nocost", profit.Orders - profit.Counted);
            // A rough figure from the orders whose costs are known, clearly marked as partial.
            if (profit.Counted > 0)
                lines.Add(MessageTemplates.Get("day-close.rough", profit.Counted, profit.Orders, SignedMoney(profit.Revenue - profit.Cost)));
        }
        else
        {
            var gross = profit.Revenue - profit.Cost;
            var net = gross - spent - wageTotal;
            if (profit.Orders > 0 || spent > 0 || wageTotal > 0)
                lines.Add(MessageTemplates.Get("day-close.net", SignedMoney(net), SignedMoney(gross), Formatters.Money(spent), Formatters.Money(wageTotal)));
            verdict = net < 0 ? MessageTemplates.Get("day-close.loss", Formatters.Money(-net)) : MessageTemplates.Get("day-close.ok");
        }

        var open = await OpenDrawerAsync(seller, ct);
        if (open is not null)
        {
            var cash = await SummariseCashAsync(seller, open, _clock.GetUtcNow().UtcDateTime, ct);
            lines.Add(MessageTemplates.Get("day-close.drawer.open", Formatters.Money(cash.Expected)));
        }
        else if (!IsCutCommandText("drawer open 5000")) lines.Add(MessageTemplates.Get("day-close.drawer.closed"));

        lines.AddRange(await DayTipsAsync(seller, orders, start, ct));
        return ("\n" + string.Join("\n", lines) + "\n", open is not null, verdict);
    }

    private const int OwedTipDays = 3;
    private const int SlowTipDays = 7;

    /// <summary>
    /// What to do next, from the same database (no AI): today against yesterday, products about to run out, the oldest money still owed,
    /// and one product that has not sold for a week. Each line only when it applies.
    /// </summary>
    private async Task<List<string>> DayTipsAsync(Seller seller, List<Order> todaysOrders, DateTime dayStartUtc, CancellationToken ct)
    {
        var tips = new List<string>();

        var yesterdayStart = dayStartUtc.AddDays(-1);
        var yesterday = await _db.Orders.AsNoTracking()
            .Where(o => o.SellerId == seller.Id && o.CreatedAt >= yesterdayStart && o.CreatedAt < dayStartUtc
                        && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .Select(o => o.Total).ToListAsync(ct);
        var diff = todaysOrders.Sum(o => o.Total) - yesterday.Sum();
        if (yesterday.Count > 0 && diff != 0)
            tips.Add(MessageTemplates.Get(diff > 0 ? "day-close.vs.up" : "day-close.vs.down", Formatters.Money(Math.Abs(diff))));

        var low = await _db.Products.AsNoTracking()
            .Where(p => p.SellerId == seller.Id && p.IsActive && p.StockQty != null && p.StockQty <= LowStockThreshold)
            .OrderBy(p => p.StockQty).Take(3).ToListAsync(ct);
        if (low.Count > 0)
        {
            // How much to reorder: about a week's sales (last 14 days / 2), and from whom when a supplier is saved.
            var lowIds = low.Select(p => p.Id).ToList();
            var twoWeeks = dayStartUtc.AddDays(-13);
            var recent = (await _db.Orders.AsNoTracking()
                    .Where(o => o.SellerId == seller.Id && o.CreatedAt >= twoWeeks && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
                    .SelectMany(o => o.Items).Where(i => i.ProductId != null && lowIds.Contains(i.ProductId.Value))
                    .Select(i => new { Id = i.ProductId!.Value, i.Quantity }).ToListAsync(ct))
                .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
            tips.Add(MessageTemplates.Get("day-close.tip.lowstock", string.Join(", ", low.Select(p =>
            {
                var weekly = (int)Math.Ceiling(recent.GetValueOrDefault(p.Id) / 2m);
                var extra = new List<string> { p.StockQty!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                if (weekly > 0) extra.Add($"~{weekly}/week");
                if (ProductDetail(p, "vendor") is { Length: > 0 } supplier) extra.Add(supplier);
                return $"{Formatters.ProductLabel(p)} ({string.Join(", ", extra)})";
            }))));
        }

        // All money still owed, then the oldest debt by name.
        var owedAll = await _db.Orders.AsNoTracking()
            .Where(o => o.SellerId == seller.Id && o.PaymentStatus == PaymentStatus.Unpaid && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .ToListAsync(ct);
        if (owedAll.Count > 0)
            tips.Add(MessageTemplates.Get("day-close.tip.owedtotal", owedAll.Count, Formatters.Money(owedAll.Sum(OrderMoney.Balance))));

        var owedBefore = dayStartUtc.AddDays(-(OwedTipDays - 1));
        var oldest = await _db.Orders.AsNoTracking().Include(o => o.Customer)
            .Where(o => o.SellerId == seller.Id && o.PaymentStatus == PaymentStatus.Unpaid && o.CreatedAt < owedBefore
                        && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .OrderBy(o => o.CreatedAt).FirstOrDefaultAsync(ct);
        if (oldest is not null)
            tips.Add(MessageTemplates.Get("day-close.tip.owed", oldest.Customer?.Name ?? $"#{oldest.Id}", Formatters.Money(OrderMoney.Balance(oldest)),
                Math.Max(OwedTipDays, (int)(dayStartUtc.AddDays(1) - oldest.CreatedAt).TotalDays)));

        var slowSince = dayStartUtc.AddDays(-SlowTipDays);
        var soldRecently = await _db.Orders.AsNoTracking()
            .Where(o => o.SellerId == seller.Id && o.CreatedAt >= slowSince && o.Status != OrderStatus.Cancelled)
            .SelectMany(o => o.Items).Where(i => i.ProductId != null).Select(i => i.ProductId!.Value).Distinct().ToListAsync(ct);
        var slow = await _db.Products.AsNoTracking()
            .Where(p => p.SellerId == seller.Id && p.IsActive && p.CreatedAt < slowSince && (p.StockQty == null || p.StockQty > 0) && !soldRecently.Contains(p.Id))
            .OrderByDescending(p => p.StockQty).FirstOrDefaultAsync(ct);
        if (slow is not null)
            tips.Add(MessageTemplates.Get("day-close.tip.slow", Formatters.ProductLabel(slow), SlowTipDays));

        if (tips.Count > 0) tips.Insert(0, MessageTemplates.Get("day-close.tips"));
        return tips;
    }

    private static string SignedMoney(decimal amount) => amount < 0 ? "-" + Formatters.Money(-amount) : Formatters.Money(amount);

    private async Task HandleCatalogAsync(Seller seller, SessionContextData ctx, string? action, CancellationToken ct)
    {
        var products = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive)
            .OrderBy(p => p.Id).ToListAsync(ct);

        if (products.Count == 0)
        {
            var ind = Industry(seller);
            await ReplyAsync(seller,
                MessageTemplates.Get("commands.011", ind.MainLine, string.Join("\n", ind.ProductLines)), ct);
            return;
        }

        await ShowCatalogPageAsync(seller, ctx, products, action, ct);
    }

    /// <summary>The value a product carries for category / vendor / manufacturer / department / brand; attributes saved under an older spelling ("Supplier") count too.</summary>
    private static string? ProductDetail(Product product, string field) =>
        field == "category"
            ? product.Category
            : ProductAttributes(product).Where(a => CommandParser.CanonicalDetailName(a.Key) == field).Select(a => a.Value).FirstOrDefault();

    /// <summary>Attributes that have no column of their own ("fabric: cotton; brand: Lucky") for the catalog export.</summary>
    private static string? OtherProductDetails(Product product)
    {
        var other = ProductAttributes(product).Where(a => CommandParser.CanonicalDetailName(a.Key) is not ("vendor" or "manufacturer" or "department" or "category")).ToList();
        return other.Count == 0 ? null : string.Join("; ", other.Select(a => $"{a.Key}: {a.Value}"));
    }

    /// <summary>"products vendor Ali" lists the matching products; "products vendor" lists the vendors in use.</summary>
    private async Task HandleCatalogFilterAsync(Seller seller, string field, string? value, CancellationToken ct)
    {
        var products = await _db.Products.AsNoTracking().Where(p => p.SellerId == seller.Id && p.IsActive).OrderBy(p => p.Id).ToListAsync(ct);
        var withDetail = products.Select(p => (Product: p, Detail: ProductDetail(p, field)?.Trim())).Where(x => !string.IsNullOrEmpty(x.Detail)).ToList();
        var label = char.ToUpperInvariant(field[0]) + field[1..];

        if (withDetail.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.012", label, field), ct);
            return;
        }

        var values = withDetail.GroupBy(x => x.Detail!, StringComparer.OrdinalIgnoreCase).Select(g => $"• {g.Key} ({g.Count()})").ToList();
        if (value is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.013", label, values.Count, string.Join("\n", values), field), ct);
            return;
        }

        var matches = withDetail.Where(x => x.Detail!.Equals(value, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) matches = withDetail.Where(x => x.Detail!.Contains(value, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.014", value, field, label, string.Join("\n", values)), ct);
            return;
        }

        var lines = matches.Select((x, i) => $"{i + 1} {Formatters.Isolate(Formatters.ProductLabel(x.Product))} - {Formatters.Money(x.Product.Price)}" + (x.Product.StockQty is { } q ? $" (stock {q})" : ""));
        await ReplyAsync(seller, MessageTemplates.Get("commands.015", label, matches[0].Detail, matches.Count, string.Join("\n", lines)), ct);
    }

    private async Task HandleShareCatalogAsync(Seller seller, CancellationToken ct)
    {
        var products = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).OrderBy(p => p.Id).ToListAsync(ct);
        if (products.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.016", Industry(seller).MainLine), ct);
            return;
        }

        var extras = await ProductFieldTextAsync(seller, products.Select(p => p.Id).ToList(), publicOnly: true, ct); // customer-facing: private fields stay out
        var lines = products.Select((p, i) => $"{i + 1}. {Formatters.ProductLabel(p)} - {Formatters.Money(p.Price)}"
            + (extras.TryGetValue(p.Id, out var f) ? $"\n   {string.Join(" · ", f)}" : "")).ToList();
        if (string.Join("\n", lines).Length > 3200)
            lines = products.Select((p, i) => $"{i + 1}. {Formatters.ProductLabel(p)} - {Formatters.Money(p.Price)}").ToList();
        await ReplyAsync(seller,
            MessageTemplates.Get("commands.017", seller.BusinessName, string.Join("\n", lines)), ct);
    }

    // "new order" typed on its own: show how, instead of sending an empty order to the AI.
    private static string NewOrderHelpTextFor(Seller seller) => MessageTemplates.Get("commands.043", Industry(seller).OrderExample);

    private static readonly IReadOnlyList<MenuSection> NewOrderHelpSections = new[]
    {
        new MenuSection("Order", new[]
        {
            new MenuRow("catalog", "🛍️ Catalog dekhein"),
            new MenuRow("orders today", "📦 Aaj ke orders"),
            BackToMenu
        })
    };

    private static string HowToText(string subject, Seller? seller = null) => subject switch
    {
        "discount" => MessageTemplates.Get("howto.discount"),
        "product" =>
            MessageTemplates.Get("product.formats", ProductFormatArgs(IndustryProfiles.Resolve(seller?.BusinessType))),
        "payment" => MessageTemplates.Get("howto.payment"),
        "loyalty" =>
            MessageTemplates.Get("commands.039"),
        "expense" => MessageTemplates.Get("howto.expense"),
        "wage" => MessageTemplates.Get("howto.wage"),
        "loss" => MessageTemplates.Get("howto.loss"),
        "report" => MessageTemplates.Get("howto.report"),
        "change-customer" => MessageTemplates.Get("change-help.customer"),
        "change-product" => MessageTemplates.Get("change-help.product"),
        "change-expense" => MessageTemplates.Get("change-help.expense"),
        "change-wage" => MessageTemplates.Get("change-help.wage"),
        "change-loss" => MessageTemplates.Get("change-help.loss"),
        _ =>
            MessageTemplates.Get("commands.040")
    };

    // Price and active flag of the product before the last upsert changed it, so the reply can say what really happened.
    private (decimal Price, bool WasActive)? _upsertBefore;

    /// <summary>This message's save was answered with the confirmation and its next-step buttons, so no other follow-up is sent.</summary>
    private bool _productSavedWithButtons;

    private async Task HandleAddProductAsync(Seller seller, ParsedCommand cmd, CancellationToken ct, List<string>? batch = null, bool offerNext = true)
    {
        var line = cmd.Product ?? new ProductLine(cmd.Text!, cmd.Amount!.Value, "piece", 1);
        if (line.Extras?.Category is { } wantedCategory && !await CategoryKnownAsync(seller, wantedCategory, ct))
        {
            await ReplyAsync(seller, MessageTemplates.Get("category.004", wantedCategory), ct);
            return;
        }
        _upsertBefore = null;
        var (saved, updated, variants) = await UpsertProductAsync(seller, line, ct);
        if (saved is null)
        {
            await ReplyVariantChoiceAsync(seller, line.Name, variants, ct);
            return;
        }
        var product = saved;
        var label = Formatters.ProductLabel(product);
        var before = _upsertBefore;
        string? existingReply = null;
        if (updated && before is { } was)
        {
            var hasDetails = line.Extras is not null;
            existingReply =
                !was.WasActive ? $"✅ {label} pehle catalog mein tha (band tha), wapas chalu: {Formatters.Money(product.Price)}{ProductDetailsText(product)}"
                : was.Price != product.Price ? MessageTemplates.Get("catalog.price.changed", label, Formatters.Money(was.Price), Formatters.Money(product.Price), ProductDetailsText(product))
                : hasDetails ? $"✅ {label} pehle se catalog mein hai (price wohi: {Formatters.Money(product.Price)}) — details update:{ProductDetailsText(product)}"
                : $"ℹ️ {label} pehle se catalog mein hai ({Formatters.Money(product.Price)}) — koi tabdeeli nahi.\nPrice badalna ho to naya price likhein, e.g. {product.Name} - {Formatters.Money(product.Price + 100).Replace("Rs.", "").Replace(",", "")}";
        }
        // Several lines saved on one YES are listed in one message by the caller; a note per line would bury it.
        if (batch is not null)
            batch.Add(existingReply ?? $"• {label} - {Formatters.Money(product.Price)}{ProductDetailsText(product)}{(updated ? " (updated)" : "")}");
        else if (offerNext && !updated && existingReply is null && SavedProductButtonBody(seller, product, label) is { } body)
        {
            // One message: what was saved, what to do next, and the taps. Being interactive, it also keeps the shortcut bar away.
            _productSavedWithButtons = true;
            _lastReply = body;
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, body, new[] { "🛍️ Add product", "📋 Catalog", MenuLabel(seller.PreferredLanguage) }, ct);
        }
        else await ReplyAsync(seller,
            existingReply is not null ? existingReply
            : updated ? MessageTemplates.Get("commands.033", label, Formatters.Money(product.Price), ProductDetailsText(product))
            : MessageTemplates.Get("product.saved", label, SavedProductRows(product)), ct);
        // A shop that sells only at the counter: a new product is saved to the catalog, and a sale is written with "walkin" (no product question on the way).
        // Once per product, not once per variant: a later colour / size listing of the same product (variants.Count > 0) does not repeat it.
        if (!updated && existingReply is null && variants.Count == 0 && seller.SalesMode == "counter" && !IsOutOfMvp(CommandKind.WalkInSale))
            await ReplyAsync(seller, MessageTemplates.Get("counter-tip.001", product.Name), ct);
        // A new variant of a product the catalog already has: name its siblings, so the seller sees the listings were kept apart.
        if (batch is null && !updated && variants.Count > 0)
            await ReplyAsync(seller, MessageTemplates.Get("variants.004", string.Join(", ", variants.Select(Formatters.ProductMatchLabel))), ct);
    }

    // Null where the shortcut bar would not show either (setup, an open question, buttons off), or when the text is too long for a button message.
    private string? SavedProductButtonBody(Seller seller, Product product, string label)
    {
        if (!_features.ShortcutButtons || _batchReplies is not null) return null;
        if (seller is not { OnboardingComplete: true, Session.State: ConversationState.Idle } || _turnCtx is not { ShortcutsOff: false }) return null;
        var body = MessageTemplates.Get("product.saved", label, SavedProductRows(product)) + "\n\n" + MessageTemplates.Get("product.saved.next");
        return body.Length <= MaxButtonBodyLength ? body : null;
    }

    /// <summary>
    /// The seller described products they sell ("teen khaddar chadar aur do wool stole naye products hain") — not an order. Products that came
    /// with a price are saved; for the rest the bot asks for the price instead of guessing one.
    /// </summary>
    private async Task HandleNewProductsAsync(Seller seller, SessionContextData ctx, IReadOnlyList<AiNewProduct> products, string? sourceText, CancellationToken ct)
    {
        // The model must not make up numbers (it likes to copy one from a similar catalog product): a price, cost or stock only counts when the seller said it
        // (digits, number words, or words the model quotes that really are in the message: NumberHasSupport), and an attribute only when its value appears in what they wrote.
        // Cost / stock the model read but the seller never said: not saved, and said so instead of dropped without a word.
        var droppedNumbers = new List<(string Name, string What)>();
        if (sourceText is not null)
        {
            var written = System.Text.RegularExpressions.Regex.Matches(sourceText.Replace(",", ""), @"\d+(?:\.\d+)?")
                .Select(m => decimal.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
            // A number the seller SAID in words ("paintees piece", "barah sau", "سترہ سو") is as much theirs as one written in digits; a voice note is
            // always words. Only numbers present in what they said count, so the model still cannot bring one in from a similar catalog product.
            foreach (var saidAmount in SpokenNumbers.Amounts(sourceText)) written.Add(saidAmount);
            foreach (var saidCount in SpokenNumbers.SmallCounts(sourceText)) written.Add(saidCount);
            products = products.Select(p =>
            {
                var nvCostOk = p.Cost is { } nvCost && NumberHasSupport(nvCost, p.CostWords, sourceText, written, isCount: false);
                var nvStockOk = p.Stock is { } nvStock && NumberHasSupport(nvStock, p.StockWords, sourceText, written, isCount: true);
                var nvPriceOk = p.Price is { } nvPrice && NumberHasSupport(nvPrice, p.PriceWords, sourceText, written, isCount: false);
                if (p.Cost is not null && !nvCostOk) droppedNumbers.Add((p.Name, "cost"));
                if (p.Stock is not null && !nvStockOk) droppedNumbers.Add((p.Name, "stock"));
                // A range counts only when both ends are supported and in order; colours and sizes only when the word is in what was said.
                var nvRangeOk = p.PriceLow is { } nvLow && p.PriceHigh is { } nvHigh && nvLow < nvHigh
                    && NumberHasSupport(nvLow, p.PriceLowWords, sourceText, written, isCount: false) && NumberHasSupport(nvHigh, p.PriceHighWords, sourceText, written, isCount: false);
                return new AiNewProduct
                {
                    Name = p.Name,
                    Price = nvPriceOk ? p.Price : null,
                    Cost = nvCostOk ? p.Cost : null,
                    Stock = nvStockOk ? p.Stock : null,
                    PriceLow = nvRangeOk ? p.PriceLow : null,
                    PriceHigh = nvRangeOk ? p.PriceHigh : null,
                    Colors = p.Colors.Where(v => sourceText.Contains(v, StringComparison.OrdinalIgnoreCase)).ToList(),
                    Sizes = p.Sizes.Where(v => sourceText.Contains(v, StringComparison.OrdinalIgnoreCase)).ToList(),
                    Attributes = p.Attributes.Where(a => sourceText.Contains(a.Value, StringComparison.OrdinalIgnoreCase)).ToDictionary(a => a.Key, a => a.Value)
                };
            }).ToList();
        }

        // A price said in words ("paintis sau" = 3500) is the seller's own words, so it counts. Only when it is the single amount in the
        // message and there is one product waiting for a price, so the model never chooses which amount belongs to which product.
        if (sourceText is not null && products.Count == 1 && products[0].Price is null && SpokenNumbers.WordAmounts(sourceText) is { Count: 1 } spoken)
            products = new List<AiNewProduct>
            {
                new() { Name = products[0].Name, Price = spoken.Single(), Cost = products[0].Cost, Stock = products[0].Stock, Attributes = products[0].Attributes, Colors = products[0].Colors, Sizes = products[0].Sizes }
            };

        var pendingExtras = ctx.PendingProductExtras ?? new Dictionary<string, ProductExtras>(StringComparer.OrdinalIgnoreCase);
        pendingExtras = new Dictionary<string, ProductExtras>(pendingExtras, StringComparer.OrdinalIgnoreCase);

        var saved = new List<string>();
        var priceKept = new List<string>();
        // With confirmation on, priced products are shown back and saved only after YES (TryHandlePendingProductAsync).
        var toConfirm = new List<ProductLine>();
        var unsplitStock = new List<string>();
        foreach (var p in products.Where(p => p.Price is not null))
        {
            // A price the AI read out of free text never silently overwrites a product that already exists: the seller changes prices on purpose.
            pendingExtras.TryGetValue(p.Name, out var earlier);
            var merged = MergeExtras(earlier, ExtrasOf(p));
            var nvHandled = false;
            // One listing, or one per colour / size combination when the seller named several of either for this product.
            var variantLines = VariantLines(p.Name, p.Price!.Value, merged);
            if (variantLines.Count > 1 && merged?.Stock is { } total)
                unsplitStock.Add(MessageTemplates.Get("variants.006", p.Name, total,
                    Formatters.ProductLabel(new Product { Name = p.Name, Color = variantLines[0].Extras?.Color, Size = variantLines[0].Extras?.Size, UnitType = "piece", UnitQty = 1 })));
            foreach (var line in variantLines)
            {
                var sameName = await SameNameListingsAsync(seller, p.Name, "piece", 1, ct);
                var (current, ambiguous) = ProductVariants.MatchListing(sameName, line.Extras?.Size, line.Extras?.Color);
                if (ambiguous)
                {
                    priceKept.Add(MessageTemplates.Get("variants.001", p.Name, string.Join(", ", sameName.Select(Formatters.ProductMatchLabel)), Formatters.ProductMatchLabel(sameName[0])));
                    continue;
                }
                if (current is not null && current.Price != p.Price!.Value)
                {
                    priceKept.Add($"⚠️ {Formatters.ProductLabel(current)} pehle se {Formatters.Money(current.Price)} par hai — price nahi badli.\nBadalni ho to likhein: edit product: {Formatters.ProductMatchLabel(current)} - {p.Price.Value:0.##}");
                    continue;
                }
                nvHandled = true;
                if (_features.ProductConfirmation)
                {
                    toConfirm.Add(line);
                    continue;
                }
                var (product, _, _) = await UpsertProductAsync(seller, line, ct);
                if (product is null) continue;
                saved.Add($"• {Formatters.ProductLabel(product)} - {Formatters.Money(product.Price)}{ProductDetailsText(product)}");
            }
            if (nvHandled) pendingExtras.Remove(p.Name);
        }

        foreach (var p in products.Where(p => p.Price is null && ExtrasOf(p) is not null))
        {
            pendingExtras.TryGetValue(p.Name, out var earlier);
            pendingExtras[p.Name] = MergeExtras(earlier, ExtrasOf(p))!;
        }

        var needPrice = products.Where(p => p.Price is null).Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Remember who is still waiting for a price, so "teenon ki 5000" in the next message prices them instead of creating a product.
        var activeNames = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).Select(p => p.Name).ToListAsync(ct);
        var stillWaiting = (ctx.PendingPriceProducts ?? new List<string>()).Concat(needPrice)
            .Where(n => !activeNames.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        ctx.PendingPriceProducts = stillWaiting.Count == 0 ? null : stillWaiting;
        ctx.PendingPriceSetAt = stillWaiting.Count == 0 ? null : _clock.GetUtcNow().UtcDateTime;
        ctx.PendingProductExtras = pendingExtras.Where(e => stillWaiting.Contains(e.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(e => e.Key, e => e.Value);
        if (ctx.PendingProductExtras.Count == 0) ctx.PendingProductExtras = null;
        // Only the products that started waiting in THIS message are listed in full; the older waiting ones get one short line.
        var newlyWaiting = needPrice.Where(n => !activeNames.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        needPrice = stillWaiting;

        var reply = saved.Count == 0 ? "" : MessageTemplates.Get("commands.044", saved.Count, (saved.Count == 1 ? "" : "s"), string.Join("\n", saved));

        if (priceKept.Count > 0) reply += string.Join("\n\n", priceKept) + "\n\n";

        // Names the seller listed without a price that are already in the catalog: say so, instead of silently skipping them.
        var already = products.Where(p => p.Price is null).Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => activeNames.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        if (already.Count > 0)
        {
            var existingProducts = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).ToListAsync(ct);
            reply += "ℹ️ Pehle se catalog mein hain: " + string.Join(", ", already.Select(n =>
                existingProducts.FirstOrDefault(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) is { } e ? $"{Formatters.ProductLabel(e)} ({Formatters.Money(e.Price)})" : n)) +
                "\nPrice badalni ho to likhein: " + already[0] + " - 700\n\n";
        }
        string Remembered(string n) => ctx.PendingProductExtras is { } extras && extras.FirstOrDefault(e => string.Equals(e.Key, n, StringComparison.OrdinalIgnoreCase)) is { Value: not null } found ? ExtrasText(found.Value) : "";
        // One template per paragraph, so each is translated by its hand-written text.
        if (newlyWaiting.Count == 1)
            reply += MessageTemplates.Get("product.price.ask.one", newlyWaiting[0] + Remembered(newlyWaiting[0]));
        else if (newlyWaiting.Count > 1)
            reply += MessageTemplates.Get("product.price.ask.many", string.Join("\n", newlyWaiting.Select(n => $"• {n}{Remembered(n)}"))) +
                     "\n\n" + MessageTemplates.Get("product.price.ask.many.how", Industry(seller).MainLine);
        // Products that were waiting before this message and still wait: one short line, never the full list again.
        var olderWaiting = needPrice.Where(n => !newlyWaiting.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        if (olderWaiting.Count > 0)
            reply += "\n\n" + MessageTemplates.Get("commands.057", string.Join(", ", olderWaiting), olderWaiting[0]);
        // A range is not a price: say what was heard and ask for one, instead of guessing an end of it.
        foreach (var nvRange in products.Where(x => x.Price is null && x.PriceLow is not null && x.PriceHigh is not null))
            reply += "\n\n" + MessageTemplates.Get("commands.055", nvRange.Name, Formatters.Money(nvRange.PriceLow!.Value), Formatters.Money(nvRange.PriceHigh!.Value));
        foreach (var nvDrop in droppedNumbers.Distinct())
            reply += "\n\n" + MessageTemplates.Get("commands.056", nvDrop.Name, nvDrop.What, Industry(seller).CostLine);
        if (newlyWaiting.Count > 0)
            reply += "\n\n" + (newlyWaiting.Count == 1 ? MessageTemplates.Get("product.price.how.one") : MessageTemplates.Get("product.price.how.many", newlyWaiting[0]));
        if (newlyWaiting.Count > 0 && _batchReplies is null)
            await SendPricePromptAsync(seller, reply.TrimEnd(), ct);
        else if (reply.Trim().Length > 0) await ReplyAsync(seller, reply.TrimEnd(), ct);
        if (toConfirm.Count > 0) await AskProductConfirmationAsync(seller, ctx, toConfirm, ct);
        foreach (var note in unsplitStock) await ReplyAsync(seller, note, ct);
    }

    // The price question carries its own ❌ Cancel. When other notes make it too long for a button message, the text goes first.
    private async Task SendPricePromptAsync(Seller seller, string text, CancellationToken ct)
    {
        var body = text;
        if (text.Length > MaxButtonBodyLength)
        {
            await ReplyAsync(seller, text, ct);
            body = MessageTemplates.Get("product.price.cancel");
        }
        _lastReply = body;
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, body, new[] { GuidedCancelTap }, ct);
    }

    /// <summary>Cost, stock and attributes the model read for one new product (color/size go to their own fields); null when there is none.</summary>
    private static ProductExtras? ExtrasOf(AiNewProduct p)
    {
        string? color = null, size = null, category = null;
        var other = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in p.Attributes)
        {
            if (name.Equals("color", StringComparison.OrdinalIgnoreCase) || name.Equals("colour", StringComparison.OrdinalIgnoreCase) || name.Equals("rang", StringComparison.OrdinalIgnoreCase)) color = value;
            else if (name.Equals("size", StringComparison.OrdinalIgnoreCase)) size = value;
            else if (CommandParser.CanonicalDetailName(name) == "category") category = value;
            else other[CommandParser.CanonicalDetailName(name)] = value;
        }
        // One colour / size named is just that colour / size; several are variants, expanded into listings once the price is known.
        IReadOnlyList<string>? colorList = p.Colors.Count > 1 ? p.Colors : null, sizeList = p.Sizes.Count > 1 ? p.Sizes : null;
        if (p.Colors.Count == 1) color ??= p.Colors[0];
        if (p.Sizes.Count == 1) size ??= p.Sizes[0];
        return p.Cost is null && p.Stock is null && color is null && size is null && category is null && other.Count == 0 && colorList is null && sizeList is null
            ? null
            : new ProductExtras(p.Cost, p.Stock, category, size, color, null, other.Count == 0 ? null : other, ColorList: colorList, SizeList: sizeList);
    }

    /// <summary>What was said later wins over what was said earlier.</summary>
    // The details said for a product that is waiting for its price, taken out of the waiting list (null when it is not waiting).
    private static ProductExtras? TakeWaitingExtras(SessionContextData ctx, string name)
    {
        if (ctx.PendingProductExtras is not { } waiting) return null;
        var key = waiting.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (key is null) return null;
        var said = waiting[key];
        waiting.Remove(key);
        if (waiting.Count == 0) ctx.PendingProductExtras = null;
        if (ctx.PendingPriceProducts is { } names)
        {
            var left = names.Where(n => !n.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            ctx.PendingPriceProducts = left.Count == 0 ? null : left;
        }
        return said;
    }

    private static ProductExtras? MergeExtras(ProductExtras? earlier, ProductExtras? later)
    {
        if (earlier is null) return later;
        if (later is null) return earlier;
        var attributes = new Dictionary<string, string>(earlier.Attributes ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in later.Attributes ?? new Dictionary<string, string>()) attributes[name] = value;
        return new ProductExtras(later.Cost ?? earlier.Cost, later.Stock ?? earlier.Stock, later.Category ?? earlier.Category, later.Size ?? earlier.Size,
            later.Color ?? earlier.Color, later.Sku ?? earlier.Sku, attributes.Count == 0 ? null : attributes,
            ColorList: later.ColorList ?? earlier.ColorList, SizeList: later.SizeList ?? earlier.SizeList);
    }

    /// <summary>
    /// Whether a number the model read is the seller's own. It counts when it was said as digits or in words the number tables know (<paramref name="written"/>), or when the
    /// model quotes the words it heard and those words really are in the message and do not name a different amount. The second way needs no word list: a spelling nobody
    /// listed still works, while a number with no words to show (one made up or copied from the catalog) never does. A small count next to an unknown word ("paanch sarpe") is
    /// not read as "5" for a price or cost, since the unknown word is exactly what a misheard "sau" looks like; for a stock count it is.
    /// </summary>
    private static bool NumberHasSupport(decimal value, string? words, string sourceText, ISet<decimal> written, bool isCount)
    {
        if (written.Contains(value)) return true;
        if (string.IsNullOrWhiteSpace(words)) return false;
        static string Squash(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"[^\p{L}\p{N}]+", "").ToLowerInvariant();
        var quote = Squash(words);
        if (quote.Length < 2 || !Squash(sourceText).Contains(quote)) return false;
        // The quote may not state another amount than the value.
        var named = new HashSet<decimal>(System.Text.RegularExpressions.Regex.Matches(words.Replace(",", ""), @"\d+(?:\.\d+)?")
            .Select(m => decimal.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture)));
        foreach (var amount in SpokenNumbers.Amounts(words)) named.Add(amount);
        if (isCount) foreach (var count in SpokenNumbers.SmallCounts(words)) named.Add(count);
        return named.Count == 0 || named.Contains(value);
    }

    /// <summary>
    /// The listings for one product: a single one, or one per colour / size combination when several were named. Stock is left off a split set: the seller
    /// gave it for one colour or size and the bot cannot tell which, so it is never spread over all of them.
    /// </summary>
    private static List<ProductLine> VariantLines(string name, decimal price, ProductExtras? extras)
    {
        var colors = extras?.ColorList is { Count: > 1 } cl ? cl.Cast<string?>().ToList() : new List<string?> { extras?.Color };
        var sizes = extras?.SizeList is { Count: > 1 } sl ? sl.Cast<string?>().ToList() : new List<string?> { extras?.Size };
        if (extras is null || (colors.Count == 1 && sizes.Count == 1)) return new List<ProductLine> { new(name, price, "piece", 1, extras) };
        return colors.SelectMany(c => sizes.Select(z => new ProductLine(name, price, "piece", 1,
                extras with { Color = c, Size = z, Stock = null, ColorList = null, SizeList = null })))
            .Take(30).ToList();
    }

    private static string ExtrasText(ProductExtras e)
    {
        var parts = new List<string>();
        if (e.Cost is { } cost) parts.Add($"cost {Formatters.Money(cost)}");
        if (e.Stock is { } stock) parts.Add($"stock {ProductPack.Of(e.Attributes)?.StockText(stock) ?? stock.ToString()}");
        if (e.Color is not null) parts.Add($"color: {e.Color}");
        if (e.Size is not null) parts.Add($"size: {e.Size}");
        if (e.ColorList is { Count: > 1 }) parts.Add($"colors: {string.Join(" / ", e.ColorList)}");
        if (e.SizeList is { Count: > 1 }) parts.Add($"sizes: {string.Join(" / ", e.SizeList)}");
        if (e.Category is not null) parts.Add($"category: {e.Category}");
        if (ProductPack.Of(e.Attributes) is { } pack) parts.Add(pack.Describe());
        if (e.Attributes is not null) parts.AddRange(e.Attributes.Where(a => !ProductPack.IsPackKey(a.Key)).Select(a => $"{a.Key}: {a.Value}"));
        return parts.Count == 0 ? "" : $" ({string.Join(", ", parts)})";
    }

    private async Task HandleAddProductsBulkAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var results = new List<string>();
        var skipped = new List<string>();
        foreach (var line in cmd.Text!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!CommandParser.TryParseProductLine(line, out ProductLine? parsed)) continue;
            var (product, updated, variants) = await UpsertProductAsync(seller, parsed!, ct);
            if (product is null) { skipped.Add(MessageTemplates.Get("variants.005", parsed!.Name, Formatters.ProductMatchLabel(variants[0]))); continue; }
            results.Add($"{results.Count + 1} {Formatters.ProductLabel(product)} - {Formatters.Money(product.Price)}{ProductDetailsText(product)}{(updated ? " (updated)" : "")}");
        }
        await ReplyAsync(seller, MessageTemplates.Get("commands.018", results.Count, string.Join("\n", results), Industry(seller).SimpleProduct), ct);
        if (skipped.Count > 0) await ReplyAsync(seller, string.Join("\n", skipped), ct);
    }

    private async Task HandleImportCatalogSheetAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var lines = _catalogSheets is null ? null : await _catalogSheets.FetchProductLinesAsync(cmd.Text!, ct);
        if (lines is null)
        {
            await ReplyAsync(seller,
                MessageTemplates.Get("commands.019"), ct);
            return;
        }

        var results = new List<string>();
        var skipped = new List<string>();
        foreach (var line in lines)
        {
            if (!CommandParser.TryParseProductLine(line, out ProductLine? parsed)) continue;
            var (product, updated, variants) = await UpsertProductAsync(seller, parsed!, ct);
            if (product is null) { skipped.Add(MessageTemplates.Get("variants.005", parsed!.Name, Formatters.ProductMatchLabel(variants[0]))); continue; }
            results.Add($"{results.Count + 1} {Formatters.ProductLabel(product)} - {Formatters.Money(product.Price)}{ProductDetailsText(product)}{(updated ? " (updated)" : "")}");
        }

        if (results.Count == 0)
        {
            await ReplyAsync(seller,
                MessageTemplates.Get("commands.020"), ct);
            return;
        }

        await ReplyAsync(seller, MessageTemplates.Get("commands.021", results.Count, string.Join("\n", results)), ct);
        if (skipped.Count > 0) await ReplyAsync(seller, string.Join("\n", skipped), ct);
    }

    // The same name with a different pack size ("Sugar 5kg" vs "Sugar 10kg") is a separate listing, and so is the same name in another size or colour.
    // Variants is the listings the line's name shares (same pack). Product is null when the line names no variant and several exist: nothing is written.
    // The one place that decides which existing listing a product line means; the upsert and the photo preview ("(update)") both call it, so they cannot disagree.
    private async Task<(ProductLine Line, List<Product> Variants, Product? Existing, bool Ambiguous)> ResolveListingAsync(Seller seller, ProductLine line, CancellationToken ct)
    {
        line = await SplitSellerColourAsync(seller, line, ct);
        var variants = await SameNameListingsAsync(seller, line.Name, line.UnitType, line.UnitQty, ct);
        var (existing, ambiguous) = ProductVariants.MatchListing(variants, line.Extras?.Size, line.Extras?.Color);
        return (line, variants, existing, ambiguous);
    }

    private async Task<(Product? Product, bool Updated, List<Product> Variants)> UpsertProductAsync(Seller seller, ProductLine line, CancellationToken ct)
    {
        Product? existing; bool ambiguous; List<Product> variants;
        (line, variants, existing, ambiguous) = await ResolveListingAsync(seller, line, ct);
        if (ambiguous) return (null, false, variants);
        if (existing is not null)
        {
            _upsertBefore = (existing.Price, existing.IsActive);
            existing.Price = line.Price;
            existing.IsActive = true;
            ApplyProductExtras(existing, line.Extras);
            SuggestNext("catalog", "menu");
            return (existing, true, variants);
        }

        var product = new Product { SellerId = seller.Id, Name = line.Name, Price = line.Price, UnitType = line.UnitType, UnitQty = line.UnitQty };
        ApplyProductExtras(product, line.Extras);
        product.Sku ??= await NextAutoSkuAsync(seller, ct);   // the seller's own code when typed; otherwise ours
        _db.Products.Add(product);
        await _db.SaveChangesAsync(ct);
        // "add product" re-opens the tap-then-type step, so the next product is one tap away.
        SuggestNext("add product", "catalog");
        return (product, false, variants);
    }

    /// <summary>
    /// "Foundation laal - 1200": the parser splits a trailing colour only for the few colours its own list knows. A colour THIS seller has already used on a product (their
    /// own catalog, in any language or script) is split here too, so no colour has to be listed in code. A line whose full name already is a listing is that product and is left
    /// alone, so nothing that was saved under the longer name is turned into a variant.
    /// </summary>
    private async Task<ProductLine> SplitSellerColourAsync(Seller seller, ProductLine line, CancellationToken ct)
    {
        if (line.Extras?.Color is not null) return line;
        var words = line.Name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2 || words[^1].Length < 2 || words[^1].Any(char.IsDigit)) return line;
        if ((await SameNameListingsAsync(seller, line.Name, line.UnitType, line.UnitQty, ct)).Count > 0) return line;
        var knownColours = await _db.Products.Where(p => p.SellerId == seller.Id && p.Color != null).Select(p => p.Color!).Distinct().ToListAsync(ct);
        if (!knownColours.Any(colour => colour.Trim().Equals(words[^1], StringComparison.OrdinalIgnoreCase))) return line;
        var extras = line.Extras ?? new ProductExtras(null, null, null, null, null, null, null);
        return line with { Name = string.Join(' ', words[..^1]), Extras = extras with { Color = words[^1] } };
    }

    private async Task<List<Product>> SameNameListingsAsync(Seller seller, string name, string unitType, decimal unitQty, CancellationToken ct)
    {
        // Compared on ListingNameKey, not the raw text: "2 PIECE - PRINTED SUIT" and "2 Piece Printed Suit" are the same listing.
        var key = ListingNameKey(name);
        return (await _db.Products.Where(p => p.SellerId == seller.Id).ToListAsync(ct))
            .Where(p => ListingNameKey(p.Name) == key && p.UnitType == unitType && p.UnitQty == unitQty).ToList();
    }

    /// <summary>Lower case, dashes and extra spaces ignored, so a dash typed in one message does not make a second product.</summary>
    internal static string ListingNameKey(string name) =>
        string.Join(' ', name.ToLowerInvariant().Replace('-', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Asked when a name has several variants and the line says which one it means by neither colour nor size.</summary>
    private Task ReplyVariantChoiceAsync(Seller seller, string name, List<Product> variants, CancellationToken ct) =>
        ReplyAsync(seller, MessageTemplates.Get("variants.001", name, string.Join(", ", variants.Select(Formatters.ProductMatchLabel)),
            Formatters.ProductMatchLabel(variants[0])), ct);

    /// <summary>Cost, stock and attributes the seller wrote after the price; only what was written is changed.</summary>
    private static void ApplyProductExtras(Product product, ProductExtras? extras)
    {
        if (extras is null) return;
        if (extras.Cost is { } cost) product.CostPrice = cost;
        if (extras.Stock is { } stock) product.StockQty = stock;
        if (extras.Category is not null) product.Category = extras.Category;
        if (extras.Size is not null) product.Size = extras.Size;
        if (extras.Color is not null) product.Color = extras.Color;
        if (extras.PriceA is { } priceA) product.PriceA = priceA;
        if (extras.PriceB is { } priceB) product.PriceB = priceB;
        if (extras.PriceC is { } priceC) product.PriceC = priceC;
        if (extras.Sku is not null) product.Barcode = extras.Sku;   // "sku ..." typed by the seller is the barcode they use
        if (extras.Attributes is { Count: > 0 } added)
        {
            // Typed details (expiry, batch, model, ...) go to their own columns; the rest stay as details.
            var details = added.Where(a => !ProductTypedDetails.TrySet(product, a.Key, a.Value)).ToList();
            if (details.Count > 0)
            {
                var merged = ProductAttributes(product);
                foreach (var (name, value) in details) merged[name] = value;
                product.AttributesJson = System.Text.Json.JsonSerializer.Serialize(merged);
            }
        }
    }

    private static Dictionary<string, string> ProductAttributes(Product product)
    {
        try
        {
            return string.IsNullOrWhiteSpace(product.AttributesJson)
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(product.AttributesJson) ?? new(), StringComparer.OrdinalIgnoreCase);
        }
        catch (System.Text.Json.JsonException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>" (cost Rs.300, stock 10, fabric: cotton)" for the seller's confirmation; color/size are already in the product label. Seller-only text.</summary>
    /// <summary>The price (with the other details) and the stock of a saved product, one row each.</summary>
    private static string SavedProductRows(Product product)
    {
        var price = Formatters.Money(product.Price) + ProductDetailsText(product, withStock: false);
        // Both rows are one template: two single-row templates joined would translate only the first label.
        return product.StockQty is { } count
            ? MessageTemplates.Get("product.saved.rows", price, ProductPack.Of(product)?.StockText(count) ?? count.ToString())
            : MessageTemplates.Get("product.row.price", price);
    }

    private static string ProductDetailsText(Product product, bool withStock = true)
    {
        var parts = new List<string>();
        if (product.CostPrice is { } cost) parts.Add($"cost {Formatters.Money(cost)}");
        if (product.RegularPrice is { } regular && regular > product.Price) parts.Add($"regular price {Formatters.Money(regular)}");
        if (!string.IsNullOrWhiteSpace(product.AgeGroup)) parts.Add($"age group: {product.AgeGroup}");
        if (!string.IsNullOrWhiteSpace(product.SizeChart)) parts.Add($"size chart: {product.SizeChart}");
        var pack = ProductPack.Of(product);
        if (withStock && product.StockQty is { } stock) parts.Add($"stock {pack?.StockText(stock) ?? stock.ToString()}");
        if (pack is not null) parts.Add(pack.Describe());
        if (!string.IsNullOrWhiteSpace(product.Category)) parts.Add($"category: {product.Category}");
        if (product.PriceA is { } levelA) parts.Add($"price A {Formatters.Money(levelA)}");
        if (product.PriceB is { } levelB) parts.Add($"price B {Formatters.Money(levelB)}");
        if (product.PriceC is { } levelC) parts.Add($"price C {Formatters.Money(levelC)}");
        parts.AddRange(ProductAttributes(product).Where(a => !ProductPack.IsPackKey(a.Key)).Select(a => $"{a.Key}: {a.Value}"));
        return parts.Count == 0 ? "" : $" ({string.Join(", ", parts)})";
    }

    private async Task HandleDeleteProductAsync(Seller seller, string name, CancellationToken ct)
    {
        var (product, variants) = await FindProductMatchAsync(seller, name, ct);
        if (product is null && variants.Count > 1) { await ReplyVariantChoiceAsync(seller, name, variants, ct); return; }
        if (product is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.022", name), ct);
            return;
        }

        await RemoveProductAsync(seller, product, ct);
    }

    private async Task RemoveProductAsync(Seller seller, Product product, CancellationToken ct)
    {
        product.IsActive = false; // soft delete: old orders keep pointing at it
        await ReplyAsync(seller, MessageTemplates.Get("commands.023", Formatters.ProductLabel(product)), ct);
    }

    /// <summary>
    /// The product a command's name means. A name shared by several variants (and naming none) gives no product and the variants to choose from:
    /// a price or stock change must never land on the first one by accident.
    /// </summary>
    private async Task<(Product? Product, List<Product> Variants)> FindProductMatchAsync(Seller seller, string name, CancellationToken ct)
    {
        var products = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).ToListAsync(ct);
        var wanted = name.Trim().ToLower();
        var variants = ProductVariants.VariantsOf(products, name);
        if (variants.Count > 1) return (null, variants);
        // A design code or SKU ("1203", "KRT-001") names its product only when exactly one product has it.
        var coded = products.Where(p => HasProductCode(p, wanted)).ToList();
        var product = products.FirstOrDefault(p => Formatters.ProductLabel(p).ToLower() == wanted)
               ?? products.FirstOrDefault(p => p.Name.ToLower() == wanted)
               ?? ProductVariants.Find(products, name)
               ?? (coded.Count == 1 ? coded[0] : null)
               // "Atta 10kg", "Cooking Oil 1L": the listing named with its pack, however the pack is written.
               ?? (products.Where(p => ProductVariants.MatchKey(Formatters.ProductLabel(p)) == ProductVariants.MatchKey(name)).ToList() is [var packed] ? packed : null);
        if (product is null && _features?.SemanticMatching == true) return await SemanticProductMatchAsync(seller, name, products, ct);
        return (product, new List<Product>());
    }

    private static readonly System.Text.RegularExpressions.Regex TierSpec =
        new(@"(\d+(?:\.\d+)?)\s*([a-z]*)\s*[=:]\s*(?:rs\.?\s*)?(\d+(?:\.\d+)?)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Screen 7c-4: "Dakao Kaju - price tiers: 1kg=320, 10kg=300, 25kg=280".</summary>
    private async Task HandlePriceTiersAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var matches = TierSpec.Matches(cmd.Text2!);
        var tiers = matches.Select(m => (Min: decimal.Parse(m.Groups[1].Value), Unit: CommandParser.NormalizeUnit(m.Groups[2].Value), Price: decimal.Parse(m.Groups[3].Value)))
            .OrderBy(t => t.Min).ToList();
        if (tiers.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.024"), ct);
            return;
        }

        var unit = tiers.Select(t => t.Unit).FirstOrDefault(u => u is not null) ?? "piece";
        var (product, variants) = await FindProductMatchAsync(seller, cmd.Text!, ct);
        if (product is null && variants.Count > 1) { await ReplyVariantChoiceAsync(seller, cmd.Text!, variants, ct); return; }
        if (product is null)
        {
            product = new Product { SellerId = seller.Id, Name = cmd.Text!, Price = tiers[0].Price, UnitType = unit, UnitQty = 1 };
            _db.Products.Add(product);
        }
        else
        {
            product.UnitType = unit;
            product.UnitQty = 1;
            product.Price = tiers[0].Price;
        }
        await _db.SaveChangesAsync(ct);

        _db.PriceTiers.RemoveRange(await _db.PriceTiers.Where(t => t.ProductId == product.Id).ToListAsync(ct));
        foreach (var t in tiers) _db.PriceTiers.Add(new PriceTier { ProductId = product.Id, MinQty = t.Min, PricePerUnit = t.Price });

        var u = Formatters.UnitShort(unit).Trim();
        var lines = tiers.Select((t, i) => i + 1 < tiers.Count
            ? $"{Formatters.Quantity(t.Min)}-{Formatters.Quantity(tiers[i + 1].Min - 1)} {u}: {Formatters.Money(t.Price)}/{u}"
            : $"{Formatters.Quantity(t.Min)}+ {u}: {Formatters.Money(t.Price)}/{u}");
        await ReplyAsync(seller, MessageTemplates.Get("commands.025", product.Name, string.Join("\n", lines)), ct);
    }

    private async Task HandleEditProductAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var (product, variants) = await FindProductMatchAsync(seller, cmd.Text!, ct);
        if (product is null && variants.Count > 1) { await ReplyVariantChoiceAsync(seller, cmd.Text!, variants, ct); return; }
        if (product is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.026", cmd.Text), ct);
            return;
        }
        await ChangeProductPriceAsync(seller, product, cmd.Amount!.Value, ct);
    }

    private async Task ChangeProductPriceAsync(Seller seller, Product product, decimal newPrice, CancellationToken ct)
    {
        var oldPrice = product.Price;
        product.Price = newPrice;
        _db.ActionLogs.Add(new ActionLog
        {
            SellerId = seller.Id,
            ActionType = ActionType.ProductPriceChanged,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { ProductId = product.Id, OldPrice = oldPrice })
        });

        await ReplyAsync(seller, MessageTemplates.Get("commands.027", product.Name, Formatters.Money(oldPrice), Formatters.Money(product.Price)), ct);
    }

    private async Task HandleMarkStatusAsync(Seller seller, ConversationSession session, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        // "mark #12 ..." (the bot's buttons) is the order id itself; "mark 2 ..." may be a position in the last list.
        var (orderId, fromList) = cmd.Text2 == "id" ? (cmd.Number!.Value, false) : ResolveListNumber(ctx, cmd.Number!.Value);
        var order = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.SellerId == seller.Id && o.Id == orderId, ct);
        if (order is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.028", cmd.Number), ct);
            return;
        }

        if (cmd.Text == "paid")
        {
            await MarkOrderPaidAsync(seller, order, ct);
        }
        else if (cmd.Text is "shipped" or "pending" && order.Status == OrderStatus.Delivered && order.PaymentStatus == PaymentStatus.Paid)
        {
            // A delivered and paid order moving back is rarely meant: ask first (the answer is read in ConversationEngine.IntentClash.cs).
            ctx.StatusRegression = $"{order.Id}:{cmd.Text}";
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
                MessageTemplates.Get("status.regress.ask", order.Id, Formatters.Status(OrderStatus.Delivered), Formatters.Status(cmd.Text == "shipped" ? OrderStatus.Shipped : OrderStatus.Pending)),
                new[] { RegressYesTap, RegressNoTap }, ct);
        }
        else
        {
            await ApplyStatusChangeAsync(seller, session, ctx, order, cmd.Text!, ct);
            // The next step as a tap: shipped -> delivered; delivered and not paid yet -> paid.
            // On the way: delivered, or came back. Delivered: paid (if not yet), or came back.
            if (order.Status == OrderStatus.Shipped) SuggestNext($"mark #{order.Id} delivered", $"mark #{order.Id} returned");
            // Just shipped without a tracking number: the next "TCS 1234567890" is its courier and number.
            if (order.Status == OrderStatus.Shipped && string.IsNullOrEmpty(order.TrackingNumber)) ctx.TapJob = "tracking";
            else if (order.Status == OrderStatus.Delivered && order.PaymentStatus != PaymentStatus.Paid) SuggestNext($"mark #{order.Id} paid", $"mark #{order.Id} returned");
            else if (order.Status == OrderStatus.Delivered) SuggestNext($"mark #{order.Id} returned", "orders today");
        }

        if (fromList)
            await ReplyAsync(seller, MessageTemplates.Get("commands.029", cmd.Number, order.Id), ct);
    }

    private async Task ApplyStatusChangeAsync(Seller seller, ConversationSession session, SessionContextData ctx, Order order, string statusKeyword, CancellationToken ct)
    {
        var previousStatus = order.Status;
        // "wahi order" after a status change points to this order (the seller just talked about it).
        RememberOrder(ctx, order.Id);
        var newStatus = statusKeyword switch
        {
            "shipped" => OrderStatus.Shipped,
            "delivered" => OrderStatus.Delivered,
            "pending" => OrderStatus.Pending,
            "returned" => OrderStatus.Returned,
            _ => order.Status
        };

        // Only something that left the shop can come back; a pending order is cancelled instead.
        if (newStatus == OrderStatus.Returned && previousStatus is not (OrderStatus.Shipped or OrderStatus.Delivered))
        {
            await ReplyAsync(seller, previousStatus == OrderStatus.Returned
                ? MessageTemplates.Get("commands.036", order.Id)
                : MessageTemplates.Get("commands.037", order.Id, Formatters.Status(previousStatus), order.Id), ct);
            return;
        }

        // Same status again: nothing to change (it would also restamp ShippedAt / DeliveredAt and log a no-op).
        if (newStatus == previousStatus)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.058", order.Id, Formatters.Status(previousStatus)), ct);
            return;
        }

        var stockBefore = StockFootprint(order);
        order.Status = newStatus;
        await ApplyStockChangeAsync(seller, stockBefore, StockFootprint(order), ct);
        // A status sent while the phone was offline is dated when it was sent.
        var changedAt = RecordTimeUtc();
        order.ShippedAt = newStatus == OrderStatus.Shipped ? changedAt : order.ShippedAt;
        order.DeliveredAt = newStatus == OrderStatus.Delivered ? changedAt : order.DeliveredAt;
        order.ReturnedAt = newStatus == OrderStatus.Returned ? changedAt : order.ReturnedAt;

        _db.ActionLogs.Add(new ActionLog
        {
            SellerId = seller.Id,
            ActionType = ActionType.OrderStatusChanged,
            OrderId = order.Id,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { PreviousStatus = previousStatus.ToString() })
        });

        var reply = MessageTemplates.Get("commands.045", order.Id, order.Customer?.Name, Formatters.ItemsSummary(order), Formatters.Status(newStatus));
        if (newStatus == OrderStatus.Returned)
            reply += MessageTemplates.Get(order.PaymentStatus == PaymentStatus.Paid ? "commands.status.returned.paid" : "commands.status.returned");
        if (newStatus == OrderStatus.Shipped && string.IsNullOrEmpty(order.TrackingNumber))
            reply += MessageTemplates.Get("commands.status.tracking");
        if (newStatus == OrderStatus.Shipped && !IsCutCommandText($"label {order.Id}"))
            reply += MessageTemplates.Get("commands.status.label", order.Id);

        var askCodCollected = newStatus == OrderStatus.Delivered && order.PaymentMethod == OrderPaymentMethod.Cod && order.PaymentStatus == PaymentStatus.Unpaid;
        if (askCodCollected)
        {
            reply += MessageTemplates.Get("commands.status.cod");
            ctx.CodCollectedOrderId = order.Id;
            SetState(session, ConversationState.AwaitingCodCollectedConfirmation);
        }

        if (askCodCollected) await AskYesNoAsync(seller, reply, ct);
        else await ReplyAsync(seller, reply, ct);
    }

    private async Task MarkOrderPaidAsync(Seller seller, Order order, CancellationToken ct)
    {
        MarkFullyPaid(seller, order);
        await ReplyAsync(seller, MessageTemplates.Get("commands.030", order.Id), ct);
    }

    /// <summary>Marks the order fully paid (undoable) and returns what was still owed, i.e. what was just collected.</summary>
    private decimal MarkFullyPaid(Seller seller, Order order)
    {
        var collected = OrderMoney.Balance(order);
        LogPaymentChange(seller, order);
        order.PaymentStatus = PaymentStatus.Paid;
        order.PaidAt = RecordTimeUtc();
        order.AmountPaid = order.Total;
        return collected;
    }

    /// <summary>Call before changing payment fields: undo restores the status and the amount paid so far.</summary>
    private void LogPaymentChange(Seller seller, Order order) =>
        _db.ActionLogs.Add(new ActionLog
        {
            SellerId = seller.Id,
            ActionType = ActionType.OrderStatusChanged,
            OrderId = order.Id,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { PreviousPaymentStatus = order.PaymentStatus.ToString(), PreviousAmountPaid = order.AmountPaid })
        });

    private async Task HandleUnpaidOrdersAsync(Seller seller, SessionContextData ctx, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && o.PaymentStatus == PaymentStatus.Unpaid && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .OrderBy(o => o.CreatedAt)
            .ToListAsync(ct);

        if (orders.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.031"), ct);
            return;
        }

        // Who owes what, buyer by buyer (largest first), before the order-by-order list.
        var byBuyer = orders.GroupBy(o => o.Customer?.Name ?? "Customer")
            .Select(g => (Name: g.Key, Owed: g.Sum(OrderMoney.Balance), Count: g.Count())).OrderByDescending(x => x.Owed).ToList();
        await ReplyAsync(seller, MessageTemplates.Get("unpaid.bycustomer",
            string.Join("\n", byBuyer.Take(8).Select(b => $"• {b.Name}: {Formatters.Money(b.Owed)} ({b.Count} order)")), byBuyer[0].Name), ct);

        ctx.LastListOrderIds = orders.Select(o => o.Id).ToList();
        var paging = OrderPageFor(ctx, CommandKind.UnpaidOrders, null, orders.Count);
        var lines = orders.Skip(paging.Skip).Take(paging.Take)
            .Select((o, i) => Formatters.OrderLine(paging.Skip + i + 1, o, seller.TimeZoneId ?? SellerClock.DefaultTimeZoneId) + (o.AmountPaid > 0 ? $", baqi {Formatters.Money(OrderMoney.Balance(o))}" : ", unpaid"));
        await ReplyOrderPageAsync(seller,
            MessageTemplates.Get(IsCutCommandText("payment link 1") ? "commands.unpaid.nolink" : "commands.032", orders.Count, string.Join("\n", lines), Formatters.Money(orders.Sum(OrderMoney.Balance))), paging, ct);
        // Each order on this page as a tap that marks it paid.
        var paidPage = orders.Skip(paging.Skip).Take(paging.Take).ToList();
        ctx.PaidPickOrderIds = paidPage.Take(PickerUnpaid).Select(o => o.Id).ToList();
        ctx.PaidPickFirstNumber = paging.Skip + 1;
        await SendMarkPaidPickerAsync(seller, paidPage, paging.Skip + 1, ct);
        // Heard after a voice note: how much is owed in all, and who owes the most.
        var topDebtor = orders.GroupBy(o => o.Customer?.Name ?? "Customer")
            .Select(g => (Name: g.Key, Owed: g.Sum(OrderMoney.Balance))).OrderByDescending(x => x.Owed).First();
        SpeakInstead(MessageTemplates.Get("spoken.unpaid", orders.Count, Formatters.Money(orders.Sum(OrderMoney.Balance)), topDebtor.Name, Formatters.Money(topDebtor.Owed)));
    }
}
