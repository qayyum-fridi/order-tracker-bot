namespace OrderTrackerBot.Application.Ai;

/// <summary>
/// What one message (typed, or a voice transcript) MEANS: one action from a closed list plus its typed fields.
/// The model never writes a command; the engine runs the action by calling its handlers with these fields, after checking them against the database.
/// </summary>
public sealed class TurnAction
{
    public const string CreateOrder = "create_order";
    public const string UpdateStatus = "update_status";
    public const string CancelOrder = "cancel_order";
    public const string ShowOrders = "show_orders";
    public const string ShowOrder = "show_order";
    public const string ShowSummary = "show_summary";
    public const string AddProduct = "add_product";
    public const string EditProduct = "edit_product";
    public const string AddStock = "add_stock";
    public const string ShowCatalog = "show_catalog";
    public const string AddCustomer = "add_customer";
    public const string EditCustomer = "edit_customer";
    public const string EditOrder = "edit_order";
    public const string ExchangeSize = "exchange_size";
    public const string CreateCategory = "create_category";
    public const string ShowCustomer = "show_customer";
    public const string DeleteProduct = "delete_product";
    public const string DeleteCustomer = "delete_customer";
    public const string RecordPayment = "record_payment";
    public const string CodPending = "cod_pending";
    public const string RecordPayout = "record_payout";
    public const string SetTracking = "set_tracking";
    public const string RecordExpense = "record_expense";
    public const string MonthlyExpense = "monthly_expense";
    public const string RecordLoss = "record_loss";
    public const string SetDelivery = "set_delivery";
    public const string SetStock = "set_stock";
    public const string RestoreProduct = "restore_product";
    public const string RestoreCustomer = "restore_customer";
    public const string HowTo = "how_to";
    public const string ContactSupport = "contact_support";
    public const string Clarify = "clarify";
    public const string Undo = "undo";
    public const string HelpOrChat = "help_or_chat";
    public const string OutOfScope = "out_of_scope";
    /// <summary>The seller is lost, upset or says something went wrong without naming a fix: they get help for the step they are on.</summary>
    public const string Confused = "confused";
    /// <summary>Send the receipt (parchi) of a saved order to the seller.</summary>
    public const string SendReceipt = "send_receipt";
    /// <summary>Pictures only: a page of the shop's daily register (روزنامچہ / khata). Nothing runs; the seller is asked how to read it.</summary>
    public const string RegisterPage = "register_page";

    // Mid-flow answers: only meaningful while the bot waits for one (a value, an optional detail, a YES / NO). The engine runs each one in the step
    // the bot is on, as if the seller had typed the same words there.
    /// <summary>The answer to the prompt the bot is waiting on: a phone, a name, a city, a choice number, a price. The answer is <see cref="Value"/>.</summary>
    public const string ProvideField = "provide_field";
    /// <summary>The seller skips an optional prompt (the buyer's phone, optional shop details), or has no such detail.</summary>
    public const string SkipField = "skip_field";
    /// <summary>The seller agrees to the question just asked.</summary>
    public const string ConfirmAction = "confirm_action";
    /// <summary>The seller explicitly cancels the open draft or prompt.</summary>
    public const string RejectAction = "reject_action";

