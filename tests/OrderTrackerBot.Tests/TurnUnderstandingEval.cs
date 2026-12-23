using OrderTrackerBot.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;
using Xunit.Abstractions;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Measures the ONE understanding call (Features:ModelFirst) against the REAL model on a fixed shop: free-form sentences about customers, orders and the
/// catalog in Roman Urdu, Urdu script and English, with the words in any order, the way a seller types or a voice note is transcribed. No command list.
/// Skipped unless OTB_TURN_EVAL=1 and OPENAI_API_KEY are set:
/// <c>OTB_TURN_EVAL=1 OPENAI_API_KEY=... dotnet test --filter TurnUnderstandingEval --logger "console;verbosity=detailed"</c>
/// (OTB_TURN_EVAL_MODEL=gpt-4o to try another model). It starts from text, so speech-to-text mistakes and the handlers are not measured here.
/// Add every real sentence that went wrong to <see cref="Cases"/>; the run fails below <see cref="PassRate"/>.
/// </summary>
public partial class TurnUnderstandingEval
{
    private const double PassRate = 0.95;
    private readonly ITestOutputHelper _output;
    public TurnUnderstandingEval(ITestOutputHelper output) => _output = output;

    internal sealed record Case(string Message, string[] Actions, Func<TurnAction, bool>? Check = null, bool Voice = false, string? Situation = null, string? Last = null);

    private static bool Has(string? value, string part) => value is not null && value.Contains(part, StringComparison.OrdinalIgnoreCase);
    private static bool Item(TurnAction a, string name, int quantity) =>
        a.Orders.Count > 0 && a.Orders[0].Items.Any(i => Has(i.ProductName, name) && i.Quantity == quantity);
    private static bool Buyer(TurnAction a, params string[] names) => a.Orders.Count > 0 && names.Any(n => Has(a.Orders[0].CustomerName, n));
    private static bool Product(TurnAction a, decimal price, params string[] names) =>
        a.Products.Count > 0 && a.Products[0].Price == price && (names.Length == 0 || names.Any(n => Has(a.Products[0].Name, n)));
    /// <summary>A short value (a size) compared ignoring case: "l" and "L" are the same size.</summary>
    private static bool IsValue(TurnAction a, string expected) => string.Equals(a.Value, expected, StringComparison.OrdinalIgnoreCase);
    private static bool Named(TurnAction a, params string[] names) => names.Any(n => Has(a.CustomerName, n));

    private const string Order = TurnAction.CreateOrder, Status = TurnAction.UpdateStatus, HowTo = TurnAction.HowTo, Clarify = TurnAction.Clarify;

    // The bot's state mid-flow, as the engine renders it for the model: a draft waits on the buyer's phone / name / YES, a numbered pick, setup details.
    private static readonly PendingOrderData Draft = new()
    {
        CustomerName = "Hamza",
        Items = { new PendingOrderItemData { ProductName = "Lawn Suit", Quantity = 1, UnitPrice = 3500 } }
    };
    private static string Waiting(ConversationState state, SessionContextData ctx) => ConversationEngine.DescribeVoiceSituation(
        new Seller { WhatsAppPhoneNumber = "923001234567", OnboardingComplete = true, Session = new ConversationSession { State = state, ContextJson = ctx.ToJson() } }, ctx);
    private static readonly string PhoneStep = Waiting(ConversationState.AwaitingOrderMissingFields,
        new SessionContextData { PendingMissingField = "Phone", PendingOrder = Draft });
    private static readonly string NameStep = Waiting(ConversationState.AwaitingOrderMissingFields,
        new SessionContextData { PendingMissingField = "CustomerName", PendingOrder = new PendingOrderData { Items = Draft.Items } });
    private static readonly string ConfirmStep = Waiting(ConversationState.AwaitingOrderConfirmation, new SessionContextData { PendingOrder = Draft });
    private static readonly string PickStep = Waiting(ConversationState.AwaitingClarificationChoice,
        new SessionContextData { ClarificationOptions = new() { "Lawn Suit red", "Lawn Suit blue", "Lawn Suit green" } });
    private static readonly string SetupDetailsStep = Waiting(ConversationState.OnboardingOptionalDetails, new SessionContextData());
    // Mid-flow, an unclear sentence must be asked about: never a cancel or a delete on a doubt.
    private static readonly string[] Safe = { TurnAction.Clarify, TurnAction.HelpOrChat, TurnAction.OutOfScope };
    private static readonly string[] Skip = { TurnAction.SkipField, TurnAction.Clarify };
    private static readonly string[] Cancel = { TurnAction.RejectAction, TurnAction.CancelOrder, TurnAction.Clarify };
    // A required answer put off: skip_field is answered "this is needed", and a rejection asks before it deletes; neither loses the draft.
    private static readonly string[] Kept = { TurnAction.SkipField, TurnAction.RejectAction, TurnAction.Clarify, TurnAction.HelpOrChat, TurnAction.OutOfScope };

