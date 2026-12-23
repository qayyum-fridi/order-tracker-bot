using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Time;

namespace OrderTrackerBot.Application.Conversation;

public enum CommandKind
{
    Start,
    Greeting,
    Help,
    Menu,
    OrdersToday,
    OrderPage,
    PendingOrders,
    TodaysSummary,
    Profit,
    Margin,
    CategorySales,
    // "Shirts category banao" / "category banao Winter 26 > Sukoon": creates the category (see HandleCreateCategoryAsync). Text = the name as typed.
    CategoryCreate,
    Insight,
    Catalog,
    CatalogFilter,
    AddProduct,
    AddProductsBulk,
    ShareCatalog,
    MenuCategory,
    CustomerList,
    CustomerDetail,
    CustomerSearch,
    // "search order Sara" / "find order 12" / "order search Frock": orders by number, customer, product or design code. Text = the words searched for.
    OrderSearch,
    DetailedForm,
    HowTo,
    EditProduct,
    MarkStatus,
    MarkAllPendingShipped,
    MarkAllTodayDelivered,
    CancelOrder,
    Undo,
    UndoNote,
    PaymentLink,
    AddPaymentMethod,
    UnpaidOrders,
    CodPending,
    AddTracking,
    TrackingLookup,
    CustomerOrderLookup,
    FuzzyStatusUpdate,
    CreateDiscount,
    DiscountList,
    CreateLoyalty,
    LoyalCustomers,
    TrendingProducts,
    SlowMovers,
    Feedback,
    SupportContact,
    CustomerFeedbackList,
    ResetAccount,
    Broadcast,
    DeleteProduct,
    PriceTiers,
    DeleteCustomer,
    RestoreCustomer,
    MoreCustomers,
    CampaignStatus,
    WeeklySummary,
    UpdateBusinessInfo,
    Subscribe,
    SupportQueries,
    ResolveSupportQuery,
    ReplySupportQuery,
    ForwardedQuery,
    ConnectInstagram,
    DisconnectInstagram,
    CommentLeads,
    LeadAction,
    ProductReport,
    Receipt,
    BrandingHelp,
    Export,
    Shortcuts,
    DeliveryCharge,
    EditOrder,
    OrderDetail,
    StatusPicker,
    Stock,
    Expense,
    ExpenseList,
    LossList,
    WageList,
    StaffAdd,
    StaffList,
    StaffRemove,
    PhotoImport,
    PhotoKind,
    BuyerEnquiry,
    EnquiryReport,
    ExpenseEdit,
    ExpenseDelete,
    MonthlyNet,
    Loss,
    Wage,
    CustomerUpdate,
    SizeExchange,
    CustomerAdd,
    CustomFieldAdd,
    CustomFieldRemove,
    CustomFieldList,
    CustomFieldSet,
    CustomFieldOption,
    CustomFieldOptionRemove,
    CustomFieldVisibility,
    CustomFieldPickLast,
    OrderPayment,
    OrderDeliveryCharge,
    OrderCourierFee,
    SupplierSet,
    TaxSettings,
    OrderTaxWithheld,
    RemoveBranding,
    DiscountPerformance,
    NewOrderHelp,
    Guide,
    ReportMenu,
    Version,
    CommandList,
    /// <summary>"setup status" / "is setup complete": whether the seller's setup is finished, and the shop it was set for.</summary>
    SetupStatus,
    /// <summary>"count customers" / "count products" / "count wages" / "count orders" / "count expenses": how many, from the seller's own rows.</summary>
    Count,
    /// <summary>"limits" / "hadood": what the bot accepts (voice note length, pictures and messages per hour).</summary>
    Limits,
    /// <summary>"rozana" / "roz ka kaam": the daily jobs as taps (new order, today's account, expense, wages, stock, menu).</summary>
    DailyJobs,
    DataEntryHelp,
    ClientLogin,
    ClientLogout,
    SetupCheck,
    Industry,
    GuideLater,
    ChangeLanguage,
    BusinessSetup,
    PaymentMethodPrompt,
    ImportCatalogSheet,
    ImportHelp,
    ImportTemplate,
    ReceiptSettings,
    ReceiptDesign,
    ReceiptSize,
    ReceiptFooter,
    ReceiptHeader,
    ReceiptContact,
    OrderNote,
    SetEmail,
    EmailReceipt,
    EmailExport,
    EmailSummary,
    PrinterHelp,
    ShippingLabel,
    BusinessLabel,
    LabelSize,
    Scan,
    BarcodeSet,
    CashDrawer,
    CashMovement,
    Payout,
    WalkInSale,
    OrderForCustomer,
    /// <summary>"naya customer": an order for a buyer not saved yet; the next message is the name (and phone / address), then products to tap.</summary>
    NewCustomerOrder,
    /// <summary>"Hina ka paisa aa gaya": Text = the buyer; her unpaid orders are listed, each a tap that marks it paid (nothing is marked by the sentence alone).</summary>
    CustomerPaid,
    /// <summary>"Hina ne 1000 diye": Text = the buyer, Amount = the money; recorded on her open order after YES.</summary>
    CustomerPartPayment,
    /// <summary>"shipped orders" / "deliver ho gaye?": orders on the way, each a tap that marks it delivered.</summary>
    ShippedOrders,
    /// <summary>"kiraya har mahine 15000": an expense written once and added by itself on the 1st of every month. Text = note, Amount; Text2 = "off" to stop.</summary>
    RecurringExpense,
    /// <summary>"price badlein": products as taps; a tap asks only the new price.</summary>
    PricePicker,
    /// <summary>"hisaab time 10": the hour (Pakistan time) of the automatic daily close. Number = the hour as typed.</summary>
    DailyCloseTime,
    /// <summary>A short reply chosen by the parser: Text is the message template key to send (buyer messages, undo, invalid phone).</summary>
    Notice,
    /// <summary>"return Shirt 1 [cash|bank|none]" at the counter: a buyer brings goods back with no order (ConversationEngine.CounterReturn.cs).</summary>
    CounterReturn
}

/// <summary>What to export: any of "orders", "customers", "catalog", "discounts" (empty = ask), and an optional orders period (today/yesterday/7d/30d/lastmonth).</summary>
public sealed record ExportRequest(IReadOnlyList<string> Datasets, string? Period);

/// <summary>One change inside "edit order" mode. Kind: done | qty | price | remove | add | phone | address | name | delivery | payment.</summary>
public sealed record OrderEditInstruction(string Kind, int? Item = null, int? Quantity = null, decimal? Amount = null, string? Text = null);

/// <summary>A catalog line: "Lawn Suit - 3500" or "Sugar 5 kg - 500" (unit type + pack size split off the name).</summary>
public sealed record ProductLine(string Name, decimal Price, string UnitType, decimal UnitQty, ProductExtras? Extras = null);

/// <summary>Extra facts written after the price: "Polo Shirt - 500, cost 300, stock 10, color white, fabric: cotton".</summary>
public sealed record ProductExtras(decimal? Cost, int? Stock, string? Category, string? Size, string? Color, string? Sku,
    IReadOnlyDictionary<string, string>? Attributes, decimal? PriceA = null, decimal? PriceB = null, decimal? PriceC = null,
    IReadOnlyList<string>? ColorList = null, IReadOnlyList<string>? SizeList = null);

/// <summary>
/// A deterministic command: fixed/near-fixed syntax that is answered by a plain DB
/// lookup or update, never an LLM call (the "no typing dots" screens in the UX spec).
/// Free-form text that matches nothing here falls through to the AI order-extraction path.
/// </summary>
public sealed class ParsedCommand
{
    public required CommandKind Kind { get; init; }
    public string? Text { get; init; }
    public string? Text2 { get; init; }
    public int? Number { get; init; }
    public decimal? Amount { get; init; }
    public ProductLine? Product { get; init; }
    public ExportRequest? Export { get; init; }
    public string? Text3 { get; init; }
    public string? Text4 { get; init; }
}

