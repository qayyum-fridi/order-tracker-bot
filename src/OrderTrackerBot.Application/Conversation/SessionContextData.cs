using System.Text.Json;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

public sealed class PendingOrderItemData
{
    public required string ProductName { get; set; }
    public int Quantity { get; set; } = 1;
    public decimal UnitPrice { get; set; }
    public int? ProductId { get; set; }
    /// <summary>piece/kg/... and pack size of the matched catalog listing, for "Sugar (5kg pack) x2 = 10kg total".</summary>
    public string UnitType { get; set; } = "piece";
    public decimal UnitQty { get; set; } = 1;
    /// <summary>True when UnitPrice came from a wholesale price tier (quantity is then in UnitType units, e.g. kg).</summary>
    public bool IsTierPrice { get; set; }
    public decimal? TierMinQty { get; set; }
    /// <summary>The unit price the seller wrote when it differs from the catalog price; cleared once they chose (price guard question).</summary>
    public decimal? StatedPrice { get; set; }
    /// <summary>The unit price the seller typed for a plain piece listing; compared with the buyer's price group price, never with the regular price alone.</summary>
    public decimal? WrittenPrice { get; set; }
    /// <summary>True once the seller answered the price question (1 or 3): the line keeps its price and is not re-priced for the buyer's group.</summary>
    public bool PriceDecided { get; set; }
    /// <summary>"written" / "catalog" when the price answer was applied without asking (strategy learning); a draft edit or cancel counts against it.</summary>
    public string? AutoPriceArm { get; set; }
    /// <summary>Listings of one name that differ by size or colour, and the typed name names none of them; the seller picks one (VariantChoice). Null once chosen.</summary>
    public List<int>? VariantProductIds { get; set; }
    /// <summary>Catalog labels the model thought were probably meant, offered as taps before this line is priced.</summary>
    public List<string>? MeantProducts { get; set; }
    /// <summary>The seller ordered this many whole packs ("2 carton"); <see cref="Quantity"/> is then packs x the product's pieces per pack (see <c>ProductPack</c>).</summary>
    public int? PackCount { get; set; }
    /// <summary>The product's pack word ("carton"), set with <see cref="PackCount"/> once the catalog product is known; shown in the draft.</summary>
    public string? PackName { get; set; }
    /// <summary>The price of ONE pack the seller said in the order ("carton 1150 ka"); used as this line's rate instead of the listed pack price.</summary>
    public decimal? PackStatedPrice { get; set; }
}

public sealed class PendingOrderData
{
    /// <summary>The delivery charge written in the message text (not a screenshot, not the seller default); null once the seller changed it.</summary>
    public decimal? TextDeliveryCharge { get; set; }
    /// <summary>True once the written-or-default delivery decision was made for this draft (silently or by answer), so it is counted once.</summary>
    public bool DeliveryDecided { get; set; }
    public string? CustomerName { get; set; }
    public List<PendingOrderItemData> Items { get; set; } = new();
    public string? Phone { get; set; }
    /// <summary>The seller said the phone is not known yet and will be added later ("Hamira ka phone 0300…"): the order is saved without one.</summary>
    public bool PhoneLater { get; set; }
    public string? Address { get; set; }
    /// <summary>A delivery shop's address question was already asked for this draft (answered or skipped), so it is not asked again.</summary>
    public bool AddressAsked { get; set; }
    public string? PaymentMethodText { get; set; }
    public string? DiscountCode { get; set; }
    public string? OrderSource { get; set; }
    public bool FromScreenshot { get; set; }
    /// <summary>Counter (offline) sale: no phone needed, saved as delivered and fully paid.</summary>
    public bool PaidInFull { get; set; }
    /// <summary>When the sale really happened (UTC), for entries made later ("kal"); null = now.</summary>
    public DateTime? SoldAt { get; set; }
    public decimal DiscountAmount { get; set; }
    /// <summary>Null until set: the seller's default delivery charge is applied when totals are computed.</summary>
    public decimal? DeliveryCharge { get; set; }
    public decimal? AdvancePaid { get; set; }
    public decimal Subtotal { get; set; }
    public decimal Total { get; set; }
    public int? DuplicateOfOrderId { get; set; }
    /// <summary>The seller said this is a new order despite the similar one, so the duplicate question is not asked again for this draft.</summary>
    public bool DuplicateAccepted { get; set; }
    /// <summary>Instagram comment lead this order converts (screen 5d-7); marked converted when the order is saved.</summary>
    public int? CommentLeadId { get; set; }
    public int? CommentLeadNumber { get; set; }
    /// <summary>The seller already answered "same customer or a new one?" for this draft, so it is not asked again.</summary>
    public bool CustomerMatchResolved { get; set; }
    /// <summary>Plain-language lines for the confirmation card: what the reader assumed (catalog match), and what it ignored (a corrected phrase). Skipped fields are worked out when the card is drawn.</summary>
    public List<string> Assumed { get; set; } = new();
    public List<string> Ignored { get; set; } = new();
}