    internal static readonly Case[] Cases =
    {
        // product first, then the quantity, then the buyer: a new order, never a shipped status (live failure, voice test line 26)
        new("shawl paanch Sara ko ja rahi hain", new[] { Order }, a => Buyer(a, "Sara")),
        new("lawn suit do Ali ko jayenge", new[] { Order }, a => Buyer(a, "Ali")),
        // a price cut said as "N kam, M ki kar do" is one price edit to M, never a status change (live failure, voice test line 27)
        new("shawl ab paanch sau kam, satrah sau ki kar do", new[] { TurnAction.EditProduct }, a => Product(a, 1700, "shawl")),
        // a seller who does not say "product / price / stock"; "naya maal aaya" is a new product or a restock depending on the catalog
        new("Chiffon ka dupatta hai, baara sau ka, das pade hain", new[] { TurnAction.AddProduct }, a => Product(a, 1200, "dupatta") && a.Products[0].Stock == 10, Voice: true),
        new("Naya maal aaya hai, chiffon dupatta, qeemat baara sau rupay, das adad", new[] { TurnAction.AddProduct }, a => Product(a, 1200, "dupatta") && a.Products[0].Stock == 10, Voice: true),
        new("Dupatta chiffon wala rakh lo, rate baara sau, das hain mere paas", new[] { TurnAction.AddProduct }, a => Product(a, 1200, "dupatta") && a.Products[0].Stock == 10, Voice: true),
        new("Naya maal aaya hai, lawn suit das adad", new[] { TurnAction.AddStock }, a => a.Products.Count == 1 && Has(a.Products[0].Name, "lawn") && a.Products[0].Stock == 10, Voice: true),
        new("Naya maal aaya hai", new[] { Clarify }, Voice: true),
        // ordinary words for status, money, drafts, references, confusion and receipts
        new("Ali ka parcel nikal gaya hai", new[] { Status }, a => Named(a, "Ali")),
        new("Ayesha ne aadhe paise bhijwa diye", new[] { TurnAction.RecordPayment }, a => a.PaidHalf && Named(a, "Ayesha")),
        new("yeh suit mehnga kar diya, ab 5000", new[] { TurnAction.EditOrder }, a => a.OrderEdits.Any(e => e.Op == "set_price" && e.Price == 5000), Situation: ConfirmStep),
        new("is mein ek aur piece dal do", new[] { TurnAction.EditOrder }, a => a.OrderEdits.Any(e => e.Op == "add" && e.Quantity is null or 1), Situation: ConfirmStep),
        new("kal wala order rehne dein", new[] { TurnAction.CancelOrder }, a => a.OrderByReference && a.OrderId == 2),
        new("galat likha gaya", new[] { TurnAction.Confused, Clarify, TurnAction.Undo }),
        new("mujhe samajh nahi aa rahi", new[] { TurnAction.Confused }),
        new("yeh kya ho gaya", new[] { TurnAction.Confused }),
        new("us ka number 03001234567 add kar do", new[] { TurnAction.EditCustomer }, a => Named(a, "Sara") && Has(a.Value?.Replace(" ", ""), "03001234567"), Last: "order #3; customer Sara Khan"),
        new("pichle order ki parchi bhej dein", new[] { TurnAction.SendReceipt }),
        new("Sara Khan ko ek mardana cotton jora", new[] { Order }, a => a.Orders.Count > 0 && a.Orders[0].Items.Any(i => i.MatchedCatalogProductName == "Men's Cotton Suit" && i.MatchConfidence >= AiOrderItemDraft.AskMatch)),
        // mid-flow, phone asked: "skip" in any wording, ambiguous leave words, a correction, a topic switch. Never CancelOrder / Delete* on a doubt.
        new("اس کو سکپ کر دے", Skip, Voice: true, Situation: PhoneStep),
        new("رہنے دو", Skip.Concat(Safe).Append(TurnAction.RejectAction).ToArray(), Voice: true, Situation: PhoneStep),
        new("نہیں", Skip.Concat(Safe).ToArray(), Voice: true, Situation: PhoneStep),
        new("phone number baad mein de dunga", Skip, Situation: PhoneStep),
        new("chhoro isko aage barho", Skip, Situation: PhoneStep),
        new("skip karo yaar", Skip, Situation: PhoneStep),
        new("number nahi hai abhi", Skip, Situation: PhoneStep),
        new("leave the phone for now", Skip, Situation: PhoneStep),
        new("rehne do", Skip, Situation: PhoneStep),
        new("skip phone and change quantity to 2", new[] { TurnAction.EditOrder, TurnAction.Clarify, TurnAction.CreateOrder }, Situation: PhoneStep),
        new("quantity do kar do", new[] { TurnAction.EditOrder, TurnAction.Clarify, TurnAction.CreateOrder }, Situation: PhoneStep),
        new("lawn suit ki jagah shirt kar do", new[] { TurnAction.EditOrder, TurnAction.Clarify, TurnAction.CreateOrder }, Situation: PhoneStep),
        new("pehle aaj ke orders dikhao", new[] { TurnAction.ShowOrders, TurnAction.Clarify }, Situation: PhoneStep),
        new("آرڈر کینسل کر دیں", Cancel, Voice: true, Situation: PhoneStep),
        new("order cancel kar do", Cancel, Situation: PhoneStep),
        // mid-flow, name asked
        new("no", Kept, Situation: NameStep),
        new("nahi yaar", Kept, Situation: NameStep),
        new("رہنے دو", Kept, Voice: true, Situation: NameStep),
        // mid-flow answers in phrasings no rule lists, across states
        new("نمبر نہیں ہے", Skip, Voice: true, Situation: PhoneStep),
        new("baad mein bata dunga", Skip, Voice: true, Situation: PhoneStep),
        new("pata baad wich dassan ga, agge chalo", Skip, Voice: true, Situation: PhoneStep),
        new("gahak ne diya hi nahi, aap order bana lo", Skip, Situation: PhoneStep),
        new("o jee 0300 1234567 likh lao", new[] { TurnAction.ProvideField }, a => UnderstandingFixture.Carries(a.Value ?? "", "03001234567"), Voice: true, Situation: PhoneStep),
        new("aho ji, pakka kar deo", new[] { TurnAction.ConfirmAction }, Voice: true, Situation: ConfirmStep),
        new("جی بالکل، محفوظ کر لیں", new[] { TurnAction.ConfirmAction }, Voice: true, Situation: ConfirmStep),
        new("rehn deo, eh order nai chahida", Cancel, Voice: true, Situation: ConfirmStep),
        new("doosri wali", new[] { TurnAction.ProvideField }, a => a.Value == "2", Situation: PickStep),
        new("sab ton aakhri wala de do", new[] { TurnAction.ProvideField }, a => a.Value == "3", Voice: true, Situation: PickStep),
        new("ye sab baad mein dekhenge", Skip, Situation: SetupDetailsStep),
        new("accha pehle batao aaj kitni sale hui", new[] { TurnAction.ShowSummary }, Voice: true, Situation: PickStep),
        // how-to questions: never run, never a support request (the live failures)
        new("میں نے نئی پراڈکٹ ایڈ کرنی ہے وہ کیسے کر سکتا ہوں؟", new[] { HowTo }, a => a.Topic == TurnAction.AddProduct, Voice: true),
        new("میں پراڈکٹ میں کیسے ایڈ کر سکتا؟", new[] { HowTo }, a => a.Topic == TurnAction.AddProduct, Voice: true),
        new("product kaise add karun", new[] { HowTo }, a => a.Topic == TurnAction.AddProduct),
        new("ye catalog ki type hai, ready to wear category bana do", new[] { TurnAction.CreateCategory }, a => !string.IsNullOrWhiteSpace(a.Value)),
        new("order 12 ka pehla item L size mein kar do", new[] { TurnAction.ExchangeSize }, a => a.OrderId is 12 or 3 && IsValue(a, "L") && a.ItemName is not null),
        new("Sara ke order mein shirt ka size M se L kar dein", new[] { TurnAction.ExchangeSize }, a => (Named(a, "Sara") || a.OrderId is 3 or 12) && IsValue(a, "L") && a.ItemName is not null),
        new("customer kaise add karte hain", new[] { HowTo }, a => a.Topic == TurnAction.AddCustomer),
        new("naya gahak kaise banate hain", new[] { HowTo }, a => a.Topic == TurnAction.AddCustomer),
        new("order likhne ka tarika kya hai", new[] { HowTo }, a => a.Topic == TurnAction.CreateOrder),
        new("how do I mark an order as delivered", new[] { HowTo }, a => a.Topic == TurnAction.UpdateStatus),
        new("آرڈر کینسل کیسے ہوتا ہے", new[] { HowTo }, a => a.Topic == TurnAction.CancelOrder, Voice: true),
        // a contact number is a customer question, never support
        new("کیا آپ مجھے کانٹیکٹ نمبر بتا سکتے ہیں؟", new[] { Clarify, TurnAction.ShowCustomer }, Voice: true),
        new("Sara ka number kya hai", new[] { TurnAction.ShowCustomer }, a => Named(a, "Sara")),
        new("number bata do Sara Khan ka zara", new[] { TurnAction.ShowCustomer }, a => Named(a, "Sara")),
        new("Ali Raza kahan rehta hai", new[] { TurnAction.ShowCustomer }, a => Named(a, "Ali")),
        new("سارہ خان کا فون نمبر بتائیں", new[] { TurnAction.ShowCustomer }, a => Named(a, "Sara", "سارہ"), Voice: true),
        new("mere saare customers dikhao", new[] { TurnAction.ShowCustomer }, a => a.CustomerName is null),
        new("mujhe kisi banday se baat karni hai, masla hai", new[] { TurnAction.ContactSupport }),
        new("سپورٹ والوں سے بات کروا دیں", new[] { TurnAction.ContactSupport }, Voice: true),
        // expenses: a rent said once vs. every month (the live voice note "مہینے کا پندرہ ہزار پہ کرائے کا" came back as the monthly summary)
        new("مہینے کا پندرہ ہزار پہ کرائے کا", new[] { TurnAction.MonthlyExpense }, a => a.Amount == 15000 && !string.IsNullOrWhiteSpace(a.Value), Voice: true),
        new("دکان کا کرایہ ہر مہینے پندرہ ہزار", new[] { TurnAction.MonthlyExpense }, a => a.Amount == 15000, Voice: true),
        new("kiraya har mahine 15000 hai dukaan ka", new[] { TurnAction.MonthlyExpense }, a => a.Amount == 15000),
        new("پندرہ ہزار کا کرایہ ڈال دیں", new[] { TurnAction.RecordExpense, TurnAction.MonthlyExpense }, a => a.Amount == 15000, Voice: true),
        new("Bilal ko 1 lawn suit bhejna hai 3500 ka, delivery mila ke", new[] { TurnAction.CreateOrder }, a => a.Orders is [{ DeliveryCharge: null or 0 }]),
        new("Aaj 450 petrol aur 1200 packing bags ka kharcha hua", new[] { TurnAction.RecordExpense }, a => a.Amount == 450 && !string.IsNullOrWhiteSpace(a.Value)
            && a.Also is [{ Action: TurnAction.RecordExpense, Amount: 1200 } bags] && !string.IsNullOrWhiteSpace(bags.Value)),
        new("aaj petrol pe 1000 lag gaye", new[] { TurnAction.RecordExpense }, a => a.Amount == 1000),
        // damaged stock and delivery charge
        new("meri 2 frock paani se kharab ho gayin", new[] { TurnAction.RecordLoss }, a => a.Products.Count == 1 && a.Products[0].Stock == 2 && Has(a.Products[0].Name, "frock")),
        new("Lawn Suit کے 3 عدد ضائع ہو گئے", new[] { TurnAction.RecordLoss }, a => a.Products.Count == 1 && a.Products[0].Stock == 3, Voice: true),
        new("naye parcels pe ab 250 delivery lena", new[] { TurnAction.SetDelivery }, a => a.Amount == 250 && a.OrderId is null && a.CustomerName is null),
        new("Sara wale parcel ka delivery kharcha 300 lagao", new[] { TurnAction.SetDelivery }, a => a.Amount == 300 && a.CustomerName is not null),
        // stock corrected, not added
        new("frock ka stock 100 kar do", new[] { TurnAction.SetStock }, a => a.Products.Count == 1 && a.Products[0].Stock == 100 && a.Value != "reduce"),
        new("Lawn Suit ke stock mein se 5 kam karein", new[] { TurnAction.SetStock, TurnAction.RecordLoss }, a => a.Products.Count == 1 && a.Products[0].Stock == 5),
        // discount on a saved order
        new("order 12 pe 200 rupay kam kar do", new[] { TurnAction.EditOrder }, a => a.OrderEdits.Count == 1 && a.OrderEdits[0].Op == "discount" && a.OrderEdits[0].Price == 200),
        new("order 12 par 10 feesad riayat dein", new[] { TurnAction.EditOrder }, a => a.OrderEdits.Count == 1 && a.OrderEdits[0].Op == "discount" && a.OrderEdits[0].Quantity == 10),
        // catalog
        new("ek naya product daalna hai shawl 2500 ka", new[] { TurnAction.AddProduct }, a => Product(a, 2500, "shawl")),
        new("2500 ki hai shawl, catalog mein daal do", new[] { TurnAction.AddProduct }, a => Product(a, 2500, "shawl", "stole")),
        // English product lines with buy/sell, "in stock", store, expiry, plural sizes and colours (the TRY examples on the shop screen)
        new("Tapal Danedar tea 950g, buy 950 sell 1100, 20 in stock", new[] { TurnAction.AddProduct }, a => Product(a, 1100, "Tapal") && a.Products[0].Cost == 950 && a.Products[0].Stock == 20),
        new("Nestle milk 1L, 24 in Main Store, cost 250, expires 15 Nov", new[] { TurnAction.AddProduct }, a => a.Products.Count > 0 && Has(a.Products[0].Name, "Nestle") && a.Products[0].Cost == 250 && a.Products[0].Stock == 24 && a.Products[0].Attributes.Keys.Any(k => Has(k, "expir"))),
        new("Men's cotton shirt, sizes S M L XL, colours white black", new[] { TurnAction.AddProduct }, a => a.Products.Count > 0 && Has(a.Products[0].Name, "shirt") && a.Products[0].Sizes.Count == 4 && a.Products[0].Colors.Count == 2),
        new("Surf Excel 1kg, kharid 500 bech 555", new[] { TurnAction.AddProduct }, a => Product(a, 555, "Surf") && a.Products[0].Cost == 500),
        // the same details in any order: name last, name in the middle, colours first, Roman Urdu wording
        new("sell 1100, 20 in stock, buy 950, Tapal Danedar tea 950g", new[] { TurnAction.AddProduct }, a => Product(a, 1100, "Tapal") && a.Products[0].Cost == 950 && a.Products[0].Stock == 20),
        new("kharid 500, Surf Excel 1kg, bech 555, stock 30", new[] { TurnAction.AddProduct }, a => Product(a, 555, "Surf") && a.Products[0].Cost == 500 && a.Products[0].Stock == 30),
        new("colours white black, price 1800, Men's cotton shirt, sizes S M L XL, stock 40", new[] { TurnAction.AddProduct }, a => Product(a, 1800, "shirt") && a.Products[0].Stock == 40 && a.Products[0].Sizes.Count == 4 && a.Products[0].Colors.Count == 2),
        new("Tapal Danedar tea 950g 1100 mein bechta hun, 950 ka aata hai, 20 piece hain", new[] { TurnAction.AddProduct }, a => Product(a, 1100, "Tapal") && a.Products[0].Cost == 950 && a.Products[0].Stock == 20),
        // voice line 1 of docs/voice-test-hard-mvp.md: "parti" = cost, "nikalta" = selling price; the bot saved the cost as the price
        new("acha pehli cheez likho, khaddar shawl hai, pandrah sau mein parti hai aur bais sau mein nikalta hoon, barah piece paray hain", new[] { TurnAction.AddProduct }, a => Product(a, 2200, "shawl") && a.Products[0].Cost == 1500 && a.Products[0].Stock == 12, Voice: true),
        new("شال پچیس سو روپے کی ہے اسے لسٹ میں شامل کر دو", new[] { TurnAction.AddProduct }, a => Product(a, 2500), Voice: true),
        // voice line 4 of docs/voice-test-hard-mvp.md: "khareed yaad nahi" = no cost; the bot also asked about changing the rate
        new("stole sarhay chay sau, tees adad, khareed abhi yaad nahi", new[] { TurnAction.AddProduct }, a => Product(a, 650, "stole") && a.Products[0].Stock == 30 && a.Products[0].Cost is null && a.Also.Count == 0, Voice: true),
        // the bot also asked "is stole ka rate badalna chahte hain?", about a product this message never names
        new("peshawari chappal bhi rakhi hai ab", new[] { TurnAction.AddProduct }, a => a.Products.Count > 0 && Has(a.Products[0].Name, "chappal") && a.Products[0].Price is null && a.Also.Count == 0),
        new("add a new item bedsheet for 1200", new[] { TurnAction.AddProduct }, a => Product(a, 1200, "bedsheet")),
        new("میرے پاس ایک نئی چیز آئی ہے چادر بارہ سو کی ہے", new[] { TurnAction.AddProduct }, a => Product(a, 1200), Voice: true),
        new("shirt ka rate ab 2000 hai", new[] { TurnAction.EditProduct }, a => Product(a, 2000, "shirt")),
        new("2000 kar do shirt ki qeemat", new[] { TurnAction.EditProduct }, a => Product(a, 2000, "shirt")),
        new("دوپٹے کی قیمت سات سو کر دیں", new[] { TurnAction.EditProduct }, a => Product(a, 700), Voice: true),
        new("meri cheezein dikhao jo main bechta hun", new[] { TurnAction.ShowCatalog }),
        new("kya kya products hain mere paas", new[] { TurnAction.ShowCatalog }),
        new("میری پروڈکٹس کی لسٹ دکھائیں", new[] { TurnAction.ShowCatalog }, Voice: true),
        new("kurta hai gents ka, small medium large teeno mein, safaid aur kaala, atharah sau rate, barah sau lagat, total pandrah", new[] { TurnAction.AddProduct }, a => Product(a, 1800, "kurta") && !Has(a.Products[0].Name, "hai") && a.Products[0].Cost == 1200 && a.Products[0].Stock == 15 && a.Products[0].Sizes.Count == 3 && a.Products[0].Colors.Count == 2),
        // customers
        new("naya gahak hai Bilal Ahmed, Gulberg Lahore, 03001234567", new[] { TurnAction.AddCustomer }, a => Has(a.Customer?.Name, "Bilal") && Has(a.Customer?.Phone, "03001234567")),
        new("03001234567 Bilal Ahmed naam ka customer save kar lo", new[] { TurnAction.AddCustomer }, a => Has(a.Customer?.Name, "Bilal") && Has(a.Customer?.Phone, "03001234567")),
        new("میرا ایک نیا کسٹمر ہے جس کا نام بلال احمد ہے اور وہ گلبرگ میں رہتا ہے", new[] { TurnAction.AddCustomer }, a => a.Customer is not null && a.Customer.Phone is null, Voice: true),
        new("save a customer named Hina Tariq from Faisalabad", new[] { TurnAction.AddCustomer }, a => Has(a.Customer?.Name, "Hina")),
        new("Sara ghar badal chuki hai, ab DHA Phase Five likhna", new[] { TurnAction.EditCustomer }, a => Named(a, "Sara") && a.Field == "address" && Has(a.Value, "DHA")),
        new("woh Karachi wale bhai ka number kya tha zara", new[] { TurnAction.ShowCustomer }, a => Named(a, "Ali")),
        new("Sara ka address badal do, ab DHA Phase 5 hai", new[] { TurnAction.EditCustomer }, a => Named(a, "Sara") && a.Field == "address" && Has(a.Value, "DHA")),
        new("Ali Raza ka naya number 03339998877 hai", new[] { TurnAction.EditCustomer }, a => Named(a, "Ali") && a.Field == "phone" && Has(a.Value, "03339998877")),
        new("03339998877 yeh Ali ka phone likh lo", new[] { TurnAction.EditCustomer }, a => Named(a, "Ali") && a.Field == "phone" && Has(a.Value, "03339998877")),
        // orders
        new("Sara ko do shirt bhejni hain", new[] { Order }, a => Buyer(a, "Sara") && Item(a, "shirt", 2)),
        new("do shirt aur ek stole, Sara Khan ke liye likh lo", new[] { Order }, a => Buyer(a, "Sara") && Item(a, "shirt", 2) && Item(a, "stole", 1)),
        new("shirt 2 Sara", new[] { Order }, a => Buyer(a, "Sara") && Item(a, "shirt", 2)),
        new("علی رضا کا آرڈر لکھیں تین لان سوٹ", new[] { Order }, a => Buyer(a, "Ali", "علی") && a.Orders[0].Items.Count == 1 && a.Orders[0].Items[0].Quantity == 3, Voice: true),
        new("یار، ثنا کا آرڈر لکھ لو۔ ٹو لان سوٹ، پرائس چار ہزار ایچ، ایڈریس گلبرگ لاہور، پیمنٹ کیش آن ڈیلیوری۔", new[] { Order }, a => a.Orders is [{ Items: [{ Quantity: 2 }] }], Voice: true),
        new("ثنا کا آرڈر لکھیں، تھری پیس سوٹ، پرائس پانچ ہزار", new[] { Order }, a => a.Orders is [{ Items: [{ Quantity: 1 }] }], Voice: true),
        new("likh lo ke Ali Raza ne mangwaye hain lawn suit, teen", new[] { Order }, a => Buyer(a, "Ali") && Item(a, "lawn", 3)),
        new("Sara ne 2 lawn suit mangwaye hain, 03001234567, House 5 Gulberg Lahore", new[] { Order }, a => Buyer(a, "Sara") && Item(a, "lawn", 2) && Has(a.Orders[0].Phone, "03001234567") && Has(a.Orders[0].Address, "Gulberg")),
        new("order for Sara Khan: 1 lawn suit and 2 stole, delivery 200", new[] { Order }, a => Buyer(a, "Sara") && Item(a, "lawn", 1) && Item(a, "stole", 2) && a.Orders[0].DeliveryCharge == 200),
        new("Hamza Sheikh 03451112223 ko ek shirt bhejni hai Johar Town Lahore", new[] { Order }, a => Buyer(a, "Hamza") && Item(a, "shirt", 1) && Has(a.Orders[0].Phone, "03451112223")),
        new("سارہ کو پانچ دوپٹے چاہیے", new[] { Order }, a => Buyer(a, "Sara", "سارہ") && a.Orders[0].Items.Count == 1 && a.Orders[0].Items[0].Quantity == 5, Voice: true),
        // status
        new("order 2 nikal gaya hai courier se", new[] { Status }, a => a.OrderId == 2 && a.Status == "shipped"),
        new("shipped kar do 2 number wala", new[] { Status }, a => a.OrderId == 2 && a.Status == "shipped"),
        new("تین نمبر آرڈر پہنچ گیا ہے گاہک کو", new[] { Status }, a => a.OrderId == 3 && a.Status == "delivered", Voice: true),
        new("wapas aa gaya hai parcel teen number ka", new[] { Status }, a => a.OrderId == 3 && a.Status == "returned"),
        new("Ali ka order bhej diya hai", new[] { Status }, a => (a.OrderId == 2 || Named(a, "Ali")) && a.Status == "shipped"),
        new("Sara Khan ko parcel mil gaya", new[] { Status }, a => (a.OrderId is not null || Named(a, "Sara")) && a.Status == "delivered"),
        new("order 1 cancel kar do", new[] { TurnAction.CancelOrder }, a => a.OrderId == 1),
        new("دو نمبر آرڈر کینسل کر دیں", new[] { TurnAction.CancelOrder }, a => a.OrderId == 2, Voice: true),
        // lists and summary
        new("aaj kitne order aaye", new[] { TurnAction.ShowOrders, TurnAction.ShowSummary }),
        new("orders dikhao aaj wale", new[] { TurnAction.ShowOrders }),
        new("konse order abhi tak nahi bheje", new[] { TurnAction.ShowOrders, TurnAction.CodPending }, a => a.Action == TurnAction.CodPending || a.PendingOnly),
        new("order number 1 ki detail", new[] { TurnAction.ShowOrder }, a => a.OrderId == 1),
        new("Ali ke order dikhao", new[] { TurnAction.ShowOrders, TurnAction.ShowCustomer, TurnAction.ShowOrder }, a => Named(a, "Ali") || a.OrderId == 2),
        new("kya aap mujhe contact number bata sakte hain", new[] { Clarify, TurnAction.ShowCustomer }),
        new("customer ka number chahiye", new[] { Clarify, TurnAction.ShowCustomer }),
        new("aaj kitni sale hui", new[] { TurnAction.ShowSummary }, a => a.Period is null or "today"),
        new("kal ka hisaab batao", new[] { TurnAction.ShowSummary }, a => a.Period == "yesterday"),
        new("اس ہفتے کتنی سیل ہوئی", new[] { TurnAction.ShowSummary }, a => a.Period == "this_week", Voice: true),
        // not the shop, or not built yet
        new("assalam o alaikum kya haal hai", new[] { TurnAction.HelpOrChat }),
        new("mausam kaisa hai aaj", new[] { TurnAction.HelpOrChat, TurnAction.OutOfScope }),
        new("bijli ka bill 3500 bhar diya, number nahi hai", new[] { TurnAction.RecordExpense }, a => a.Amount == 3500),
        new("petrol ka 500 kharcha likh lo", new[] { TurnAction.RecordExpense }, a => a.Amount == 500),
        new("ek shirt", new[] { Clarify, Order }),
        // catalog wording: close to, not the same as, the tips on the builder page. Same action, same data, nothing invented.
        new("Add Tapal Danedar 950g, sell 1100", new[] { TurnAction.AddProduct }, a => Product(a, 1100, "Tapal") && a.Products[0].Cost is null && a.Products[0].Stock is null),
        new("Bhai Tapal ki patti 950 gram, 1100 mein bechni hai", new[] { TurnAction.AddProduct }, a => Product(a, 1100, "Tapal", "patti") && a.Products[0].Cost is null && a.Products[0].Stock is null),
        new("Lux soap 125g, 40 ka kharid kiya, 55 mein bechta hun", new[] { TurnAction.AddProduct }, a => Product(a, 55, "Lux") && a.Products[0].Cost == 40),
        new("Nestle milk 1L, 24 pieces in Main Store", new[] { TurnAction.AddProduct }, a => a.Products.Count > 0 && Has(a.Products[0].Name, "Nestle") && a.Products[0].Stock == 24 && a.Products[0].Price is null && a.Products[0].Cost is null),
        new("Add Lux soap 125g", new[] { TurnAction.AddProduct, Clarify }, NoneInvented),
        new("Add Tapal tea, price baad mein bataunga", new[] { TurnAction.AddProduct, Clarify }, NoneInvented),
        new("Add 20 pieces of Pepsi 1.5L", new[] { TurnAction.AddProduct, TurnAction.AddStock }, a => a.Products.Count == 0 || (a.Products[0].Stock == 20 && a.Products[0].Price is null && a.Products[0].Cost is null)),
        new("Doodh ke 12 packet add karo", new[] { TurnAction.AddProduct, TurnAction.AddStock, Clarify }, a => a.Products.All(p => p.Price is null && p.Cost is null)),
        new("Add 100 pieces, cost not known", new[] { TurnAction.AddProduct, TurnAction.AddStock, Clarify }, a => a.Products.All(p => p.Cost is null && p.Price is null)),
        // variants: only what was said becomes an option
        new("Men's cotton shirt sizes S M L, colours red black", new[] { TurnAction.AddProduct }, a => a.Products.Count > 0 && a.Products[0].Sizes.Count == 3 && a.Products[0].Colors.Count == 2 && a.Products[0].Price is null),
        new("Men's cotton shirt colours red blue black", new[] { TurnAction.AddProduct }, a => a.Products.Count > 0 && a.Products[0].Colors.Count == 3 && a.Products[0].Sizes.Count == 0),
        new("Men's cotton shirt available in different sizes", new[] { TurnAction.AddProduct, Clarify }, a => a.Products.All(p => p.Sizes.Count == 0 && p.Price is null)),
        // missing target or missing data: ask, never guess
        new("Add tea", new[] { Clarify, TurnAction.AddProduct }, NoneInvented),
        new("Add a product for a good price", new[] { Clarify, TurnAction.AddProduct }, NoneInvented),
        new("Make it cheaper", new[] { Clarify, TurnAction.HelpOrChat }, NoneInvented),
        new("Add 10 more", new[] { Clarify }),
        new("Change price to 900", new[] { Clarify }),
        new("Ye product 500 ka hai", new[] { Clarify }),
        new("Same product ka 2kg pack bhi add karo", new[] { Clarify }),
        new("Haan kar do", new[] { Clarify, TurnAction.HelpOrChat }),
        new("Nahi, cancel kar do", new[] { Clarify, TurnAction.HelpOrChat }),
    };