public static class CommandParser
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly Regex Start = new(@"^start$", Opts);
    private static readonly Regex Greeting = new(@"^(hi|hello|hey|salam|assalam[u]?\s*alaikum|asalam[u]?\s*alaikum)$", Opts);
    private static readonly Regex Help = new(@"^(help|مدد|what\s+can\s+i\s+do|how\s+to\s+use|madad\s+chahiye)$", Opts);
    private static readonly Regex Guide = new(@"^(guide|gaid|guide\s+dekhein|guide\s+dekhna|poora\s+guide|گائیڈ|گائڈ|گائیڈ\s+دیکھیں)$", Opts);
    // "industry" / "business type clothing" / "dukaan ki qism grocery": pick the kind of shop (examples, tips); Text = what was written (null = show the choices).
    private static readonly Regex IndustryCmd = new(@"^(?:industry|business\s+type|shop\s+type|dukaan\s+(?:ki\s+)?(?:qism|type)|کاروبار\s+کی\s+قسم)(?:\s*[:=]?\s+(?<v>.+))?$", Opts);
    private static readonly Regex SetupCheckCmd = new(@"^(?:data\s+check|setup\s+check|data\s+checklist|checklist|setup\s+status|data\s+theek\s*hai|ڈیٹا\s*چیک|چیک\s*لسٹ)$", Opts);
    private static readonly Regex LimitsCmd = new(@"^(?:limits?|hadood|hadd|meri\s+limits?|kitni\s+limits?|حد|حدود)$", Opts);
    private static readonly Regex DailyJobsCmd = new(@"^(?:rozana|roz\s+ka\s+kaam|rozana\s+kaam|daily\s+(?:jobs?|work)|روزانہ|روز\s+کا\s+کام)$", Opts);
    /// <summary>"commands", "command list", "basic commands", "commands dikhao", "cheat sheet", "kya commands hain": the typed-command cheat sheet.</summary>
    private static readonly Regex CommandListCmd = new(@"^(?:(?:basic|all|sab|saari|mere|bot)\s+)?commands?(?:\s+(?:list|dikhao|dikhayen|dikhaiye|batao|bataen|dekhein|dekhna|chahiye))?$|^(?:list\s+of|show)\s+commands?$|^cheat\s*sheet$|^(?:kya|kaun\s+(?:se|si))\s+commands?(?:\s+hain)?$|^کمانڈز?(?:\s+(?:لسٹ|فہرست|دکھائیں))?$", Opts);
    private static readonly Regex VersionCmd =new(@"^(?:bot\s+)?(?:version|build|ورژن)$", Opts);
    // The typed command only. Other ways of asking ("is setup complete") are placed by the intent catalog (DB keywords, then the AI router).
    private static readonly Regex SetupStatusCmd = new(@"^setup\s+complete$", Opts);
    private static readonly Regex CountCmd = new(@"^count\s+(?<what>customers|products|wages|orders|expenses)$", Opts);
    // "data help" / "how to add" / "kaise dalein": the formats and the typed commands for every kind of data.
    private static readonly Regex DataEntryHelpCmd = new(@"^(?:data\s+(?:entry|help)|entry\s+help|how\s+to\s+add|kaise\s+(?:dalein|daalein)|ڈیٹا\s+کیسے\s+(?:ڈالیں|ڈالوں)|ڈیٹا\s+کا\s+طریقہ)$", Opts);
    private static readonly Regex ClientLoginCmd = new(@"^(?:dashboard\s+)?(?:login|log\s+in|لاگ\s*ان)$", Opts);
    private static readonly Regex ClientLogoutCmd = new(@"^(?:dashboard\s+)?(?:logout|log\s+out|sign\s*out)(?:\s+all)?$", Opts);
    // "margin last month", "margin 7 days", "profit margin this week": the margin each product made in that period. Text2 = period key.
    private static readonly Regex MarginPeriodCmd = new(@"^(?:margins?|profit\s+margins?)\s+(?<p>.+)$", Opts);
    // Buyer questions. The bot never sees a buyer's chat, so the seller writes a question down ("enquiry Frock blue", "buyer ne pucha Frock"),
    // and "enquiries [period]" / "enquiry report" counts how often each product was asked about next to how many were sold.
    private static readonly Regex EnquiryReportCmd = new(@"^(?:enquiries|enquiry\s+report|inquiries|inquiry\s+report|pooch(?:ain|en)?\s+(?:report|list))(?:\s+(?<p>.+))?$", Opts);
    private static readonly Regex EnquiryLogCmd = new(@"^(?:(?:buyer|customer|gahak|گاہک)\s+(?:ne\s+)?)?(?:enquiry|inquiry|pooch(?:a|ha|hi)?|puchh?a|پوچھا)\s*[:\-]?\s+(?<t>.{2,200})$", Opts);

    private static readonly Regex MarginCmd = new(@"^(?:margins?|margin\s+(?:list|report)|profit\s+margins?|discount\s+(?:room|limit)|munafa\s+per\s+product)$", Opts);
    // "Shirts category banao", "Winter 26 > Sukoon category banao", "category banao Shirts", "category add Winter 26 > Sukoon".
    // The name is kept as typed; the engine splits "Parent > Child" (or "Parent / Child") and refuses an empty or too long name.
    private static readonly Regex CategoryCreateCmd = new(@"^(?:(?<c>.+?)\s+(?:categor(?:y|ies)|qism|kism)\s+(?:banao|bana\s+do|banaen|banayein|create|add|karo|kar\s+do)|(?:categor(?:y|ies)|qism|kism)\s+(?:banao|bana\s+do|create|add)\s+(?<c2>.+?))$", Opts);
    private static readonly Regex CategorySalesCmd = new(@"^(?:category[\s-]*wise\s+(?:sales?|report)|sales?\s+by\s+category|category\s+(?:sales?|report)|category\s+ki\s+sale|categories\s+sales?)(?:\s+(?<p>.+))?$", Opts);
    // "language urdu", "change language to english", "urdu mein karo", "اردو ma tabdeel karo": the seller names the language, so the bot switches without the picker.
    private const string LanguageWord = @"urdu|اردو|english|انگریزی|roman\s*urdu|roman";
    private static readonly Regex LanguageSetCommand = new(@"^(?:language|change\s+language|zabaan|zaban|زبان)\s+(?:to\s+|ko\s+)?(?<lang>" + LanguageWord + @")$", Opts);
    private static readonly Regex LanguageNamed = new(@"(?<lang>" + LanguageWord + @")", Opts);
    private static readonly Regex LanguageChangeWord = new(@"tabdeel|tabdil|badal|badlo|badlein|change|switch|karo|kar\s*do|kar\s*dein|kardo|kardiya|kar\s*diya|تبدیل|بدل|کردیا|کردو|کریں", Opts);

    private static ParsedCommand? TryParseLanguageSet(string message)
    {
        var match = LanguageSetCommand.Match(message);
        if (!match.Success && message.Length <= 40 && message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 6
            && LanguageChangeWord.IsMatch(message))
            match = LanguageNamed.Match(message);
        if (!match.Success) return null;
        var word = match.Groups["lang"].Value.ToLowerInvariant().Replace(" ", "");
        // Targets are the words Lang.Resolve understands.
        var target = word switch
        {
            "urdu" or "اردو" => "اردو",
            "english" or "انگریزی" => "english",
            _ => "roman urdu",
        };
        return new ParsedCommand { Kind = CommandKind.ChangeLanguage, Text = target };
    }

    // "reports" alone: the report list as taps (ConversationEngine.ReportMenu.cs).
    private static readonly Regex ReportMenuCmd = new(@"^(?:reports|reports\s+menu|report\s+menu|رپورٹس)$", Opts);
    private static readonly Regex GuideLater = new(@"^baad\s+mein$", Opts);
    private static readonly Regex ChangeLanguage = new(@"^(change\s+language|language(\s+(badlein|badlo|change))?|zabaa?n\s+(badlein|badlo)|language\s+badal(na|ein)?|زبان\s+بدلیں)$", Opts);
    private static readonly Regex BusinessSetup = new(@"^(business\s+setup|setup|settings)$", Opts);
    private static readonly Regex PaymentMethodPrompt = new(@"^payment\s+method$", Opts);
    private static readonly Regex LeadingSymbols = new(@"^[\p{So}\p{Cs}\uFE0F\u200D\s]+", RegexOptions.Compiled);
    private static readonly Regex Menu = new(@"^((?:main\s+)?menu|مینو)$", Opts);
    // Report periods: today (default) / "yesterday" / "lastmonth" -> ParsedCommand.Text. Roman Urdu "aaj ke orders",
    // "kal ka summary", "pichle mahine ke orders" and the Urdu-script equivalents are accepted alongside English.
    private const string Of = @"(?:ka|ke|ki|کا|کے|کی)";
    private const string OrdersWord = @"(?:orders?|آرڈرز?)";
    private const string SummaryWord = @"(?:summary|خلاصہ)";
    private const string Today = @"(?:aaj|آج)";
    private const string Yesterday = @"(?:kal|کل)";
    private const string LastMonth = @"(?:(?:pichle|pichhle|pichlay|پچھلے)\s+(?:mahine|mahinay|maheene|mahiny|مہینے))";
    // "kal ke orders" / "kal ke kitne orders the?" / "aaj kitne orders aaye": the period word, optional ka/ke, optional "kitne", the word orders, optional question tail.
    private const string OrdersOfPeriod = @"(?:\s+" + Of + @")?(?:\s+(?:kitne|kitnay|کتنے))?\s+" + OrdersWord + @"(?:\s+(?:the|thay|tha|hain|hai|aaye|aae|hue|تھے|تھا|ہیں|ہے|آئے|ہوئے))*\s*[?؟]?";
    private static readonly Regex OrdersToday = new(@"^(?:orders|orders?\s+today|today\s+orders?|show\s+orders?|today'?s\s+orders?|" + Today + OrdersOfPeriod + @")$", Opts);
    // "orders this week", "orders 7 days", "orders tomorrow", "آرڈرز پچھلے ہفتے": any period the report words understand (checked after the fixed forms).
    private static readonly Regex OrdersWithPeriod = new(@"^(?:orders?|آرڈرز?)\s+(?<p>.+?)\s*[?؟!.]*$", Opts);
    // "products last month" / "best sellers 7 days" / "trending products yesterday": best sellers in any report period.
    private static readonly Regex ProductsWithPeriod = new(@"^(?:(?:top|best)\s+)?(?:products?|sellers?|bestsellers?|trending(?:\s+products?)?|پروڈکٹس?|مصنوعات)\s+(?<p>.+?)\s*[?؟!.]*$", Opts);
    private static readonly Regex OrdersYesterday = new(@"^(?:orders?\s+yesterday|yesterday'?s\s+orders?|" + Yesterday + OrdersOfPeriod + @")$", Opts);
    private static readonly Regex OrdersLastMonth = new(@"^(?:orders?\s+last\s+month|last\s+month'?s?\s+orders?|" + LastMonth + OrdersOfPeriod + @")$", Opts);
    // "orders next", "orders prev", "orders last", "orders page 3", "orders size 25": moves through (or sets the size of) the order list last shown.
    private static readonly Regex OrderPageCmd = new(@"^(?:orders?|order\s+list)\s+(?<a>next|prev|previous|last|page\s+\d{1,4}|size\s+\d{1,3})$", Opts);
    private static readonly Regex PendingOrders = new(@"^(pending\s+orders?|pending|active\s+orders?|پینڈنگ\s+آرڈرز?)$", Opts);
    private static readonly Regex TodaysSummary = new(@"^(?:today'?s\s+summary|today\s+summary|today\s+(?:report|sales)|hisaa?b\s+kitab|aaj\s+ka\s+account|daily\s+(?:account|report|summary|hisaa?b)|hisaa?b|" + Today + @"\s+" + Of + @"\s+" + SummaryWord + @")$", Opts);
    private static readonly Regex YesterdaysSummary = new(@"^(?:yesterday'?s\s+summary|summary\s+yesterday|" + Yesterday + @"\s+" + Of + @"\s+" + SummaryWord + @")$", Opts);
    private static readonly Regex LastMonthSummary = new(@"^(?:last\s+month'?s?\s+summary|summary\s+last\s+month|" + LastMonth + @"\s+" + Of + @"\s+" + SummaryWord + @")$", Opts);
    // "catalog next" / "catalog prev" / "catalog page 3" / "catalog a-z" / "catalog latest" / "catalog reset": page and sort the catalog list. Text = next|prev|az|latest|reset|page:N.
    private static readonly Regex CatalogView = new(
        @"^(?:catalog|catalogue|products)\s+(?:(?<n>next|agla|aage)|(?<p>prev|previous|back|pichla|peeche)|(?<az>a\s*-?\s*z|alphabet\w*|alphabetical|naam\s+ke\s+hisaab\s+se)|(?<l>latest|newest|naya\s+pehle)|(?<r>reset|clear|first|pehla)|(?<last>last|aakhri|akhri)|page\s*(?<pg>\d{1,3}))$", Opts);
    // "page 8" on its own (jump), "catalog size 25" / "page size 25" / "per page 50" (how many products a page), "search chini" / "find chini" / "catalog search chini".
    private static readonly Regex CatalogPageJump = new(@"^(?:go\s+to\s+)?page\s*(?<pg>\d{1,3})$|^(?:last|aakhri)\s+page$", Opts);
    private static readonly Regex CatalogPageSize = new(@"^(?:(?:catalog|list|page|products)\s+size|per\s+page|page\s+per|catalog\s+per\s+page)\s*[:=]?\s*(?<n>\d{1,3})$", Opts);
    // "search customer: Sara", "find order 12": other commands that begin with the same words stay theirs.
    private static readonly Regex SearchOtherThings = new(@"^(?:customers?|orders?|order\s*id|discounts?|expenses?|suppliers?|couriers?|payouts?|queries|query|#?\d+|گاہک|آرڈر)\b", Opts);
    // "find the delayed orders", "find repeat customers": a request about something else, unless it starts with "catalog" / "products".
    private static readonly Regex NotProductSearch = new(@"^(?:the|all)\s|(?<!\p{L})(?:stock|customers?|differences?)(?!\p{L})", Opts);
    // "exchange 12 1 to L" / "size exchange 12 1 to color white": order 12, item 1 switches to that size or colour of the same product.
    private static readonly Regex SizeExchangeCmd = new(@"^(?:size\s+)?exchange\s+#?(?<o>\d+)\s+(?:item\s+|#)?(?<i>\d+)\s+(?:to|ko)\s+(?<v>[^,]{1,40}?)\s*$", Opts);
    private static readonly Regex ProductCodeLookup = new(@"^(?:sku|code|design(?:\s+(?:no|code))?)\s+(?<c>[A-Za-z0-9][A-Za-z0-9\-]{1,39})$", Opts);
    private static readonly Regex CatalogSearch = new(@"^(?:(?:catalog|products)\s+)?(?:search|find|dhoondo|dhundo|talash|ڈھونڈو|تلاش)\s+(?<q>.{2,60})$", Opts);
    private static readonly Regex Catalog = new(@"^(?:catalog|catalogue|products|my\s+products|product\s+list|item\s+list|show\s+products|all\s+products|(?:saare\s+)?products?\s+dikhao|saare\s+products|maal|rate\s+list|price\s+list|کیٹلاگ|(?:show|dikhao|dikhana|dekhao|dekhein|view)\s+(?:my\s+|mera\s+)?catalog|catalog\s+(?:show|list|view|dikhao|dikhana|dekhao|dekhein|dekhna))$", Opts);
    private static readonly Regex ShareCatalog = new(@"^share\s+catalog$", Opts);
    private static readonly Regex MenuCategory = new(@"^menu\s+(orders|reports|catalog|payments|discounts|customers|settings|shop)$", Opts);
    private static readonly Regex CustomerList = new(@"^(customers?\s+list|my\s+customers|customers|(?:show|all|saare)\s+customers)$", Opts);
    // "customers last 7 days" / "pichle hafte ke customers": customers who ordered in a period (the period must parse, else not this command).
    private static readonly Regex CustomersWithPeriod = new(@"^(?:(?:customers?|گاہک)\s+(?<p>.+?)|(?<p>.+?)\s+(?:ke\s+)?(?:customers?|گاہک))\s*[?؟!.]*$", Opts);
    private static readonly Regex CustomerSearch = new(@"^search\s+customers?:\s*(.+)$", Opts);
    // "search customer Sara", "customer search Sara", "find orders 12": the same searches written without the colon. Checked before the catalog search.
    private static readonly Regex CustomerSearchWords = new(@"^(?:(?:search|find|dhoondo|dhundo|talash|ڈھونڈو|تلاش)\s+customers?|customers?\s+(?:search|find|talash))\s*:?\s+(?<q>.{1,60})$", Opts);
    private static readonly Regex OrderSearchWords = new(@"^(?:(?:search|find|dhoondo|dhundo|talash|ڈھونڈو|تلاش)\s+(?:orders?|آرڈر)|(?:orders?|آرڈر)\s+(?:search|find|talash))\s*:?\s+(?<q>.{1,60})$", Opts);
    private static readonly Regex CustomerDetail = new(@"^customer\s+(?!(?:paid|requested|k[aei]|کا|کی|کے)(?!\p{L})|list$|feedback$|(?:edit|update|change|delete|remove|hatao|dikhao|dikhayen|show|view|display|dekho)(?!\p{L}))(.+)$", Opts);
    private static readonly Regex DeleteCustomer = new(@"^(?:delete|remove)\s+customer:?\s*(.+)$", Opts);
    private static readonly Regex RestoreCustomer = new(@"^restore\s+customer:?\s*(.+)$", Opts);
    private static readonly Regex MoreCustomers = new(@"^(more|aur|next)$", Opts);
    private static readonly Regex DeleteProduct = new(@"^(?:delete|remove)\s+product:?\s*(.+)$", Opts);
    private static readonly Regex PriceTiers = new(@"^(.+?)\s*[-–:]\s*(?:price\s+tiers?|bulk\s+pric(?:e|ing)|wholesale)\s*:\s*(.+)$", Opts);
    private static readonly Regex CampaignStatus = new(@"^campaign\s+status$", Opts);
    private static readonly Regex ProductReport = new(@"^(.+?)\s+(?:ka|ki)\s+report$|^report:?\s+(.+)$", Opts);
    // WhatsApp "/" commands (registered via deploy/whatsapp-conversational-components.json) arrive as "/orders" etc. and map to the typed command.
    public static readonly IReadOnlyList<(string Name, string Description, string Text)> SlashCommands = new[]
    {
        ("menu", "Main menu kholein", "menu"),
        ("neworder", "Naya order darj karein", "new order"),
        ("orders", "Aaj ke orders", "orders today"),
        ("pending", "Pending orders", "pending orders"),
        ("unpaid", "Unpaid orders", "unpaid orders"),
        ("summary", "Aaj ka hisaab", "today's summary"),
        ("catalog", "Apna catalog", "catalog"),
        ("customers", "Customers ki list", "customer list"),
        ("receipt", "Order ki PDF receipt", "receipt"),
        ("export", "Excel file (orders, customers...)", "export"),
        ("logo", "Receipt par apna logo/banner", "logo"),
        ("help", "Madad", "help"),
    };

    private static string? ExpandSlashCommand(string message)
    {
        var name = message.TrimStart('/').Split(' ', 2)[0].Trim().ToLowerInvariant();
        foreach (var command in SlashCommands) if (command.Name == name) return command.Text;
        return null;
    }

    // Delivery charge: "delivery 200" / "delivery charges: Rs 250" sets the seller's default (or, while confirming an order, just that
    // order's); "free delivery" = 0; "delivery charge" alone shows it. "order 12 delivery 300" changes a saved order.
    private const string DeliveryWord = @"(?:delivery|deliveri|ڈیلیوری)(?:\s+(?:charges?|fee|fees|kharcha))?";
    // A minus sign is captured as "neg" so a negative charge is refused, never read as a positive one.
    private static readonly Regex DeliveryAmount = new(@"^(?:set\s+)?" + DeliveryWord + @"\s*(?:[:=]|(?<neg>-))?\s*(?:rs\.?\s*)?(?<n>\d{1,6})(?:\s*(?:rs|rupees?|روپے))?$", Opts);
    private static readonly Regex DeliveryFree = new(@"^(?:free\s+delivery|delivery\s+free|no\s+delivery(?:\s+charges?)?|delivery\s+(?:charges?\s+)?(?:nahi|none|off)|فری\s+ڈیلیوری)$", Opts);
    private static readonly Regex DeliveryShow = new(@"^(?:my\s+)?" + DeliveryWord + "$", Opts);
    private static readonly Regex OrderDelivery = new(@"^(?:order|آرڈر)?\s*#?(?<id>\d+)\s+" + DeliveryWord + @"\s*[:=-]?\s*(?:rs\.?\s*)?(?<n>\d{1,6}|free|0)$|^(?:order|آرڈر)\s*#?(?<id>\d+)\s+free\s+delivery$", Opts);

    // Tax setup: "ntn 1234567-8" / "strn 17-00-8888-001-37" / "sales tax 18" / "sales tax off"; with no value they show the current one,
    // "tax" shows all three. Text = ntn|strn|rate|show, Text2 = the value ("off" clears; "set" for a rate), Amount = the rate.
    private static readonly Regex TaxId = new(@"^(?:my\s+)?(?<k>ntn|strn)(?:\s*[:=#-]?\s*(?<v>\d[\d\- ]{5,24}\d|off|remove|none|nahi|hata\s*do))?$", Opts);
    private static readonly Regex SalesTaxRate = new(@"^(?:sales\s+tax|gst|سیلز\s+ٹیکس)(?:\s+rate)?\s*[:=-]?\s*(?:(?<n>\d{1,2}(?:\.\d{1,2})?)\s*%?|(?<off>off|none|nahi|remove|hata\s*do))?$", Opts);
    private static readonly Regex TaxShow = new(@"^(?:my\s+)?(?:taxes|tax(?:\s+(?:settings?|setup|info))?)$", Opts);
    // Income tax a courier / payment gateway held back from a payout: "order 12 withheld 120" / "12 wht 120" / "order 12 tax withheld 0".
    // "courier fee 12 250" / "courier bill order 12 250" / "order 12 courier fee 250" / "12 courier charges 250": what the courier charged the seller (seller-only record).
    private const string CourierWord = @"(?:courier|کوریئر|کورئیر|rider|tcs|leopards)";
    private const string FeeWord = @"(?:fee|fees|bill|charges?|charged|kharcha|kharch|cost|kiraya|فیس|بل)";
    private static readonly Regex OrderCourierFee = new(
        @"^(?:" + CourierWord + @"\s+" + FeeWord + @"\s+(?:order\s+|آرڈر\s+)?#?(?<id>\d+)\s*:?\s*(?:rs\.?\s*)?(?<a>\d+(?:\.\d+)?)|(?:order\s+|آرڈر\s+)?#?(?<id2>\d+)\s+" + CourierWord + @"\s+" + FeeWord + @"\s*:?\s*(?:rs\.?\s*)?(?<a2>\d+(?:\.\d+)?))(?:\s*(?:rs|rupees?|rupay|روپے))?$", Opts);
    // "supplier Lawn Suit Shah Alam" / "supplier Lawn Suit: Shah Alam" / "supplier Shah Alam: Lawn Suit, Frock" / "Lawn Suit ka supplier Shah Alam" / "supplier remove Lawn Suit" / "suppliers" (the report).
    private static readonly Regex SupplierReport = new(@"^(?:suppliers?|supplier\s+(?:list|report|wise|wise\s+report))$", Opts);
    private static readonly Regex SupplierRemove = new(@"^supplier\s+(?:remove|hatao|hata\s+do|clear|delete)\s+(?<p>.+)$", Opts);
    private static readonly Regex SupplierFirst = new(@"^supplier\s+(?!ka\b|ki\b|ke\b|se\b|ko\b|mein\b|main\b|ne\b|wise\b|report\b|list\b|sales\b|profit\b|kaun\b|kon\b|kis\b|which\b|who\b|kya\b|takes?\b|delivers?\b|aata\b|lagta\b)(?<rest>.+)$", Opts);
    private static readonly Regex SupplierSentence = new(@"(?<![\p{L}\p{N}])(?:kitna|kitni|kitne|lagta|lagte|hota|hoti|hote|hai|hain|margin|lead|time|sahab|maal|manga\w*)(?![\p{L}\p{N}])", Opts);
    private static readonly Regex SupplierOf = new(@"^(?<p>.+?)\s+(?:ka|ki|ke)\s+supplier\s+(?!kaun\b|kon\b|kya\b|kaunsa\b|hai\b|hain\b)(?<s>.+)$", Opts);
    private static readonly Regex OrderTaxWithheld = new(@"^(?:order|آرڈر)?\s*#?(?<id>\d+)\s+(?:tax\s+)?(?:withheld|withholding|wht|katauti|kata)\s*:?\s*(?:rs\.?\s*)?(?<a>\d+(?:\.\d+)?)(?:\s*(?:rs|rupees?|روپے))?$", Opts);

    // "Sara ka phone 0300..." / "Sara ka address House 5" / "customer Sara city Lahore" / "customer Sara name Sara Khan".
    // Text = who, Text2 = phone|address|city|name, Text3 = the new value. Questions ("Sara ka phone kya hai") are left alone.
    private const string CustomerField = @"(?<f>phone|number|fone|mobile|e-?mail|address|pata|patta|city|shehar|naam|name|group|price\s*group|فون|نمبر|پتہ|شہر|نام)";
    private static readonly Regex CustomerEmailValue = new(@"^[^\s@,;<>]+@[^\s@,;<>]+\.[^\s@,;<>]{2,}$", Opts);
    private static readonly Regex CustomerUpdateOf = new(@"^(?:customer\s+)?(?<name>[^\d,:]{2,40}?)\s+(?:ka|ki|کا|کی)\s+(?:naya\s+|new\s+)?" + CustomerField + @"\s*(?:ab\s+|hai\s+|:|=|-)?\s*(?<v>.+)$", Opts);
    private static readonly Regex CustomerUpdatePrefix = new(@"^customer\s+(?<name>[^\d,:]{2,40}?)\s+" + CustomerField + @"\s*:?\s*(?<v>.+)$", Opts);
    private static readonly Regex QuestionWords = new(@"^(?:kya|kia|kiya|batao|bata|dikhao|kaun|kahan|\?)|\?$", Opts);

    // "customer add Sara, Model Town, 0300…", "naya client hai Muhammad Ali, address Model Town Lahore, phone baad mein": a buyer saved before any order.
    // Text = name, Text2 = phone, Text3 = address, Text4 = city. Plain rules, no AI: the same words work when the model is not reachable.
    private const string CustomerWord = @"(?:customer|client|gahak|grahak|kharidar|buyer|کسٹمر|کلائنٹ|گاہک|صارف|صارفہ|خریدار)";
    private static readonly Regex CustomerAddPrefix = new(
        @"^(?:" + CustomerWord + @"\s+(?:add|jodo|shamil)|(?:add|new|naya|nayi|naye|نیا|نئی)\s+" + CustomerWord + @"(?![\p{L}\p{N}]))(?:\s+(?:karo|kar\s+do|hai|hain|ye|yeh))?\s*[:\-–,]?\s*(?<rest>.+)$", Opts);
    // The way a seller says it aloud: "mera customer hai jiska naam Bilal hai, ...", "ek naya client aaya hai, uska naam Bilal hai", "میرا کسٹمر ہے جس کا نام محمد علی ہے".
    private static readonly Regex CustomerAddSentencePrefix = new(
        @"^(?:(?:mera|meri|mere|میرا|میری|میرے)\s+(?:(?:paas|پاس)\s+)?)?(?:(?:ek\s+)?(?:naya|nayi|naye|new)\s+|(?:ایک\s+)?(?:نیا|نئی)\s+)?" + CustomerWord + @"(?![\p{L}\p{N}])"
        + @"(?:\s+(?:aaya|aya|hai|hain|آیا|ہے|ہیں))*\s*[,،]?\s*(?:(?:(?:jis|us|is)\s*(?:ka|ki)|(?:جس|اس)\s*(?:کا|کی)|ka|ki|کا|کی)\s+)?(?:naam|name|نام)\b\s*(?:hai\b|ہے)?\s*[:\-–,،]?\s*(?<rest>.+)$", Opts);
    private static readonly Regex CustomerAddLabel = new(
        @"(?<![\p{L}\p{N}])(?<k>address|pata|patta|phone|fone|mobile|number|city|shehar|پتہ|ایڈریس|ایڈرس|فون|موبائل|نمبر|شہر)(?![\p{L}\p{N}])", Opts);
    private static readonly Regex CustomerAddPhoneLike = new(@"^\+?\d[\d\s-]{8,16}\d$", Opts);
    private static readonly Regex CustomerAddInlinePhone = new(@"^(?<name>\D+?)\s+(?<phone>\+?\d[\d\s-]{8,16}\d)(?:\s+(?<after>\D.*))?$", Opts);
    private static readonly Regex CustomerAddNameBlocked = new(@"^(?:order|orders|list|report|search|find|phone|number|address|city|summary|catalog|price|bana\p{L}*|create|make|naya|nayi)\b", Opts);
    private static readonly Regex CustomerAddFillerOnly = new(@"^(?:hai|hain|ہے|ہیں)$", Opts);
    private static readonly Regex CustomerAddNameWord = new(@"^[\p{L}\p{M}.'’-]+$", Opts);
    // "naya customer add karna hai" asks to add one; the words left after the prefix are a verb, not a buyer's name.
    private static readonly Regex CustomerAddVerbWord = new(@"^(?:add|karna|karni|karne|krna|karo|kar|save|delete|hatana|likhna)$", Opts);
    // "naya gahak kaise banate hain" / "customer add kaise karte hain" ask how: those words are neither a new buyer's name nor one to look up.
    private static readonly Regex AsksHow = new(@"(?<![\p{L}\p{N}])(?:kaise|kese|kaisay|kesay|کیسے)(?![\p{L}\p{N}])", Opts);
    // A comma-separated piece that is only spoken filler ("uska", "اس کا"): not an address.
    private static readonly Regex CustomerAddFillerPiece = new(@"^(?:hai|hain|ہے|ہیں|uska|uski|iska|iski|اس\s+کا|اس\s+کی)$", Opts);
    private static readonly char[] CustomerAddSeparators = { ',', '،', ';', '\n', '|' };
    // "Muhammad Ali hai", "ماڈل ٹاؤن لاہور ہے", "address ... uska": spoken filler around a value is not part of it.
    private static readonly Regex CustomerAddTrailingFiller = new(@"\s+(?:hai|hain|ہے|ہیں|uska|uski|iska|iski|اس\s+کا|اس\s+کی)$", Opts);
    private static readonly Regex CustomerAddLeadingFiller = new(@"^(?:hai|hain|ہے|ہیں)\s+", Opts);
    private static readonly char[] CustomerAddEdge = { ',', '،', ':', ';', '=', '-', '–', '—', '.', '!', '۔', ' ' };

    private static string CleanCustomerPart(string text)
    {
        var value = text.Trim().Trim(CustomerAddEdge);
        value = CustomerAddLeadingFiller.Replace(value, "");
        value = CustomerAddTrailingFiller.Replace(value, "");
        return value.Trim().Trim(CustomerAddEdge);
    }

    private static bool ValidCustomerName(string name)
    {
        // "naya client hai" leaves only "hai" as the name: a spoken filler word alone is not a buyer's name.
        if (name.Length is < 2 or > 40 || AsksHow.IsMatch(name) || CustomerAddNameBlocked.IsMatch(name) || CustomerAddFillerOnly.IsMatch(name)) return false;
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length is >= 1 and <= 4 && words.All(w => CustomerAddNameWord.IsMatch(w)) && !words.Any(w => CustomerAddVerbWord.IsMatch(w));
    }

    /// <summary>The comma-separated pieces of a value, cleaned, without empty or filler-only pieces.</summary>
    private static List<string> CustomerParts(string text) =>
        text.Split(CustomerAddSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(CleanCustomerPart).Where(p => p.Length > 0 && !CustomerAddFillerPiece.IsMatch(p)).ToList();

    // "naye customer ka order shamil karein": the thing added is the order.
    private static readonly Regex CustomersOrder = new(@"(?:customer|کسٹمر|گاہک)\s+(?:ka|ki|کا|کی)\s+(?:order|آرڈر)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static ParsedCommand? TryParseCustomerAdd(string message)
    {
        if (CustomersOrder.IsMatch(message)) return null;
        var m = CustomerAddPrefix.Match(message.Trim());
        if (!m.Success) m = CustomerAddSentencePrefix.Match(message.Trim());
        if (!m.Success) return null;
        var rest = m.Groups["rest"].Value.Trim();
        string name;
        string? phone = null, address = null, city = null;

        // A detail with no label: a phone-shaped piece is the phone, the first other piece the address, the next the city.
        void Unlabelled(string part)
        {
            if (CustomerAddPhoneLike.IsMatch(part)) phone ??= part;
            else if (address is null) address = part;
            else city ??= part;
        }

        var labels = CustomerAddLabel.Matches(rest);
        if (labels.Count > 0)
        {
            name = CleanCustomerPart(rest[..labels[0].Index]);
            for (var i = 0; i < labels.Count; i++)
            {
                var end = i + 1 < labels.Count ? labels[i + 1].Index : rest.Length;
                // A label's text runs to the next label, so "نمبر 03211234567، صدر کراچی" carries the address after a comma: split it.
                var pieces = CustomerParts(rest[(labels[i].Index + labels[i].Length)..end]);
                if (pieces.Count == 0) continue;
                switch (labels[i].Groups["k"].Value.ToLowerInvariant())
                {
                    case "phone" or "fone" or "mobile" or "number" or "فون" or "نمبر":
                        // "phone baad mein ..." = no phone yet, and the words after it are not details.
                        if (!CustomerAddPhoneLike.IsMatch(pieces[0])) break;
                        phone ??= pieces[0];
                        foreach (var extra in pieces.Skip(1)) Unlabelled(extra);
                        break;
                    case "city" or "shehar" or "شہر":
                        city ??= pieces[0];
                        foreach (var extra in pieces.Skip(1).Where(p => CustomerAddPhoneLike.IsMatch(p))) phone ??= extra;
                        break;
                    default:
                        // An address may itself hold commas ("House 5, Street 2"): only a phone-shaped piece is taken out of it.
                        foreach (var extra in pieces.Where(p => CustomerAddPhoneLike.IsMatch(p))) phone ??= extra;
                        var place = string.Join(", ", pieces.Where(p => !CustomerAddPhoneLike.IsMatch(p)));
                        if (place.Length > 0) address ??= place;
                        break;
                }
            }
        }
        else
        {
            var parts = rest.Split(CustomerAddSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) return null;
            name = CleanCustomerPart(parts[0]);
            // "customer add Bilal 03001234567 Model Town": no commas, the phone after the name ends it; words after the phone are the address.
            if (CustomerAddInlinePhone.Match(name) is { Success: true } inline)
            {
                name = CleanCustomerPart(inline.Groups["name"].Value);
                phone = inline.Groups["phone"].Value.Trim();
                if (CleanCustomerPart(inline.Groups["after"].Value) is { Length: > 0 } after) Unlabelled(after);
            }
            foreach (var part in parts.Skip(1).Select(CleanCustomerPart).Where(p => p.Length > 0)) Unlabelled(part);
        }

        return ValidCustomerName(name)
            ? new ParsedCommand { Kind = CommandKind.CustomerAdd, Text = name, Text2 = phone, Text3 = address, Text4 = city }
            : null;
    }

    private static readonly Regex NotACustomerName = new(
        @"(?<![\p{L}\p{N}])(?:hai|hain|ہے|ہیں|mera|meri|mere|میرا|میری|میرے|paas|پاس|jis|جس|ek|ایک|naya|nayi|نیا|نئی)(?![\p{L}\p{N}])", Opts);

    private static ParsedCommand? TryParseCustomerUpdate(string message)
    {
        var m = CustomerUpdateOf.Match(message);
        if (!m.Success) m = CustomerUpdatePrefix.Match(message);
        if (!m.Success) return null;
        if (NotACustomerName.IsMatch(m.Groups["name"].Value)) return null;
        var value = m.Groups["v"].Value.Trim();
        if (QuestionWords.IsMatch(value)) return null;
        var fieldWord = Regex.Replace(m.Groups["f"].Value.ToLowerInvariant(), @"\s+", "");
        var field = fieldWord switch
        {
            "phone" or "number" or "fone" or "mobile" or "فون" or "نمبر" => "phone",
            "address" or "pata" or "patta" or "پتہ" => "address",
            "city" or "shehar" or "شہر" => "city",
            "group" or "pricegroup" => "group",
            "email" or "e-mail" => "email",
            _ => "name"
        };
        if (field == "phone")
        {
            var digits = Regex.Replace(value, @"[\s-]", "");
            if (!Regex.IsMatch(digits, @"^\+?\d{7,15}$")) return null;
            value = digits;
        }
        else if (field == "email")
        {
            value = value.ToLowerInvariant();
            if (value.Length > 254 || !CustomerEmailValue.IsMatch(value)) return null;
        }
        else if (field == "group")
        {
            // "Sara ka group B" / "group none": only A, B, C or "none" (= regular price); anything else is not a customer update.
            value = value.ToUpperInvariant() switch { "A" or "B" or "C" => value.ToUpperInvariant(), "NONE" or "REGULAR" => "regular", _ => "" };
            if (value.Length == 0) return null;
        }
        else if (value.Length < 2) return null;
        return new ParsedCommand { Kind = CommandKind.CustomerUpdate, Text = m.Groups["name"].Value.Trim(), Text2 = field, Text3 = value };
    }

    // "stock" lists tracked stock; "stock Frock 20" sets, "stock Frock +10" adds, "stock Frock off" stops tracking. Text = product, Text2 = set|add|off.
    private static readonly Regex StockList = new(@"^(?:stock|stocks|inventory|stock\s+list|show\s+stock|current\s+stock|available\s+stock|stock\s+report|(?:stock|stocks|inventory)\s+(?:dekhna|dekhni|dekho|dekhein|dekhen|dekh\s+lo|dikhao|dikhana|dikhayein|dikhaen|check\s+karo|check\s+karna)|stock\s+kitna\s+hai|maal\s+kitna\s+hai|stock\s+check|اسٹاک)$", Opts);
    // Only the items running low (3 or fewer left).
    private static readonly Regex LowStockList = new(@"^(?:low\s+stock(?:\s+items)?|low\s+inventory|restock\s+list|stock\s+kam\s+hai|short\s+stock|kam\s+stock|out\s+of\s+stock|khatam\s+maal)$", Opts);
    private static readonly Regex StockOff = new(@"^(?:stock|اسٹاک)\s*:?\s*(?<name>[^\d].*?)\s+(?:off|band|remove|hatao)$", Opts);
    // sign: "+10" adds, "-5" (minus right before the number) takes away; a dash with spaces ("stock Shirt - 5") is only a separator.
    private const string StockAmount = @"\s*(?:[=:]|\s-\s)?\s*(?:(?<sign>\+)\s*|(?<sign>-)(?=\d))?(?<![\d])(?<n>\d{1,6})$";
    private static readonly Regex StockSet = new(@"^(?:stock|اسٹاک)\s*:?\s*(?<name>[^\d].*?)" + StockAmount + @"|^(?<name>[^\d].*?)\s+(?:ka\s+|ki\s+)?(?:stock|اسٹاک)" + StockAmount, Opts);
    // "stock Shirt -5" also has the shape of a product line ("name - price"); a message that starts with the word stock is a stock command.
    private static readonly Regex StartsWithStock = new(@"^(?:stock|اسٹاک)\b", Opts);

    // "order 12" / "#12" shows one order in full.
    // "status" / "status 13" / "update status 13" / "order 13 status" / "mark 13" (no status said): show the statuses the order can move to as a pick-list.
    private static readonly Regex StatusPicker = new(@"^(?:(?:update|change)\s+)?(?:status|اسٹیٹس)(?:\s+(?:update|change))?(?:\s+#?(?<n>\d+))?$|^(?:order|آرڈر|mark|update)\s*#?(?<n>\d+)\s*(?:status|اسٹیٹس)?(?:\s+(?:update|change))?$", Opts);
    private static readonly Regex OrderDetail = new(@"^(?:(?:find\s+)?order|آرڈر)\s*#?(?<n>\d+)(?:\s+(?:details?|dikhao|dikha\s+do))?$|^#(?<n>\d+)$", Opts);

    // Part payments: "order 12 advance 500", "12 paid 1000", "advance 500 order 12" add to what the buyer has paid so far.
    private const string PaidWord = @"(?:advance|paid|payment|received|mila|mile|ملے|ایڈوانس)";
    private static readonly Regex OrderPayment = new(@"^(?:order|آرڈر)?\s*#?(?<id>\d+)\s+" + PaidWord + @"\s*:?\s*(?:rs\.?\s*)?(?<a>\d+(?:\.\d+)?)(?:\s*(?:rs|rupees?|روپے))?$" +
        @"|^(?:advance|payment|paid)\s+(?:rs\.?\s*)?(?<a>\d+(?:\.\d+)?)\s+(?:for\s+|in\s+)?(?:order|آرڈر)\s*#?(?<id>\d+)$", Opts);

    // An advance written inside a new order ("Sara, 1 frock, 0300..., advance 500 jazzcash" / "1000 advance").
    private static readonly Regex AdvanceInTextAfter = new(@"(?<![\p{L}\p{N}])(?:advance|adv|ایڈوانس)(?:\s+(?:paid|diya|di|mila|received|bheja))?\s*[:=-]?\s*(?<rs>rs\.?\s*)?(?<n>\d{1,6})(?!\d)(?<rs2>\s*(?:rs|rupees?|rupay|روپے))?", Opts);
    private static readonly Regex AdvanceInTextBefore = new(@"(?<![\p{L}\p{N}])(?<rs>rs\.?\s*)?(?<n>\d{1,6})(?<rs2>\s*(?:rs|rupees?|rupay|روپے))?\s+(?:advance|ایڈوانس)(?![\p{L}])", Opts);

    /// <summary>Finds an advance amount the seller wrote inside an order (or typed alone while confirming: "advance 500").</summary>
    // "mark 99 shipped aur mark 12 shipped", "mark 1 delivered, mark 2 shipped": status commands joined by aur / and / & / a comma.
    private const int MaxStatusBatch = 10;
    private static readonly Regex StatusBatchSeparator = new(@"\s*,\s*|\s+(?:aur|and|&)\s+", Opts);

    /// <summary>The status commands of a batch, in order. Null unless every part is a status command on its own.</summary>
    public static List<ParsedCommand>? TryParseStatusBatch(string message)
    {
        var parts = StatusBatchSeparator.Split(message.Trim()).Where(p => p.Length > 0).ToList();
        if (parts.Count < 2 || parts.Count > MaxStatusBatch) return null;
        var commands = new List<ParsedCommand>();
        foreach (var part in parts)
        {
            if (TryParse(part) is not { Kind: CommandKind.MarkStatus } status) return null;
            commands.Add(status);
        }
        return commands;
    }

    // "Sara ke sab orders delivered", "Ali ke tamam orders shipped kar do": every open order of one buyer (ConversationEngine.Commands2.cs).
    private static readonly Regex CustomerBulkStatusCmd = new(
        @"^(?<who>.+?)\s+(?:ke|ka|ki)\s+(?:sab|sare|saare|tamam|all)\s+orders?\s+(?<st>delivered|shipped)(?:\s+(?:kar\s+(?:do|dein|den)|karo|kar\s+dein))?$", Opts);

    /// <summary>The buyer's name and the status ("delivered" or "shipped") a customer-wide status message asks for; null otherwise.</summary>
    public static (string Customer, string Status)? TryParseCustomerBulkStatus(string message)
    {
        var m = CustomerBulkStatusCmd.Match(message.Trim());
        return m.Success ? (m.Groups["who"].Value.Trim(), m.Groups["st"].Value.ToLowerInvariant()) : null;
    }

    public static bool TryFindAdvanceInOrderText(string message, out decimal amount)
    {
        amount = 0;
        var text = NormalizeDigits(message);
        foreach (var regex in new[] { AdvanceInTextAfter, AdvanceInTextBefore })
        {
            foreach (Match m in regex.Matches(text))
            {
                var value = decimal.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
                var saysRupees = m.Groups["rs"].Success && m.Groups["rs"].Length > 0 || m.Groups["rs2"].Success && m.Groups["rs2"].Length > 0;
                if (value >= 50 || saysRupees)
                {
                    amount = value;
                    return true;
                }
            }
        }
        return false;
    }

    // "edit order 12" / "order 12 edit" / "edit order" (latest) / "آرڈر 12 تبدیل" opens edit mode for a saved order.
    private const string EditVerb = @"(?:edit|change|update|badlo|badlein|badalna|theek\s+karo|tabdeel|tabdeeli)";
    private static readonly Regex EditOrder = new(@"^" + EditVerb + @"\s+order(?:\s*#?(?<n>\d+))?$|^order\s*#?(?<n>\d+)\s+" + EditVerb +
        @"$|^(?:edit|ایڈٹ)\s+آرڈر(?:\s*(?<n>\d+))?$|^آرڈر\s*(?<n>\d+)\s+(?:تبدیل|بدلیں|ایڈٹ|درست)(?:\s+کریں)?$", Opts);

    // "ok" and "theek hai" are agreement, not "save": in edit mode they keep the order open (see TryHandleEditModeWordsAsync).
    // "discount 300" / "discount 10%" on a saved order; "discount 0" takes it off.
    private static readonly Regex EditDiscount = new(
        @"^(?:discount|chhoot|riayat|رعایت|ڈسکاؤنٹ)\s*[:=-]?\s*(?:rs\.?\s*)?(?<n>\d{1,7}(?:\.\d+)?)\s*(?<pct>%|percent|feesad|فیصد)?$", Opts);
    private static readonly Regex EditDone = new(@"^(?:done|bas|save|ho\s+gaya|ہو\s+گیا|بس)[.!]*$", Opts);
    private static readonly Regex EditQty = new(@"^(?:(?:qty|quantity|tadaad|item)\s*#?(?<i>\d+)\s*(?:=|:|ko|to|->)?\s*|#?(?<i>\d+)\s*(?:=|ko|to|->)\s*)(?<q>\d+)$", Opts);
    private static readonly Regex EditPrice = new(@"^(?:price|rate|qeemat|قیمت)\s*#?(?<i>\d+)\s*(?:=|:|ko|to|->)?\s*(?:rs\.?\s*)?(?<a>\d+(?:\.\d+)?)$", Opts);
    private static readonly Regex EditRemove = new(@"^(?:remove|delete|hatao|hata\s+do|nikalo)\s*(?:item\s*)?#?(?<i>\d+)$|^(?:item\s*)?#?(?<i>\d+)\s+(?:hatao|hata\s+do|remove|nikalo)$", Opts);
    private static readonly Regex EditAddLeadingQty = new(@"^(?:add|aur|jodo|daalo|dalo)\s+(?<q>\d+)\s*x?\s+(?<p>\D.*)$", Opts);
    private static readonly Regex EditAdd = new(@"^(?:add|aur|jodo|daalo|dalo)\s+(?<p>.+?)(?:\s+x?(?<q>\d+))?$", Opts);
    private static readonly Regex EditPhone = new(@"^(?:phone|fone|number|mobile|نمبر|فون)\s*:?\s*(?<t>\+?\d[\d\s-]{6,19})$", Opts);
    private static readonly Regex EditAddress = new(@"^(?:address|pata|patta|پتہ)\s*:?\s*(?<t>.{3,200})$", Opts | RegexOptions.Singleline);
    private static readonly Regex EditName = new(@"^(?:name|naam|نام)\s*:?\s*(?<t>.{2,60})$", Opts);
    private static readonly Regex EditPayment = new(@"^(?:payment|paisay|ادائیگی)\s*:?\s*(?<t>cod|cash|jazz\s*cash|easy\s*paisa|bank|advance|prepaid|online|card)$", Opts);

    /// <summary>Parses one change typed while editing a saved order.</summary>
    public static bool TryParseOrderEdit(string message, out OrderEditInstruction instruction)
    {
        // Digits too big for int/decimal ("price 1 = 99999999999999999999999") are not an edit: the parser never throws on typed text.
        try { return TryParseOrderEditCore(message, out instruction); }
        catch (OverflowException) { instruction = null!; return false; }
    }

    private static bool TryParseOrderEditCore(string message, out OrderEditInstruction instruction)
    {
        var text = NormalizeDigits(LeadingSymbols.Replace(message.Trim(), "").Trim());
        Match m;
        instruction = new OrderEditInstruction("done");
        if (EditDone.IsMatch(text)) return true;
        if (TryParseDeliveryAmount(text, out var delivery)) { instruction = new("delivery", Amount: delivery); return true; }
        if ((m = EditDiscount.Match(text)).Success)
        {
            instruction = new("discount", Amount: decimal.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture), Text: m.Groups["pct"].Success ? "%" : null);
            return true;
        }
        if ((m = EditPrice.Match(text)).Success) { instruction = new("price", int.Parse(m.Groups["i"].Value), Amount: decimal.Parse(m.Groups["a"].Value, System.Globalization.CultureInfo.InvariantCulture)); return true; }
        if ((m = EditQty.Match(text)).Success) { instruction = new("qty", int.Parse(m.Groups["i"].Value), int.Parse(m.Groups["q"].Value)); return true; }
        if ((m = EditRemove.Match(text)).Success) { instruction = new("remove", int.Parse(m.Groups["i"].Value)); return true; }
        if ((m = EditPhone.Match(text)).Success) { instruction = new("phone", Text: Regex.Replace(m.Groups["t"].Value, @"[\s-]", "")); return true; }
        if ((m = EditPayment.Match(text)).Success) { instruction = new("payment", Text: m.Groups["t"].Value.ToLowerInvariant()); return true; }
        if ((m = EditAddress.Match(text)).Success) { instruction = new("address", Text: m.Groups["t"].Value.Trim()); return true; }
        if ((m = EditName.Match(text)).Success) { instruction = new("name", Text: m.Groups["t"].Value.Trim()); return true; }
        if ((m = EditAddLeadingQty.Match(text)).Success || (m = EditAdd.Match(text)).Success)
        {
            instruction = new("add", Quantity: m.Groups["q"].Success ? int.Parse(m.Groups["q"].Value) : 1, Text: m.Groups["p"].Value.Trim());
            return true;
        }
        return false;
    }

    // A delivery charge written inside an order ("Sara, 1 frock, 0300..., delivery 300" / "+250 delivery" / "free delivery").
    // Small bare numbers are left alone — "delivery 15 tareekh ko" is a date, not Rs.15 — unless "Rs"/"rupay" says it's money.
    private static readonly Regex DeliveryInTextAfter = new(@"(?<![\p{L}\p{N}])(?:delivery|deliveri|shipping|ڈیلیوری)(?:\s+(?:charges?|fee|fees|kharcha))?\s*(?:[:=]|(?<neg>-))?\s*(?<rs>rs\.?\s*)?(?<n>\d{1,5})(?!\d)(?<rs2>\s*(?:rs|rupees?|rupay|روپے))?", Opts);
    private static readonly Regex DeliveryInTextBefore = new(@"(?<![\p{L}\p{N}])(?<neg>-)?\+?\s*(?<rs>rs\.?\s*)?(?<n>\d{1,5})(?<rs2>\s*(?:rs|rupees?|rupay|روپے))?\s+(?:delivery|ڈیلیوری)(?:\s+(?:charges?|fee|kharcha))?(?![\p{L}])(?!\s+(?:mila|samet|included|ملا|سمیت)(?![\p{L}]))", Opts); // "3500 delivery mila ke" is a price
    private static readonly Regex DeliveryFreeInText = new(@"(?<![\p{L}])(?:free\s+delivery|delivery\s+free|فری\s+ڈیلیوری)(?![\p{L}])", Opts);

    /// <summary>Finds a delivery charge the seller wrote inside an order message; false when none is stated.</summary>
    public static bool TryFindDeliveryInOrderText(string message, out decimal amount)
    {
        amount = 0;
        var text = NormalizeDigits(message);
        if (DeliveryFreeInText.IsMatch(text)) return true;
        foreach (var regex in new[] { DeliveryInTextAfter, DeliveryInTextBefore })
        {
            foreach (Match m in regex.Matches(text))
            {
                if (m.Groups["neg"].Success) continue;
                var value = decimal.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
                var saysRupees = m.Groups["rs"].Success && m.Groups["rs"].Length > 0 || m.Groups["rs2"].Success && m.Groups["rs2"].Length > 0;
                if (value >= 50 || saysRupees)
                {
                    amount = value;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>"delivery 250" / "free delivery" -> the amount; used for the seller default and inside an order confirmation.</summary>
    // "meri dukaan ka naam hai Piyush Shop" (also Urdu script, and "nahi, yeh galat hai, ..." before it): the shop name the seller says or types.
    private static readonly Regex ShopNameStatement = new(
        @"^(?:.*?[\s,،.]+)?(?:(?:mera|meri|mere|میرا|میری|میرے)\s+)?(?:dukaan|dukan|dokan|shop|دکان|دوکان)(?:\s+ka|\s+کا)?\s+(?:naam|name|نام)(?:\s+(?:hai|ہے))?\s*[:\-]?\s*(?<name>.+?)[\s.۔!]*$", Opts);

    public static bool TryParseShopName(string message, out string name)
    {
        var match = ShopNameStatement.Match(message.Trim());
        name = match.Success ? match.Groups["name"].Value.Trim() : "";
        return match.Success && name.Length is >= 2 and <= 60 && !name.Any(char.IsDigit);
    }

    public static bool TryParseDeliveryAmount(string message, out decimal amount)
    {
        var text = LeadingSymbols.Replace(message.Trim(), "").Trim();
        amount = 0;
        if (DeliveryFree.IsMatch(text)) return true;
        var m = DeliveryAmount.Match(text);
        if (!m.Success || m.Groups["neg"].Success) return false;
        amount = decimal.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    // "shortcut off" / "shortcut on": the quick-action buttons that follow replies.
    private static readonly Regex Shortcuts = new(@"^(?:shortcuts?|quick\s+actions?)\s+(?<v>on|off|chalu|band)$", Opts);

    // "export" -> asks what; "export orders customers", "export all", "export orders 30 days", "customers export", "excel". One .xlsx comes back.
    private static readonly Regex ExportLead = new(@"^(?:data\s+)?(?:export|download|ایکسپورٹ|ڈاؤنلوڈ)(?:\s+(?<what>.+))?$|^(?:excel|xlsx)$", Opts);
    // "import" explains how to bring data from an old system; "import template customers" sends that Excel template (with its Guide tab).
    private static readonly Regex ImportHelpLead = new(@"^(?:(?:data\s+)?import(?:\s+(?:data|karna|karein|karo))?|(?:purana|puraana|old)\s+(?:data|system)(?:\s+(?:import|laana|lana|laayein|lao|migrate))?|(?:data\s+)?migrate|امپورٹ|ڈیٹا\s+امپورٹ)$", Opts);
    // "Purana data system se data aana hai, excel file bhej raha hoon": starts like the command and says it wants to bring data in.
    // Without such a word ("purana data delete karo", "purana data ka total") it is not the import help.
    private static readonly Regex ImportHelpSentence = new(@"^(?:purana|puraana|old)\s+(?:data|system)(?![\p{L}\p{N}]).*" + NotLetter + @"(?:system|aana|aani|laana|lana|laani|lani|lao|laayein|layein|import|migrate|excel|file|sheet|transfer|shift|upload|lekar)" + NotLetterAfter, Opts);
    private static readonly Regex DestroyWords = new(NotLetter + @"(?:delete|remove|clear|reset|hata|hatao|mita|mitao|khatam)" + NotLetterAfter, Opts);
    private static readonly Regex ImportTemplateLead = new(@"^import\s+(?:template|file|format)s?(?:\s+(?<t>.+))?$|^(?<t>.+?)\s+import\s+(?:template|file|format)s?$|^import\s+(?<t>.+?)\s+(?:template|file|format)s?$", Opts);
    private static readonly Regex ImportWhichCustomers = new(NotLetter + @"(?:customers?|gahak|گاہک)" + NotLetterAfter, Opts);
    private static readonly Regex ImportWhichCatalog = new(NotLetter + @"(?:catalog|catalogue|products?|maal|کیٹلاگ)" + NotLetterAfter, Opts);
    private static readonly Regex ImportWhichAll = new(NotLetter + @"(?:all|everything|both|dono|sab(?:\s+kuch)?|سب)" + NotLetterAfter, Opts);

    /// <summary>"customers" | "catalog" | "all", or null when the words name none of them (the bot then shows the choices).</summary>
    public static string? ParseImportTemplateKind(string? what)
    {
        var text = what ?? "";
        var customers = ImportWhichCustomers.IsMatch(text);
        var catalog = ImportWhichCatalog.IsMatch(text);
        if (ImportWhichAll.IsMatch(text) || (customers && catalog)) return "all";
        return customers ? "customers" : catalog ? "catalog" : null;
    }

    private static readonly Regex ExportTrail = new(@"^(?<what>.+?)\s+(?:export|excel|xlsx|download)$", Opts);
    private const string NotLetter = @"(?<![\p{L}\p{N}])";
    private const string NotLetterAfter = @"(?![\p{L}\p{N}])";
    private static readonly (string Name, Regex Pattern)[] ExportDatasetWords =
    {
        ("orders", new(NotLetter + @"(?:orders?|آرڈرز?)" + NotLetterAfter, Opts)),
        ("customers", new(NotLetter + @"(?:customers?|گاہک|کسٹمرز?)" + NotLetterAfter, Opts)),
        ("catalog", new(NotLetter + @"(?:catalog(?:ue)?|products?|کیٹلاگ)" + NotLetterAfter, Opts)),
        ("discounts", new(NotLetter + @"(?:discounts?|loyalty|coupons?|ڈسکاؤنٹس?)" + NotLetterAfter, Opts)),
        ("expenses", new(NotLetter + @"(?:expenses?|kharch(?:a|e|ay)?|اخراجات|خرچہ|خرچ)" + NotLetterAfter, Opts)),
    };
    private static readonly Regex ExportAll = new(NotLetter + @"(?:all|everything|sab(?:\s+kuch)?|poora|full|backup|سب)" + NotLetterAfter, Opts);
    private static readonly (string Period, Regex Pattern)[] ExportPeriodWords =
    {
        ("lastmonth", new(NotLetter + @"(?:last\s+month|pichle\s+mahine?|pichla\s+mah(?:ina)?|پچھلے\s+مہینے)" + NotLetterAfter, Opts)),
        ("30d", new(NotLetter + @"(?:30\s*(?:days?|din)|month|mahina|mahine|مہینہ)" + NotLetterAfter, Opts)),
        ("7d", new(NotLetter + @"(?:7\s*(?:days?|din)|week|hafta|ہفتہ)" + NotLetterAfter, Opts)),
        ("yesterday", new(NotLetter + @"(?:yesterday|kal|کل)" + NotLetterAfter, Opts)),
        ("today", new(NotLetter + @"(?:today|aaj|آج)" + NotLetterAfter, Opts)),
    };

    // "profit" (last 30 days), "profit today|yesterday|week|month|last month", "munafa", "منافع". Text = period key ("today", "yesterday", "lastmonth", "7d", "30d").
    // Anything else after the word (e.g. "profit margin on frock") is not a profit command.
    private static readonly Regex ProfitLead = new(@"^(?:profit(?:\s+report)?|munafa|nafa|منافع|نفع)(?:\s+(?<p>.+))?$", Opts);

    private static ParsedCommand? TryParseProfit(string message)
    {
        var m = ProfitLead.Match(message);
        if (!m.Success) return null;
        if (!m.Groups["p"].Success) return new ParsedCommand { Kind = CommandKind.Profit, Text = "30d" };
        // A whole period phrase first ("last week", "this quarter", "1 May se 15 May"), then the older keyword scan.
        var period = ReportPeriods.TryParseKey(m.Groups["p"].Value, DateTime.UtcNow, out var phraseKey)
            ? phraseKey
            : ExportPeriodWords.FirstOrDefault(p => p.Pattern.IsMatch(m.Groups["p"].Value)).Period;
        return period is null ? null : new ParsedCommand { Kind = CommandKind.Profit, Text = period };
    }

    // Expenses: "expense 500 packaging", "kharcha Rs 1,200 rent", "expense packaging 500". Text = note (may be empty), Amount = value.
    private const string ExpenseWord = @"(?:expenses?|kharcha|kharch|kharcay|خرچہ|خرچ)";
    private const string ExpenseAmount = @"(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d{1,2})?)";
    private static readonly Regex ExpenseAmountFirst = new(@"^" + ExpenseWord + @"\s*:?\s*" + ExpenseAmount + @"(?:\s+(?<note>.+))?$", Opts);
    private static readonly Regex ExpenseNoteFirst = new(@"^" + ExpenseWord + @"\s*:?\s*(?<note>[^\d].*?)\s+" + ExpenseAmount + @"$", Opts);
    // "expenses", "expenses today|last month|this month" -> list. Text = "today" | "month" | "lastmonth".
    // "expense delete 12", "expense edit 12 800 packaging" (amount and/or note). The number is the id the "expenses" list shows (#12).
    private static readonly Regex ExpenseDeleteCmd = new(@"^" + ExpenseWord + @"\s+(?:delete|remove|hatao|hata\s+do|mita\s+do)\s+#?(?<id>\d{1,9})$", Opts);
    private static readonly Regex ExpenseEditCmd = new(@"^" + ExpenseWord + @"\s+(?:edit|update|change|badlo|badlein)\s+#?(?<id>\d{1,9})(?:\s+(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d{1,2})?))?(?:\s+(?<note>[^\d].*))?$", Opts);
    // "expenses this week", "wages last 7 days", "losses yesterday": any report period after the word (no period = this month).
    private static readonly Regex ListWithPeriod = new(@"^(?<w>expenses?|kharche|kharcha|اخراجات|losses?|nuqsan|nuksan|نقصان|wages?|tankhwah|tankhah|تنخواہ)(?:\s+(?<p>.+?))?\s*[?؟!.]*$", Opts);
    private static readonly Regex ExpenseListLead =new(@"^(?:expenses?|total\s+expenses|kharche|kharcha|اخراجات)(?:\s+(?<p>today|aaj|آج|this\s+month|month|is\s+mahine|last\s+month|pichle\s+mahine|pichla\s+mah(?:ina)?))?$", Opts);
    // "monthly net", "net", "is mahine ka net", "last month net".
    private static readonly Regex MonthlyNetLead = new(@"^(?:(?:monthly|month|mahana|mahaana)\s+net|net|is\s+mahine\s+ka\s+net|ماہانہ\s+نیٹ)(?:\s+(?<last>last\s+month|pichle\s+mahine|pichla\s+mah(?:ina)?))?$|^(?<last>last\s+month|pichle\s+mahine\s+ka)\s+net$", Opts);

    // Losses: "loss 2 Frock damaged", "nuqsan 2 Frock", "damage 1 Lawn Suit expired". Amount = quantity, Text = product, Text2 = reason (may be null).
    private static readonly Regex LossLine = new(@"^(?:loss|nuqsan|nuksan|damage)\s*:?\s*(?<q>\d{1,6})\s+(?<name>[^\d].*?)(?:\s+(?<r>damaged|kharab|expired|chori|theft|lost|gum|stained|torn|broken|faulty|dirty|spoiled|wasted|ruined))?$", Opts);
    // Wages: "Ali ki 5000 dihari" (one day's pay), "Ali ko 3 din 1500" (daily rate x days), "wage Ali 5000" / "salary Ali 5000" (flat).
    // Text = worker, Amount = total paid, Number = days (daily-rate forms only).
    private static readonly Regex WageDaily = new(@"^(?:(?:wages?|salary|tankhwah|tankhah|تنخواہ)\s+)?(?<name>[^\d,:]{2,40}?)\s+(?:ki|ka|ko|کی)\s+(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d{1,2})?)\s+(?:dihari|daily)$", Opts);
    private static readonly Regex WageDays = new(@"^(?:(?:wages?|salary|tankhwah|tankhah|تنخواہ)\s+)?(?<name>[^\d,:]{2,40}?)\s+(?:ki|ka|ko|کی)\s+(?<d>\d{1,3})\s+(?:din|days?)\s+(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d{1,2})?)$", Opts);
    private static readonly Regex WageFlat = new(@"^(?:wages|wage|salary|tankhwah|tankhah|تنخواہ)\s*:?\s*(?<name>[^\d,:]{2,40}?)\s+(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d{1,2})?)(?:\s+(?:dihari|daily))?$", Opts);

    // "Ali ko 5000 tankhwah di" / "Ali ko 5000 tankhwah diye": the amount comes before the word, and the word is the verb of giving.
    private static readonly Regex WageGiven = new(@"^(?<name>[^\d,:]{2,40}?)\s+(?:ko|ki|ka)\s+(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d{1,2})?)\s+(?:wage|salary|tankhwah|tankhah|تنخواہ)\s+(?:di|diya|dia|diye|dein|de\s+do|de\s+diya|de\s+di|di\s+hai)$", Opts);

    // "Ali ki tankhwah 6000 kar do" / "Ali ki salary 6000 karo": the wage is set to this amount (a correction), not paid again.
    private static readonly Regex WageSet = new(@"^(?<name>[^\d,:]{2,40}?)\s+(?:ki|ka|ko|کی)\s+(?:wages?|salary|tankhwah|tankhah|تنخواہ)\s+(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d{1,2})?)\s+(?:kar\s*do|kardo|karo|kar\s*dein|kar\s+diya)$", Opts);

    // More ways a seller says it (MVP): the word before the amount ("Ali ki salary 20000 de di"), "diya" as the verb, a worker word instead of a name
    // ("mazdoor ko 1500 di"), a day's pay ("Bilal ko 800 dihari di") and the question "is mahine salary kitni gayi".
    private const string WordGive = @"(?:di|diya|dia|diye|dein|de\s+do|de\s+diya|de\s+di|di\s+hai|de\s+di\s+hai)";
    private const string WordWage = @"(?:wages?|salary|tankhwah|tankhah|تنخواہ)";
    private const string WordMoney = @"(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d{1,2})?)";
    private static readonly Regex WageWordFirstGiven = new(@"^(?<name>[^\d,:]{2,40}?)\s+(?:ki|ka|ko|کی)\s+" + WordWage + @"\s+" + WordMoney + @"\s+" + WordGive + "$", Opts);
    private static readonly Regex WageWorkerGiven = new(@"^(?<name>(?:workers?|mazdoor|mazdur|karigar|staff|helper|driver|munshi|مزدور|ورکر)(?:\s+[^\d,:]{1,30})?)\s+(?:ko|ki)\s+" + WordMoney + @"(?:\s+(?<d>dihari|daily))?\s+" + WordGive + "$", Opts);
    private static readonly Regex WageDihariGiven = new(@"^(?<name>[^\d,:]{2,40}?)\s+(?:ko|ki)\s+" + WordMoney + @"\s+(?:dihari|daily)\s+" + WordGive + "$", Opts);
    private static readonly Regex WageQuestion = new(@"^(?:(?<name>[^\d,:]{2,40}?)\s+(?:ki|ka)\s+)?(?:(?<p>[^\d,:]{2,30}?)\s+)?" + WordWage + @"\s+(?:kitni|kitna|kitne)\s+(?:hui|hua|gayi|gai|gaya|diye|di|thi|hai|huin)\s*[?؟]?$", Opts);

    // "cancel 1 cancel 2 cancel 3": several order cancels in one message. A half-entered draft must not take it as its cancel answer.
    public static bool IsNumberedCancelRun(string message) =>
        Regex.IsMatch(message.Trim(), @"^cancel\s+#?\d+\s+cancel\s+#?\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static ParsedCommand? TryParseLossOrWage(string message)
    {
        var m = LossLine.Match(message);
        if (m.Success)
            return new ParsedCommand { Kind = CommandKind.Loss, Amount = int.Parse(m.Groups["q"].Value), Text = m.Groups["name"].Value.Trim(), Text2 = m.Groups["r"].Success ? m.Groups["r"].Value.ToLowerInvariant() : null };

        if ((m = WageDays.Match(message)).Success && TryParseMoney(m.Groups["a"].Value, out var rate))
        {
            var days = int.Parse(m.Groups["d"].Value);
            return new ParsedCommand { Kind = CommandKind.Wage, Text = m.Groups["name"].Value.Trim(), Amount = rate * days, Number = days };
        }
        if ((m = WageDaily.Match(message)).Success && TryParseMoney(m.Groups["a"].Value, out var daily))
            return new ParsedCommand { Kind = CommandKind.Wage, Text = m.Groups["name"].Value.Trim(), Amount = daily, Number = 1 };
        if ((m = WageFlat.Match(message)).Success && TryParseMoney(m.Groups["a"].Value, out var flat))
            return new ParsedCommand { Kind = CommandKind.Wage, Text = m.Groups["name"].Value.Trim(), Amount = flat };
        if ((m = WageSet.Match(message)).Success && TryParseMoney(m.Groups["a"].Value, out var setAmount))
            return new ParsedCommand { Kind = CommandKind.Wage, Text = m.Groups["name"].Value.Trim(), Amount = setAmount, Text2 = "set" };
        if ((m = WageGiven.Match(message)).Success && TryParseMoney(m.Groups["a"].Value, out var given))
            return new ParsedCommand { Kind = CommandKind.Wage, Text = m.Groups["name"].Value.Trim(), Amount = given };
        if ((m = WageWordFirstGiven.Match(message)).Success && TryParseMoney(m.Groups["a"].Value, out var wordFirst))
            return new ParsedCommand { Kind = CommandKind.Wage, Text = m.Groups["name"].Value.Trim(), Amount = wordFirst };
        if ((m = WageDihariGiven.Match(message)).Success && TryParseMoney(m.Groups["a"].Value, out var dihari))
            return new ParsedCommand { Kind = CommandKind.Wage, Text = m.Groups["name"].Value.Trim(), Amount = dihari, Number = 1 };
        if ((m = WageWorkerGiven.Match(message)).Success && TryParseMoney(m.Groups["a"].Value, out var worker))
            return new ParsedCommand { Kind = CommandKind.Wage, Text = m.Groups["name"].Value.Trim(), Amount = worker, Number = m.Groups["d"].Success ? 1 : null };
        if ((m = WageQuestion.Match(message)).Success)
        {
            // Read-only: lists the period's wages (every worker; a name in the question does not filter yet).
            var phrase = m.Groups["p"].Success ? m.Groups["p"].Value : m.Groups["name"].Success ? m.Groups["name"].Value : "";
            var key = phrase.Length > 0 && ReportPeriods.TryParseKey(phrase, DateTime.UtcNow, out var found) ? found : null;
            if (phrase.Length == 0 || key is not null || m.Groups["name"].Success)
                return new ParsedCommand { Kind = CommandKind.WageList, Text = key };
        }
        return null;
    }

    // Spending said the way a seller talks: "kiraya 15000 diya", "bijli ka bill 8000", "petrol 1000", "aaj chai pe 200 lage",
    // "packaging ke 500 lag gaye", "rent 30000 paid", "800 ka kharcha tha rickshaw". Never "Ali ko 500 di" (that is a person, not a cost):
    // a plain verb of giving needs an expense word first; a verb of spending (lage, paid...) does not.
    private const string ExpenseNouns = @"(?:kiraya|rent|bijli|electricity|petrol|diesel|gas|internet|wifi|rickshaw|chai|pani|packaging|safai|mobile\s+load)";
    private const string SpendVerb = @"(?:ada\s+kiya|ada\s+kiye|lage|lag\s+gaye|lag\s+gaya|kharch\s+hue|kharch\s+hua)";
    private static readonly Regex ExpenseSpentOn = new(@"^(?:(?:aaj|kal)\s+)?(?<note>[^\d,:]{2,60}?)\s+(?:ke|ka|ki|pe|par|mein)\s+" + WordMoney + @"\s+" + SpendVerb + "$", Opts);
    private static readonly Regex ExpenseSpentVerb = new(@"^(?:(?:aaj|kal)\s+)?(?<note>[^\d,:]{2,60}?)\s+" + WordMoney + @"\s+" + SpendVerb + "$", Opts);
    private static readonly Regex ExpenseNounGiven = new(@"^(?:(?:aaj|kal)\s+)?(?<note>" + ExpenseNouns + @"(?:\s+[^\d,:]{1,30})?)\s+" + WordMoney + @"(?:\s+(?:" + WordGive + @"|paid))?$", Opts);
    // "Chai - 150" is how a product is typed, and these words are also things a shop sells. Rent and bills ("kiraya - 15000", "pani ka bill - 500") stay spending.
    private static readonly Regex SellableProductLine = new(@"^(?:petrol|diesel|gas|internet|wifi|rickshaw|chai|pani|packaging|mobile\s+load)\b(?![^\d]*\bbill\b)[^\d,:]*[-–=]\s*(?:rs\.?\s*)?\d[\d,.]*$", Opts);
    private static readonly Regex ExpenseAmountKharcha = new(@"^" + WordMoney + @"\s+(?:ka|ki|ke)\s+(?:kharcha|kharch)\s+(?:tha\s+|hua\s+|hai\s+)?(?<note>[^\d].*)$", Opts);
    private static readonly Regex PersonParticle = new(@"\s(?:ko|ka|ki|ke|se|ne|کو)$", Opts);

    private static ParsedCommand? TryParseExpenseNatural(string message)
    {
        if (SellableProductLine.IsMatch(message)) return null;
        foreach (var rx in new[] { ExpenseSpentOn, ExpenseSpentVerb, ExpenseNounGiven, ExpenseAmountKharcha })
        {
            var m = rx.Match(message);
            if (!m.Success || !TryParseMoney(m.Groups["a"].Value, out var amount) || amount <= 0) continue;
            var note = m.Groups["note"].Value.Trim();
            if (note.Length == 0 || PersonParticle.IsMatch(note)) continue;
            return new ParsedCommand { Kind = CommandKind.Expense, Amount = amount, Text = note };
        }
        return null;
    }

    // Staff records (no login): "staff add Ali 03001234567 driver", "staff list" / "staff", "staff remove Ali". Text = name, Text2 = phone, Text3 = role.
    private static readonly Regex StaffAddCmd = new(@"^staff\s+(?:add|naya|new)\s+(?<name>\p{L}[\p{L} .'-]{0,39}?)(?:\s+(?<phone>\+?\d[\d\- ]{6,15}\d))?(?:\s+(?<role>\p{L}[\p{L} .'-]{0,29}))?\s*$", Opts);
    private static readonly Regex StaffRemoveCmd = new(@"^staff\s+(?:remove|hatao|delete)\s+(?<name>\p{L}[\p{L} .'-]{0,39})\s*$", Opts);
    private static readonly Regex StaffListCmd = new(@"^staff(?:\s+(?:list|dikhao|dikhaen|sab))?\s*$", Opts);

    private static ParsedCommand? TryParseStaff(string message)
    {
        var text = message.Trim();
        if ((StaffAddCmd.Match(text)) is { Success: true } add)
            return new ParsedCommand
            {
                Kind = CommandKind.StaffAdd,
                Text = add.Groups["name"].Value.Trim(),
                Text2 = add.Groups["phone"].Success ? new string(add.Groups["phone"].Value.Where(char.IsDigit).ToArray()) : null,
                Text3 = add.Groups["role"].Success ? add.Groups["role"].Value.Trim() : null,
            };
        if (StaffRemoveCmd.Match(text) is { Success: true } remove)
            return new ParsedCommand { Kind = CommandKind.StaffRemove, Text = remove.Groups["name"].Value.Trim() };
        if (StaffListCmd.IsMatch(text)) return new ParsedCommand { Kind = CommandKind.StaffList };
        return null;
    }

    // Photo import: "photo import" (the menu of what to photograph) and "photo customers|products|wages|orders" (Text = the kind).
    private static readonly Regex PhotoImportCmd = new(@"^(?:📷\s*)?(?:photo|picture|tasveer|تصویر)\s+(?:import|imports|upload)(?:\s+karein)?$", Opts);
    private static readonly Regex PhotoKindCmd = new(@"^(?:📷\s*)?(?:photo|picture|tasveer|تصویر)\s+(?<k>customers?|products?|catalog|wages?|salary|orders?|cancel)$", Opts);

    private static ParsedCommand? TryParsePhoto(string message)
    {
        var text = message.Trim();
        if (PhotoImportCmd.IsMatch(text)) return new ParsedCommand { Kind = CommandKind.PhotoImport };
        if (PhotoKindCmd.Match(text) is { Success: true } kind)
            return new ParsedCommand { Kind = CommandKind.PhotoKind, Text = kind.Groups["k"].Value.ToLowerInvariant() };
        return null;
    }

    private static bool TryParseMoney(string text, out decimal value) =>
        decimal.TryParse(text.Replace(",", ""), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out value);

    private static ParsedCommand? TryParseExpenseChange(string message)
    {
        var m = ExpenseDeleteCmd.Match(message);
        if (m.Success && int.TryParse(m.Groups["id"].Value, out var deleteId))
            return new ParsedCommand { Kind = CommandKind.ExpenseDelete, Number = deleteId };

        m = ExpenseEditCmd.Match(message);
        if (!m.Success || !int.TryParse(m.Groups["id"].Value, out var editId)) return null;
        decimal? amount = m.Groups["a"].Success && TryParseMoney(m.Groups["a"].Value, out var value) ? value : null;
        var note = m.Groups["note"].Success ? m.Groups["note"].Value.Trim() : "";
        return new ParsedCommand { Kind = CommandKind.ExpenseEdit, Number = editId, Amount = amount, Text = note };
    }

    // "return Shirt 1" / "counter return Lawn Suit 2 cash" / "wapas Shirt 1 none": goods back at the counter. Text = product, Number = quantity, Text2 = refund (cash|bank|none).
    private static readonly Regex CounterReturnCmd = new(@"^(?:counter\s+)?(?:return|wapas)\s+(?<n>.*[^\W\d_].*?)\s+(?<q>\d{1,3})(?:\s+(?<r>cash|bank|none))?$", Opts);

    private static ParsedCommand? TryParseCounterReturn(string message)
    {
        var m = CounterReturnCmd.Match(message);
        if (!m.Success || !int.TryParse(m.Groups["q"].Value, out var qty)) return null;
        return new ParsedCommand { Kind = CommandKind.CounterReturn, Text = m.Groups["n"].Value.Trim(), Number = qty, Text2 = m.Groups["r"].Success ? m.Groups["r"].Value : "none" };
    }

    // "expense 500 chai on 28/11" / "on 28/11/2026": the day it was spent (a ledger page). Text2 = the date as typed; the engine resolves it.
    private static readonly Regex ExpenseDateTail = new(@"\s+on\s+(?<d>\d{1,2}[/\-.]\d{1,2}(?:[/\-.]\d{2,4})?)$", Opts);

    private static ParsedCommand? TryParseExpense(string message)
    {
        string? spentOn = null;
        if (ExpenseDateTail.Match(message) is { Success: true } dated && Regex.IsMatch(message, @"^" + ExpenseWord + @"\b", Opts))
        {
            spentOn = dated.Groups["d"].Value;
            message = message[..dated.Index];
        }
        var m = ExpenseAmountFirst.Match(message);
        if (!m.Success) m = ExpenseNoteFirst.Match(message);
        if (m.Success && decimal.TryParse(m.Groups["a"].Value.Replace(",", ""), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var amount))
            return new ParsedCommand { Kind = CommandKind.Expense, Amount = amount, Text = m.Groups["note"].Success ? m.Groups["note"].Value.Trim() : "", Text2 = spentOn };

        if ((m = ExpenseListLead.Match(message)).Success)
        {
            var p = m.Groups["p"].Success ? m.Groups["p"].Value.ToLowerInvariant() : "";
            var period = p.Contains("last") || p.StartsWith("pichl") ? "lastmonth" : p is "today" or "aaj" or "آج" ? "today" : "month";
            return new ParsedCommand { Kind = CommandKind.ExpenseList, Text = period };
        }
        if ((m = MonthlyNetLead.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.MonthlyNet, Text = m.Groups["last"].Success ? "lastmonth" : "month" };
        return null;
    }

    // "For how long": any report followed or preceded by a period phrase, in English / Roman Urdu / Urdu script —
    // "orders last quarter", "pichle hafte ka profit", "kharcha 1 May se 15 May", "aaj 2pm se 6pm ke orders", "کل کے آرڈرز".
    // The period itself is understood by ReportPeriods; ParsedCommand.Text carries its key. A phrase that is not entirely a period
    // (a customer's name, an order number) is left alone, so "Ayesha ka order" and "orders 12" are never taken for reports.
    private static readonly (Regex Words, CommandKind Kind)[] PeriodReportWords =
    {
        (new(@"^(?:orders?|order\s+list|آرڈرز?)$", Opts), CommandKind.OrdersToday),
        (new(@"^(?:summary|reconciliation|hisab|hisaab|sales?|bikri|خلاصہ|حساب|فروخت|سیلز)$", Opts), CommandKind.TodaysSummary),
        (new(@"^(?:profit|munafa|nafa|منافع|نفع)$", Opts), CommandKind.Profit),
        (new(@"^(?:expenses?|kharcha|kharche|kharch|اخراجات|خرچہ|خرچ)$", Opts), CommandKind.ExpenseList),
        (new(@"^net$", Opts), CommandKind.MonthlyNet),
        (new(@"^(?:customers|گاہک|کسٹمرز)$", Opts), CommandKind.CustomerList),
        (new(@"^(?:discounts?|discount\s+(?:report|performance)|coupons?|ڈسکاؤنٹس?)$", Opts), CommandKind.DiscountPerformance),
        (new(@"^(?:trending(?:\s+products?)?|top\s+products?|best\s*sellers?|best\s+selling(?:\s+products?)?)$", Opts), CommandKind.TrendingProducts),
        (new(@"^(?:slow\s+movers?|slow\s+products?)$", Opts), CommandKind.SlowMovers),
    };
    private static readonly Regex PeriodReportTail = new(
        @"(?:\s+(?:the|thay|tha|thi|hain|hai|aaye|aae|hue|hui|batao|bataein|bataiye|btao|dikhao|dikhana|dikhain|dekhao|dekhein|show|please|plz|بتاؤ|بتائیں|دکھاؤ|دکھائیں|تھے|تھا|ہیں|ہے|آئے|ہوئے))+$", Opts);
    private static readonly HashSet<string> OfTokens = new(StringComparer.OrdinalIgnoreCase) { "ka", "ke", "ki", "kay", "کا", "کے", "کی" };
    private static readonly HashSet<string> HowManyTokens = new(StringComparer.OrdinalIgnoreCase) { "kitne", "kitni", "kitna", "کتنے", "کتنی", "کتنا" };

    private static CommandKind? PeriodReportKind(string words) =>
        PeriodReportWords.Where(w => w.Words.IsMatch(words)).Select(w => (CommandKind?)w.Kind).FirstOrDefault();

    private static ParsedCommand? TryParsePeriodReport(string message)
    {
        var text = PeriodReportTail.Replace(message.Trim(), "").Trim();
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2 || tokens.Length > 10) return null;
        var now = DateTime.UtcNow;

        for (var i = 1; i < tokens.Length; i++)
        {
            // "<report> <period>": orders last quarter
            if (PeriodReportKind(string.Join(' ', tokens[..i])) is { } leading
                && ReportPeriods.TryParseKey(string.Join(' ', tokens[i..]), now, out var leadingKey))
                return new ParsedCommand { Kind = leading, Text = leadingKey };

            // "<period> ka/ke/ki [kitne] <report>": pichle hafte ka profit
            if (!OfTokens.Contains(tokens[i])) continue;
            var next = i + 1;
            if (next < tokens.Length && HowManyTokens.Contains(tokens[next])) next++;
            if (next >= tokens.Length) continue;
            if (PeriodReportKind(string.Join(' ', tokens[next..])) is { } trailing
                && ReportPeriods.TryParseKey(string.Join(' ', tokens[..i]), now, out var trailingKey))
                return new ParsedCommand { Kind = trailing, Text = trailingKey };
        }

        return null;
    }

    public static ExportRequest ParseExportRequest(string? what)
    {
        var text = what ?? "";
        var datasets = ExportAll.IsMatch(text)
            ? ExportDatasetWords.Select(d => d.Name).ToList()
            : ExportDatasetWords.Where(d => d.Pattern.IsMatch(text)).Select(d => d.Name).ToList();
        // A whole period phrase ("last quarter", "this year", "1 May se 15 May", "aaj 2pm se 6pm") once the dataset words are taken out;
        // otherwise the older keyword scan ("30 days", "last month", "today", "kal").
        var rest = text;
        foreach (var d in ExportDatasetWords) rest = d.Pattern.Replace(rest, " ");
        rest = ExportAll.Replace(rest, " ");
        rest = Regex.Replace(rest, @"[,&]|(?<![\p{L}\p{N}])(?:and|aur|اور)(?![\p{L}\p{N}])", " ");
        rest = Regex.Replace(rest, @"\s+", " ").Trim();
        var period = rest.Length > 0 && ReportPeriods.TryParseKey(rest, DateTime.UtcNow, out var phraseKey)
            ? phraseKey
            : ExportPeriodWords.FirstOrDefault(p => p.Pattern.IsMatch(text)).Period;
        return new ExportRequest(datasets, period);
    }

    // "logo" / "banner" explain how to set one; "remove logo" clears it. Text is "logo" or "banner".
    private const string BrandingWord = @"(?<k>logo|banner|لوگو|بینر)";
    private static readonly Regex BrandingHelp = new(@"^(?:(?:receipt|set|my)\s+)?" + BrandingWord + "$", Opts);
    private static readonly Regex RemoveBranding = new(@"^(?:remove|delete|clear)\s+(?:receipt\s+)?" + BrandingWord + @"$|^" + BrandingWord + @"\s+(?:hatao|hata\s+do|remove)$", Opts);

    private static string BrandingKind(string word) => word.ToLowerInvariant() is "logo" or "لوگو" ? "logo" : "banner";

    private static readonly Regex BrandingWordAnywhere = new(@"(?<![\p{L}\p{N}])" + BrandingWord + @"(?![\p{L}\p{N}])", Opts);
    // A free-text wish to brand receipts, e.g. "receipt mein apna logo lagana hai", "bill par image kaise lagaon". No digits, so product
    // lines ("Logo T-shirt - 1500") never match: either an image-ish word plus a receipt word, or logo/banner plus a "want to" verb.
    private static readonly Regex BrandingImageWish = new(@"(?<![\p{L}\p{N}])(?:logo|banner|image|photo|picture|tasveer|tasweer|لوگو|بینر|تصویر)(?![\p{L}\p{N}])", Opts);
    private static readonly Regex ReceiptWish = new(@"(?<![\p{L}\p{N}])(?:receipt|invoice|bill|rasid|raseed|رسید)(?![\p{L}\p{N}])", Opts);
    private static readonly Regex WantVerb = new(@"lagan|lagao|lagaon|lagani|lagay|add|set|upload|use|rakh|chahiye|chahta|chahti|change|badal|لگا|چاہی|بدل", Opts);

    /// <summary>
    /// A caption on a picture marks it as receipt branding: exactly "logo"/"banner"/"لوگو"/"بینر" (optionally "receipt logo"),
    /// or a short sentence naming one ("ye mera logo hai", "receipt ke liye banner").
    /// </summary>
    public static bool TryParseBrandingCaption(string? caption, out string kind)
    {
        kind = "";
        var text = (caption ?? "").Trim();
        if (text.Length == 0 || text.Length > 60) return false;
        var m = BrandingHelp.Match(text);
        if (!m.Success) m = BrandingWordAnywhere.Match(text);
        if (!m.Success) return false;
        kind = BrandingKind(m.Groups["k"].Value);
        return true;
    }

    private static bool TryParseBrandingWish(string message, out string? kind)
    {
        kind = null;
        if (message.Length > 90 || message.Any(char.IsDigit) || !BrandingImageWish.IsMatch(message)) return false;
        if (!ReceiptWish.IsMatch(message) && !(BrandingWordAnywhere.IsMatch(message) && WantVerb.IsMatch(message))) return false;
        if (BrandingWordAnywhere.Match(message) is { Success: true } m) kind = BrandingKind(m.Groups["k"].Value);
        return true;
    }

    // "receipt" (latest order) / "receipt 12" / "receipt Ayesha" / "Ayesha ki receipt" / "رسید 12". Number or Text is the order reference.
    private static readonly Regex BillQuestion = new(@"\?|" + NotLetter + @"(?:kitna|kitni|kitne|kya|kia|kaun|kab|kahan|kyun|kyon|check|total|hua|banta|how|what|which|کتنا|کتنی|کتنے|کیا)" + NotLetterAfter, Opts);
    private static readonly Regex BillOrderRef = new(NotLetter + @"(?:order|id)\s*(?:id\s*)?#?(?<n>\d+)|#(?<n>\d+)", Opts);
    private const string ReceiptWord = @"(?:receipt|invoice|rasid|raseed|bill|رسید)";
    private static readonly Regex Receipt = new(@"^(?:(?:order|pdf|show|print|duplicate)\s+)?" + ReceiptWord + @"(?:\s*:?\s*#?(?<n>\d+)|\s*:?\s+(?<name>.+))?$|^(?<name>.+?)\s+(?:ki|ka|ke)\s+" + ReceiptWord + "$", Opts);
    private static readonly Regex DiscountPerformance = new(@"^discount\s+(?:performance|report)$", Opts);
    private static readonly Regex WeeklySummary = new(@"^(weekly\s+summary|week\s+ka\s+summary|ہفتہ\s+وار\s+خلاصہ|ہفتے\s+کا\s+خلاصہ)$", Opts);
    private static readonly Regex UpdateBusinessInfo = new(@"^(update\s+)?business\s+(info|details)$", Opts);
    private static readonly Regex Subscribe = new(@"^(subscribe|subscription|upgrade|plans?)$", Opts);
    private static readonly Regex BroadcastNatural = new(@"\b(?:sab|saare|sare|all)\s+customers?\s+ko\s+(?:batao|bata\s+do|bhejo|bhej\s+do|message\s+karo)\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    // The menu tells sellers to write "naya product: Frock - 1800": the prefix is dropped and the rest read as a product line (a colon is required, so "naya product hai" sentences are left alone).
    private static readonly Regex TrailingRemark = new(@"\s*[(（]\s*(?:confirm(?:ed)?|yes|ok|okay|haan|han|done)\s*[)）]\s*$", Opts);
    private static readonly Regex NewProductPrefix = new(@"^(?:(?:naya|nayi|nai|new)\s+(?:products?|maal|cheez|chiz|item)|نیا\s+(?:مال|پروڈکٹ)|نئی\s+چیز)\s*:\s*(?<r>.+)$", Opts);
    // "category is Summer Wear aur ...": the category a seller gives for the product waiting for YES. Captured text ends before "aur" / punctuation.
    // "Frock 1800, Stole 600, Lawn Suit 3500": a name and a short price per item, nothing else. A phone number or an address never fits this.
    private static readonly Regex ProductPriceItem = new(@"^\p{L}[\p{L}\p{M}\d .()/&'-]{0,40}?(?:\s+|\s*-\s*)(?:rs\.?\s*)?(?:\d{1,3}(?:,\d{3})+|\d{1,6})(?:\.\d+)?(?:\s*(?:per|/)\s*(?:kg|gram|g|ltr|litre|liter|ml|pack|piece|pc|set|pair|dozen|meter|yard))?(?:\s*x\s*\d{1,4})?$", Opts);

    internal static bool LooksLikeProductPriceList(string message)
    {
        // Invisible marks, emoji and backticks are decoration, not part of a name. A comma inside a number ("1,800") is not a separator.
        var plain = string.Concat(TextHygiene.StripInvisible(message).EnumerateRunes()
            .Where(r => r.Value != '`' && System.Text.Rune.GetUnicodeCategory(r) is not (System.Globalization.UnicodeCategory.OtherSymbol or System.Globalization.UnicodeCategory.ModifierSymbol or System.Globalization.UnicodeCategory.Format))
            .Select(r => r.ToString()));
        var parts = System.Text.RegularExpressions.Regex.Split(plain, @",(?!\d{3}(?!\d))|[;&\n]")
            .Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        return parts.Count > 0 && parts.All(p => ProductPriceItem.IsMatch(p));
    }

    internal static readonly Regex ProductCategory = new(@"(?:^|[\s,.;])(?:category|categorie|catagory|کیٹ[یی]گری|کیٹ[یی]گر[یی])\s*(?:is|hai|:|=|ہے)?\s*(?<c>[^,.;]{2,40}?)(?=\s+(?:aur|and|plus|jo|jis)\b|\s*[,.;]|\s*$)", Opts);
    private static readonly Regex AddProduct = new(@"^add\s+product:\s*(.+?)\s*-\s*(\d+(?:\.\d+)?)$", Opts);
    private static readonly Regex EditProduct = new(@"^edit\s+product:\s*(.+?)\s*-\s*(\d+(?:\.\d+)?)$", Opts);
    private static readonly Regex MarkAllPendingShipped = new(@"^mark\s+all\s+pending\s+as\s+shipped$", Opts);
    // "kiraya har mahine 15000", "har mahine kiraya 15000", "monthly kiraya 15000"; "kiraya har mahine band" stops it.
    private static readonly Regex RecurringExpenseCmd = new(
        @"^(?:(?<note>[\p{L}][\p{L} ]{1,30}?)\s+(?:har\s+mahine|har\s+maah|monthly|mahana)|(?:har\s+mahine|har\s+maah|monthly|mahana)\s+(?<note>[\p{L}][\p{L} ]{1,30}?))\s+(?:(?:rs\.?\s*)?(?<a>\d{1,3}(?:,\d{3})+|\d{2,7})|(?<off>band|off|stop|khatam))$", Opts);
    // "Ali ki tankhwah har mahine 20000" (stop: "... har mahine band"); "har mahine list" shows what is set up.
    private static readonly Regex RecurringWageCmd = new(
        @"^(?<w>[\p{L}][\p{L} ]{1,30}?)\s+(?:ki|ka|ko)\s+(?:tankhwah|tankhah|tankha|salary)\s+(?:har\s+mahine|har\s+maah|monthly)\s+(?:(?:rs\.?\s*)?(?<a>\d{1,3}(?:,\d{3})+|\d{2,7})|(?<off>band|off|stop|khatam))$", Opts);
    private static readonly Regex RecurringListCmd = new(@"^(?:har\s+mahine|monthly)\s+(?:wale|list|kharche|kya\s+hai)$|^monthly\s+(?:items|expenses)$", Opts);
    // "price badlein" / "rate badlo" / "edit price": products as taps, then only the new price.
    private static readonly Regex PricePickerCmd = new(@"^(?:price|prices|rate|qeemat|keemat)\s+badl\w*$|^edit\s+prices?$", Opts);
    // "hisaab time 10" / "hisaab ka time 10 baje" / "closing time 22": the hour of the daily close.
    private static readonly Regex DailyCloseTimeCmd = new(@"^(?:hisaab|hisab|closing|din\s+band)\s+(?:ka\s+)?(?:time|waqt)\s+(?<h>\d{1,2})(?:\s*(?:baje|bje|pm))?$", Opts);
    private static readonly Regex ShippedOrdersCmd = new(@"^(?:shipped\s+orders?|orders?\s+shipped|raste\s+mein(?:\s+orders?)?|deliver\s+ho\s+gaye\s*\??|kaun\s+se\s+deliver\s+hue\s*\??)$", Opts);
    // "sab aaj wale delivered", "inka status delivered kar do", "sara delivered karo": the shipped orders of today, after YES.
    // Token rule: a delivered word, a plural word (sab, sara, in ...), and no number, so "order 12 delivered" stays a single order.
    private static readonly HashSet<string> DeliveredWords = new(StringComparer.OrdinalIgnoreCase) { "deliver", "delivered", "delever", "delivar" };
    // Only words that mean "all of them" or "today": common words such as "in" or "status" would pull other commands in.
    private static readonly HashSet<string> AllWords = new(StringComparer.OrdinalIgnoreCase) { "sab", "sabhi", "sare", "saare", "inka", "inke", "inhe", "inhein", "aaj" };  // "sara" is left out: it is also a customer name (Sara).

    private static readonly HashSet<string> NotAName = new(StringComparer.OrdinalIgnoreCase)
    {
        "aaj", "today", "kal", "is", "us", "in", "un", "sab", "sabhi", "hafte", "mahine", "din", "آج", "کل", "اس", "ان", "سب"
    };

    internal static bool IsBulkTodayDelivered(string message)
    {
        var text = message.Trim();
        if (text.Length == 0 || text.Length > 80 || text.Any(char.IsDigit)) return false;
        var words = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('.', '!', '?', ',')).ToList();
        var hasDelivered = words.Any(DeliveredWords.Contains);
        var hasAll = words.Any(AllWords.Contains);
        var mark = words.Any(w => w.Equals("mark", StringComparison.OrdinalIgnoreCase) || w.Equals("all", StringComparison.OrdinalIgnoreCase));
        // A question or a request to see the list is not an order to change.
        var asksToSee = words.Any(w => w.Equals("dikhao", StringComparison.OrdinalIgnoreCase) || w.Equals("dikha", StringComparison.OrdinalIgnoreCase) || w.Equals("show", StringComparison.OrdinalIgnoreCase) || w.Equals("list", StringComparison.OrdinalIgnoreCase) || w.Equals("kitne", StringComparison.OrdinalIgnoreCase) || w.Equals("kitna", StringComparison.OrdinalIgnoreCase) || w.Equals("kab", StringComparison.OrdinalIgnoreCase) || w.Equals("kaun", StringComparison.OrdinalIgnoreCase) || w.Equals("report", StringComparison.OrdinalIgnoreCase));
        var today = words.Any(w => w.Equals("today", StringComparison.OrdinalIgnoreCase) || w.Equals("aaj", StringComparison.OrdinalIgnoreCase));
        // "Sara ke sab orders delivered": ka / ke / ki after a name narrows it to one customer's orders, which is not this bulk change of every order
        // of today. After a time word or pronoun ("aaj ke sab", "in ke") it is still all of them.
        var namesSomeone = words.Skip(1).Select((w, i) => (Word: w, Before: words[i]))
            .Any(p => p.Word.ToLowerInvariant() is "ka" or "ke" or "ki" or "کا" or "کے" or "کی" && !NotAName.Contains(p.Before));
        return hasDelivered && (hasAll || (mark && today)) && words.Count <= 10 && !asksToSee && !namesSomeone;
    }
    // "mark 3 shipped" / "mark 3 bhej diya" / "آرڈر 3 شپ ہو گیا": the verb phrase is mapped by StatusFromPhrase.
    private static readonly Regex MarkStatus = new(@"^(?:mark|order|آرڈر)\s+(\d+)\s+(.+)$", Opts);
    // "mark #12 delivered": the real order id, never a position in the last list (what the bot's own buttons send).
    private static readonly Regex MarkStatusById = new(@"^(?:mark|order|آرڈر)\s+#(\d+)\s+(.+)$", Opts);
    // "set order 48 status to delivered": a status change written with "set"; without this the custom-field rule takes it.
    private static readonly Regex SetOrderStatus = new(@"^set\s+order\s+(?<h>#)?(?<n>\d+)\s+status\s+(?:(?:to|as)\s+)?(?<s>[^=:]+?)[.!۔]*$", Opts);
    private const string DoneWords = @"(?:\s+(?:ho\s*(?:gaya|gya|gaye|gai|gayi)|kar\s+(?:diya|dia|do|dein|den)|ہو\s+گیا(?:\s+ہے)?|کر\s+(?:دیا|دو|دیں)))?";
    private static readonly Regex ShippedPhrase = new(@"^(?:shipped?" + DoneWords + @"|bhej\s*(?:diya|dia|di|do)|شپ" + DoneWords + @"|بھیج\s+(?:دیا|دو))$", Opts);
    private static readonly Regex DeliveredPhrase = new(@"^(?:deliver(?:ed)?" + DoneWords + @"|(?:pohanch|pahunch|pohnch)\s+gaya|ڈیلیور" + DoneWords + @"|پہنچ\s+گیا"
        // "complete" is the seller's word for the final state: delivered.
        + @"|(?:complete(?:d)?|mukammal|mukamal)" + DoneWords + @"|(?:مکمل|کمپلیٹ(?:ڈ)?)" + DoneWords + @")$", Opts);
    private static readonly Regex PaidPhrase = new(@"^(?:paid" + DoneWords + @"|payment\s+(?:aa|mil)\s+(?:gayi|gai)|پیڈ" + DoneWords + @"|ادائیگی\s+ہو\s+گئی)$", Opts);
    private static readonly Regex PendingPhrase = new(@"^(?:pending|پینڈنگ)$", Opts);
    private static readonly Regex ReturnedPhrase = new(@"^(?:return(?:ed)?" + DoneWords + @"|(?:wapas|wapis|waapas)(?:\s+(?:aa|a|aya|agaya|aa\s*gaya|aa\s*gya|ho\s*gaya|ho\s*gya|kar\s+diya))?|واپس(?:\s+(?:آ\s+گیا|آیا|ہو\s+گیا))?|ریٹرن)$", Opts);

    private static string? StatusFromPhrase(string phrase)
    {
        phrase = phrase.Trim();
        if (ShippedPhrase.IsMatch(phrase)) return "shipped";
        if (DeliveredPhrase.IsMatch(phrase)) return "delivered";
        if (PaidPhrase.IsMatch(phrase)) return "paid";
        if (PendingPhrase.IsMatch(phrase)) return "pending";
        if (ReturnedPhrase.IsMatch(phrase)) return "returned";
        return FuzzyStatusWord(phrase);
    }

    private static readonly string[] StatusWords = { "shipped", "delivered", "pending", "returned" };

    /// <summary>A one-word status with a typo ("shiped", "delivred", "pendng"): the status it is a near miss of, else null.</summary>
    private static string? FuzzyStatusWord(string phrase) =>
        phrase.Length < 5 || phrase.Contains(' ') ? null : TextDistance.Closest(phrase, StatusWords, 2);

    private static readonly Regex PriceCurrency = new(@"(?<=[-–=]\s*)(?:rs\.?|pkr)\s*", Opts);
    private static readonly Regex ThousandsComma = new(@"(?<=\d),(?=\d{3}(?!\d))", Opts);

    /// <summary>"Chadar - Rs. 2,200" -> "Chadar - 2200": the currency marker after the dash and thousands commas are dropped before a product line is read.</summary>
    public static string NormalizeProductPriceText(string text) => ThousandsComma.Replace(PriceCurrency.Replace(text, ""), "");

    private static readonly Regex PercentSign = new(@"(\d)\s*%", Opts);
    private static readonly Regex CodeThenValue = new(@"^(?<code>[A-Za-z][A-Za-z0-9_-]{1,29})\s+(?=\d|rs\b)", Opts);

    /// <summary>"EID10 10%" / "EID10 10 percent" / "EID10 Rs.50 flat" -> "EID10, 10 percent" / "EID10, Rs.50 flat" (the format the discount reader expects).</summary>
    public static string NormalizeDiscountSpec(string text) =>
        FlatOff.Replace(CodeThenValue.Replace(PercentSign.Replace(text.Trim(), "$1 percent"), "${code}, "), "${code}, Rs.${n} flat");

    // "SAVE200, 200 off" (no percent sign, no "flat"): an amount off is Rupees, as sellers say "200 off".
    private static readonly Regex FlatOff = new(@"^(?<code>[A-Za-z][A-Za-z0-9_-]{1,29})\s*,\s*(?:rs\.?\s*)?(?<n>\d+)\s*(?:rs\.?|rupay|rupees)?\s*off$", Opts);
    private static readonly Regex CancelOrder = new(@"^cancel\s+(?:order\s+)?#?(\d+)$", Opts);
    private static readonly Regex Undo = new(@"^undo$", Opts);
    private static readonly Regex UndoNote = new(@"^(?:undo\s+note|note\s+undo)$", Opts);
    private static readonly Regex PaymentLink = new(@"^payment\s+link(?:\s+(\d+))?$", Opts);
    private static readonly Regex AddPaymentMethod = new(@"^add\s+payment:\s*(jazzcash|easypaisa|bank|safepay)\s*(?:,\s*(.+))?$", Opts);
    private static readonly Regex UnpaidOrders = new(@"^(?:unpaid\s+orders?|pending\s+payments?|payment\s+due\s+list)$", Opts);
    // "kitne paise baqi hain", "kis ka paisa baqi hai", "baqi paise", "kis ne paise dene hain": the money still owed, in plain words.
    private const string MoneyWord = @"(?:paise|paisa|pesay|paisay|payment|payments|raqam|udhaar|udhar)";
    private static readonly Regex UnpaidOrdersSpoken = new(
        @"^(?:(?:kitne|kitna|kitni|kis\s+(?:ka|ki|ke)|kin\s+(?:ka|ki|ke)|kaun\s+(?:se|sa|si))\s+)?" + MoneyWord + @"\s+(?:baqi|baaqi|baki|baaki|reh\s+gaye|rehte)(?:\s+(?:hain|hai|he|hein))?\s*\??$"
        + @"|^(?:baqi|baaqi|baki|baaki)\s+" + MoneyWord + @"(?:\s+(?:kitne|kitna|dikhao|batao))?\s*\??$"
        + @"|^(?:kis|kin)\s+(?:ne|se)\s+" + MoneyWord + @"\s+(?:dene|lene)\s+(?:hain|hai|he|hein)\s*\??$", Opts);
    // Words that start a sentence about the shop or a period, not a buyer's name ("aaj ka paisa aa gaya", "sab ka payment mil gaya").
    private static readonly Regex CustomerPaidNotAName = new(@"^(?:aaj|kal|sab|sabhi|is|us|order|orders|customer|courier|tcs|leopards|mera|meri|mere|humara|hamara)\b", Opts);
    // "Hina ka paisa aa gaya", "Hina ne paise de diye", "Hina se payment mil gayi": that buyer paid; her unpaid orders are offered as taps.
    private static readonly Regex CustomerPaidSpoken = new(
        @"^(?<n>[\p{L}][\p{L} .'’-]{1,30}?)\s+(?:(?:ka|ki|ke)\s+" + MoneyWord + @"\s+(?:aa|a|mil)|se\s+" + MoneyWord + @"\s+(?:mil|aa|a))\s+(?:gaya|gaye|gayi|gai|gya|gyi|gye)\s*[.!]?$"
        // "Sara ne paise de diye (hain)": no amount said, so her open orders are listed and the reply asks how much (as the AI route does), with no AI call.
        + @"|^(?<n>[\p{L}][\p{L} .'’-]{1,30}?)\s+ne\s+" + MoneyWord + @"\s+(?:de|dey|bhej)\s+(?:diye|diya|di|dia)(?:\s+(?:hain|hai))?\s*[.!]?$", Opts);
    // "Hina ne 1000 diye", "Hina se 1,500 mil gaye": an amount from that buyer, recorded on her open order after YES (the same step the AI route uses).
    private static readonly Regex CustomerPartPaymentSpoken = new(
        @"^(?<n>[\p{L}][\p{L} .'’-]{1,30}?)\s+(?:ne|se)\s+(?:rs\.?\s*)?(?<a>\d{1,3}(?:,\d{3})+|\d{2,7})\s*(?:rs|rupay|rupaye|rupees?|روپے)?\s+"
        + @"(?:de\s+|bhej\s+)?(?:diye|diya|di|dia|bheje|mil\s+(?:gaye|gaya|gayi|gai)|aa\s+(?:gaye|gaya|gayi|gai)|mile)(?:\s+(?:hain|hai))?\s*[.!]?$", Opts);
    private static readonly Regex CodPending = new(@"^cod\s+pending$", Opts);
    private static readonly Regex AddTracking = new(@"^add\s+tracking:\s*(.+?)\s*,\s*(.+)$", Opts);
    private static readonly Regex TrackingLookup = new(@"^(.+?)\s+(?:ka|کا)\s+(?:tracking|ٹریکنگ)$", Opts);
    // Trailing request words are allowed ("Ali ka order khol do", "Ali ka order dikhao bhai"); anything that changes the order (cancel, edit...) is not.
    private static readonly Regex CustomerOrderLookup = new(@"^(.+?)\s+" + Of + @"\s+(?:order|آرڈر)(?:\s+(?:khol\w*|dikha\w*|bata\w*|dekh\w*|show|کھول|دکھا\w*|بتا\w*)(?:\s+(?:de|do|dein|den|dedo|kar|karo|please|plz|bhai|ji|دو|دیں))*)?$", Opts);

    // Receipt settings, order note, email and printer help (ConversationEngine.ReceiptSettings.cs). Anchored and specific so nothing else is caught.
    private static readonly Regex ReceiptSettingsCmd = new(@"^receipts?\s+(?:settings?|options?)$", Opts);
    private static readonly Regex ReceiptDesignCmd = new(@"^(?:receipts?\s+(?:design|customi[sz]e|look|style|layout)|(?:design|customi[sz]e)\s+(?:my\s+)?receipts?|receipt\s+design\s+karo)$", Opts);
    private static readonly Regex ReceiptSizeCmd = new(@"^receipts?\s+(?:size|paper)\s*:?\s*(?<v>.+)$", Opts);
    private static readonly Regex ReceiptFooterCmd = new(@"^receipts?\s+footer\s*:?\s*(?<v>.*)$", Opts | RegexOptions.Singleline); // several lines allowed
    // [\s\S] rather than .: a contact may be typed on several lines, and Opts has no Singleline.
    private static readonly Regex ReceiptHeaderCmd = new(@"^receipts?\s+header\s*:?\s*(?<v>[\s\S]*)$", Opts);
    private static readonly Regex ReceiptContactCmd = new(@"^receipts?\s+contact\s*:?\s*(?<v>[\s\S]*)$", Opts);
    private static readonly Regex OrderNoteCmd = new(@"^(?:note|order\s+note)\s+#?(?<n>\d{1,9})\s*:?\s*(?<t>.*)$", Opts);
    private static readonly Regex SetEmailCmd = new(@"^email\s*:?\s+(?<a>\S+@\S+|off|hata\s*do|hata|remove|delete|clear)$", Opts);
    private static readonly Regex EmailReceiptCmd = new(@"^email\s+(?:the\s+)?(?:receipt|bill|invoice)(?:\s+#?(?<n>\d{1,9}))?(?:\s+(?:to|ko)\s+(?<a>\S+@\S+|buyer|customer))?$", Opts);
    // "email export [orders 30 days] [to addr]" / "email summary [to addr]" (ConversationEngine.EmailReports.cs). No address = the seller's own.
    private static readonly Regex EmailExportCmd = new(@"^email\s+(?:export|excel|xlsx)(?:\s+(?!(?:to|ko)\s)(?<what>.+?))?(?:\s+(?:to|ko)\s+(?<a>\S+@\S+))?$", Opts);
    private static readonly Regex EmailSummaryCmd = new(@"^email\s+(?:summary|hisaab|hisab|khulasa|خلاصہ)(?:\s+(?:to|ko)\s+(?<a>\S+@\S+))?$", Opts);
    private static readonly Regex PrinterHelpCmd =new(@"^(?:printer|thermal\s+printer|(?:print|printer)\s+(?:help|guide|setup))$", Opts);

    // Courier / gateway payouts (ConversationEngine.Payouts.cs): payout 11700 TCS orders 1 2 3 fee 300 | payout pending | payouts | payout skip 12 | payout undo.
    private static readonly Regex PayoutCmd = new(@"^(?:payouts?|settlements?)(?:\s+(?<rest>.+))?$", Opts);
    private static readonly Regex AwaitingPayoutCmd = new(@"^(?:(?:awaiting|pending|baqi|courier|tcs)\s+(?:payouts?|settlements?))$", Opts);
    // Offline / counter sales (ConversationEngine.WalkIn.cs): walkin Frock 2, Stole cash | counter sale 1500 | offline sale Chai - 200 kal.
    private static readonly Regex WalkInCmd = new(@"^(?:walk[\s-]?in(?:\s+(?:sale|order))?|counter\s+sale|offline\s+(?:sale|order)|dukan\s+(?:ki\s+)?sale|dukan\s+par(?!.*(?:adaigi|payment|mosool)))(?:\s+(?<rest>.+))?$", Opts);
    // "order for Sara" / "Sara ke liye order": start an order for a saved customer (ConversationEngine.WalkIn.cs).
    private static readonly Regex NewCustomerOrderCmd = new(@"^(?:➕\s*)?(?:naya|nayi|new)\s+(?:customer|gahak|grahak|client)(?:\s+ka)?(?:\s+order)?$", Opts);
    private static readonly Regex OrderForCmd = new(@"^(?:order\s+for\s+(?<n>.*[^\W\d_].*)|(?<n2>.*[^\W\d_].*?)\s+(?:ke\s+liye|k\s+liye|ko)\s+order(?:\s+(?:banao|banana|dena))?)$", Opts);
    private static readonly Regex PayoutAmountFirst = new(@"^(?:rs\.?\s*)?(?<a>\d[\d,]*(?:\.\d+)?)\s*(?<r>.*)$", Opts);

    // Labels, barcode scanning and the cash drawer (ConversationEngine.Labels.cs / Scan.cs / CashDrawer.cs).
    private static readonly Regex LabelSizeCmd = new(@"^labels?\s+size\s*:?\s*(?<v>.*)$", Opts);
    private static readonly Regex BusinessLabelCmd = new(@"^(?:(?:business|shop|dukan|store)\s+(?:labels?|stickers?)|labels?\s+(?:business|shop|dukan)|stickers?)$", Opts);
    private static readonly Regex ShippingLabelCmd = new(@"^(?:(?:print\s+)?(?:shipping|parcel|courier|order|delivery)\s+|print\s+)?labels?(?:\s+#?(?<n>\d{1,9}))?(?:\s+(?:for\s+|ka\s+)?(?<name>\D.*))?$", Opts);
    private static readonly Regex ScanCmd = new(@"^(?:scan|scanner)(?:\s+(?<v>.+))?$", Opts);
    private static readonly Regex BarcodeRemoveCmd = new(@"^barcode\s+(?:remove|off|hata\w*|delete|clear)\s+(?<name>.+)$", Opts);
    private static readonly Regex BarcodeSetCmd = new(@"^(?:barcode|sku)\s+(?<name>.+?)\s+(?<code>[A-Za-z0-9\-]{4,40})$", Opts);
    private static readonly Regex BarcodeHelpCmd = new(@"^barcodes?$", Opts);
    private const string CashAmount = @"(?<amt>\d[\d,]*(?:\.\d+)?)";
    private static readonly Regex DrawerCmd = new(@"^(?:cash\s*drawer|drawer|galla|gala|cash\s*box|cashbox)(?:\s+(?<act>open|close|status|history|balance|khol\w*|band\w*))?(?:\s+" + CashAmount + @")?(?:\s+(?<note>.+))?$", Opts);
    private static readonly Regex CashOpenCloseCmd = new(@"^cash\s+(?<act>open|close|status|history|balance)(?:\s+" + CashAmount + @")?(?:\s+(?<note>.+))?$", Opts);
    private static readonly Regex CashMoveCmd = new(@"^cash\s+(?<k>in|out|sale|undo|jama|nikala|nikalo|bikri)(?:\s+" + CashAmount + @")?(?:\s+(?<note>.+))?$", Opts);
    private static readonly Regex CashAloneCmd = new(@"^(?:cash|galla)$", Opts);

    private static decimal? ParseCashAmount(Group g) =>
        g.Success && decimal.TryParse(g.Value.Replace(",", ""), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string DrawerAction(string? word)
    {
        var w = (word ?? "").ToLowerInvariant();
        return w.StartsWith("open") || w.StartsWith("khol") ? "open"
            : w.StartsWith("close") || w.StartsWith("band") ? "close"
            : w == "history" ? "history" : "status";
    }

    // "Ali koi customer hai?", "Ali naam ka koi customer hai, yeh mujhe bataen": does this person exist? Answered by the customer search.
    private static readonly Regex CustomerExists = new(@"^(\p{L}[\p{L}\s]{0,30}?)(?:\s+naam\s+" + Of + @")?\s+(?:koi\s+)?customer\s+(?:hai|hain|exist\w*|milta\w*|mil\s+sakta\w*)\b", Opts);
    private static readonly Regex FuzzyStatusUpdate = new(@"^(.+?)\s+" + Of + @"\s+(?:order|آرڈر)\s+.*?(deliver|ship|pending|bhej|return|wapas|wapis|waapas|ڈیلیور|شپ|پینڈنگ|واپس|ریٹرن)", Opts);
    private static readonly Regex CreateDiscount = new(@"^create\s+discount:\s*(.+)$", Opts);
    private static readonly Regex DiscountList = new(@"^discount\s+list$", Opts);
    private static readonly Regex CreateLoyalty = new(@"^create\s+loyalty:\s*(\d+)\s+orders?\s*=\s*(\d+(?:\.\d+)?)\s*(?:%|percent|pc)?\s*off$", Opts);
    private static readonly Regex LoyalCustomers = new(@"^loyal\s+customers?$", Opts);
    private static readonly Regex TrendingProducts = new(@"^trending\s+products?$", Opts);
    private static readonly Regex SlowMovers = new(@"^slow\s+movers?$", Opts);
    private static readonly Regex CustomerFeedbackList = new(@"^customer\s+feedback$", Opts);
    // Roman Urdu and Urdu forms too ("mera account reset kar do", "میرا اکاؤنٹ ری سیٹ کر دیں"); the reset still asks YES first.
    private static readonly Regex ResetAccount = new(
        @"^(reset|delete)\s+account$|^account\s+(reset|delete)$|^(?:(?:mera|meri|mere)\s+)?account\s+(?:reset|delete)(?:\s+kar\s*(?:do|dein|den|dijiye))?$|^(?:میرا\s+)?اکا[ؤو]نٹ\s+(?:ری\s*سیٹ|حذف)(?:\s*کر\s*(?:دیں|دو|دیجیے))?$", Opts);
    private static readonly Regex Feedback = new(@"^feedback:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    private static readonly Regex Broadcast = new(@"^broadcast:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    // "Lawn Suit - 3500" / "Lawn suite-3500" / "Frock = 1800" with no command prefix. The name has no digits,
    // commas or colons, so real orders ("Sara, 1 frock, 0300...") never match.
    private static readonly Regex BareProductLine = new(@"^([^\d,:\n]{2,50}?)\s*[-–=]\s*(\d{1,7}(?:\.\d+)?)$", Opts);
    // Names with digits ("3 Piece Lawn Suit", "Design 1203", "Lawn Suit 2-piece"): the same line shapes, but the name must look like a product, not a
    // bookkeeping / address fragment ("order 12 - 500", "House 5 - 300").
    private static readonly Regex BareProductLineDigits = new(@"^([^,:\n]{2,50}?)\s*[-–=]\s*(?:rs\.?\s*)?(\d{1,7}(?:\.\d+)?)$", Opts);
    private static readonly Regex DigitNameBlocked = new(
        @"^(?:order|orders|order\s*id|rs|pkr|price|qty|quantity|stock|house|street|st|flat|plot|room|phone|mobile|no|number|id|mark|cancel|edit|delete|remove|discount|code|total|paid|advance|delivery|expense|cash|payout|courier|label|receipt|note|barcode|scan)\b", Opts);
    private static bool DigitNameLooksLikeProduct(string name) =>
        name.Count(char.IsLetter) >= 3 && !Regex.IsMatch(name, @"[-–=]\s*(?:rs\.?\s*)?\d{2,}") && !DigitNameBlocked.IsMatch(name.Trim()) && !IsAddressFragment(name.Trim());
    private static readonly HashSet<string> BookkeepingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "price", "prices", "discount", "discounts", "qty", "quantity", "stock", "delivery", "advance", "cost", "total", "amount", "rate",
        "keemat", "kam", "less", "dc", "tadaad", "paid", "payment", "expense", "expenses", "kharcha", "loss", "nuqsan", "wage", "salary", "tankhwah", "customer", "phone", "address", "city",
        "order", "orders", "report", "reports"
    };
    // Address fragments typed as "Sector F-10" or "House 500, Street 10": a single word, or a word plus a letter/number.
    private static readonly HashSet<string> AddressWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "house", "ghar", "street", "gali", "sector", "block", "plot", "flat", "road", "phase", "floor", "mohalla", "colony", "near", "no"
    };
    private static readonly Regex AddressNumber = new(@"^(?:[a-z]|\d+)$", Opts);
    private static bool IsAddressFragment(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            1 => AddressWords.Contains(parts[0]),
            2 => AddressWords.Contains(parts[0]) && AddressNumber.IsMatch(parts[1]),
            _ => false,
        };
    }
    // Weight/pack products: "Sugar 5 kg - 500", "Rice 10kg - 1200", "Eggs 1 dozen - 400".
    private static readonly Regex UnitProductLine = new(@"^([^\d,:\n]{2,50}?)\s+(\d+(?:\.\d+)?)\s*([a-z]+)\s*[-–=]\s*(\d{1,7}(?:\.\d+)?)$", Opts);
    private static readonly Regex NameWithUnit = new(@"^(.+?)\s+(\d+(?:\.\d+)?)\s*([a-z]+)$", Opts);

    public static string? NormalizeUnit(string raw) => UnitRegistry.Normalize(raw);

    public static bool TryParseProductLine(string line, out string name, out decimal price)
    {
        var ok = TryParseProductLine(line, out ProductLine? product);
        name = product?.Name ?? "";
        price = product?.Price ?? 0;
        return ok;
    }

    // Colours a seller writes after a product name ("Lipstick mattr red - 950"): the last word is the variant, the rest is the name.
    private static readonly HashSet<string> ColourWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "red", "white", "black", "blue", "green", "pink", "gold", "silver", "brown", "grey", "gray", "yellow", "purple",
        "orange", "maroon", "navy", "cream", "beige", "magenta", "peach", "lilac", "ivory", "teal"
    };

    private static ProductLine SplitColourWord(ProductLine product)
    {
        var words = product.Name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2 || !ColourWords.Contains(words[^1]) || product.Extras?.Color is not null) return product;
        var extras = product.Extras ?? new ProductExtras(null, null, null, null, null, null, null);
        return product with { Name = string.Join(' ', words[..^1]), Extras = extras with { Color = words[^1] } };
    }

    private static readonly Regex ProductDetailWithoutComma = new(
        @"^([^,;|]*?[-–=]\s*(?:rs\.?\s*)?\d[\d.]*)\s+(stock|cost|color|colour|size|category|sku)\b", Opts);

    // "Polo Shirt - 500, cost 300, stock 10": the first number is the sale price, the rest are comma/semicolon/pipe separated details.
    private static readonly Regex ProductWithDetailsDigits = new(@"^([^,;:|\n]{2,50}?)\s*[-–=]\s*(?:rs\.?\s*)?(\d{1,7}(?:\.\d+)?)\s*[,;|]\s*(.+)$", Opts);
    private static readonly Regex ProductWithDetails = new(@"^([^\d,;:|\n]{2,50}?)\s*[-–=]\s*(?:rs\.?\s*)?(\d{1,7}(?:\.\d+)?)\s*[,;|]\s*(.+)$", Opts);
    private static readonly Regex KnownDetail = new(
        @"^(?<key>price[ ]+[abc]|cost price|purchase price|kharid price|buying price|cost|purchase|kharid|khareed|buy|buying|stock|quantity|qty|tadad|maal|colour|colours|color|colors|rang|size|sizes|category|qism|kism|sku)\b\s*[:=]?\s*(?<val>.+)$", Opts);
    private static readonly Regex AttributeDetail = new(@"^(?<key>[^\d:=]{2,30}?)\s*:\s*(?<val>.+)$", Opts);

    // The words sellers use for who supplied/made/sorted a product, folded onto one stored name so "vendor: X" and "supplier: X" group together.
    private static readonly Dictionary<string, string> DetailAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["category"] = "category", ["categories"] = "category", ["qism"] = "category", ["kism"] = "category",
        ["vendor"] = "vendor", ["vendors"] = "vendor", ["supplier"] = "vendor", ["suppliers"] = "vendor", ["wholesaler"] = "vendor", ["wholesalers"] = "vendor",
        ["dealer"] = "vendor", ["dealers"] = "vendor",
        ["manufacturer"] = "manufacturer", ["manufacturers"] = "manufacturer", ["maker"] = "manufacturer", ["makers"] = "manufacturer", ["mfg"] = "manufacturer",
        ["company"] = "manufacturer", ["companies"] = "manufacturer", ["factory"] = "manufacturer",
        ["department"] = "department", ["dept"] = "department", ["section"] = "department",
        ["brand"] = "brand",
    };

    /// <summary>"Supplier" -> "vendor", "Dept" -> "department"; any other name is returned as written (trimmed).</summary>
    public static string CanonicalDetailName(string name)
    {
        var trimmed = name.Trim();
        return DetailAliases.TryGetValue(trimmed, out var canonical) ? canonical : trimmed;
    }

    // "products vendor Ali Traders", "catalog category Shirts", "products by department": list the catalog filtered on one detail.
    // Without a value it lists the values in use. Text = canonical field, Text2 = value (null = list values).
    private static readonly Regex CatalogFilter = new(
        @"^(?:products?|catalog|items?)\s+(?:by\s+|ka\s+)?(?<f>categor(?:y|ies)|qism|kism|vendors?|suppliers?|wholesalers?|dealers?|manufacturers?|makers?|mfg|company|companies|factory|department|dept|section|brand)s?\b\s*[:=]?\s*(?<v>.*)$", Opts);

    // A space separates "sizes S M L"; with a slash written, only the slash does, so "Off White" and "Free Size" stay whole.
    private static char[] PluralSeparators(string value) => value.Contains('/') ? new[] { '/' } : new[] { ',', '/', ' ' };

    private static bool TryParseProductDetails(string rest, out ProductExtras? extras)
    {
        extras = null;
        decimal? cost = null; int? stock = null;
        decimal? priceA = null, priceB = null, priceC = null;
        string? category = null, size = null, color = null, sku = null;
        IReadOnlyList<string>? sizeList = null, colorList = null;
        Dictionary<string, string>? attributes = null;
        var any = false;

        foreach (var part in rest.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (KnownDetail.Match(part) is { Success: true } known)
            {
                var key = known.Groups["key"].Value.ToLowerInvariant();
                var value = known.Groups["val"].Value.Trim();
                var number = Regex.Match(value.Replace(",", ""), @"^(?:rs\.?\s*)?(\d{1,7})(?:\.\d+)?$", RegexOptions.IgnoreCase);
                switch (key)
                {
                    case "cost" or "cost price" or "purchase" or "purchase price" or "kharid" or "khareed" or "kharid price" or "buy" or "buying" or "buying price":
                        if (!number.Success) return false;
                        cost = decimal.Parse(Regex.Match(value.Replace(",", ""), @"\d+(?:\.\d+)?").Value, System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case "stock" or "qty" or "quantity" or "tadad" or "maal":
                        if (!number.Success) return false;
                        stock = int.Parse(number.Groups[1].Value);
                        break;
                    case "price a" or "price b" or "price c":
                        // "price B 450": the buyer price group B (see ApplyBuyerPriceGroupAsync), not the regular price.
                        if (!number.Success) return false;
                        var level = decimal.Parse(Regex.Match(value.Replace(",", ""), @"\d+(?:\.\d+)?").Value, System.Globalization.CultureInfo.InvariantCulture);
                        if (key == "price a") priceA = level;
                        else if (key == "price b") priceB = level;
                        else priceC = level;
                        break;
                    case "color" or "colour" or "rang": color = value; break;
                    case "colors" or "colours":
                        // "colours white black" / "colours: white, black": several colours, one listing each; one colour is just that colour.
                        var colours = value.Split(PluralSeparators(value), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (colours.Length > 1) colorList = colours;
                        else color = value;
                        break;
                    case "size" or "sizes":
                        // "size: S, M, L" is several sizes: one listing each (the same variants the AI path makes); one size is just that size.
                        // "sizes S M L XL" (plural, spaces) is the same list.
                        var sizes = value.Split(key == "sizes" ? PluralSeparators(value) : new[] { ',', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (sizes.Length > 1) sizeList = sizes;
                        else size = value;
                        break;
                    case "category" or "qism" or "kism": category = value; break;
                    default: sku = value; break;
                }
            }
            else if (AttributeDetail.Match(part) is { Success: true } attribute)
            {
                // Any other detail must be written "name: value" so ordinary words are never mistaken for an attribute.
                var name = CanonicalDetailName(attribute.Groups["key"].Value);
                if (name == "category") category = attribute.Groups["val"].Value.Trim();
                else (attributes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[name] = attribute.Groups["val"].Value.Trim();
            }
            else return false;
            any = true;
        }

        if (!any) return false;
        extras = new ProductExtras(cost, stock, category, size, color, sku, attributes, priceA, priceB, priceC, ColorList: colorList, SizeList: sizeList);
        return true;
    }

    public static bool TryParseProductLine(string line, out ProductLine? product)
    {
        if (!ParseProductLineCore(line, out product)) return false;
        product = ApplyUnitAttribute(SplitColourWord(product!));
        // "Frock - -5" (name "Frock -", price 5) is a typo, not a product: never saved. (A price of 0 stays allowed: free sample products.)
        var name = product!.Name.Trim();
        if (!name.Any(char.IsLetter) || name.EndsWith('-') || name.EndsWith('–') || name.EndsWith('='))
        {
            product = null;
            return false;
        }
        return true;
    }

    /// <summary>
    /// "Lawn - 3500, unit: thaan": the unit the seller names. A known unit word is mapped; any other short word (letters only, 2 to 15) is kept as typed.
    /// Without "unit:" the line keeps its unit (piece). The unit attribute is taken out of the other attributes.
    /// </summary>
    private static ProductLine ApplyUnitAttribute(ProductLine product)
    {
        var attributes = product.Extras?.Attributes;
        if (attributes is null || !attributes.TryGetValue("unit", out var word)) return product;
        var unit = NormalizeUnit(word) ?? (word.Trim() is { Length: >= 2 and <= 15 } typed && typed.All(c => char.IsLetter(c) || c == ' ') ? typed.ToLowerInvariant() : null);
        if (unit is null) return product;
        var rest = attributes.Where(kv => !kv.Key.Equals("unit", StringComparison.OrdinalIgnoreCase)).ToDictionary(kv => kv.Key, kv => kv.Value);
        return product with { UnitType = unit, Extras = product.Extras! with { Attributes = rest.Count == 0 ? null : rest } };
    }

    // "160 per kg", "160/kg", "Rs.160 per dozen": the price of one unit, the words after it (", stock 50") kept.
    private static readonly Regex PricePerUnit = new(
        @"^(?<head>[^,;|\n]*?[-–=]\s*(?:rs\.?\s*)?\d[\d.]*)\s*(?:rs\.?|rupees?|rupay|rupaye)?\s*(?:per\s+|/\s*)(?<u>[a-z]+)(?![a-z\d])\.?(?<rest>.*)$", Opts);

    /// <summary>
    /// "Sugar - 160 per kg, stock 50": the same product line without the unit words, sold by one of that unit. A pack in the name wins when the
    /// price is for that pack ("Atta 10kg - 1400 per bag"); a price per kg of a 10 kg pack is two different prices, so it is not read here.
    /// </summary>
    private static bool ParseProductLineCore(string line, out ProductLine? product)
    {
        product = null;
        var per = PricePerUnit.Match(NormalizeProductPriceText(line.Trim()));
        if (!per.Success || NormalizeUnit(per.Groups["u"].Value) is not { } perUnit) return ParsePlainProductLine(line, out product);
        if (!ParsePlainProductLine(per.Groups["head"].Value + per.Groups["rest"].Value, out product)) return false;
        if (product!.UnitType == "piece") product = product with { UnitType = perUnit, UnitQty = 1 };
        else if (product.UnitType == perUnit && product.UnitQty != 1)
        {
            product = null;
            return false;
        }
        return true;
    }

    private static bool ParsePlainProductLine(string line, out ProductLine? product)
    {
        product = null;
        var text = NormalizeProductPriceText(line.Trim());
        // "Lipstick - 950 stock 1000": a detail word after the price is enough; the comma is optional.
        text = ProductDetailWithoutComma.Replace(text, "$1, $2");

        var detailed = ProductWithDetails.Match(text);
        if (detailed.Success && TryParseProductDetails(detailed.Groups[3].Value, out var extras))
        {
            product = new ProductLine(detailed.Groups[1].Value.Trim(), decimal.Parse(detailed.Groups[2].Value), "piece", 1, extras);
            return true;
        }
        detailed = ProductWithDetailsDigits.Match(text);
        if (detailed.Success && DigitNameLooksLikeProduct(detailed.Groups[1].Value) && TryParseProductDetails(detailed.Groups[3].Value, out extras))
        {
            product = SplitUnit(detailed.Groups[1].Value, decimal.Parse(detailed.Groups[2].Value)) with { Extras = extras };
            return true;
        }
        var m = UnitProductLine.Match(text);
        if (m.Success && NormalizeUnit(m.Groups[3].Value) is { } unit)
        {
            // "Lawn Suit 3 Piece - 4500" is a 3-piece suit (one item), not a pack of three: a piece count stays in the name.
            product = unit == "piece"
                ? new ProductLine($"{m.Groups[1].Value.Trim()} {m.Groups[2].Value} {m.Groups[3].Value}", decimal.Parse(m.Groups[4].Value), "piece", 1)
                : new ProductLine(m.Groups[1].Value.Trim(), decimal.Parse(m.Groups[4].Value), unit, decimal.Parse(m.Groups[2].Value));
            return true;
        }

        m = BareProductLine.Match(text);
        if (!m.Success && BareProductLineDigits.Match(text) is { Success: true } digits && DigitNameLooksLikeProduct(digits.Groups[1].Value))
        {
            product = SplitUnit(digits.Groups[1].Value, decimal.Parse(digits.Groups[2].Value));
            return true;
        }
        if (!m.Success || m.Groups[1].Value.Trim().Length == 0) return false;
        // "Price -500", "Qty -1": a bookkeeping word with a number is a failed instruction (the minus sign is not a separator), not a product.
        if (BookkeepingWords.Contains(m.Groups[1].Value.Trim())) return false;
        if (IsAddressFragment(m.Groups[1].Value.Trim())) return false;
        product = new ProductLine(m.Groups[1].Value.Trim(), decimal.Parse(m.Groups[2].Value), "piece", 1);
        return true;
    }

    /// <summary>"Lawn 400": a name and a price with no separator. Used only while the catalog is being set up, where a bare name and number is a product.</summary>
    public static bool TryParseSpacedProductLine(string line, out ProductLine? product)
    {
        product = null;
        var m = SpacedPriceLine.Match(line.Trim());
        if (!m.Success) return false;
        var name = m.Groups[1].Value.Trim();
        // "stock Frock 20" is a command: a command word starting the name disqualifies it.
        if (BookkeepingWords.Contains(name.Split(' ')[0]) || IsAddressFragment(name)) return false;
        product = new ProductLine(name, decimal.Parse(m.Groups[2].Value), "piece", 1);
        return true;
    }

    /// <summary>"Sugar 5 kg" -> (Sugar, kg, 5); a name without a recognised unit is a single piece.</summary>
    public static ProductLine SplitUnit(string name, decimal price)
    {
        var m = NameWithUnit.Match(name.Trim());
        // A piece count ("Lawn Suit 3 Piece", "Bedsheet 2 pcs") names the item, not a pack: it stays in the name, one piece.
        return m.Success && NormalizeUnit(m.Groups[3].Value) is { } unit && unit != "piece"
            ? new ProductLine(m.Groups[1].Value.Trim(), price, unit, decimal.Parse(m.Groups[2].Value))
            : new ProductLine(name.Trim(), price, "piece", 1);
    }

    // "add discount" / "new product" with no details: show the exact format instead of guessing via the AI.
    private static readonly Regex DetailedForm = new(@"^(?:add\s+)?(product|customer|order)\s*\(\s*detailed\s*\)$|^new\s+(order)\s*\(\s*detailed\s*\)$", Opts);
    private static readonly Regex NewOrderHelp = new(@"^(?:new|naya|nya|add|create|make)\s+orders?$|^(?:naya\s+order\s+banao|order\s+bana\s+do)$|^نیا\s+آرڈر$|^(?:naya\s+)?orders?\s+(?:add|darj|likhna|karna|dalna)(?:\s+(?:karna|karni|hai|karein|krna))*$", Opts);
    // Any wording that asks to start a new order with no order details ("naya order bana dein", "aaj ki tareekh ka naya order bana do",
    // "یہ ایک نیا آرڈر بنا دیں"): an order noun + a create verb, and nothing that makes it another command (a number, a question,
    // edit / cancel / report words, a buyer or product word). Extra words such as a date are ignored.
    private static readonly Regex NewOrderNoun = new(@"(?<!\p{L})orders?(?!\p{L})|آرڈر|اڈر", Opts);
    private static readonly Regex NewOrderVerb = new(@"(?<!\p{L})(?:bana\p{L}*|bnao|bna\p{L}*|create|make|add|naya|nayi|nya|new|likh\p{L}*|darj\p{L}*|daal\p{L}*|dal\s*(?:do|dein|den|o|ein)|kar\s*(?:do|dein|den|o|ein)|karein|start|shuru\p{L}*)(?!\p{L})|بنا\p{L}*|بنائ\p{L}*|بناو\p{L}*|لکھ\p{L}*|درج|ڈال\p{L}*|کر\s*دیں|کریں|کر\s*دو|شروع", Opts);
    // Words that make a create-sentence into another command (a question, a lookup, an edit, a status change, a number).
    private const string NotActionWords = @"\p{Nd}|[?؟]|(?<!\p{L})(?:edit|cancel|khatam|khtam|radd|mark|status|delete|undo|receipt|label|summary|list|kitn\p{L}*|kya|kab|kaun\p{L}*|show|dikhao|dekh\p{L}*|search|find|talash|khoj|dhoond\p{L}*|dhund\p{L}*|remove|hata\p{L}*|track\p{L}*|return\p{L}*|wapas|shipped|delivered|paid|advance|bhej\p{L}*|forward|export|total|courier|payout)(?!\p{L})|(?<!\p{L})(?:chahte|chahti|chahta|chahiye|hain|kehna|kehte)(?!\p{L})|ترمیم|منسوخ|حذف|دکھ|کیا|کتن|کب|کون|رسید|لیبل|خلاصہ|فہرست|ختم|تلاش|ڈھونڈ|کھوج";
    // A short request to start something ("naya expense bana do", "expense add karna hai"), not a statement about it ("ek naya product hai").
    private static readonly Regex NotCreateHelpRequest = new(NotActionWords + @"|(?<!\p{L})(?:ye|yeh|jo|ke|ki|ek)(?!\p{L})|(?<!(?:karna|karni|karne|likhna|likhni|likhein|likho) )(?<!\p{L})hai(?!\p{L})"
        + @"|(?<!\p{L})(?:transaction|purchase|khareedari|lain\s+dain|delivery|date|maloom|bill|بل)(?!\p{L})|خریداری|لین\s+دین|قرض|معلوم|ڈیلیوری", Opts);
    // Nouns that belong to another command when they are the subject of an order sentence; "update" and "free" (delivery) change one, they do not start one.
    private static readonly Regex NotNewOrderRequest = new(NotActionWords + @"|(?<!\p{L})hai(?!\p{L})|(?<!\p{L})(?:update|free|report|reports|expenses?|stock|discount|profit|munafa|margin|cost|products?|catalog|customers?|walk-?in|counter)(?!\p{L})|رپورٹ|کسٹمر|گاہک|اپ\s*ڈیٹ|فری|مفت|"
        // an existing order ("to the order", "اس آرڈر میں"), its price / lines / shipping, a supplier purchase, a delivery mark or a restore
        + @"(?:to|in|on|from)\s+the\s+order|order\s+(?:mein|me)(?!\p{L})|آرڈر\s+میں|(?<!\p{L})(?:is|us)\s+order\s+(?:ki|ko|ka|par|se)(?!\p{L})|اس\s+آرڈر\s+(?:کی|کو|کا|پر|سے)"
        + @"|(?<!\p{L})(?:price|shipping|charges|ikhrajaat|purchase|khareedari|line|saaf|hazf|bahaal|close|band|baghair|بند|بغیر)(?!\p{L})|قیمت|شپنگ|اخراجات|خریداری|لائن|صاف|بحال|پہنچ|نشان", Opts);
    private static bool IsNewOrderRequest(string message) =>
        message.Length <= 120 && NewOrderNoun.IsMatch(message) && NewOrderVerb.IsMatch(message) && !NotNewOrderRequest.IsMatch(message);

    // "naya customer bana dein", "expense add karna hai", "wages ka form", "losses likhni hain" with no details: the how-to for that noun.
    private static readonly (string Topic, Regex Noun)[] CreateHelpNouns =
    {
        ("customer", new(@"(?<!\p{L})(?:customers?|clients?|grahak\p{L}*)(?!\p{L})|کسٹمر|گاہک|کلائنٹ", Opts)),
        ("product", new(@"(?<!\p{L})(?:products?|items?)(?!\p{L})|پروڈکٹ|آئٹم", Opts)),
        ("expense", new(@"(?<!\p{L})(?:expenses?|kharch\p{L}*|kharcha)(?!\p{L})|خرچ\p{L}*", Opts)),
        ("wage", new(@"(?<!\p{L})(?:wages?|salary|salaries|tankhwah|tankhah)(?!\p{L})|تنخواہ", Opts)),
        ("loss", new(@"(?<!\p{L})(?:loss|losses|nuqsan|nuksan|damage)(?!\p{L})|نقصان", Opts)),
        ("report", new(@"(?<!\p{L})reports?(?!\p{L})|رپورٹ", Opts)),
        ("payment", new(@"(?<!\p{L})payments?(?!\p{L})|پیمنٹ|ادائیگی", Opts)),
    };
    private static ParsedCommand? TryParseCreateHelp(string message)
    {
        if (message.Length > 60 || NotCreateHelpRequest.IsMatch(message) || !NewOrderVerb.IsMatch(message) || NewOrderNoun.IsMatch(message)) return null;
        var topics = CreateHelpNouns.Where(n => n.Noun.IsMatch(message)).Select(n => n.Topic).Distinct().ToList();
        if (topics.Count != 1) return null;
        return topics[0] == "customer"
            ? new ParsedCommand { Kind = CommandKind.DetailedForm, Text = "customer" }
            : new ParsedCommand { Kind = CommandKind.HowTo, Text = topics[0] };
    }

    private static readonly Regex HowTo =new(@"^(?:add|new|create|make)\s+(discount|product|payment|loyalty|tracking)s?$", Opts);

    /// <summary>"add product" typed or tapped ("🛍️ Add product"): a how-to found by the anchored syntax, not by the loose how-to rules.</summary>
    internal static bool IsExactHowTo(string message) =>
        TryParse(message) is { Kind: CommandKind.HowTo }
        && HowTo.IsMatch(LeadingSymbols.Replace(InputTextNormalizer.Normalize(message).Trim(), "").Trim());
    // Spoken/Roman Urdu "[ek HBL 50 ka] discount naya bana dein" / "ڈسکاؤنٹ نیا بنا دیں": same as "create discount" with no details.
    private static readonly Regex NaturalCreateDiscount = new(
        @"^(?:[^\n,:]{0,40}?\s)?(?:(?:naya|nya|new|نیا)\s+)?(?:discount|ڈسکاؤنٹ)\s+(?:(?:naya|nya|new|نیا)\s+)?(?:bana\w*(?:\s+(?:do|dein|den|dijiye|karo))?|add\s+kar\w*|بنا\w*(?:\s*(?:دیں|دو))?)[.!۔\s]*$", Opts);

    private static readonly Regex SafepayId = new(@"^safepay\s+id:\s*(.+)$", Opts);

    // Large-catalog onboarding path (Setup Effort spec): seller fills a Google Sheet template
    // and sends the share link back instead of typing 50+ products one by one.
    private static readonly Regex CatalogSheetLink = new(@"https://docs\.google\.com/spreadsheets/d/[A-Za-z0-9_-]+[^\s]*", Opts);

    // Screens 5d-5..5d-10: Instagram comment leads and buyer support queries.
    // The seller asks to reach the people behind the bot. "contact support [what it is about]" is the typed form the intent catalog builds.
    private static readonly Regex ContactSupportCmd = new(@"^(?:contact\s+support(?:\s*[:\-]?\s+(?<topic>.+))?|support|helpline|رابطہ\s+سپورٹ)$", Opts | RegexOptions.Singleline);
    private static readonly Regex SupportQueries =new(@"^(?:support\s+quer(?:y|ies)|customer\s+quer(?:y|ies)|open\s+quer(?:y|ies)|queries)$", Opts);
    private static readonly Regex ResolveSupportQuery = new(@"^mark\s+(?:query\s+)?(\d+)\s+(?:as\s+)?(?:resolved|solved|done)$", Opts);
    private static readonly Regex ReplySupportQuery = new(@"^reply\s+(\d+)(?:\s*:\s*(.+))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    private static readonly Regex ConnectInstagram = new(@"^(?:connect|link)\s+(?:instagram|insta|ig)$|^(?:instagram|insta|ig)\s+(?:connect|link)$", Opts);
    private static readonly Regex DisconnectInstagram = new(@"^(?:disconnect|unlink)\s+(?:instagram|insta|ig)$", Opts);
    private static readonly Regex CommentLeads = new(@"^(?:comment\s+leads?|leads|ig\s+leads?|instagram\s+leads?)$", Opts);
    private static readonly Regex LeadAction = new(@"^lead\s+#?(\d+)\s+(converted|convert|followed\s*up|follow\s*up|dismiss(?:ed)?|spam)(?:\s+(?:order\s+)?#?(\d+))?$", Opts);
    private const string AskedVerb = @"(?:poocha|pucha|puchha|poochha|puocha|pooch\s+raha|pooch\s+rahi|pooch\s+rahe|asked)(?:\s+(?:hai|he|tha|thi))?";
    private const RegexOptions QueryOpts = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline;
    // "mera order kab tak aayega? — Bilal ne poocha" (any punctuation separator: -, –, —, ?, …)
    private static readonly Regex QueryThenAsker = new(@"^(?<q>.+?)\s*[^\p{L}\p{N}\s]+\s*(?<name>[\p{L}][\p{L} .]{0,39}?)\s+ne\s+" + AskedVerb + @"[.!]*$", QueryOpts);
    // "Bilal ne poocha: mera order kab aayega?"
    private static readonly Regex AskerThenQuery = new(@"^(?<name>[\p{L}][\p{L} .]{0,39}?)\s+ne\s+" + AskedVerb + @"\s*[:\-—–]\s*(?<q>.+)$", QueryOpts);
    // "query: Bilal, mera order kab aayega?"
    private static readonly Regex QueryPrefix = new(@"^(?:customer\s+)?(?:query|sawal)\s*:\s*(?<name>[^,\n]{2,40}?)\s*,\s*(?<q>.+)$", QueryOpts);

    /// <summary>A buyer question the seller forwarded, in one of the fixed shapes above; the AI catches looser phrasings.</summary>
    public static bool TryParseForwardedQuery(string message, out string customerName, out string question)
    {
        foreach (var regex in new[] { QueryThenAsker, AskerThenQuery, QueryPrefix })
        {
            var m = regex.Match(message.Trim());
            if (!m.Success) continue;
            customerName = m.Groups["name"].Value.Trim();
            question = m.Groups["q"].Value.Trim();
            if (customerName.Length > 0 && question.Length > 0) return true;
        }
        customerName = question = "";
        return false;
    }

    // Handler contract: Text2 starts with "deliver" / "ship" / "pending".
    private static string FuzzyStatusKeyword(string word)
    {
        word = word.ToLowerInvariant();
        if (word.ToLowerInvariant() is "return" or "wapas" or "wapis" or "waapas" or "واپس" or "ریٹرن") return "return";
        return word.StartsWith("deliver") || word == "ڈیلیور" ? "deliver"
            : word.StartsWith("ship") || word.StartsWith("bhej") || word == "شپ" ? "ship"
            : "pending";
    }

    // Eastern Arabic-Indic (٠-٩) and Extended (۰-۹) digits that Urdu keyboards produce -> ASCII, so "آرڈر ۳ شپ ہو گیا" parses.
    internal static string NormalizeDigits(string text)
    {
        if (!text.Any(c => c is >= '\u0660' and <= '\u0669' or >= '\u06F0' and <= '\u06F9')) return text;
        return string.Create(text.Length, text, (span, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var c = src[i];
                span[i] = c is >= '\u0660' and <= '\u0669' ? (char)('0' + (c - '\u0660'))
                    : c is >= '\u06F0' and <= '\u06F9' ? (char)('0' + (c - '\u06F0'))
                    : c;
            }
        });
    }

    // Words a speaker (or a speech-to-text transcript) puts in front of a command: "acha, orders today", "bhai suno order 3 shipped".
    // Not "zara": it is also a common first name ("Zara ka order").
    private static readonly Regex LeadingFiller = new(
        @"^(?:(?:assalam(?:u|o)?\s*(?:o\s*)?alaikum|asalam\s*o\s*alaikum|salam|hello(?:\s+bot)?|hey|hi|acha|accha|achha|bhai(?:jan)?|jee|ji|umm+|um+|uh+|hmm+|suno|yaar|please|plz|dekho|okay\s+so|ok\s+so|haan\s+to|bot|اچھا|بھائی|سنو|جی|سلام|ہیلو)(?![\p{L}\p{N}])[\s,.:!-]*)+", Opts);
    private static readonly Regex TrailingPunctuation = new(@"[\s.!?,;:…،۔؟]+$", RegexOptions.Compiled);

    // A spoken negation, question or plan ("deliver nahi hua", "kab ship hoga", "kya deliver ho gaya", "abhi tak pending hai"): it reports or asks
    // about a status, it does not set one.
    private static readonly Regex NotAStatusChange = new(
        @"(?<![\p{L}\p{N}])(?:nahi|nahin|nai|nhi|nah|mat|na\s+hua|na\s+hui|kab|kya|kyun|kyu|kaise|kahan|kaha|kidhar|kitne|when|why|not|abhi\s+tak|hoga|hogi|hongay|honge|chahiye|should|was|has|did|will)(?![\p{L}\p{N}])|\?|؟|نہیں|نہ|کب|کیا|کیوں|کہاں|گا(?![\p{L}])|گی(?![\p{L}])", Opts);

    /// <summary>
    /// Parses a typed or transcribed message into a command. Leading fillers ("acha", "bhai", "please") and trailing sentence punctuation
    /// (speech-to-text ends sentences with "." or "?") are ignored; a question mark also stops a status question from being read as an update.
    /// </summary>
    // Seller-defined attributes (English / Roman Urdu / Urdu-script words, same word order): "add field product Fabric",
    // "remove field customer Birthday", "fields", "fields product Frock", "set product Frock Fabric = Cotton", "set product Frock".
    // Text = product|customer|order, Text2 = field name / record, Text3 = value.
    private const string FieldEntity = @"(?<e>products?|customers?|orders?|پروڈکٹ|پراڈکٹ|مصنوعات|کسٹمر|گاہک|آرڈر)";
    private const string FieldWord = @"(?:custom\s+)?(?:fields?|attributes?|فیلڈز?|خصوصیت|خصوصیات)";
    private const string OptionWord = @"(?:options?|choices?|آپشنز?|انتخاب)";
    private const string AddVerb = @"(?:add|new|create|naya|nayi|نیا|نئی|شامل(?:\s+کریں)?|بنائیں)";
    private const string RemoveVerb = @"(?:remove|delete|del|hatao|ہٹائیں|ہٹاؤ|حذف(?:\s+کریں)?)";
    private static readonly Regex CustomFieldAddA = new(@"^(?:(?:add|new|create|naya|nayi|نیا|نئی|شامل)\s+" + FieldWord + @"|" + FieldWord + @"\s+" + AddVerb + @")\s+(?:for\s+|to\s+)?" + FieldEntity + @"\s*[:\-]?\s*(?<n>.+)$", Opts);
    private static readonly Regex CustomFieldAddB = new(@"^(?:add|new|create|naya|nayi|نیا|نئی|شامل)\s+" + FieldEntity + @"\s+" + FieldWord + @"\s*[:\-]?\s*(?<n>.+)$", Opts);
    private static readonly Regex CustomFieldRemoveA = new(@"^(?:" + RemoveVerb + @"\s+" + FieldWord + @"|" + FieldWord + @"\s+" + RemoveVerb + @")\s+(?:for\s+|from\s+)?" + FieldEntity + @"\s*[:\-]?\s*(?<n>.+)$", Opts);
    private static readonly Regex CustomFieldRemoveB = new(@"^" + RemoveVerb + @"\s+" + FieldEntity + @"\s+" + FieldWord + @"\s*[:\-]?\s*(?<n>.+)$", Opts);
    private static readonly Regex CustomFieldList = new(@"^(?:my\s+|show\s+)?(?:custom\s+)?(?:fields|attributes|فیلڈز|خصوصیات)$", Opts);
    private static readonly Regex CustomFieldShow = new(@"^(?:custom\s+)?(?:fields|attributes|فیلڈز|خصوصیات)\s+(?:of\s+|for\s+)?" + FieldEntity + @"\s+(?<r>.+)$", Opts);
    private static readonly Regex CustomFieldSet = new(@"^(?:set|سیٹ)\s+" + FieldEntity + @"\s+(?<l>[^=:]+?)\s*[=:]\s*(?<v>.+)$", Opts);
    private static readonly Regex CustomFieldPick = new(@"^(?:set|سیٹ)\s+" + FieldEntity + @"\s+(?<l>[^=:]+)$", Opts);
    private static readonly Regex CustomFieldPickLast = new(@"^(?:set\s+fields?|فیلڈ\s+سیٹ\s+کریں|فیلڈز\s+سیٹ\s+کریں)$", Opts);
    private static readonly Regex CustomFieldOptionAdd = new(@"^" + AddVerb + @"\s+" + OptionWord + @"\s+(?:for\s+|to\s+)?" + FieldEntity + @"\s+(?<l>[^=:]+?)\s*[=:]\s*(?<v>.+)$", Opts);
    private static readonly Regex CustomFieldOptionRemove = new(@"^" + RemoveVerb + @"\s+" + OptionWord + @"\s+(?:for\s+|from\s+)?" + FieldEntity + @"\s+(?<l>[^=:]+?)\s*[=:]\s*(?<v>.+)$", Opts);
    private static readonly Regex CustomFieldVisibility = new(@"^(?<w>hide|private|چھپائیں|نجی|show|public|دکھائیں|عوامی)\s+" + FieldWord + @"\s+" + FieldEntity + @"\s+(?<n>.+)$", Opts);

    private static string FieldEntityOf(Match m)
    {
        var word = m.Groups["e"].Value.ToLowerInvariant();
        if (word.StartsWith("product") || word is "پروڈکٹ" or "پراڈکٹ" or "مصنوعات") return "product";
        if (word.StartsWith("customer") || word is "کسٹمر" or "گاہک") return "customer";
        return "order";
    }

    private static ParsedCommand? TryParseCustomField(string message)
    {
        if (CustomFieldPickLast.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CustomFieldPickLast };

        var m = CustomFieldAddA.Match(message);
        if (!m.Success) m = CustomFieldAddB.Match(message);
        if (m.Success) return new ParsedCommand { Kind = CommandKind.CustomFieldAdd, Text = FieldEntityOf(m), Text2 = m.Groups["n"].Value.Trim() };

        m = CustomFieldRemoveA.Match(message);
        if (!m.Success) m = CustomFieldRemoveB.Match(message);
        if (m.Success) return new ParsedCommand { Kind = CommandKind.CustomFieldRemove, Text = FieldEntityOf(m), Text2 = m.Groups["n"].Value.Trim() };

        if ((m = CustomFieldVisibility.Match(message)).Success)
        {
            var hide = m.Groups["w"].Value.ToLowerInvariant() is "hide" or "private" or "چھپائیں" or "نجی";
            return new ParsedCommand { Kind = CommandKind.CustomFieldVisibility, Text = FieldEntityOf(m), Text2 = m.Groups["n"].Value.Trim(), Text3 = hide ? "private" : "public" };
        }

        if (CustomFieldList.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CustomFieldList };
        if ((m = CustomFieldShow.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomFieldList, Text = FieldEntityOf(m), Text2 = m.Groups["r"].Value.Trim() };
        if ((m = CustomFieldSet.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomFieldSet, Text = FieldEntityOf(m), Text2 = m.Groups["l"].Value.Trim(), Text3 = m.Groups["v"].Value.Trim() };
        // No "=": the seller taps the field/value instead of typing it.
        if ((m = CustomFieldPick.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomFieldSet, Text = FieldEntityOf(m), Text2 = m.Groups["l"].Value.Trim() };
        if ((m = CustomFieldOptionAdd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomFieldOption, Text = FieldEntityOf(m), Text2 = m.Groups["l"].Value.Trim(), Text3 = m.Groups["v"].Value.Trim() };
        if ((m = CustomFieldOptionRemove.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomFieldOptionRemove, Text = FieldEntityOf(m), Text2 = m.Groups["l"].Value.Trim(), Text3 = m.Groups["v"].Value.Trim() };
        return null;
    }

    public static ParsedCommand? TryParse(string rawMessage)
    {
        // Digits too big for int/decimal ("Order 9999999999") are not a command: the parser never throws on typed text.
        try { return TryParseCommand(InputTextNormalizer.Normalize(rawMessage)); }
        catch (OverflowException) { return null; }
    }

    private static ParsedCommand? TryParseCommand(string rawMessage)
    {
        var text = rawMessage.Trim();
        var filler = LeadingFiller.Match(text);
        if (filler.Success && filler.Length < text.Length) text = text[filler.Length..].Trim();
        if (NewProductPrefix.Match(text) is { Success: true } newProduct) text = newProduct.Groups["r"].Value.Trim();
        // "cancel 3 (confirm)": a note in brackets at the end is a remark, not part of the command. The bot still asks before cancelling.
        text = TrailingRemark.Replace(text, "").TrimEnd();

        var parsed = ParseCore(text, wasQuestion: false) ?? ParseCasual(text) ?? ParseNotice(text);
        if (parsed is not null) return parsed;

        var bare = TrailingPunctuation.Replace(text, "");
        if (bare.Length == 0 || bare.Length == text.Length) return null;
        return ParseCore(bare, wasQuestion: text[bare.Length..].Contains('?') || text[bare.Length..].Contains('؟'))
            ?? ParseCasual(bare) ?? ParseNotice(bare);
    }

    private const RegexOptions CasualOpts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Everyday phrasing that stands for a command the parser already has ("2 ka status shipped karo" = "mark 2 shipped").
    // Only tried when the message parsed to nothing, so every phrase that already works keeps its meaning.
    private static readonly (Regex Pattern, string Replacement)[] CasualRewrites =
    {
        (new Regex(@"^(?<n>\d+)\s+ka\s+status\s+(?<s>shipped|delivered|returned)(?:\s+kar\s*do|\s+karo|\s+kardo|\s+kar\s*dein)?$", CasualOpts), "mark ${n} ${s}"),
        (new Regex(@"^(?<n>\d+)\s+ka\s+status\s+(?:cancelled|canceled)(?:\s+kar\s*do|\s+karo|\s+kardo)?$", CasualOpts), "cancel ${n}"),
        (new Regex(@"^(?<n>\d+)\s+(?:cancel|cancelled)\s+(?:karo|kar\s*do|kardo)$", CasualOpts), "cancel ${n}"),
        (new Regex(@"^(?<n>\d+)\s+wapas\s+(?:aa\s+gaya|aa\s+gayi|aa\s+gaye|aaya)$", CasualOpts), "mark ${n} returned"),
        (new Regex(@"^(?:order\s+|#)?(?<n>\d+)\s+ki\s+(?:details?|tafseel)(?:\s+(?:dikhao|batao|bata\s+do))?$", CasualOpts), "order ${n}"),
        (new Regex(@"^(?<name>.{2,}?)\s+(?:mein|me)\s+(?<q>\d+)\s+(?:aur\s+)?(?:aaye|aayi|aa\s+gaye|aa\s+gaya|aana\s+hai|aaye\s+hain)$", CasualOpts), "stock ${name} +${q}"),
        (new Regex(@"^(?<name>.{2,}?)\s+(?:ka|ki|ke)\s+(?:rate|price)\s+(?<p>\d+(?:\.\d+)?)\s+(?:kar\s*do|karo|kardo|kar\s*dein)$", CasualOpts), "edit product: ${name} - ${p}"),
        (new Regex(@"^email\s+(?:badlo|badal\s+do|change\s+karo|change\s+kar\s+do)\s+(?<a>\S+@\S+)$", CasualOpts), "email ${a}"),
        (new Regex(@"^(?<name>.{2,}?)\s+ka\s+record$", CasualOpts), "customer ${name}"),
        (new Regex(@"^(?:aaj|aj)\s+kitna\s+(?:bika|bikri\s+hui|sale\s+hui)$", CasualOpts), "aaj ka hisaab"),
        (new Regex(@"^kal\s+wala\s+hisaab$", CasualOpts), "kal ka hisaab"),
        (new Regex(@"^sab\s+se\s+zyada\s+kya\s+bika$", CasualOpts), "sab se zyada bika"),
        (new Regex(@"^shortcut\s+band(?:\s+karo|\s+kar\s*do|\s+kardo)?$", CasualOpts), "shortcut off"),
        (new Regex(@"^pichle\s+hafte\s+kitna\s+(?:bika|bikri|sale)(?:\s+(?:dekho|dikhao|batao|bata\s+do))?$", CasualOpts), "pichle hafte ka hisaab"),
        (new Regex(@"^sab\s+se\s+(?:mehnga|mehngi|mehnge)(?:\s+(?:kya(?:\s+hai)?|product|item|kaun\s+sa))?$", CasualOpts), "mehnga product"),
        (new Regex(@"^(?<name>.{2,}?)\s+(?:dhoondo|dhundo|dhoondho|talash\s+karo)$", CasualOpts), "search customer: ${name}"),
        (new Regex(@"^kitna\s+bacha\s+hai(?:\s+dukan\s+(?:mein|me))?$", CasualOpts), "monthly net"),
        // A product is switched off (soft delete: old orders keep it), so "Bag hata do" is the delete command. Only a short product name: a sentence
        // ("Ali ko list se hata do", "Shirt ab nahi bechti, list se hata do") is left for the model, which knows a customer from a product.
        (new Regex(@"^(?!.*(?<!\p{L})(?:ko|se|list|customer|client|orders?|ab|nahi|usko|isko|unko|catalog|aur|indraj|entry|line|cheez)(?!\p{L}))(?<name>[^\s,،]{2,}(?:\s+[^\s,،]+){0,2})\s+(?:hata\s+do|hata\s+dein|hatao|hatado)$", CasualOpts), "delete product ${name}"),
        // "catalog bhejo", "aaj ka hisaab dikhao": the trailing verb is a request to show it; the command is the rest.
        (new Regex(@"^(?<rest>.+?)\s+(?:bhejo|bhej\s+do|dikhao|dikhayein|batao)$", CasualOpts), "${rest}"),
    };

    // Phrases the bot cannot act on safely, answered with a short template (CommandKind.Notice): a buyer message (the bot never
    // messages buyers), an undo for one order (undo only covers the last action), a phone with letters in it.
    private static readonly (Regex Pattern, string TemplateKey)[] NoticePhrases =
    {
        (new Regex(@"^.{2,}?\s+ko\s+(?:message|msg|sms|text)\s+(?:bhejo|bhej\s+do|bhejen|send\s+karo)$", CasualOpts), "notice.buyer.001"),
        (new Regex(@"^order\s+\d+\s+undo$", CasualOpts), "notice.undo.001"),
        (new Regex(@"^(?:last|pichla|aakhri)\s+(?:expense|kharcha)\s+(?:wapas|undo)(?:\s+karo|\s+kar\s*do)?$", CasualOpts), "notice.undo.001"),
        (new Regex(@"^[^\d,:]{2,40}?\s+(?:ka|ki)\s+(?:phone|number|mobile)\s+[^\s\d]+$", CasualOpts), "notice.phone.001"),
        // Changing a saved order's date: an order word, a date word and a change word in any order ("order ki date kaise badlein", "change order date").
        (new Regex(@"^(?=.*\b(?:order|orders|آرڈر)\b)(?=.*\b(?:date|tareekh|tarikh|تاریخ)\b)(?=.*\b(?:change|bad(?:a)?l\w*|tabdeel\w*|edit|update|بدل\w*|تبدیل\w*)\b).{8,}$", CasualOpts), "notice.orderdate.001"),
    };

    private static ParsedCommand? ParseNotice(string text)
    {
        foreach (var (pattern, key) in NoticePhrases)
            if (pattern.IsMatch(text)) return new ParsedCommand { Kind = CommandKind.Notice, Text = key };
        return null;
    }

    // A rewritten phrase can need one more rewrite ("Sara ka record dikhao" -> "Sara ka record" -> "customer Sara"), so depth is capped.
    private static ParsedCommand? ParseCasual(string text, int depth = 0)
    {
        foreach (var (pattern, replacement) in CasualRewrites)
        {
            var match = pattern.Match(text);
            if (!match.Success) continue;
            var rewritten = match.Result(replacement).Trim();
            if (ParseCore(rewritten, wasQuestion: false) is { } direct) return direct;
            if (depth < 2 && ParseCasual(rewritten, depth + 1) is { } chained) return chained;
        }
        return null;
    }

    private static ParsedCommand? ParseCore(string rawMessage, bool wasQuestion)
    {
        var message = NormalizeDigits(rawMessage.Trim());
        // A tapped button keeps its emoji ("📋 Menu", "⚙️ Business Setup") — parse the words.
        var stripped = LeadingSymbols.Replace(message, "").Trim();
        if (stripped.Length > 0) message = stripped;
        if (message.StartsWith('/') && ExpandSlashCommand(message) is { } expanded) message = expanded;
        Match m;

        if (ReceiptDesignCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ReceiptDesign };
        if (ReceiptSettingsCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ReceiptSettings };
        if ((m = ReceiptSizeCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ReceiptSize, Text = m.Groups["v"].Value.Trim() };
        if ((m = ReceiptFooterCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ReceiptFooter, Text = m.Groups["v"].Value.Trim() };
        if ((m = ReceiptHeaderCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ReceiptHeader, Text = m.Groups["v"].Value.Trim() };
        if ((m = ReceiptContactCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ReceiptContact, Text = m.Groups["v"].Value.Trim() };
        if ((m = OrderNoteCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.OrderNote, Number = int.Parse(m.Groups["n"].Value), Text = m.Groups["t"].Value.Trim() };
        if ((m = EmailReceiptCmd.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.EmailReceipt,
                Number = m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value) : null,
                Text2 = m.Groups["a"].Success ? m.Groups["a"].Value : null
            };
        if ((m = EmailExportCmd.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.EmailExport,
                Export = ParseExportRequest(m.Groups["what"].Success ? m.Groups["what"].Value : "all"),
                Text2 = m.Groups["a"].Success ? m.Groups["a"].Value : null
            };
        if ((m = EmailSummaryCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.EmailSummary, Text2 = m.Groups["a"].Success ? m.Groups["a"].Value : null };
        if ((m = SetEmailCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.SetEmail, Text = m.Groups["a"].Value.Trim() };
        if (PrinterHelpCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.PrinterHelp };

        if (NewCustomerOrderCmd.IsMatch(message))
            return new ParsedCommand { Kind = CommandKind.NewCustomerOrder };
        if ((m = OrderForCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.OrderForCustomer, Text = (m.Groups["n"].Success ? m.Groups["n"].Value : m.Groups["n2"].Value).Trim() };
        if ((m = WalkInCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.WalkInSale, Text = m.Groups["rest"].Success ? m.Groups["rest"].Value.Trim() : "" };

        if (AwaitingPayoutCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Payout, Text = "pending" };
        if ((m = PayoutCmd.Match(message)).Success)
        {
            var rest = m.Groups["rest"].Success ? m.Groups["rest"].Value.Trim() : "";
            var word = rest.Split(' ', 2)[0].ToLowerInvariant();
            var after = rest.Contains(' ') ? rest[(rest.IndexOf(' ') + 1)..].Trim() : "";
            if (rest.Length == 0 || word is "pending" or "baqi" or "due" or "awaiting")
                return new ParsedCommand { Kind = CommandKind.Payout, Text = "pending" };
            if (word is "list" or "history" or "all") return new ParsedCommand { Kind = CommandKind.Payout, Text = "list" };
            if (word is "undo") return new ParsedCommand { Kind = CommandKind.Payout, Text = "undo" };
            if (word is "skip" or "ignore") return new ParsedCommand { Kind = CommandKind.Payout, Text = "skip", Text2 = after };
            if (PayoutAmountFirst.Match(rest) is { Success: true } record)
                return new ParsedCommand { Kind = CommandKind.Payout, Text = "record", Amount = ParseCashAmount(record.Groups["a"]), Text2 = record.Groups["r"].Value.Trim() };
        }
        if ((m = LabelSizeCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.LabelSize, Text = m.Groups["v"].Value.Trim() };
        if (BusinessLabelCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.BusinessLabel };
        if ((m = ShippingLabelCmd.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.ShippingLabel,
                Number = m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value) : null,
                Text = m.Groups["name"].Success ? m.Groups["name"].Value.Trim() : null
            };
        if ((m = ScanCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.Scan, Text = m.Groups["v"].Success ? m.Groups["v"].Value.Trim() : "" };
        if ((m = BarcodeRemoveCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.BarcodeSet, Text = m.Groups["name"].Value.Trim(), Text2 = null };
        if ((m = BarcodeSetCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.BarcodeSet, Text = m.Groups["name"].Value.Trim(), Text2 = m.Groups["code"].Value };
        if (BarcodeHelpCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Scan, Text = "help" };
        if ((m = CashMoveCmd.Match(message)).Success)
        {
            var kind = m.Groups["k"].Value.ToLowerInvariant();
            var normalized = kind is "jama" ? "in" : kind is "nikala" or "nikalo" ? "out" : kind is "bikri" ? "sale" : kind;
            return new ParsedCommand { Kind = CommandKind.CashMovement, Text = normalized, Amount = ParseCashAmount(m.Groups["amt"]), Text2 = m.Groups["note"].Success ? m.Groups["note"].Value.Trim() : null };
        }
        if ((m = CashOpenCloseCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CashDrawer, Text = DrawerAction(m.Groups["act"].Value), Amount = ParseCashAmount(m.Groups["amt"]), Text2 = m.Groups["note"].Success ? m.Groups["note"].Value.Trim() : null };
        if ((m = DrawerCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CashDrawer, Text = DrawerAction(m.Groups["act"].Value), Amount = ParseCashAmount(m.Groups["amt"]), Text2 = m.Groups["note"].Success ? m.Groups["note"].Value.Trim() : null };
        if (CashAloneCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CashDrawer, Text = "status" };

        if ((m = CatalogSheetLink.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ImportCatalogSheet, Text = m.Value };
        if (Start.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Start };
        if (Greeting.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Greeting };
        if (Help.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Help };
        if (ChangeLanguage.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ChangeLanguage };
        if (TryParseLanguageSet(message) is { } setLanguage) return setLanguage;
        if (BusinessSetup.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.BusinessSetup };
        if (PaymentMethodPrompt.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.PaymentMethodPrompt };
        if (ReportMenuCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ReportMenu };
        if (Guide.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Guide, Text = message.Contains("dekh", StringComparison.OrdinalIgnoreCase) || message.StartsWith("poora", StringComparison.OrdinalIgnoreCase) ? "full" : null };
        if (CategoryCreateCmd.Match(message) is { Success: true } catCreate)
        {
            var catName = (catCreate.Groups["c"].Success ? catCreate.Groups["c"].Value : catCreate.Groups["c2"].Value).Trim();
            if (catName.Length > 0) return new ParsedCommand { Kind = CommandKind.CategoryCreate, Text = catName };
        }
        if (CategorySalesCmd.Match(message) is { Success: true } catSales)
        {
            var periodText = catSales.Groups["p"].Success ? catSales.Groups["p"].Value.Trim() : null;
            if (periodText is null) return new ParsedCommand { Kind = CommandKind.CategorySales };
            if (ReportPeriods.TryParseKey(periodText, DateTime.UtcNow, out var catPeriod)) return new ParsedCommand { Kind = CommandKind.CategorySales, Text = catPeriod };
        }
        if (MarginCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Margin };
        if (MarginPeriodCmd.Match(message) is { Success: true } marginPeriod
            && ReportPeriods.TryParseKey(marginPeriod.Groups["p"].Value, DateTime.UtcNow, out var marginKey))
            return new ParsedCommand { Kind = CommandKind.Margin, Text2 = marginKey };
        if (EnquiryReportCmd.Match(message) is { Success: true } enquiryReport)
            return new ParsedCommand { Kind = CommandKind.EnquiryReport, Text = enquiryReport.Groups["p"].Success ? enquiryReport.Groups["p"].Value.Trim() : null };
        if (EnquiryLogCmd.Match(message) is { Success: true } enquiryLog)
            return new ParsedCommand { Kind = CommandKind.BuyerEnquiry, Text = enquiryLog.Groups["t"].Value.Trim() };
        if (IndustryCmd.Match(message) is { Success: true } industry)
            return new ParsedCommand { Kind = CommandKind.Industry, Text = industry.Groups["v"].Success ? industry.Groups["v"].Value.Trim() : null };
        if (SetupCheckCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.SetupCheck };
        if (VersionCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Version };
        if (CommandListCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CommandList };
        if (SetupStatusCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.SetupStatus };
        if (CountCmd.Match(message) is { Success: true } count) return new ParsedCommand { Kind = CommandKind.Count, Text = count.Groups["what"].Value.ToLowerInvariant() };
        if (LimitsCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Limits };
        if (DailyJobsCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.DailyJobs };
        if (DataEntryHelpCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.DataEntryHelp };
        if (ClientLoginCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ClientLogin };
        if (ClientLogoutCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ClientLogout };
        if (GuideLater.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.GuideLater };
        if (Menu.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Menu };
        if (OrderPageCmd.Match(message) is { Success: true } pageM)
        {
            var action = pageM.Groups["a"].Value.ToLowerInvariant();
            var text = action switch
            {
                "prev" or "previous" => "prev",
                "last" => "last",
                _ when action.StartsWith("page", StringComparison.Ordinal) => "page:" + new string(action.Where(char.IsDigit).ToArray()),
                _ when action.StartsWith("size", StringComparison.Ordinal) => "size:" + new string(action.Where(char.IsDigit).ToArray()),
                _ => "next"
            };
            return new ParsedCommand { Kind = CommandKind.OrderPage, Text = text };
        }
        if (OrdersToday.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.OrdersToday };
        if (OrdersYesterday.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.OrdersToday, Text = "yesterday" };
        if (OrdersLastMonth.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.OrdersToday, Text = "lastmonth" };
        if (OrdersWithPeriod.Match(message) is { Success: true } withPeriod && ReportPeriods.TryParseKey(withPeriod.Groups["p"].Value, DateTime.UtcNow, out var periodKey))
            return new ParsedCommand { Kind = CommandKind.OrdersToday, Text = periodKey };
        if (ProductsWithPeriod.Match(message) is { Success: true } productsPeriod && ReportPeriods.TryParseKey(productsPeriod.Groups["p"].Value, DateTime.UtcNow, out var productsKey))
            return new ParsedCommand { Kind = CommandKind.TrendingProducts, Text = productsKey };
        if (PendingOrders.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.PendingOrders };
        if (TodaysSummary.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.TodaysSummary };
        if (YesterdaysSummary.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.TodaysSummary, Text = "yesterday" };
        if (LastMonthSummary.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.TodaysSummary, Text = "lastmonth" };
        if ((m = CatalogFilter.Match(message)).Success)
        {
            var value = m.Groups["v"].Value.Trim();
            return new ParsedCommand { Kind = CommandKind.CatalogFilter, Text = CanonicalDetailName(m.Groups["f"].Value), Text2 = value.Length == 0 ? null : value };
        }
        if (CatalogPageSize.Match(message) is { Success: true } sizeM)
            return new ParsedCommand { Kind = CommandKind.Catalog, Text = "size:" + sizeM.Groups["n"].Value };
        if (CatalogPageJump.Match(message) is { Success: true } jump)
            return new ParsedCommand { Kind = CommandKind.Catalog, Text = jump.Groups["pg"].Success ? "page:" + jump.Groups["pg"].Value : "last" };
        if ((m = OrderSearchWords.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.OrderSearch, Text = m.Groups["q"].Value.Trim() };
        if ((m = CustomerSearchWords.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomerSearch, Text = m.Groups["q"].Value.Trim() };
        if (SizeExchangeCmd.Match(message) is { Success: true } exchange)
            return new ParsedCommand { Kind = CommandKind.SizeExchange, Number = int.Parse(exchange.Groups["o"].Value), Text = exchange.Groups["i"].Value, Text2 = exchange.Groups["v"].Value.Trim() };
        if (ProductCodeLookup.Match(message) is { Success: true } codeLookup)
            return new ParsedCommand { Kind = CommandKind.Catalog, Text = "code:" + codeLookup.Groups["c"].Value };
        if (CatalogSearch.Match(message) is { Success: true } search
            && (message.TrimStart().StartsWith("catalog", StringComparison.OrdinalIgnoreCase) || message.TrimStart().StartsWith("products", StringComparison.OrdinalIgnoreCase)
                || (!search.Groups["q"].Value.Contains(':') && !SearchOtherThings.IsMatch(search.Groups["q"].Value) && !NotProductSearch.IsMatch(search.Groups["q"].Value))))
            return new ParsedCommand { Kind = CommandKind.Catalog, Text = "q:" + search.Groups["q"].Value.Trim() };
        if (CatalogView.Match(message) is { Success: true } view)
            return new ParsedCommand { Kind = CommandKind.Catalog, Text = view.Groups["n"].Success ? "next" : view.Groups["p"].Success ? "prev" : view.Groups["az"].Success ? "az"
                : view.Groups["l"].Success ? "latest" : view.Groups["r"].Success ? "reset" : view.Groups["last"].Success ? "last" : "page:" + view.Groups["pg"].Value };
        if (Catalog.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Catalog };
        if (ShareCatalog.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ShareCatalog };
        if ((m = SetOrderStatus.Match(message)).Success && StatusFromPhrase(m.Groups["s"].Value) is { } setStatus)
            return new ParsedCommand { Kind = CommandKind.MarkStatus, Number = int.Parse(m.Groups["n"].Value), Text = setStatus, Text2 = m.Groups["h"].Success ? "id" : null };
        if (TryParseCustomField(message) is { } customField) return customField;
        if ((m = MenuCategory.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.MenuCategory, Text = m.Groups[1].Value.ToLowerInvariant() };
        // Before the customer look-ups: "mera customer hai jiska naam ..." would otherwise read as "is there a customer ...?".
        if (!wasQuestion && TryParseCustomerAdd(message) is { } customerAdd) return customerAdd;
        if (CustomerList.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CustomerList };
        if (CustomersWithPeriod.Match(message) is { Success: true } customersPeriod
            && ReportPeriods.TryParseKey(customersPeriod.Groups["p"].Value.Trim(), DateTime.UtcNow, out var customersKey))
            return new ParsedCommand { Kind = CommandKind.CustomerList, Text = customersKey };
        if ((m = CustomerSearch.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomerSearch, Text = m.Groups[1].Value.Trim() };
        if ((m = CustomerExists.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomerSearch, Text = m.Groups[1].Value.Trim() };
        if ((m = DeleteCustomer.Match(message)).Success)
        {
            var arg = m.Groups[1].Value.Trim();
            return new ParsedCommand { Kind = CommandKind.DeleteCustomer, Text = arg, Number = int.TryParse(arg, out var n) ? n : null };
        }
        if ((m = RestoreCustomer.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.RestoreCustomer, Text = m.Groups[1].Value.Trim() };
        if (MoreCustomers.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.MoreCustomers };
        if ((m = DeleteProduct.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.DeleteProduct, Text = m.Groups[1].Value.Trim() };
        if ((m = PriceTiers.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.PriceTiers, Text = m.Groups[1].Value.Trim(), Text2 = m.Groups[2].Value.Trim() };
        if (CampaignStatus.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CampaignStatus };
        if (DiscountPerformance.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.DiscountPerformance };
        // Before TryParseExpense: "expense edit 12 800" would otherwise read as an expense note "edit 12" of Rs.800.
        if (TryParseExpenseChange(message) is { } expenseChange) return expenseChange;
        if (TryParseExpense(message) is { } expense) return expense;
        if (TryParseCounterReturn(message) is { } counterReturn) return counterReturn;
        if (ListWithPeriod.Match(message) is { Success: true } listed && (!listed.Groups["p"].Success || ReportPeriods.TryParseKey(listed.Groups["p"].Value, DateTime.UtcNow, out _)))
        {
            var word = listed.Groups["w"].Value.ToLowerInvariant();
            var key = listed.Groups["p"].Success && ReportPeriods.TryParseKey(listed.Groups["p"].Value, DateTime.UtcNow, out var found) ? found : null;
            if (word is "expenses" or "expense" or "kharche" or "kharcha" or "اخراجات")
                return new ParsedCommand { Kind = CommandKind.ExpenseList, Text = key };
            if (word is "losses" or "loss" or "nuqsan" or "nuksan" or "نقصان")
                return new ParsedCommand { Kind = CommandKind.LossList, Text = key };
            if (word is "wages" or "wage" or "tankhwah" or "tankhah" or "تنخواہ")
                return new ParsedCommand { Kind = CommandKind.WageList, Text = key };
        }
        if (TryParseStaff(message) is { } staff) return staff;
        if (TryParsePhoto(message) is { } photo) return photo;
        // Monthly items come before one-off wages and expenses: "Ali ki tankhwah har mahine 20000" is a monthly wage, not a wage paid now.
        if (RecurringListCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.RecurringExpense, Text2 = "list" };
        if ((m = RecurringWageCmd.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.RecurringExpense, Text = m.Groups["w"].Value.Trim(), Text3 = "wage",
                Amount = m.Groups["a"].Success ? decimal.Parse(m.Groups["a"].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture) : null,
                Text2 = m.Groups["off"].Success ? "off" : null,
            };
        if ((m = RecurringExpenseCmd.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.RecurringExpense, Text = m.Groups["note"].Value.Trim().ToLowerInvariant(),
                Amount = m.Groups["a"].Success ? decimal.Parse(m.Groups["a"].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture) : null,
                Text2 = m.Groups["off"].Success ? "off" : null,
            };
        if (PricePickerCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.PricePicker };
        if ((m = DailyCloseTimeCmd.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.DailyCloseTime, Number = int.Parse(m.Groups["h"].Value, System.Globalization.CultureInfo.InvariantCulture) };
        if (TryParseLossOrWage(message) is { } lossOrWage) return lossOrWage;
        if (TryParseExpenseNatural(message) is { } spent) return spent;
        if (LowStockList.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Stock, Text2 = "low" };
        if (StockList.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Stock };
        if ((m = StockOff.Match(message)).Success) return new ParsedCommand { Kind = CommandKind.Stock, Text = m.Groups["name"].Value.Trim(), Text2 = "off" };
        // "Frock - 1800, stock 10" ends in a stock amount but is a product line (price + details), not "Frock stock 10".
        // "Frock - 1800, stock 10" is a product line; "stock Shirt -5" / "Shirt ka stock -3" (a minus on the number) are stock changes.
        if ((m = StockSet.Match(message)).Success && (StartsWithStock.IsMatch(message) || m.Groups["sign"].Value == "-" || !TryParseProductLine(message, out _))
            // "Sugar - 160 per xyz, stock 50" is a product line that could not be read, never a product called "Sugar - 160 per xyz,".
            && !m.Groups["name"].Value.TrimEnd().EndsWith(','))
            return new ParsedCommand
            {
                Kind = CommandKind.Stock, Text = m.Groups["name"].Value.Trim(), Text2 = m.Groups["sign"].Success ? "add" : "set",
                Amount = decimal.Parse(m.Groups["n"].Value) * (m.Groups["sign"].Value == "-" ? -1 : 1)
            };
        if ((m = OrderDetail.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.OrderDetail, Number = int.Parse(m.Groups["n"].Value) };
        if ((m = OrderPayment.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.OrderPayment, Number = int.Parse(m.Groups["id"].Value),
                Amount = decimal.Parse(m.Groups["a"].Value, System.Globalization.CultureInfo.InvariantCulture) };
        if ((m = EditOrder.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.EditOrder, Number = m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value) : null };
        if ((m = OrderDelivery.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.OrderDeliveryCharge, Number = int.Parse(m.Groups["id"].Value),
                Amount = m.Groups["n"].Success && m.Groups["n"].Value != "free" ? decimal.Parse(m.Groups["n"].Value) : 0
            };
        if ((m = OrderCourierFee.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.OrderCourierFee,
                Number = int.Parse(m.Groups["id"].Success ? m.Groups["id"].Value : m.Groups["id2"].Value),
                Amount = decimal.Parse(m.Groups["a"].Success ? m.Groups["a"].Value : m.Groups["a2"].Value, System.Globalization.CultureInfo.InvariantCulture)
            };
        if ((m = OrderTaxWithheld.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.OrderTaxWithheld, Number = int.Parse(m.Groups["id"].Value),
                Amount = decimal.Parse(m.Groups["a"].Value, System.Globalization.CultureInfo.InvariantCulture) };
        if ((m = TaxId.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.TaxSettings, Text = m.Groups["k"].Value.ToLowerInvariant(), Text2 = m.Groups["v"].Success ? m.Groups["v"].Value.Trim() : null };
        if ((m = SalesTaxRate.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.TaxSettings, Text = "rate", Text2 = m.Groups["n"].Success ? "set" : m.Groups["off"].Success ? "off" : null,
                Amount = m.Groups["n"].Success ? decimal.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) : null
            };
        if (TaxShow.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.TaxSettings, Text = "show" };
        if (TryParseDeliveryAmount(message, out var deliveryAmount))
            return new ParsedCommand { Kind = CommandKind.DeliveryCharge, Amount = deliveryAmount };
        if (DeliveryShow.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.DeliveryCharge };
        if ((m = Shortcuts.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.Shortcuts, Text = m.Groups["v"].Value.ToLowerInvariant() is "on" or "chalu" ? "on" : "off" };
        if (TryParseProfit(message) is { } profit) return profit;
        if ((m = ImportTemplateLead.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ImportTemplate, Text = ParseImportTemplateKind(m.Groups["t"].Success ? m.Groups["t"].Value : null) };
        if (ImportHelpLead.IsMatch(message) || (ImportHelpSentence.IsMatch(message) && !DestroyWords.IsMatch(message))) return new ParsedCommand { Kind = CommandKind.ImportHelp };
        if ((m = ExportLead.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.Export, Export = ParseExportRequest(m.Groups["what"].Success ? m.Groups["what"].Value : null) };
        if ((m = ExportTrail.Match(message)).Success && ParseExportRequest(m.Groups["what"].Value) is { Datasets.Count: > 0 } trailing)
            return new ParsedCommand { Kind = CommandKind.Export, Export = trailing };
        if (TryParsePeriodReport(message) is { } periodReport) return periodReport;
        if (SupplierReport.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Insight, Text = "suppliers", Text3 = message };
        if ((m = SupplierRemove.Match(message)).Success) return new ParsedCommand { Kind = CommandKind.SupplierSet, Text = m.Groups["p"].Value.Trim(), Text2 = "remove" };
        if (!wasQuestion && (m = SupplierFirst.Match(message)).Success && !SupplierSentence.IsMatch(m.Groups["rest"].Value)) return new ParsedCommand { Kind = CommandKind.SupplierSet, Text = m.Groups["rest"].Value.Trim(), Text2 = "set" };
        if (!wasQuestion && (m = SupplierOf.Match(message)).Success) return new ParsedCommand { Kind = CommandKind.SupplierSet, Text = m.Groups["p"].Value.Trim(), Text2 = "of", Text3 = m.Groups["s"].Value.Trim() };
        if (InsightParser.TryParse(message) is { } insight) return insight;
        if ((m = RemoveBranding.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.RemoveBranding, Text = BrandingKind(m.Groups["k"].Value) };
        if ((m = BrandingHelp.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.BrandingHelp, Text = BrandingKind(m.Groups["k"].Value) };
        if (TryParseBrandingWish(message, out var wishKind))
            return new ParsedCommand { Kind = CommandKind.BrandingHelp, Text = wishKind };
        // "bill kitna hua order id 501 ka?" asks for a total; it is not "bill <name>" (a receipt for that customer).
        var billQuestion = ReceiptWish.IsMatch(message) && BillQuestion.IsMatch(message);
        if (billQuestion && BillOrderRef.Match(message) is { Success: true } billOrder)
            return new ParsedCommand { Kind = CommandKind.OrderDetail, Number = int.Parse(billOrder.Groups["n"].Value) };
        if (!billQuestion && (m = Receipt.Match(message)).Success)
            return new ParsedCommand
            {
                Kind = CommandKind.Receipt,
                Number = m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value) : null,
                Text = m.Groups["name"].Success ? m.Groups["name"].Value.Trim() : null
            };
        if ((m = ProductReport.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ProductReport, Text = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim() };
        if (WeeklySummary.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.WeeklySummary };
        if (UpdateBusinessInfo.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.UpdateBusinessInfo };
        if (Subscribe.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Subscribe };
        if (SupportQueries.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.SupportQueries };
        if (ContactSupportCmd.Match(message) is { Success: true } contactSupport)
            return new ParsedCommand { Kind = CommandKind.SupportContact, Text = contactSupport.Groups["topic"].Success ? contactSupport.Groups["topic"].Value.Trim() : null };
        if ((m = ResolveSupportQuery.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ResolveSupportQuery, Number = int.Parse(m.Groups[1].Value) };
        if ((m = ReplySupportQuery.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.ReplySupportQuery, Number = int.Parse(m.Groups[1].Value), Text = m.Groups[2].Success ? m.Groups[2].Value.Trim() : null };
        if (ConnectInstagram.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ConnectInstagram };
        if (DisconnectInstagram.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.DisconnectInstagram };
        if (CommentLeads.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CommentLeads };
        if ((m = LeadAction.Match(message)).Success)
        {
            var verb = m.Groups[2].Value.ToLowerInvariant();
            var action = verb.StartsWith("conv") ? "converted" : verb.StartsWith("follow") ? "followed_up" : "dismissed";
            return new ParsedCommand
            {
                Kind = CommandKind.LeadAction, Number = int.Parse(m.Groups[1].Value), Text = action,
                Amount = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : null
            };
        }
        if (TryParseForwardedQuery(message, out var asker, out var question))
            return new ParsedCommand { Kind = CommandKind.ForwardedQuery, Text = asker, Text2 = question };

        if (!wasQuestion && TryParseCustomerUpdate(message) is { } customerUpdate) return customerUpdate;
        if ((m = CustomerDetail.Match(message)).Success && !AsksHow.IsMatch(m.Groups[1].Value))
        {
            var arg = m.Groups[1].Value.Trim();
            return new ParsedCommand { Kind = CommandKind.CustomerDetail, Text = arg, Number = int.TryParse(arg, out var n) ? n : null };
        }

        if ((m = AddProduct.Match(message)).Success)
        {
            var product = SplitUnit(m.Groups[1].Value, decimal.Parse(m.Groups[2].Value));
            return new ParsedCommand { Kind = CommandKind.AddProduct, Text = product.Name, Amount = product.Price, Product = product };
        }

        if ((m = EditProduct.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.EditProduct, Text = m.Groups[1].Value.Trim(), Amount = decimal.Parse(m.Groups[2].Value) };

        if (MarkAllPendingShipped.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.MarkAllPendingShipped };
        if (ShippedOrdersCmd.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ShippedOrders };
        if (IsBulkTodayDelivered(message)) return new ParsedCommand { Kind = CommandKind.MarkAllTodayDelivered };

        if ((m = StatusPicker.Match(message)).Success && !OrderDetail.IsMatch(message))
            return new ParsedCommand { Kind = CommandKind.StatusPicker, Number = m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value) : null };

        if ((m = MarkStatusById.Match(message)).Success && StatusFromPhrase(m.Groups[2].Value) is { } markStatusById)
            return new ParsedCommand { Kind = CommandKind.MarkStatus, Number = int.Parse(m.Groups[1].Value), Text = markStatusById, Text2 = "id" };
        if ((m = MarkStatus.Match(message)).Success && StatusFromPhrase(m.Groups[2].Value) is { } markStatus)
            return new ParsedCommand { Kind = CommandKind.MarkStatus, Number = int.Parse(m.Groups[1].Value), Text = markStatus };

        if ((m = CancelOrder.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CancelOrder, Number = int.Parse(m.Groups[1].Value) };

        if (UndoNote.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.UndoNote };
        if (Undo.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.Undo };

        if ((m = PaymentLink.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.PaymentLink, Number = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : null };

        if ((m = AddPaymentMethod.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.AddPaymentMethod, Text = m.Groups[1].Value.ToLowerInvariant(), Text2 = m.Groups[2].Success ? m.Groups[2].Value.Trim() : null };

        if (UnpaidOrders.IsMatch(message) || UnpaidOrdersSpoken.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.UnpaidOrders };
        if ((m = CustomerPartPaymentSpoken.Match(message)).Success && !CustomerPaidNotAName.IsMatch(m.Groups["n"].Value))
            return new ParsedCommand { Kind = CommandKind.CustomerPartPayment, Text = m.Groups["n"].Value.Trim(), Amount = decimal.Parse(m.Groups["a"].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture) };
        if ((m = CustomerPaidSpoken.Match(message)).Success && !CustomerPaidNotAName.IsMatch(m.Groups["n"].Value))
            return new ParsedCommand { Kind = CommandKind.CustomerPaid, Text = m.Groups["n"].Value.Trim() };
        if (CodPending.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CodPending };

        if ((m = AddTracking.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.AddTracking, Text = m.Groups[1].Value.Trim(), Text2 = m.Groups[2].Value.Trim() };

        if ((m = TrackingLookup.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.TrackingLookup, Text = m.Groups[1].Value.Trim() };

        if (!wasQuestion && !NotAStatusChange.IsMatch(message) && (m = FuzzyStatusUpdate.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.FuzzyStatusUpdate, Text = m.Groups[1].Value.Trim(), Text2 = FuzzyStatusKeyword(m.Groups[2].Value) };

        if ((m = CustomerOrderLookup.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CustomerOrderLookup, Text = m.Groups[1].Value.Trim() };

        if ((m = CreateDiscount.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CreateDiscount, Text = NormalizeDiscountSpec(m.Groups[1].Value) };

        if (DiscountList.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.DiscountList };

        if ((m = CreateLoyalty.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.CreateLoyalty, Number = int.Parse(m.Groups[1].Value), Amount = decimal.Parse(m.Groups[2].Value) };

        if (LoyalCustomers.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.LoyalCustomers };
        if (TrendingProducts.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.TrendingProducts };
        if (SlowMovers.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.SlowMovers };

        if (ResetAccount.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.ResetAccount };

        if (CustomerFeedbackList.IsMatch(message)) return new ParsedCommand { Kind = CommandKind.CustomerFeedbackList };

        if ((m = Feedback.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.Feedback, Text = m.Groups[1].Value.Trim() };

        if ((m = Broadcast.Match(message)).Success || (m = BroadcastNatural.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.Broadcast, Text = m.Groups[1].Value.Trim() };

        if ((m = SafepayId.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.AddPaymentMethod, Text = "safepay", Text2 = m.Groups[1].Value.Trim() };

        if ((m = DetailedForm.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.DetailedForm, Text = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToLowerInvariant() };

        if (NewOrderHelp.IsMatch(message) || IsNewOrderRequest(message)) return new ParsedCommand { Kind = CommandKind.NewOrderHelp };
        if (TryParseCreateHelp(message) is { } createHelp) return createHelp;

        if ((m = HowTo.Match(message)).Success)
            return new ParsedCommand { Kind = CommandKind.HowTo, Text = m.Groups[1].Value.ToLowerInvariant() };

        if (NaturalCreateDiscount.IsMatch(message))
            return new ParsedCommand { Kind = CommandKind.HowTo, Text = "discount" };

        var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 1 && TryParseProductLine(lines[0], out ProductLine? line))
            return new ParsedCommand { Kind = CommandKind.AddProduct, Text = line!.Name, Amount = line.Price, Product = line };
        if (lines.Length > 1 && lines.All(l => TryParseProductLine(l, out ProductLine? _)))
            return new ParsedCommand { Kind = CommandKind.AddProductsBulk, Text = message };
        if (lines.Length == 1 && TryParseInlineProducts(lines[0]) is { } inlineProducts)
            return new ParsedCommand { Kind = CommandKind.AddProductsBulk, Text = inlineProducts };

        if (TryParseNounAction(message) is { } nounAction) return nounAction;

        return FuzzyCommand(message);
    }

    // "customers dikhao", "product edit karna hai", "expense delete", "wages list": a view / edit / delete verb with one noun and no details.
    // View runs the noun's list command; edit and delete show the exact format (or say the command does not exist yet).
    private static readonly Regex NounViewVerb = new(@"(?<!\p{L})(?:show|list|view|display|see|dikhao|dikhayen|dikhaen|dekho|dekhna|dekhein|dekhen|dekhni|dekh|saare|sare|sab|all)(?!\p{L})|دکھا\p{L}*|دکھائ\p{L}*|دیکھ\p{L}*|لسٹ|فہرست|سب", Opts);
    private static readonly Regex NounEditVerb = new(@"(?<!\p{L})(?:edit|update|change|modify|badlo|badlein|badalna|badal\p{L}*|theek|sudhar\p{L}*|tabdeel\p{L}*|tabdil\p{L}*)(?!\p{L})|ترمیم\p{L}*|تبدیل\p{L}*|بدل\p{L}*|اپڈیٹ|درست\p{L}*|ٹھیک|سدھار\p{L}*", Opts);
    private static readonly Regex NounDeleteVerb = new(@"(?<!\p{L})(?:delete|remove|hatao|hata\p{L}*|mitao|mita\p{L}*|khatam|nikal\p{L}*|nikalo)(?!\p{L})|حذف|ہٹا\p{L}*|مٹا\p{L}*|نکال\p{L}*|خارج\p{L}*", Opts);
    // "add Shoes to my product list" (the list is where) and "profit by product", "customer ledger" (a question about it): not the plain list.
    private static readonly Regex NounViewBlocker = new(@"(?<!\p{L})(?:add|shamil|search|find|talash|dhoond\p{L}*|dhund\p{L}*)(?!\p{L})|شامل|تلاش|ڈھونڈ"
        + @"|(?<!\p{L})(?:profit|munafa|stock|farokht|selling|sold|purchase|balance|overdue|ledger|khata)(?!\p{L})|منافع|اسٹاک|فروخت|خریداری|بیلنس|کھات", Opts);
    // A question, a statement about the noun, or a number: not a plain request, so it goes to the AI or another rule.
    private static readonly Regex NotNounActionRequest = new(@"\p{Nd}|[?؟]|(?<!\p{L})(?:kitn\p{L}*|kya|kab|kaun\p{L}*|ye|yeh|jo|ke|ki|ek|hain|kehna|kehte|chahte|chahti|chahta|chahiye)(?!\p{L})|(?<!(?:karna|karni|karne|karein|karo|dikhao|dikhayen|likhna|likhni|likhein|likho|dekhna|dekhni|dekhein|dekho|hatana|hatani|badalna|badalni|edit|delete) )(?<!\p{L})hai(?!\p{L})", Opts);

    private static ParsedCommand? TryParseNounAction(string message)
    {
        if (message.Length > 60 || NotNounActionRequest.IsMatch(message) || NewOrderNoun.IsMatch(message)) return null;
        var topics = CreateHelpNouns.Where(n => n.Noun.IsMatch(message)).Select(n => n.Topic).Distinct().ToList();
        if (topics.Count != 1) return null;
        var topic = topics[0];
        if (NounViewVerb.IsMatch(message) && !NounViewBlocker.IsMatch(message))
        {
            var listing = topic switch
            {
                "customer" => "customers",
                "product" => "products",
                "expense" => "expenses",
                "wage" => "wages",
                "loss" => "losses",
                "report" => null,
                _ => null,
            };
            return listing is null
                ? (topic == "report" ? new ParsedCommand { Kind = CommandKind.HowTo, Text = "report" } : null)
                : TryParse(listing);
        }
        if (topic == "payment") return null;
        if (NounEditVerb.IsMatch(message) || NounDeleteVerb.IsMatch(message))
            return topic == "report" ? null : new ParsedCommand { Kind = CommandKind.HowTo, Text = "change-" + topic };
        return null;
    }

    // "Shirt 200 and pants 800" / "Shirt - 300, pant - 500": several products on one line, with or without dashes.
    private static readonly Regex InlineProductSplit = new(@"\s+(?:and|aur|&)\s+|\s*[,;+&]\s*", Opts);
    private static readonly Regex SpacedPriceLine = new(@"^([^\d,:\n]{3,50}?)\s+(?:rs\.?\s*|pkr\s*)?(\d{2,7})$", Opts);
    private static readonly Regex PhoneLike = new(@"(?<!\d)(?:\+?92[-\s]?|0)3\d{2}[-\s]?\d{7}(?!\d)", Opts);

    /// <summary>Returns the products as newline-separated "name - price" lines, or null unless EVERY part is a product (a phone number means it is an order).</summary>
    private static string? TryParseInlineProducts(string text)
    {
        if (PhoneLike.IsMatch(text)) return null;
        var parts = InlineProductSplit.Split(text).Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
        if (parts.Length < 2) return null;

        var normalized = new List<string>();
        foreach (var part in parts)
        {
            if (TryParseProductLine(part, out ProductLine? _)) normalized.Add(part);
            else if (SpacedPriceLine.Match(part) is { Success: true } m && !IsAddressFragment(m.Groups[1].Value.Trim())) normalized.Add($"{m.Groups[1].Value.Trim()} - {m.Groups[2].Value}");
            else return null;
        }
        return string.Join("\n", normalized);
    }

    // Typo tolerance ("odrers todya" -> orders today). Only fixed phrases; undo is excluded since a typo must never revert work.
    private static readonly (string Phrase, CommandKind Kind)[] FuzzyPhrases =
    {
        ("orders today", CommandKind.OrdersToday), ("pending orders", CommandKind.PendingOrders),
        ("today's summary", CommandKind.TodaysSummary), ("catalog", CommandKind.Catalog),
        ("unpaid orders", CommandKind.UnpaidOrders), ("cod pending", CommandKind.CodPending),
        ("loyal customers", CommandKind.LoyalCustomers), ("trending products", CommandKind.TrendingProducts),
        ("slow movers", CommandKind.SlowMovers), ("discount list", CommandKind.DiscountList),
        ("share catalog", CommandKind.ShareCatalog), ("customer list", CommandKind.CustomerList), ("menu", CommandKind.Menu), ("help", CommandKind.Help),
        ("campaign status", CommandKind.CampaignStatus), ("weekly summary", CommandKind.WeeklySummary),
        ("reset account", CommandKind.ResetAccount), ("support queries", CommandKind.SupportQueries),
        ("comment leads", CommandKind.CommentLeads), ("discount performance", CommandKind.DiscountPerformance), ("new order", CommandKind.NewOrderHelp), ("connect instagram", CommandKind.ConnectInstagram)
    };

    private static ParsedCommand? FuzzyCommand(string message)
    {
        var text = message.Trim().ToLowerInvariant();
        if (text.Length < 4 || text.Any(char.IsDigit) || text.Contains(',')) return null;

        var best = FuzzyPhrases
            .Select(p => (p.Kind, Distance: EditDistance(text, p.Phrase), p.Phrase))
            .OrderBy(p => p.Distance)
            .First();
        var allowed = best.Phrase.Length >= 8 ? 2 : 1;
        return best.Distance is > 0 && best.Distance <= allowed ? new ParsedCommand { Kind = best.Kind } : null;
    }

    // Optimal-string-alignment distance: an adjacent swap ("odrers") costs 1, not 2.
    private static int EditDistance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
        {
            var cost = a[i - 1] == b[j - 1] ? 0 : 1;
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
        }
        return d[a.Length, b.Length];
    }

    // Explicit approval: only when the bot has just asked for one (the caller decides which question is pending).
    private static readonly Regex ConfirmYes = new(@"^(yes|y|ha|haan|han|hanji|ha\s+ji|han\s+ji|han\s+g|ha\s+g|ji|ji\s+haan|jee|jee\s+haan|ہاں|جی|جی\s+ہاں)[.!]*$", Opts);
    private static readonly Regex ConfirmNo = new(@"^(no|n|nahi|nahin|nhi|nai|نہیں)$", Opts);
    // Typed or spoken words that name the save itself ("save kar do") save a waiting product, like its Save button.
    internal static readonly Regex ProductSaveYes = new(
        @"^(save(\s+(karo|kar\s+do|kardo|kijiye|kar\s+dijiye))?|(?:(?:اسے|حصے|اس|یہ)\s+)?(?:سیو|محفوظ)\s+(?:کر\s*دو|کر\s*دیں|کریں|کیجیے|کیجئے))[.!]*$", Opts);
    // Agreement at the product screen that does not name the save: like at an order draft it saves nothing, the card is shown again.
    private static readonly Regex ProductAgreement = new(@"^(sahi\s+hai|theek\s+hai|thik\s+hai|kar\s+do|kardo|bilkul|yes\s+please|ٹھیک\s+ہے|صحیح\s+ہے)[.!]*$", Opts);
    // Agreement that is not an explicit yes: "ok", "theek hai", a thumb or a tick. It never saves anything.
    private static readonly Regex Acknowledgement = new(@"^(ok|okay|theek\s+hai|thik\s+hai|👍\S*|✅)[.!]*$", Opts);

    // "What do I do / say now?" — answered with a tip for the current step in ANY state (the plain words help / guide / menu keep their old meaning).
    // "setup" as the speech model writes it: setup, set up, سیٹ اپ, سیک اپ, سیٹاپ.
    private const string SetupWord = @"(?:set\s*up|سی[ٹک]\s*اپ|سیٹاپ|سٹ\s*اپ)";
    private static readonly Regex GuidanceRequest = new(
        @"^(?:(?:ab\s+)?kya\s+kar(?:un|oon|u)(?:\s+ab)?|kaise\s+kar(?:un|oon|u)|kya\s+(?:bolun|bolu|likhun|likhu)|samajh\s+nahi\s+aa\s+raha|(?:mujhe\s+)?(?:madad|help)\s+chahiye|help\s+me|need\s+help|guidelines?|tips?|what\s+now|what\s+can\s+i\s+(?:do|say|type)|\?+|کیا\s+کروں|مجھے\s+مدد\s+چاہیے"
        // "ab kya karna hai", "agla kaam kya hai", "what is next": the next step, asked in other words.
        + @"|ab\s+kya\s+kar(?:na\s+hai|ein|en)|agla\s+(?:kaam|step)\s+kya\s+hai|next\s+(?:step\s+)?kya\s+hai|what(?:'s|\s+is)\s+(?:next|left)|اب\s+کیا\s+کرنا\s+ہے|اگلا\s+(?:کام|مرحلہ)\s+کیا\s+ہے"
        // "setup mein abhi kya cheez baqi hai?": what is left of the setup (the setup word is required, "kya baqi hai" alone may be a balance question).
        + @"|" + SetupWord + @"\s+(?:mein|me)\s+(?:(?:abhi|ab)\s+)?kya\s+(?:(?:cheez|kuch|kaam|kya)\s+)?(?:baqi|baaki|baki|bacha|bachi)\s+hai"
        + @"|" + SetupWord + @"\s+میں\s+(?:(?:ابھی|اب)\s+)?کیا\s+(?:(?:چیز|کچھ|کام)\s+)?باقی\s+ہے)[.!?؟۔]*$", Opts);

    public static bool IsGuidanceRequest(string message) => GuidanceRequest.IsMatch(message.Trim());

    public static bool IsAffirmative(string message) => ConfirmYes.IsMatch(message.Trim());
    public static bool IsAcknowledgement(string message) => Acknowledgement.IsMatch(message.Trim());
    internal static bool IsProductAgreement(string message) => ProductAgreement.IsMatch(message.Trim()) || IsAcknowledgement(message);
    public static bool IsNegative(string message) => ConfirmNo.IsMatch(message.Trim());
}