/// <summary>"order for Sara": the next idle message is read as that saved customer's items instead of asking for name and phone again.</summary>
public sealed class OrderForCustomerData
{
    public string Name { get; set; } = "";
    public string? Phone { get; set; }
    public string? Address { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>The seller said they will send several of something one by one ("3 products add karne hain"): each matching line is counted until the count is reached or they say done.</summary>
/// <summary>A planned request the planner stopped on because it needed one answer from the seller ("Shawl add karo" with no price): the next message is read together with it.</summary>
public sealed class AgentPendingData
{
    public string Message { get; set; } = "";
    public string Question { get; set; } = "";
    public DateTime At { get; set; } = DateTime.UtcNow;
}

public sealed class AgentAwaitingData
{
    public string Tool { get; set; } = "";
    /// <summary>How many were promised (0 = until the seller says done).</summary>
    public int Remaining { get; set; }
    public int Done { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>A "did you mean ...?" tap offered for an unknown product name: the button title as sent, and the catalog label it stands for.</summary>
/// <summary>A monthly expense: the note (its first word is the category) and the amount.</summary>
public sealed class RecurringExpenseData
{
    public string Note { get; set; } = "";
    public decimal Amount { get; set; }
    /// <summary>A monthly salary: Note is the worker's name, saved as a wage, not an expense.</summary>
    public bool IsWage { get; set; }
}

/// <summary>One line of a tap-by-tap order: the catalog label tapped and how many.</summary>
public sealed class TapCartItem
{
    public string Label { get; set; } = "";
    public int Qty { get; set; } = 1;
}

public sealed class ProductSuggestion
{
    public string Title { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>Everything an in-flight multi-turn flow needs, serialized to ConversationSession.ContextJson.</summary>
/// <summary>The record the seller last looked at ("Set fields" button target).</summary>
public sealed class FieldsTargetData
{
    public string Entity { get; set; } = "";
    public int EntityId { get; set; }
    public string RecordName { get; set; } = "";
}

/// <summary>Where a seller is in tapping through custom fields: Stage = entity | record | field | value | text.</summary>
public sealed class CustomFieldPickData
{
    public string Stage { get; set; } = "value";
    public string Entity { get; set; } = "";
    public int EntityId { get; set; }
    public string RecordName { get; set; } = "";
    public int FieldId { get; set; }
}

/// <summary>The completion screen of setup, held back until the "shop only or delivery too" question is answered or passed over.</summary>
public sealed record PendingSetupDoneData(bool Skipped, string? ShopType);

/// <summary>A photo the seller sent: its WhatsApp message id (what a reply quotes), the media id to download, and when it came.</summary>
public sealed record RecentPhoto(string MessageId, string MediaId, DateTime At);

public sealed class SessionContextData
{
    /// <summary>Setup's last question is open: the next tap or word answers "shop only or delivery too" (see SalesMode).</summary>
    public bool AwaitingSalesMode { get; set; }
    public PendingSetupDoneData? PendingSetupDone { get; set; }
    /// <summary>"Change language" was tapped at the shop-name question: after the pick, that question is asked again.</summary>
    public bool ReturnToShopName { get; set; }
    /// <summary>A shop name typed (or spoken) at the start choice, kept only after the seller says yes: a sentence is not saved as the name unasked.</summary>
    public string? PendingShopName { get; set; }
    /// <summary>The sales-mode question was the last thing asked: only the very next message may answer it with a bare "1" / "2".</summary>
    public bool SalesModeJustAsked { get; set; }
    /// <summary>A job was just tapped ("order-customer", "product", "expense", "wage"): only the very next plain message is read as that entry.</summary>
    public string? TapJob { get; set; }
    /// <summary>The open cancel question was already asked again once, after a reply that was neither yes nor no.</summary>
    public bool CancelReasked { get; set; }
    /// <summary>The broadcast audience that is waiting for the final YES, and when it was asked.</summary>
    public string? BroadcastFilter { get; set; }
    public DateTime? BroadcastAskedAt { get; set; }
    /// <summary>A tap-by-tap order being built for <see cref="OrderForCustomer"/>: products tapped so far, with how many of each.</summary>
    public List<TapCartItem>? TapCart { get; set; }
    /// <summary>The numbered product list is the last thing shown: a lone number is a line of it. Off once the cart is shown, where a number is a quantity.</summary>
    public bool TapPickerOpen { get; set; }
    /// <summary>Products are being added after "Add product": after each Save the next plain line is read as the next product.</summary>
    public bool ProductChain { get; set; }
    /// <summary>The product picker's next page ("🔍 Aur products") and the search it shows, if one was typed.</summary>
    public int TapPickerPage { get; set; }
    /// <summary>Expenses added by themselves on the 1st of each month ("kiraya har mahine 15000").</summary>
    public List<RecurringExpenseData>? RecurringExpenses { get; set; }
    /// <summary>The hour (0-23, Pakistan time) of the automatic daily close; null = 9 pm.</summary>
    public int? DailyCloseHour { get; set; }
    public string? TapPickerFilter { get; set; }
    /// <summary>When the seller last asked to reach support (UTC); a repeat inside a few hours is told the first request is already with the team, and the founder is not alerted again.</summary>
    public DateTime? SupportRequestedAt { get; set; }

    public OrderForCustomerData? OrderForCustomer { get; set; }
    public AgentAwaitingData? AgentAwaiting { get; set; }
    public AgentPendingData? AgentPending { get; set; }
    /// <summary>The did-you-mean buttons last sent for the product question (<c>ProductChoice</c>); a tap on one is read as "2 &lt;label&gt;".</summary>
    public List<ProductSuggestion>? ProductSuggestions { get; set; }

    /// <summary>The last order saved with an auto-applied price answer; an undo of that order counts against that answer.</summary>
    public AutoPriceUse? AutoPriceUse { get; set; }

    /// <summary>The last order saved with a delivery charge written in the message; a later change of that charge counts against that decision.</summary>
    public TextDeliveryUse? TextDeliveryUse { get; set; }
    public PendingOrderData? PendingOrder { get; set; }
    /// <summary>When the draft was first shown for confirmation (UTC). Set by the engine on persist; cleared with the draft.</summary>
    public DateTime? PendingOrderAskedAt { get; set; }
    /// <summary>The "cancel this draft?" question was the bot's last question, so the very next yes / no answers it, not the draft. Cleared by any message.</summary>
    public bool DiscardAsked { get; set; }
    public string? PendingMissingField { get; set; }
    /// <summary>Draft edit menu: the field (name / phone / address / payment / qty / remove) whose new value the next plain message is. Cleared once used, with the draft, or when the flow resets.</summary>
    public string? PendingEditField { get; set; }
    public List<string>? ClarificationOptions { get; set; }
    /// <summary>When the open 1 / 2 pick question was first asked (UTC). Set by the engine on persist, cleared when the question is gone; a question older than <c>PickQuestionExpiry</c> is dropped.</summary>
    public DateTime? PickAskedAt { get; set; }
    /// <summary>The "which did you mean?" taps for a message the model was not sure about (ConversationEngine.ActionChoice.cs). Set together with <see cref="ClarificationOptions"/>.</summary>
    public ActionChoiceData? ActionChoice { get; set; }
    /// <summary>The sentence the bot just asked "what did you mean?" about; when the seller picks an option it is learned for this seller.</summary>
    public string? ClarifiedText { get; set; }
    /// <summary>Phrases this seller taught (normalised sentence -> command text), see ConversationEngine.Learning.cs.</summary>
    public Dictionary<string, string>? LearnedPhrases { get; set; }
    /// <summary>How many times the seller confirmed each learned phrase; a phrase is used only from the second confirmation (a stray tap teaches nothing).</summary>
    public Dictionary<string, int>? LearnedVotes { get; set; }
    /// <summary>The name the seller typed when it matched several customers (the list was shown); the next exact name they send is the pick.</summary>
    public string? LastAmbiguousCustomerText { get; set; }
    /// <summary>The customer the bot last updated for this seller, and when; "wahi" / "uska" points to them for ten minutes (ConversationEngine.Recent.cs).</summary>
    public int? LastCustomerId { get; set; }
    public DateTime? LastCustomerAt { get; set; }
    /// <summary>The order the seller last saved or opened, and when; "wahi order" / "uska order" points to it for ten minutes (ConversationEngine.Recent.cs).</summary>
    /// <summary>Photo import: the kind the seller chose ("customer", "products", "wages", or "order"), and when. The next photo is read as that kind (ten minutes).</summary>
    public string? PendingPhotoKind { get; set; }
    /// <summary>When the seller tapped "photo orders": the next photo (ten minutes) is an order screenshot, so it is never tried as a price list.</summary>
    public DateTime? OrderPhotoChosenAt { get; set; }
    public DateTime? PendingPhotoAt { get; set; }
    /// <summary>Tap options offered for an unplaced message: the words of that message, the intent of each option (label -> intent id), and when. A tap within ten minutes votes the words for that intent.</summary>
    public List<string>? MissChoiceWords { get; set; }
    public Dictionary<string, string>? MissChoiceIntents { get; set; }
    public DateTime? MissChoiceAt { get; set; }
    /// <summary>A "did you mean" question about one misspelt keyword (ConversationEngine.WordFix.cs), waiting for Yes / No.</summary>
    public PendingWordFixData? PendingWordFix { get; set; }
    /// <summary>How many pages were read for the chosen kind (see MaxPhotoPagesPerRound).</summary>
    public int PendingPhotoPages { get; set; }
    public int? LastOrderId { get; set; }
    public DateTime? LastOrderAt { get; set; }
    /// <summary>Customer learning (MVP): ambiguous name (normalised) -> the customer id the seller picked by typing the exact name.</summary>
    public Dictionary<string, int>? LearnedCustomerIds { get; set; }
    /// <summary>How many times the seller picked that customer for that name; the pick is used from the second time.</summary>
    public Dictionary<string, int>? LearnedCustomerVotes { get; set; }
    public string? PendingNewProductName { get; set; }
    /// <summary>Products scanned with a barcode scanner and not yet turned into an order (product id -> pieces); "scan done" makes the order draft.</summary>
    public Dictionary<int, int>? ScanCart { get; set; }
    /// <summary>Saved customer whose phone matches the draft's but whose name differs ("Muhammad Ali" for "Ali"); asked about before saving.</summary>
    public string? PendingCustomerMatchName { get; set; }
    /// <summary>Products the seller named ("naye products hain") that the bot is still waiting to get a price for.</summary>
    public List<string>? PendingPriceProducts { get; set; }
    /// <summary>When <see cref="PendingPriceProducts"/> was last set; an old question is dropped, so a number sent later is not taken as a price.</summary>
    public DateTime? PendingPriceSetAt { get; set; }
    /// <summary>Cost/stock/attributes already given for those products, kept until their price arrives (product name -> details).</summary>
    public Dictionary<string, ProductExtras>? PendingProductExtras { get; set; }
    /// <summary>A product line waiting for the seller's YES (JSON of the ProductLine); null when nothing waits.</summary>
    public string? PendingProductJson { get; set; }
    public DateTime? PendingProductAskedAt { get; set; }

    // The variant the waiting product must be (size / colour), chosen by tap or number before YES. Serialized ConversationEngine.ProductConfirm.cs.
    public string? PendingVariantJson { get; set; }
    public List<int>? BulkStatusOrderIds { get; set; }
    public DateTime? BulkStatusAskedAt { get; set; }
    /// <summary>What the pending bulk YES does: null = shipped (the "pending as shipped" bulk); "delivered" = today's shipped orders.</summary>
    public string? BulkStatusTarget { get; set; }
    public int? CancelOrderId { get; set; }
    /// <summary>Stage 7: the ConfirmationRecord the open YES/NO asks under (cancel or status). Null for the older, ungated questions.</summary>
    public string? ConfirmationId { get; set; }
    /// <summary>A status change Features:ModelFirst picked, waiting for YES/NO (AwaitingModelStatusConfirmation).</summary>
    public int? ModelStatusOrderId { get; set; }
    public string? ModelStatusValue { get; set; }
    /// <summary>A product price or customer detail change Features:ModelFirst picked, waiting for YES/NO in the same state.</summary>
    public ModelEditData? ModelEdit { get; set; }
    /// <summary>When the open AwaitingModelStatusConfirmation question was first asked; an older one is dropped, so a late YES changes nothing.</summary>
    public DateTime? ModelConfirmAskedAt { get; set; }

    /// <summary>Actions from one message that run once the open yes/no question is answered, in order.</summary>
    public List<QueuedModelTurn> ModelQueue { get; set; } = new();
    /// <summary>The advance amount waiting for the order it belongs to (see ConversationEngine.PendingAdvance.cs).</summary>
    public PendingAdvanceData? PendingAdvance { get; set; }

    /// <summary>The order the bot just asked "how much was paid?" about; only the next message can answer it.</summary>
    public PaymentAskData? PaymentAsk { get; set; }

    /// <summary>A separate request ("Naya customer Zia add karo") held while an unsaved draft is open, until the seller picks finish-first or discard (ConversationEngine.IntentClash.cs).</summary>
    public QueuedModelTurn? ClashRequest { get; set; }

    /// <summary>A whole new order (or other sentence) sent while the bot waited for one field of an unsaved draft: held until the seller picks finish-first or discard.</summary>
    public string? ClashText { get; set; }

    /// <summary>The seller chose to save a draft although tracked stock is short (F8); read once by the save.</summary>
    public bool AllowShortStock { get; set; }

    /// <summary>How many answers in a row an open question refused without anything changing; the second one gets the guidance with an exit (ConversationEngine.IntentClash.cs).</summary>
    public int NoProgressCount { get; set; }

    /// <summary>"orderId:status" of a delivered and paid order the seller asked to move back, waiting for a Yes / No tap (F11).</summary>
    public string? StatusRegression { get; set; }

    /// <summary>The prompt whose buttons answer the open question, and the question it was sent for (ConversationEngine.TapGuard.cs).</summary>
    public string? ActivePromptId { get; set; }
    public string? ActivePromptQuestion { get; set; }
    /// <summary>The newest prompt that carried order-command taps ("Mark #12 shipped", "mark 2 paid").</summary>
    public string? CommandPromptId { get; set; }
    /// <summary>The last taps that ran, as "promptId|value": the same tap again is ignored, another tap on an answered prompt is told so.</summary>
    public List<string>? ResolvedTaps { get; set; }
    /// <summary>When the last of <see cref="ResolvedTaps"/> ran.</summary>
    public DateTime? LastTapAt { get; set; }

    /// <summary>
    /// The queued action being run right now (set when it leaves <see cref="ModelQueue"/>, cleared when it ends). Still set at the start of the
    /// next message means the app died while running it: it may have changed data, so it is reported, never re-run.
    /// </summary>
    public QueuedModelTurn? RunningTurn { get; set; }

    /// <summary>A guided question is open (ConversationEngine.Guided.cs): the understood action waiting for the tapped order ("#12") or customer ("@5").</summary>
    public QueuedModelTurn? GuidedTurn { get; set; }

    /// <summary>
    /// Stage 6: the PendingActions row for the open guided question. Null for sessions saved before pending actions existed:
    /// those keep the older path, so a deploy never strands an open question.
    /// </summary>
    public string? PendingActionId { get; set; }

    public int? CodCollectedOrderId { get; set; }
    public string? RuntimeFilterCommand { get; set; }
    public int? TrackingPromptOrderId { get; set; }
    public string? BroadcastMessageText { get; set; }
    public string? BroadcastChannel { get; set; }
    public string? PendingDiscountCode { get; set; }
    /// <summary>Order ids in the order of the last numbered list shown, so "mark 1 shipped" means list position 1.</summary>
    /// <summary>Days the seller's supplier takes to deliver stock ("maal aane mein 5 din lagte hain"); the re-order advice compares days of stock left with it. Null = not told.</summary>
    public int? SupplierLeadDays { get; set; }
    /// <summary>The seller-local day (yyyy-MM-dd) the "add cost prices" reminder was last sent, so it comes at most once a day.</summary>
    public string? SetupNudgeDay { get; set; }
    /// <summary>Proactive messages (weekly summary, trial reminder) that could not be sent because WhatsApp's 24-hour window had closed. Sent with the seller's next message.</summary>
    public List<string>? PendingNotices { get; set; }
    /// <summary>The page (1-based) and order ("az" / "latest" / null = as added) of the catalog list the seller last looked at ("catalog next").</summary>
    public int CatalogPage { get; set; }
    public string? CatalogSort { get; set; }
    /// <summary>What the seller searched for in the catalog ("catalog search chini"); the list shows only matches until "catalog reset".</summary>
    public string? CatalogQuery { get; set; }
    /// <summary>How many products a catalog page holds (5-50); 0 = 10. Kept until the seller changes it ("catalog size 25").</summary>
    public int CatalogPageSize { get; set; }
    /// <summary>The order list the seller last looked at (its command kind and text, e.g. "orders today", "search order sara") and its page; "orders next" re-runs it.</summary>
    public CommandKind? OrderListKind { get; set; }
    public string? OrderListText { get; set; }
    public int OrderListPage { get; set; }
    /// <summary>The seller turned the quick-action buttons off ("shortcut off").</summary>
    public bool ShortcutsOff { get; set; }
    /// <summary>The one-time explanation of the quick-action buttons has been shown.</summary>
    public bool ShortcutIntroShown { get; set; }

    /// <summary>WhatsApp media id of the uploaded import file, re-downloaded on YES so the parsed rows needn't be stored.</summary>
    public string? PendingImportMediaId { get; set; }
    /// <summary>Its file name, so the re-read on YES labels a CSV sheet the same way the check did.</summary>
    public string? PendingImportFileName { get; set; }
    /// <summary>The state the upload arrived in (a mid-onboarding seller goes back there after YES/NO).</summary>
    public ConversationState? ImportReturnState { get; set; }
    /// <summary>The document read (JSON) behind a photo preview, awaiting YES / NO. Consolidated again on YES.</summary>
    public string? PendingDocumentJson { get; set; }

    public List<int>? LastListOrderIds { get; set; }
    /// <summary>Order ids offered by the last "Paid karein" picker and the list number of the first; "1 3" / "sab" typed next marks several paid.</summary>
    public List<int>? PaidPickOrderIds { get; set; }
    public int PaidPickFirstNumber { get; set; }
    public List<int>? LastListCustomerIds { get; set; }
    public int CustomerListPage { get; set; }
    public List<PendingOrderItemData>? QueuedSeparateOrderItems { get; set; }
    public PendingOrderData? QueuedOrderTemplate { get; set; }
    /// <summary>Orders for other customers from the same message, walked one by one after the current draft.</summary>
    public List<PendingOrderData>? QueuedOrders { get; set; }
    /// <summary>Complete drafts for several customers awaiting one "YES" (screen 22b).</summary>
    public List<PendingOrderData>? MultiOrders { get; set; }
    public List<int>? ReceiptCandidateOrderIds { get; set; }
    public decimal? ReceiptAmount { get; set; }
    public string? ReceiptProvider { get; set; }
    public string? ReceiptTransactionId { get; set; }
    public int? DeleteCustomerId { get; set; }
    public int? LoyaltyOrderId { get; set; }
    /// <summary>The saved order being edited ("edit order 12"), and whether its pre-edit snapshot is already in the undo log.</summary>
    public CustomFieldPickData? CustomFieldPick { get; set; }
    public FieldsTargetData? FieldsTarget { get; set; }
    public int? EditOrderId { get; set; }
    public bool EditSnapshotLogged { get; set; }
    /// <summary>Set after a bare "nahi" in edit mode: the next word decides between editing on ("jaari") and discarding the edits ("chhoro").</summary>
    public bool EditDiscardPending { get; set; }
    /// <summary>The newest "order edited" undo entry before this edit started: a newer one belongs to this edit and is the only one "chhoro" may undo.</summary>
    public int EditBaselineLogId { get; set; }
    /// <summary>A phone, address or name edit that would change a customer record shared with other orders: it waits for "haan" (the next message).</summary>
    public OrderEditInstruction? EditPendingCustomerChange { get; set; }
    public decimal? LoyaltyDiscountPercent { get; set; }
    /// <summary>Typed steps read from a voice note that are waiting for YES (risky actions), in the order they will run.</summary>
    public List<string>? PendingVoiceSteps { get; set; }
    /// <summary>When <see cref="PendingVoiceSteps"/> were parked (UTC). A YES after the window is not approval of those steps.</summary>
    public DateTime? PendingVoiceParkedAt { get; set; }
    /// <summary>When "reset account" asked for YES (UTC). A YES after the window does not wipe the account.</summary>
    public DateTime? ResetAskedAt { get; set; }
    /// <summary>Id of the open reset prompt. Created with the prompt, cleared when it is answered. A YES needs it to claim the reset.</summary>
    public string? ResetGenerationId { get; set; }
    /// <summary>Newest action-log id for the seller when the steps were parked. Any change since then (a new order, edit, undo...) makes the YES stale.</summary>
    public int PendingVoiceLogId { get; set; }
    /// <summary>Voice steps after an order draft; they run once that draft is saved, edited or cancelled (one draft at a time).</summary>
    public List<string>? PendingVoiceContinue { get; set; }
    /// <summary>When <see cref="PendingVoiceContinue"/> was parked (UTC). Steps left this long are stale and are not replayed.</summary>
    public DateTime? PendingVoiceContinueAt { get; set; }
    /// <summary>When the voice note that holds <see cref="PendingVoiceContinue"/> was really sent (UTC), so its records keep that time.</summary>
    public DateTime? PendingVoiceContinueSentAt { get; set; }
    /// <summary>When the voice note that holds <see cref="PendingVoiceSteps"/> was really sent (UTC), so its records keep that time once YES runs them.</summary>
    public DateTime? PendingVoiceSentAt { get; set; }
    /// <summary>WhatsApp ids of the latest voice notes that were handled (newest last). A reply to one of them is not run again.</summary>
    public List<string>? ProcessedVoiceNoteIds { get; set; }
    /// <summary>Action log ids (exclusive start, inclusive end) made by the last voice note, for "undo note".</summary>
    public int LastVoiceNoteStartLogId { get; set; }
    public int LastVoiceNoteEndLogId { get; set; }
    /// <summary>WhatsApp id of that voice note, so a reply to it can be read as a correction of the order it made.</summary>
    public string? LastVoiceNoteMessageId { get; set; }
    /// <summary>The last pictures (up to 5) sent without a type word, and when the newest came (UTC): a following "expense" / "wages" / "customer" message labels them all.</summary>
    public List<string>? PendingPictureMediaIds { get; set; }
    public DateTime? PendingPictureAt { get; set; }
    /// <summary>The seller's recent photos by WhatsApp message id, so a reply quoting one can read it again (ConversationEngine.Media.cs). Newest last.</summary>
    public List<RecentPhoto>? RecentPhotos { get; set; }
    /// <summary>The prompt that asked what the remembered pictures are: only a tap on one of its buttons can label them.</summary>
    public string? PendingPicturePromptId { get; set; }
    /// <summary>The newest remembered picture was recognised as a register page, so "kharcha" reads its money-out rows instead of one bill.</summary>
    public bool PendingPictureIsRegister { get; set; }
    /// <summary>True while the steps waiting for YES were read from pictures, so more labelled pictures may be added to the same YES (never to a voice note's steps).</summary>
    public bool PendingVoiceFromPicture { get; set; }
    /// <summary>The text of the "yes" button that came with the waiting steps (it names the amount or order), so a tap on it counts as YES.</summary>
    public string? PendingVoiceYesLabel { get; set; }
    /// <summary>The action log id of the last expense saved without asking (earned trust): undoing exactly that one counts as a correction.</summary>
    public int? AutoExpenseLogId { get; set; }
    /// <summary>True once the seller was told, with their first unlabelled picture, how to send a clear one and how to label it.</summary>
    public bool PhotoTipShown { get; set; }
    /// <summary>Messages in a row the bot did not understand; at 2 the seller gets the three-button guide and the count starts again. Any understood message resets it.</summary>
    public int ConsecutiveMisses { get; set; }
    /// <summary>SHA-256 of the audio of the last voice note that made actions, and of the latest notes that did (newest last).</summary>
    public string? LastVoiceNoteHash { get; set; }
    public List<string>? ProcessedVoiceHashes { get; set; }
    /// <summary>Pictures already charged to the monthly image quota ("mediaId" = base unit, "mediaId#heavy" = the extra units of a price-list / register read), so a tap on the same picture never charges twice. Newest last.</summary>
    public List<string>? ChargedImageIds { get; set; }
    public string? SelectedPlan { get; set; }
    /// <summary>Support query whose drafted reply is awaiting YES/EDIT.</summary>
    public int? SupportQueryId { get; set; }
    /// <summary>Set by "lead N converted": the next order logged is linked to this comment lead.</summary>
    public int? ConvertingLeadId { get; set; }

    /// <summary>Interactive guide (screens 1c-2/1c-3): topic, and the step shown last (0 = topic not chosen yet).</summary>
    public string? GuideTopic { get; set; }
    public int GuideStep { get; set; }
    /// <summary>Set when "guide" is opened mid-onboarding, so exiting resumes there instead of dropping to Idle
    /// (an incomplete seller landing on Idle would otherwise restart onboarding from scratch).</summary>
    public ConversationState? GuideReturnState { get; set; }

    /// <summary>
    /// What survives <see cref="ClearTransientState"/>: seller settings, what the seller taught the bot, double-tap and duplicate-note protection,
    /// what "wahi order" / "mark 1" / "catalog next" point at, and once-only flags. A new field is transient unless it is added here.
    /// </summary>
    internal static readonly IReadOnlySet<string> DurableFields = new HashSet<string>
    {
        nameof(RecurringExpenses), nameof(DailyCloseHour), nameof(SupplierLeadDays), nameof(ShortcutsOff), nameof(CatalogPageSize),
        nameof(LearnedPhrases), nameof(LearnedVotes), nameof(LearnedCustomerIds), nameof(LearnedCustomerVotes),
        nameof(ResolvedTaps), nameof(ProcessedVoiceNoteIds), nameof(ProcessedVoiceHashes),
        nameof(LastVoiceNoteStartLogId), nameof(LastVoiceNoteEndLogId), nameof(LastVoiceNoteMessageId), nameof(LastVoiceNoteHash),
        nameof(LastOrderId), nameof(LastOrderAt), nameof(LastCustomerId), nameof(LastCustomerAt),
        nameof(LastListOrderIds), nameof(LastListCustomerIds), nameof(CustomerListPage),
        nameof(CatalogPage), nameof(CatalogSort), nameof(CatalogQuery), nameof(OrderListKind), nameof(OrderListText), nameof(OrderListPage), nameof(FieldsTarget),
        nameof(AutoPriceUse), nameof(TextDeliveryUse), nameof(AutoExpenseLogId),
        nameof(PhotoTipShown), nameof(ShortcutIntroShown), nameof(SetupNudgeDay), nameof(PendingNotices), nameof(ConsecutiveMisses), nameof(SupportRequestedAt),
    };

    /// <summary>Puts every field that belongs to a flow back to what a new session has; <see cref="DurableFields"/> are not touched.</summary>
    public void ClearTransientState()
    {
        var fresh = new SessionContextData();
        foreach (var property in typeof(SessionContextData).GetProperties().Where(p => p.CanWrite && !DurableFields.Contains(p.Name)))
            property.SetValue(this, property.GetValue(fresh));
    }

    /// <summary>
    /// Drops what belongs to a question that is no longer open, whichever way it was left (answered, cancelled, menu, another flow).
    /// Without this an abandoned question's payload is picked up by the next question that shares its YES. Run on every save of the session.
    /// </summary>
    public void ClearClosedQuestions(ConversationState state)
    {
        if (state != ConversationState.AwaitingModelStatusConfirmation)
        {
            ModelEdit = null;
            ModelStatusOrderId = null;
            ModelStatusValue = null;
        }
        if (state is not (ConversationState.AwaitingModelStatusConfirmation or ConversationState.AwaitingCancelConfirmation)) ConfirmationId = null;
        if (state != ConversationState.AwaitingCancelConfirmation)
        {
            CancelOrderId = null;
            CancelReasked = false;
        }
        if (state != ConversationState.AwaitingBulkStatusConfirmation)
        {
            BulkStatusOrderIds = null;
            BulkStatusAskedAt = null;
            BulkStatusTarget = null;
        }
        if (state != ConversationState.AwaitingClarificationChoice) ActionChoice = null;
        if (state != ConversationState.AwaitingVoiceConfirmation)
        {
            PendingVoiceSteps = null;
            PendingVoiceParkedAt = null;
            PendingVoiceSentAt = null;
            PendingVoiceFromPicture = false;
            PendingVoiceYesLabel = null;
        }
        if (state != ConversationState.AwaitingReceiptOrderChoice)
        {
            ReceiptCandidateOrderIds = null;
            ReceiptAmount = null;
            ReceiptProvider = null;
            ReceiptTransactionId = null;
        }
        if (state != ConversationState.AwaitingDeleteCustomerConfirmation) DeleteCustomerId = null;
        if (state != ConversationState.AwaitingLoyaltyDiscountConfirmation)
        {
            LoyaltyOrderId = null;
            LoyaltyDiscountPercent = null;
        }
        if (state != ConversationState.AwaitingCodCollectedConfirmation) CodCollectedOrderId = null;
        if (state != ConversationState.AwaitingResetConfirmation)
        {
            ResetAskedAt = null;
            ResetGenerationId = null;
        }
        if (state != ConversationState.Idle) return;

        ClarificationOptions = null;
        ClarifiedText = null;
        GuidedTurn = null;
        PendingActionId = null;
        RuntimeFilterCommand = null;
        BroadcastMessageText = null;
        BroadcastChannel = null;
        BroadcastFilter = null;
        BroadcastAskedAt = null;
        PendingDiscountCode = null;
        CustomFieldPick = null;
        EditOrderId = null;
        EditSnapshotLogged = false;
        EditDiscardPending = false;
        EditBaselineLogId = 0;
        EditPendingCustomerChange = null;
        SupportQueryId = null;
        PendingImportMediaId = null;
        PendingImportFileName = null;
        ImportReturnState = null;
        if (PendingOrder is null)
        {
            PendingMissingField = null;
            PendingEditField = null;
            PendingNewProductName = null;
            PendingCustomerMatchName = null;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>
    /// Puts every setting back to what a new session has. The engine saves its in-memory context at the end of every turn, so clearing the stored
    /// JSON alone (as "reset account" did) is undone by that save: the waiting-for-price names, voice hashes, tips and the rest came back.
    /// </summary>
    public void ResetToEmpty()
    {
        var fresh = new SessionContextData();
        foreach (var property in typeof(SessionContextData).GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
            property.SetValue(this, property.GetValue(fresh));
    }

    public static bool IsReadable(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return true;
        try { JsonSerializer.Deserialize<SessionContextData>(json); return true; }
        catch (JsonException) { return false; }
    }

    public static SessionContextData FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new SessionContextData();
        // Unreadable saved state must not lock the seller out: it is dropped, and the end-of-turn save writes valid JSON again.
        try { return JsonSerializer.Deserialize<SessionContextData>(json) ?? new SessionContextData(); }
        catch (JsonException) { return new SessionContextData(); }
    }
}

/// <summary>An order saved with an auto-applied price answer (<see cref="PendingOrderItemData.AutoPriceArm"/>).</summary>
public sealed record AutoPriceUse(int OrderId, string Arm);

/// <summary>An order saved with the delivery charge the seller wrote in the message (<see cref="PendingOrderData.TextDeliveryCharge"/>).</summary>
public sealed record TextDeliveryUse(int OrderId, decimal Charge);

/// <summary>An edit the model understood and the seller has not confirmed yet: a product's new price, or one field of a customer.</summary>
public sealed class ModelEditData
{
    /// <summary>undo: the action-log entry the YES question was about.</summary>
    public int? LogId { get; set; }
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal? Amount { get; set; }
    public string? Field { get; set; }
    public string? Value { get; set; }
    /// <summary>exchange_size: the order and its 1-based item number, plus the new size or colour in Value.</summary>
    public int? OrderId { get; set; }
    /// <summary>edit_customer: the customer the name resolved to when the question was asked; checked again after YES.</summary>
    public int? CustomerId { get; set; }
    /// <summary>edit_product / delete_product / restore_product: the one product the question named; the change is applied to it by id after YES.</summary>
    public int? ProductId { get; set; }
    /// <summary>add_picture_product_duplicate: the catalog listings the warning named; "update" applies to these by id.</summary>
    public List<int> ProductIds { get; set; } = new();
    public int? ItemNo { get; set; }
    /// <summary>edit_order: the "edit order" instructions to run after YES, one per line ("1 = 3", "remove 2", "add Shirt 1").</summary>
    public List<string> Lines { get; set; } = new();
    /// <summary>held_negated: an action that would run without a YES, held because the message also said no / don't; it runs after YES.</summary>
    public QueuedModelTurn? Held { get; set; }
}

/// <summary>A message the model could not place with confidence: its words and the actions offered as taps.</summary>
public sealed class ActionChoiceData
{
    public string Message { get; set; } = "";
    public bool FromVoice { get; set; }
    public List<ActionChoiceOption> Options { get; set; } = new();
}

public sealed class ActionChoiceOption
{
    /// <summary>The action, or "none" for the "Kuch aur" tap.</summary>
    public string Action { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>The model's own 0 to 10 score for this action when it was offered (0 for "Kuch aur"); kept only to tune the cut-offs.</summary>
    public int Score { get; set; }
}

/// <summary>An advance the seller said with no order named ("chaar hazaar ka advance"): kept for the next reply, which names the order.</summary>
public sealed class PendingAdvanceData
{
    public decimal Amount { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>"How much did Sara pay?" was asked about this order.</summary>
public sealed class PaymentAskData
{
    public int OrderId { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>A further action from the same message, waiting until the open question is answered (see <c>DrainModelQueueAsync</c>).</summary>
public sealed record QueuedModelTurn(OrderTrackerBot.Application.Ai.TurnAction Action, string Message);