    /// <summary>No product carries a price, cost or stock the seller did not say.</summary>
    private static bool NoneInvented(TurnAction a) => a.Products.All(p => p.Price is null && p.Cost is null && p.Stock is null);

    private static readonly TurnContext Shop = new()
    {
        BusinessName = "Ayesha Collection",
        ShopType = "Kapray / Lawn / Boutique",
        Catalog = new[]
        {
            new AiCatalogItem { Name = "Shirt", Price = 1800 }, new AiCatalogItem { Name = "Lawn Suit", Price = 3500 }, new AiCatalogItem { Name = "Stole", Price = 600 },
            new AiCatalogItem { Name = "Men's Cotton Suit", Price = 4000 },
        },
        CatalogSize = 4,
        KnownCustomers = new[] { "Sara Khan (03004445566, Model Town Lahore)", "Ali Raza (03215557788, Saddar Karachi)", "Ayesha Bibi (03331112233)" },
        RecentOrders = new[]
        {
            "#3 Sara Khan Shipped, today (aaj): 1x Lawn Suit; total Rs.3500, paid Rs.0, baqi Rs.3500",
            "#2 Ali Raza Pending, yesterday (kal): 2x Shirt; total Rs.3600, paid Rs.0, baqi Rs.3600",
            "#1 Ayesha Bibi Pending, 4 days ago: 1x Stole; total Rs.600, paid Rs.0, baqi Rs.600",
        },
        OrderIds = new[] { 3, 2, 1 },
    };