    /// <summary>Every action the model may pick. Anything else in a reply is discarded.</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        CreateOrder, UpdateStatus, CancelOrder, ShowOrders, ShowOrder, ShowSummary, AddProduct, EditProduct, AddStock, ShowCatalog,
        AddCustomer, EditCustomer, EditOrder, ExchangeSize, CreateCategory, ShowCustomer, DeleteProduct, DeleteCustomer, RestoreProduct, RestoreCustomer,
        RecordPayment, CodPending, RecordPayout, SetTracking, RecordExpense, MonthlyExpense, RecordLoss, SetDelivery, SetStock, HowTo, ContactSupport, Clarify, Undo, HelpOrChat, OutOfScope, Confused, SendReceipt, RegisterPage,
        ProvideField, SkipField, ConfirmAction, RejectAction
    };

    /// <summary>
    /// Actions that only answer in the chat. Every member of <see cref="All"/> is in exactly one of this and <see cref="SideEffectActions"/>
    /// (a test fails otherwise). Used to score the model evals. The mid-flow answers are here because they only answer the prompt the bot
    /// is waiting on; the step's own handler still applies every rule (a draft is never dropped without its own cancel).
    /// </summary>
    public static readonly IReadOnlySet<string> SideEffectFreeActions = new HashSet<string>
    {
        ShowOrders, ShowOrder, ShowSummary, ShowCatalog, ShowCustomer, CodPending, HowTo, Clarify, HelpOrChat, OutOfScope, Confused, SendReceipt, RegisterPage,
        ProvideField, SkipField, ConfirmAction, RejectAction
    };

    /// <summary>
    /// Actions that can change the shop's records (with or without a YES first), or reach outside the chat: contact_support changes no record
    /// but sends a request to the team.
    /// </summary>
    public static readonly IReadOnlySet<string> SideEffectActions = new HashSet<string>
    {
        CreateOrder, UpdateStatus, CancelOrder, AddProduct, EditProduct, AddStock, AddCustomer, EditCustomer, EditOrder, ExchangeSize, CreateCategory,
        DeleteProduct, DeleteCustomer, RestoreProduct, RestoreCustomer, RecordPayment, RecordPayout, SetTracking, RecordExpense, MonthlyExpense,
        RecordLoss, SetDelivery, SetStock, Undo, ContactSupport
    };

    /// <summary>Most actions one message may carry. Extra ones beyond this are dropped by the parser.</summary>
    public const int MaxActionsPerMessage = 5;

    /// <summary>edit_customer: the one detail of a saved customer that changes.</summary>
    public static readonly IReadOnlyList<string> CustomerFields = new[] { "phone", "address", "city", "name" };

    /// <summary>cod_pending with this value: the money customers owe (udhar), not what couriers still have to pay.</summary>
    public const string OwedByCustomers = "customers";

    /// <summary>edit_order: one change to a saved order's items. set_quantity / set_price / remove name an item; add names a product and a quantity.</summary>
    public static readonly IReadOnlyList<string> OrderEditOps = new[] { "set_quantity", "remove", "add", "set_price", "discount" };

    /// <summary>exchange_size: the item of a saved order whose size or colour changes, as the seller named the product. The new variant is <see cref="Value"/>.</summary>
    public string? ItemName { get; init; }

    /// <summary>how_to: what the seller asks how to do. "other" = something else.</summary>
    public static readonly IReadOnlyList<string> HowToTopics = new[]
    {
        AddProduct, EditProduct, AddStock, ShowCatalog, AddCustomer, EditCustomer, ShowCustomer, CreateOrder, UpdateStatus, CancelOrder, ShowOrders, ShowSummary, Undo, "other"
    };

    public static readonly IReadOnlyList<string> Statuses = new[] { "shipped", "delivered", "returned", "pending" };

    /// <summary>Report windows the model may name. The engine maps each to a period the report code already understands.</summary>
    public static readonly IReadOnlyList<string> Periods = new[]
    {
        "today", "yesterday", "this_week", "last_week", "this_month", "last_month", "last_7_days", "last_30_days"
    };

    /// <summary>How the message relates to the open question (phase 1: read and logged, not yet acted on).</summary>
    public const string AnswerOpenPrompt = "answer_open_prompt";
    public const string SwitchOrEscape = "switch_or_escape";
    public const string AnswerAndQueueSecond = "answer_and_queue_second";
    public const string NegatedNoOp = "negated_no_op";
    public static readonly IReadOnlyList<string> Dispositions = new[] { AnswerOpenPrompt, SwitchOrEscape, AnswerAndQueueSecond, NegatedNoOp };

    /// <summary>One of <see cref="Dispositions"/> while a question is open; null when idle or when the model gave none.</summary>
    public string? Disposition { get; init; }

    public string Action { get; init; } = HelpOrChat;

    /// <summary>register_page: how many separate line-item rows the page shows; null when the model gave no count.</summary>
    public int? LedgerRows { get; init; }

    /// <summary>How sure the model is that <see cref="Action"/> is what the seller means, 0 to 10. Null = not given (older answers, scripted tests): the action is trusted as before.</summary>
    public int? Score { get; init; }

    /// <summary>Up to two other actions that could also fit the message, each with its own 0 to 10 score.</summary>
    public List<ActionGuess> Alternatives { get; init; } = new();

    /// <summary>create_order: one entry per customer.</summary>
    public List<AiOrderDraft> Orders { get; init; } = new();

    /// <summary>add_product: the products the seller described.</summary>
    public List<AiNewProduct> Products { get; init; } = new();

    /// <summary>update_status / cancel_order / show_order: the order number the seller said, when they said one.</summary>
    public int? OrderId { get; init; }

    private string? _customerName;
    /// <summary>The seller pointed at an order without a number ("kal wala", "pichla", "us ka") and the model filled <see cref="OrderId"/> from the context.</summary>
    public bool OrderByReference { get; set; }

    /// <summary>Set by the engine only: a referenced order id that was really in the context sent to the model.</summary>
    public bool OrderRefVerified { get; set; }

    /// <summary>record_payment: half of what is left came in ("aadhe paise"); the engine works out the figure from the order.</summary>
    public bool PaidHalf { get; init; }

    /// <summary>update_status / cancel_order / show_order / show_orders: the customer the seller named instead of (or besides) a number.</summary>
    public string? CustomerName { get => _customerName; init => _customerName = Domain.Entities.Customer.FitName(value); }

    /// <summary>update_status: one of <see cref="Statuses"/>.</summary>
    public string? Status { get; init; }

    /// <summary>show_orders / show_summary: one of <see cref="Periods"/>; null = today.</summary>
    public string? Period { get; init; }

    /// <summary>show_orders: true when the seller asked for orders still waiting to be sent.</summary>
    public bool PendingOnly { get; init; }

    /// <summary>add_customer: the buyer to save.</summary>
    public AiNewCustomer? Customer { get; init; }

    /// <summary>edit_customer: one of <see cref="CustomerFields"/>, with <see cref="Value"/> as its new value and <see cref="CustomerName"/> as the customer.</summary>
    public string? Field { get; init; }
    public string? Value { get; set; }

    /// <summary>how_to: one of <see cref="HowToTopics"/>.</summary>
    public string? Topic { get; init; }

    /// <summary>clarify: the one short question to ask the seller, in simple Roman Urdu.</summary>
    public string? Question { get; init; }

    /// <summary>edit_order: the changes to the order's items, in the order the seller said them.</summary>
    public List<AiOrderEdit> OrderEdits { get; init; } = new();

    /// <summary>
    /// The further actions the same message asked for ("Ali ka order bhej do aur Sara ka phone 0300..."), in the order said.
    /// Only the first action is held in the top-level object; the parser fills this list, and the engine runs them one after another.
    /// </summary>
    public List<TurnAction> Also { get; init; } = new();

    /// <summary>record_payout / set_tracking: the courier's name as said ("TCS", "Leopards"); null when none was said.</summary>
    public string? Courier { get; init; }

    /// <summary>record_payment / record_payout: the money received, as said; null when no amount was said.</summary>
    public decimal? Amount { get; init; }

    // record_loss: the product and the pieces written off are in Products (name, stock); Value is the reason.
    // set_stock: the product and the figure are in Products (name, stock); Value "reduce" takes that many off, anything else makes it the total.
    // set_delivery: Amount is the charge (0 = free); with no order number and no customer it is the usual charge for new orders.

    /// <summary>record_payment: the whole balance came in ("poora paisa aa gaya", "COD aa gaya") and no amount was said.</summary>
    public bool PaidInFull { get; init; }
}