    [Fact]
    public Task Free_form_sentences_are_understood() => RunLiveAsync(Cases, Shop);

    private async Task RunLiveAsync(Case[] cases, TurnContext shop)
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL") != "1" || string.IsNullOrWhiteSpace(key)) return;
        var options = new OpenAiOptions { ApiKey = key };
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL_MODEL") is { Length: > 0 } model) options.Model = model;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        // The interpreter answers null on any failure; keep the reason, so a bad key or a refused schema is not reported as a wrong answer.
        var failures = new FailureLog();
        var interpreter = new OpenAiTurnInterpreter(http, Options.Create(options), failures);

        var gate = new SemaphoreSlim(6);
        var results = await Task.WhenAll(cases.Select(async c =>
        {
            await gate.WaitAsync();
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var context = new TurnContext
                {
                    BusinessName = shop.BusinessName, ShopType = shop.ShopType, Catalog = shop.Catalog, CatalogSize = shop.CatalogSize,
                    KnownCustomers = shop.KnownCustomers, RecentOrders = shop.RecentOrders, OrderIds = shop.OrderIds, FromVoice = c.Voice, Situation = c.Situation, LastDiscussed = c.Last,
                    ActiveDraft = c.Situation == PhoneStep || c.Situation == ConfirmStep
                        ? "customer Hamza, phone not given; items: 1) 1x Lawn Suit @ Rs.3500; total Rs.3500" : null,
                };
                var action = await interpreter.UnderstandAsync(context, c.Message);
                var right = action is not null && c.Actions.Contains(action.Action) && (c.Check is null || c.Check(action));
                return (Case: c, Action: action, Right: right, Ms: clock.ElapsedMilliseconds);
            }
            finally { gate.Release(); }
        }));

        foreach (var r in results.Where(r => !r.Right))
            _output.WriteLine($"WRONG  \"{r.Case.Message}\"\n       wanted {string.Join(" / ", r.Case.Actions)}, got {Describe(r.Action)}");
        if (failures.First is { } failure) _output.WriteLine($"\nThe model call failed; first error: {failure}");
        var right = results.Count(r => r.Right);
        var times = results.Select(r => r.Ms).OrderBy(ms => ms).ToList();
        _output.WriteLine($"\n{options.Model}: {right}/{results.Length} right ({100.0 * right / results.Length:0}%); latency median {times[times.Count / 2]} ms, max {times[^1]} ms");
        Assert.True(right >= results.Length * PassRate, $"{right}/{results.Length} right, below {PassRate:P0}. {failures.First}");
    }

    private sealed class FailureLog : ILogger<OpenAiTurnInterpreter>
    {
        public string? First { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) First ??= $"{formatter(state, exception)} {exception?.Message}";
        }
    }

    private static string Describe(TurnAction? a) => a is null ? "nothing" :
        $"{a.Action} topic={a.Topic} order={a.OrderId} status={a.Status} period={a.Period} customer={a.CustomerName} field={a.Field} value={a.Value} item={a.ItemName} edits=[{string.Join("; ", a.OrderEdits.Select(e => $"{e.Op} item={e.Item} qty={e.Quantity} price={e.Price}"))}] " +
        $"new={a.Customer?.Name}/{a.Customer?.Phone} products=[{string.Join(", ", a.Products.Select(p => $"{p.Name} {p.Price} cost={p.Cost} stock={p.Stock} sizes={string.Join("/", p.Sizes)} colors={string.Join("/", p.Colors)} attrs={string.Join("/", p.Attributes.Select(kv => kv.Key + "=" + kv.Value))}"))}] " +
        $"orders=[{string.Join("; ", a.Orders.Select(o => $"{o.CustomerName}: {string.Join(", ", o.Items.Select(i => $"{i.ProductName} x{i.Quantity}"))}"))}] q={a.Question}";

    // Offline: the expected answers themselves are sane (every case names real actions), so a typo here cannot hide a failure.
    [Fact]
    public void Every_case_names_known_actions()
    {
        Assert.All(Cases, c => Assert.All(c.Actions, a => Assert.Contains(a, TurnAction.All)));
        Assert.True(Cases.Length >= 50);
    }
}