/// <summary>One change to a saved order's items, as the seller said it. Item is the product name as spoken; the engine finds its line in the order.</summary>
public sealed class AiOrderEdit
{
    public string Op { get; init; } = "";
    public string? Item { get; init; }
    public int? Quantity { get; init; }
    public decimal? Price { get; init; }
}

/// <summary>What the model is shown besides the message, so its answer is about THIS seller's shop.</summary>
/// <summary>Another action the model thinks could fit the message, with how sure it is (0 to 10).</summary>
public sealed record ActionGuess(string Action, int Score);

public sealed class TurnContext
{
    /// <summary>Set after the seller tapped which action they meant: the model must return exactly this action, with its fields filled from the message.</summary>
    public string? ConfirmedAction { get; init; }
    public string BusinessName { get; init; } = "";
    public string? ShopType { get; init; }
    /// <summary>The order draft open right now, in full; null when none.</summary>
    public string? ActiveDraft { get; init; }
    /// <summary>The order and customer talked about last, for "us ka", "wahi", "pichla"; null when none is recent.</summary>
    public string? LastDiscussed { get; init; }
    /// <summary>The order ids the model is shown, so a referenced one can be checked.</summary>
    public IReadOnlyList<int> OrderIds { get; init; } = Array.Empty<int>();
    /// <summary>The products most likely meant by this message (by sound and spelling), not the whole catalog: a shop can have hundreds.</summary>
    public IReadOnlyList<AiCatalogItem> Catalog { get; init; } = Array.Empty<AiCatalogItem>();
    /// <summary>How many products the shop has in all, so the model knows the list above is a part.</summary>
    public int CatalogSize { get; init; }
    public IReadOnlyList<string> RecentOrders { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> KnownCustomers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RecentExchanges { get; init; } = Array.Empty<string>();
    /// <summary>What the bot is waiting for right now (state, expected field, open draft), in English; null when idle with nothing open.</summary>
    public string? Situation { get; init; }
    /// <summary>True when an order draft or product waits for Save: a cancel now would throw it away.</summary>
    public bool HasUnsavedWork { get; init; }
    /// <summary>True when the text is speech-to-text of a voice note (misheard words, no punctuation, numbers in words).</summary>
    public bool FromVoice { get; init; }
}

/// <summary>The single understanding step. Null = the model is unavailable or its answer was unusable: the caller falls back to the older pipeline.</summary>
public interface ITurnInterpreter
{
    /// <summary>Reads the text (typed, or a voice transcript) and, for a screenshot, the picture too. <paramref name="image"/> null = text only.</summary>
    Task<TurnAction?> UnderstandAsync(TurnContext context, string text, AiImageInput? image = null, CancellationToken cancellationToken = default);
}
