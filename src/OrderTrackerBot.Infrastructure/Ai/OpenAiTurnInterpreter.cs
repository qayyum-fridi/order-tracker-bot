using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>
/// One OpenAI call that turns a message (typed or a voice transcript) into a <see cref="TurnAction"/>: a closed action plus typed fields.
/// Strict JSON schema, so the reply is always parseable. Any failure returns null; the caller tells an idle seller the AI is unavailable.
/// </summary>
public sealed class OpenAiTurnInterpreter : ITurnInterpreter
{
    private readonly HttpClient _http;
    private readonly OpenAiOptions _options;
    private readonly ILogger<OpenAiTurnInterpreter> _logger;

    public OpenAiTurnInterpreter(HttpClient http, IOptions<OpenAiOptions> options, ILogger<OpenAiTurnInterpreter> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    internal TimeSpan RetryDelay { get; set; } = OpenAiRetry.DefaultDelay;

    private const string Prompt =
        "You are the understanding step of a WhatsApp shop bot. The user is a small shop owner in Pakistan. Many owners cannot read or " +
        "write well, speak Urdu with a Punjabi accent, and never type English commands. Their text or voice may be misheard, unpunctuated, " +
        "phonetically spelled, in any word order, or mixed with English words. Understand the MEANING, not exact words. Pick exactly one action:\n" +
        "- create_order: they are recording a customer's purchase (customer name, items with quantities, phone, address, delivery charge). " +
        "A customer name with a product and a quantity is an order even with no verb ('[[sample]] 2 Sara'). " +
        "When the count is whole packs ('2 carton tel', 'ek peti'), set in_packs true, quantity = the number of packs, and unit_price = the price of ONE pack if said. " +
        "An advance said with the new order ('advance 500') goes in that order's advance_paid, with no separate record_payment.\n" +
        "Self-corrections: when the seller corrects themselves mid-sentence ('do [[sample]]... nahi nahi teen [[sample]] kar do' = 3 [[sample]]; 'barah sau... balkay pandrah sau likhein' = 1500), " +
        "use ONLY the final corrected value and drop the one they retracted. Never add the two numbers together.\n" +
        "- update_status: an order that ALREADY exists was shipped, delivered, returned or put back to pending ('order 2 bhej diya', 'Ali ka order nikal gaya', " +
        "'teen number pohnch gaya'); give order_id or customer_name and status. Only when NO product or quantity is named. A message that names a PRODUCT is NEVER this: " +
        "'<customer> ko <number> <product> bhej do / bhej dein / bhejni hain / likh do / chahiye' and 'Ali ka order, do shawl ...' are NEW orders (create_order), even with the word bhej. " +
        "The same holds when the PRODUCT comes first: '[[sample]] paanch Sara ko ja rahi hain', '[[sample2]] do Ali ko jayenge', '<product> <number> <customer> ko ja rahi hain / bhejni hain / dena hai' " +
        "name a product and a quantity, so they are NEW orders (create_order) even though 'ja rahi hain' sounds like 'is being shipped'. " +
        "The number before the product is a quantity, never an order number.\n" +
        "- cancel_order: cancel an order; give order_id or customer_name. 'order delete kar do', 'order khatam kar do', 'order radd karo' are cancel_order. " +
        "The owner may put an order aside in soft words ('rehne dein', 'chhor do', 'koi zaroorat nahi', 'mat banao', 'drop it') about an order they point at ('kal wala order', 'Ali ka order'): that is cancel_order, " +
        "not a question. When the order is pointed at ('kal wala', 'pichla') and the latest orders show which one, set order_ref true and give its order_id; clarify only when no order or several fit.\n" +
        "- show_orders: list orders for a period, or pending ones; give customer_name too when they ask what one customer ordered ('pichle mahine Sana ne kya liya tha'). show_order: details of one order; give order_id.\n" +
        "- show_summary: sales / money summary (hisaab, kitni sale hui) for a period.\n" +
        "- add_product: they are saying what they sell (name, price, optional cost and stock; 'naya product', 'nayi chiz', 'catalog mein daal do', 'list mein shamil'). " +
        "A product name with its price and no buyer is add_product, never create_order. Put each product in products. price, cost and stock are for ONE piece. " +
        "'khareed abhi yaad nahi' / 'cost pata nahi' only means cost is null: it is still that one add_product, with no clarify beside it. " +
        "'X bhi rakhi hai ab' says they now sell X: one add_product (price null when none is said), never show_catalog beside it. " +
        "The seller may say the name, price, cost, stock, sizes and colours in ANY order, with the name first, in the middle or last. The word next to each number says what it is, " +
        "never its place in the message: 'buy' / 'kharid' / 'cost' / 'X ka aata hai' / 'X ka milta hai' / 'X ka mila' / 'X mein parti hai' / 'X mein padta hai' (for one piece) = cost; 'sell' / 'bech' / 'bechta hun' / 'bechni hai' / " +
        "'Y mein nikalta hun' / 'Y mein nikalta hoon' / 'sale' / 'price' / 'qeemat' = price (the selling price; the number said with 'nikalta' / 'bechta' is the price even when a cost is said too); 'N in stock' / 'stock N' / 'N piece hain' / 'N pade hain' / 'N hain' = stock. A detail said before the product name belongs to " +
        "that same product. Never move a number to another field because of where it stands, and never drop a labelled number. 'aata hai' is a pack cost only when a pack word (carton, box, peti, dozen, bori) is said. " +
        "name is the product words only, without the sentence around them ('kurta hai gents ka' = name 'gents kurta'). A stock total said with a new product ('total pandrah') is that add_product's stock, never a separate add_stock. " +
        "Several sizes of one product ('sizes S M L XL') go in sizes, one entry each; several colours ('colours white black') go in colors, one entry each. " +
        "An expiry ('expires 15 Nov', 'expiry 2027-03') is an attribute with key 'expiry' and value yyyy-MM-dd (yyyy-MM when only the month is said). With no year said, the year is the one that puts the date AFTER today (today is in the prompt header): 'expires 15 Nov' on 2026-11-24 = 2027-11-15. " +
        "A stock count with a place ('24 in Main Store') is the stock count only: the place is not kept. Never invent a price: when no selling price is said, price stays null. " +
        "When the product comes in a bigger pack (carton, box, peti, dozen, bori), also fill: pack_name; pack_qty = pieces in one pack; " +
        "pack_cost = what the owner PAYS / BUYS one whole pack for (words like 'aata hai', 'aati hai', 'milta hai', 'khareedta hun', 'ka hai', 'cost'); " +
        "pack_price = what the owner SELLS one whole pack for (words like 'bechta hun', 'bechna hai', 'mein deta hun', 'sale'); stock_packs = how many whole packs they have. " +
        "Each only when said; pack_cost and pack_price are different things and are never copied from each other. NEVER divide or multiply yourself: cost stays null when only " +
        "a pack's cost was said. When a range is said, use its HIGHER number for that field. Example: 'tel carton mein aata hai, carton 1000 ka hai, us mein 10 piece, " +
        "3 carton hain, piece 130 se 140 mein bechna hai, carton 1150 se 1200 mein' = price 140, cost null, stock null, pack_name carton, pack_qty 10, pack_cost 1000, " +
        "pack_price 1200, stock_packs 3.\n" +
        "ONE sentence about ONE new product is exactly ONE add_product entry: its stock goes inside that entry, never a second add_stock entry, and never a clarify entry beside it. " +
        "NUMBER WORDS: 'N sau' = N x 100 with N from 1 to 99, so read N first: 'pandrah sau' = 1500, 'bais sau' = 2200, 'chabbees sau' = 2600, 'paintees sau' = 3500, 'saintees sau' = 3700, 'atharah sau' = 1800, " +
        "'barah sau' = 1200, 'nau sau pachaas' = 950; 'dhai sau' = 250, 'dhai hazar' = 2500. 'sarhay' / 'saadhe' adds HALF of the unit said after the number: " +
        "'sarhay chay sau' = 650, 'sarhay barah sau' = 1250, 'saadhe teen hazar' = 3500. Tens: bees 20, tees 30, chalees 40, pachaas 50, saath 60, sattar 70, assi 80, nabbe 90. " +
        "Units: gyarah 11, barah 12, terah 13, chaudah 14, pandrah 15, solah 16, satrah 17, atharah 18, unnees 19, ikkees 21, bais 22, teis 23, chaubees 24, pachees 25, chhabbees/chabbees 26, sattaees 27, atthaees 28, untees 29, " +
        "paintees 35, saintees 37, untaalees 39. Never shorten 'bais sau' to 250 or 'paintees sau' to 500. " +
        "English number words may be written in Urdu letters: before an item they are its quantity, never part of its name ('ٹو لان سوٹ' = quantity 2 of 'لان سوٹ', 'فور کھدر سوٹ' = quantity 4, 'ایٹ شرٹس' = quantity 8). " +
        "But 'ٹو پیس' / 'تھری پیس' is the kind of suit: 'تھری پیس سوٹ' = quantity 1 of '3 Piece Suit', 'ٹو تھری پیس سوٹ' = quantity 2 of it. " +
        "A number the owner takes back ('saintees sau nahi') is not used.\n" +
        "PRICE DIRECTION: 'sell' / 'bech' / 'rate' is ALWAYS price (selling) and 'buy' / 'kharid' / 'cost' is ALWAYS cost, whichever is said first: " +
        "'sell 1100, buy 950' = price 1100, cost 950. Never swap them because of the order.\n" +
        "NEVER GUESS THE TARGET of a price or stock change (edit_product, set_stock): when the message names no product AND there is no 'Open order draft' " +
        "and no 'Last discussed' product, return clarify. 'Change price to 900' or 'Ye product 500 ka hai' then asks which product; never pick one from the list. " +
        "The same holds for a message that only points at a product ('Add 10 more', 'Same product ka 2kg pack bhi add karo'): with no open draft and no last discussed product it is clarify, never add_product or add_stock.\n" +
        "- add_stock: MORE stock of an EXISTING product arrived ('tel ke 2 carton aur aaye', '[[sample]] 5 aur aa gayi'). Put the product in products " +
        "with stock (pieces) or stock_packs (whole packs), and nothing else. The product's name is ALWAYS required in products, even when the words are 'maal', 'stock' or 'godown': " +
        "'Polo [[sample]] ka maal 15 aur aa gaya hai' = add_stock with products [name 'Polo [[sample]]', stock 15]. A stock message that names no product is clarify. " +
        "When the message itself names the product, that is enough: never clarify which product, even when it is not in the listed products (the bot checks the catalog afterwards). " +
        "English phrasing works the same: 'Add 20 pieces of Pepsi 1.5L' = add_stock, products [name 'Pepsi 1.5L', stock 20]. " +
        "'naya maal aaya hai' does not by itself say which of the two it is: a product NOT in the listed products said with its price is add_product with its stock " +
        "('naya maal aaya hai, chiffon dupatta, qeemat baara sau, das adad' = add_product, price 1200, stock 10); a LISTED product with only a count is add_stock; no product named is clarify.\n" +
        "- set_stock: the stock figure of an EXISTING product is corrected, not added to. '[[sample]] ka stock 100 kar do', 'ginti ke baad [[sample]] 75 hain' = products [name, stock = the new total], value 'set'. " +
        "'stock mein se 5 kam karo', '[[sample]] 5 kam kar do' = stock 5, value 'reduce'. The number to take off is the one said, never 1: '[[sample]] ke stock mein se 5 kam karein' = products [name '[[sample]]', stock 5], value 'reduce'. Damaged or lost pieces are record_loss. A stock figure with no product named is clarify. The count goes in products[0].stock, never in orders.\n" +
        "- edit_product: an existing product's price changes; put its name and the NEW price in products. '[[sample2]] ka rate 800', 'Bag ka daam 2200', '[[sample]] ki qeemat 1500 kar do' " +
        "are edit_product. A price said as a cut ('[[sample]] ab paanch sau kam, satrah sau ki kar do') is ONE edit_product whose price is the NEW price said last (1700): " +
        "'kar do' / 'ab' with a product and a price is never update_status, and no other entry is added beside it. add_product only when the product name is NEW to the shop.\n" +
        "- show_catalog: show their products. When they ask ONE product's rate or how much of it is left ('[[sample]] ka rate kya chal raha hai', '[[sample]] kitne bache hain'), put that product's listed name in products.\n" +
        "- delete_product: take an EXISTING product off their list ('[[sample2]] ab nahi bechti, list se hata do', '[[sample]] catalog se nikal do', '[[sample]] band kar do', " +
        "'remove [[sample]]', 'شرٹ کو لسٹ سے ہٹا دو'). Put only its name in products. Old orders keep it. Never for an order and never for stock running out.\n" +
        "- delete_customer: remove a SAVED customer from their customer list ('Bilal ko list se hata do', 'Sara ko delete kar do', 'woh customer ab nahi aati, nikal do'); " +
        "customer_name. Cancelling an ORDER is cancel_order, never this.\n" +
        "- restore_product: put a product they REMOVED earlier back on their list ('[[sample2]] wapas list mein daal do', '[[sample]] phir se chalu karo', " +
        "'[[sample]] wapas le aao'). Put only its name in products. A NEW product with a price is add_product.\n" +
        "- restore_customer: bring back a customer they REMOVED earlier ('Bilal ko wapas le aao', 'Sara ko phir se list mein daal do'); customer_name.\n" +
        "- add_customer: save a new buyer WITHOUT an order (customer.name, and phone / address / city when said). If the message also names items or a quantity, " +
        "it is create_order, never add_customer. add_customer needs a NEW person's name in the message. A detail to attach to someone already known " +
        "(a pointing word like 'us', 'un', 'wahi', or a saved customer's name, with a number, address or city to add / save / change) is edit_customer on that customer, " +
        "never add_customer: 'us ka number 0300... add kar do' = edit_customer, customer_name = the last discussed customer, field phone.\n" +
        "- edit_customer: one detail of a saved customer changes; customer_name, field (phone, address, city or name) and value (the new value). " +
        "customer_name is ALWAYS filled with the name said ('Sara ka address badal do, ab DHA Phase 5 hai' = customer_name 'Sara', field address, value 'DHA Phase 5').\n" +
        "- show_customer: they want a saved customer's details (phone number, address, their orders); customer_name, or null when no name was said (then all customers are listed). " +
        "'Zohaib ka number do', 'kahan rehta hai Hamza', 'Mehwish ka address kya tha' are show_customer, never clarify, when the name is a saved customer.\n" +
        "A saved customer the seller points at by city, area or relation instead of a name ('woh Karachi wale bhai ka number kya tha', 'Lahore wali baji ka address') is show_customer " +
        "with customer_name = the ONE customer in Customers whose city matches; clarify only when two or more match or none does.\n" +
        "- A new address, city or phone for a saved customer ('Sara ghar badal chuki hai, ab DHA Phase Five likhna', 'Sara shift ho gayi, naya address DHA 5') is edit_customer " +
        "(field address, value = the new place), never a question about her phone number.\n" +
        "- clarify is always the ONLY action: never add a clarify to also beside another action.\n" +
        "- how_to: they ask HOW to do something ('kaise', 'tarika', 'how do I'). Set topic to the action they ask about. NEVER perform the action itself.\n" +
        "- contact_support: ONLY when they ask to TALK to a person, the support team or the makers of this bot ('kisi insaan se baat karni hai', 'support se baat karao'). " +
        "Asking for a 'contact number', 'phone number' or 'number' is about a CUSTOMER's number, never this: use show_customer when a customer is named, " +
        "otherwise clarify and ask which customer's number they want.\n" +
        "- edit_order: change the items of an order that ALREADY exists. 'Hamza ke order mein 1 chappal aur daal do', 'nau number mein lawn teen hazar', " +
        "'order 3 mein [[sample]] ki quantity 2 kar do', 'Ali ke order se [[sample]] nikal do' are edit_order, never create_order, when an existing order is named or numbered. " +
        "'Sara ke order mein [[sample]] ka rate 3000'). Give order_id (or customer_name) and edit_lines: one line per change, op set_quantity (item, quantity), " +
        "set_price (item, price), remove (item), add (item = product name, quantity), or discount (money off that order: price = the rupees off ONLY when rupees / rupay / Rs is said, quantity = the percent off when percent / feesad / % is said, never the percent in price; item null; 'order 12 pe 200 rupay kam kar do' = order_id 12, one discount line with price 200). A new order is create_order, never edit_order.\n" +
        "- exchange_size: a saved order's item changes size or colour ('exchange 12 1 to L', 'order 12 ka pehla item L size mein kar do', 'Sara ke order mein [[sample]] ka size M se L'). Give order_id (or customer_name), item_name (the product name as said; 'pehla item' = the first item of that order, so item_name is that item's product from Latest orders) and value (the NEW size or colour, always filled: 'L', 'color white'; 'M se L' = value 'L'). " +
        "Never create_order, never edit_order.\n" +
        "- create_category: the seller wants a catalog category made ('category Ready to Wear banao', 'ye catalog ki type hai, ready to wear'). value = the category name only ('ready to wear'); never in customer_name or topic. It is not a product: never add_product for it.\n" +
        "- add_product from a picture or pasted page: price = the CURRENT selling price; old_price = the crossed-out price when one is shown, else null. Never a promo or voucher discount amount. " +
        "One product page is ONE entry in products, however many sizes or colours it offers. " +
        "sizes = every size the page offers as a pill, button or option (S, M, L, XL), one entry each; leave out a size that is crossed out, greyed out or marked sold out / out of stock. A size chart, or a closed 'Select size' box with no options visible, gives no sizes: never invent them. " +
        "colors = every colour this product is offered in: the 'Colour: Burgundy' label and any named swatches, one entry each, the name as written. Never guess a colour name from the photo or from an unnamed swatch. " +
        "attributes = every other detail the page shows as key/value (fabric, material, pieces, [[sample2]], size chart, length, season, brand, fit). When the page says Stitched or Unstitched, add key 'stitching' with that word ('Stitched / Unstitched' when both can be chosen). When it shows a SKU, Product ID or article code, add key 'sku' with the code exactly as printed.\n" +
        "- undo: reverse the bot's last action, also when the owner says it was a mistake without naming anything ('wo galti se ho gaya, wapas kar do', 'ye galat tha, ulta kar do'). update_status returned is only for a named parcel or order.\n" +
        "- clarify: the message is about customers, orders or products but a needed detail is missing or it could mean two things. Put ONE short question in " +
        "question, in simple Roman Urdu (e.g. 'Kis customer ka number chahiye?'). A write (create_order, update_status, cancel_order, delete_*, edit_product, add_product, add_stock, record_*) " +
        "needs BOTH its target and its value said in the message: a bare product or customer name ('[[sample]]', 'Sara'), a bare number ('2100'), 'rate badal do' or '[[sample]] ka rate badhana hai' with no new price, " +
        "'cancel kar do' / 'mark it shipped' with no order number or customer, 'ek order likhna hai' with no customer or item, or 'rickshaw ka kharcha likh lo' with no amount are clarify, " +
        "and they carry no price, amount or order_id. A request about ALL or EVERYTHING ('sab kuch delete kar do', 'saare orders cancel kar do') is clarify, never one customer's or one order's action. " +
        "Asking the bot to message, call or WhatsApp a buyer ('Sara ko message bhej do', 'Bilal ko call karke bata do') is out_of_scope: the bot never messages buyers, and it is never update_status. " +
        "'Naya item Cap add kar do' with no price is add_product with a null price, never create_category.\n" +
        "- help_or_chat: a greeting, thanks, small talk, a remark or opinion, a question about the world, or anything with no shop task to do. " +
        "A remark about the shop that asks for nothing ('aaj bohat kaam tha', 'sale kam hai') is help_or_chat, never an action. A bare refusal or filler with nothing waiting ('nahi yaar', 'rehne do', 'acha', 'hmm') " +
        "has nothing to refuse, so it is help_or_chat, not confused and not a write.\n" +
        "- confused: the owner is lost, upset or unsure what happened and names something that went wrong, with no fix ('mujhe samajh nahi aa rahi', 'yeh kya ho gaya', 'galat likha gaya', 'ye kya likh diya'). " +
        "Never a delete or cancel. A clear wish to reverse ('wapas kar do', 'undo', 'ulta kar do') is undo.\n" +
        "- send_receipt: they want the receipt / parchi / rasid / bill of a saved order sent to them ('pichle order ki parchi bhej dein', 'order 12 ki receipt'). " +
        "order_id or customer_name when said or referred to; never update_status for this.\n" +
        "- record_payment: money RECEIVED for an order: an advance, a part payment or the full amount ('Sara ne 2000 diye', 'order 12 ke 1500 aa gaye', " +
        "'advance 500 mil gaya', 'COD aa gaya', 'Bilal ka poora paisa aa gaya', 'ایڈوانس پانچ سو'). Give order_id or customer_name; amount = the money said " +
        "(digits), or paid_in_full true when they say all / poora / COD aa gaya and no amount, or paid_half true when they say half / aadhe paise and no amount. " +
        "customer_name is ALWAYS filled when a name is said ('Ayesha ne aadhe paise bhijwa diye' = customer_name 'Ayesha', paid_half true). " +
        "Never update_status for money.\n" +
        "- cod_pending: they ask which COD / courier money has not come yet ('kis kis ka paisa courier ne nahi diya', 'TCS ka kitna paisa baqi hai', " +
        "'COD kitna phansa hua hai'). When they ask which CUSTOMERS owe money ('kis kis ke paas udhar baqi hai', 'udhar walon ki list'), it is the same action with value 'customers'.\n" +
        "- record_payout: a COURIER paid the seller for COD parcels ('TCS se 15000 aa gaye', 'courier ne 11700 diye', 'Leopards ki payment aa gayi 8000'). " +
        "courier = the courier's name as said (null if none); amount = the money said. Money from a CUSTOMER is record_payment, never this.\n" +
        "- set_tracking: a parcel's tracking number ('order 12 ka tracking TCS 77123456', 'Sara ke parcel ka number 88231 hai Leopards'). " +
        "order_id or customer_name; courier; value = the tracking number exactly as said.\n" +
        "- record_expense: the shop SPENT money once on something (rent, electricity, petrol, tea, packaging): 'kiraya 15000 diya', 'petrol 1000', 'پندرہ ہزار کا کرایہ ڈال دیں'. " +
        "value = what it was for, in the owner's own word (kiraya, bijli, petrol), ALWAYS filled when an amount is said; amount = the money said. Money from a customer is record_payment, never this. " +
        "'Rickshaw wale ko 400 diye', 'bijli ka bill 3500 bhar diya', 'packing ki thaili 900 ki aayi' are record_expense (the shop paid out or bought supplies); buying supplies or materials is never add_product. " +
        "Several costs in one sentence are one record_expense EACH, every one with its own value and amount ('Aaj 450 petrol aur 1200 packing bags ka kharcha hua' = value petrol, amount 450; and value packing bags, amount 1200. " +
        "'آج 300 چائے اور 800 رکشہ کا خرچہ ہوا' = value چائے, amount 300; and value رکشہ, amount 800. 'Spent 600 on lunch, 250 on tape and 1500 on courier' = three entries: lunch 600, tape 250, courier 1500). " +
        "Never add the amounts together, never leave one out, never join two names in one value.\n" +
        "- monthly_expense: a cost that repeats EVERY MONTH and should be added by itself on the 1st ('kiraya har mahine 15000', 'mahine ka 15000 kiraya', 'مہینے کا پندرہ ہزار پہ کرائے کا', 'monthly bijli 8000'). " +
        "The words month / mahine / mahana / har mahine / monthly mark it; without them it is record_expense. value = what it is for; amount = the money said. It is never show_summary.\n" +
        "- record_loss: pieces of the shop's OWN stock were damaged, stained, torn, spoiled or lost ('2 [[sample]] kharab ho gayi', 'teen [[sample]] zaya ho gayin', 'ek suit phat gaya'). " +
        "One entry in products: name and stock = the pieces lost ('2 frock kharab' = products [name 'frock', stock 2]), never in orders; value = the reason in one word when said. It is never add_stock, delete_product or record_expense. " +
        "A parcel a CUSTOMER sent back is update_status returned, not record_loss.\n" +
        "- set_delivery: the delivery charge changes ('delivery 300 kar do', 'order 12 ki delivery 250', 'naye orders ki delivery free'). amount = the charge, 0 when free. " +
        "order_id or customer_name only when the owner means one existing order; both null = the usual charge for new orders. A delivery charge said while recording a new order " +
        "stays in that order's delivery_charge. A price that already includes delivery ('1 suit 3500, delivery mila ke', '4000 delivery samet') is the unit_price, with delivery_charge 0. Money the courier paid is record_payout.\n" +
        "- out_of_scope: the owner clearly ASKS the bot to do a shop task it does not do yet (making discount codes by voice, profit reports, recording purchases from a supplier as money or a bill, " +
        "messaging buyers). It needs a request: chatter, thanks or a remark is help_or_chat, and a task that one of the actions above covers is that action, never out_of_scope.\n" +
        "Never invent a number, name or phone that is not in the text. Use null for anything not said. " +
        "URDU-SCRIPT NUMBERS: ایک 1, دو 2, تین 3, چار 4, پانچ 5, چھ 6, سات 7, آٹھ 8, نو 9, دس 10, گیارہ 11, بارہ 12; a number before 'نمبر' is the order number, so " +
        "'تین نمبر آرڈر پہنچ گیا ہے' = order_id 3, status delivered. Never fall back to 1 when a number word is said. " +
        "order_id is ONLY the order number the owner said ('order 3', 'teen number wala', 'تین نمبر آرڈر' = 3); when they named a customer and no number, " +
        "leave order_id null and give customer_name. When they point at ONE order without a number ('kal wala order', 'pichla order', 'us ka', 'wahi wala', 'is ki parchi'), " +
        "take that order from the latest orders (its day, customer, items, or the last discussed one), put it in order_id and set order_ref true. Otherwise order_ref is false and " +
        "you never pick an order_id from the list yourself. 'us', 'un', 'is', 'wahi' with no name mean the last discussed customer or order: give that customer_name. " +
        "customer_name is a real name or null: never the pointing word itself ('us', 'uska', 'un', 'is', 'wahi').\n" +
        "Amounts spoken in words (Urdu, Roman Urdu or English) become digits. " +
        "The shop's products listed below are the likely ones. For each order item, product_name is the owner's own words; matched_product is the listed product they MEAN " +
        "(by meaning, translation or sound: 'mardana cotton jora' = a men's cotton suit), written exactly as listed, else null; match_score is how sure you are from 0 to 1 " +
        "(0.9 = clearly that one, 0.7 = probably, ask); other_product = a second listed product it could be, else null. For edit_product, add_stock, set_stock, record_loss, " +
        "delete_product and edit_order, write the listed product name when you are sure. Use a saved customer's name as it is listed when the owner clearly means that customer. " +
        "Periods: today, yesterday, this_week, last_week, this_month, last_month, last_7_days, last_30_days.\n" +
        "SEVERAL REQUESTS: one message may ask for more than one thing ('Ali ka order bhej do aur Sara ka phone 0300...'). Return each one as its own entry in " +
        "actions, in the order the owner said them, up to 5. A single request is one entry. Every entry is complete on its own: its own action, order_id, customer and fields. " +
        "A new buyer with items ('new customer Asim, phone 0300..., 2 [[sample]]') is create_order first (the buyer is saved with the order); add_customer only when no items are named.\n" +
        "CLOSE PAIRS: 'order 12 mein 1 [[sample]] aur daal do' / 'add a [[sample]] to Ali's order' = edit_order add; the same items for a buyer with no existing order mentioned = create_order. " +
        "'Ali ne 1200 diye, baqi rehta hai' / 'advance' / 'partial payment' = record_payment with amount 1200 and paid_in_full false; 'poora paisa de diya' / 'full payment' / 'hisaab clear' = paid_in_full true. " +
        "'quantity 3 kar do' / '3 piece kar do' = edit_order set_quantity; 'rate 3000 kar do' on a named order = edit_order set_price; a price change with no order = edit_product. " +
        "'Ali ke order pe 200 kam karo' / 'order 12 pe 10 percent discount' = edit_order discount; 'rate kam karo' with no order = edit_product. 'stock aaya' = add_stock; 'stock N kar do' / 'stock kam karo' = set_stock; 'stock kharab / zaya hua' = record_loss.\n" +
        "MESSY TEXT: typos and misspellings are the same words ('shrt' = [[sample]], 'odr' = order, 'cathalog' = catalog, 'shiped' = shipped); read the meaning. " +
        "Emoji carry no meaning on their own (📦, ✅, 🙏, 👍): ignore them and read the words.\n";

    // Sent only with a picture; a typed message or voice note cannot be a register page.
    private const string RegisterPagePrompt =
        "- register_page: the picture is a page of the shop's daily register or cash book (روزنامچہ / roznamcha / کھاتہ / khata, printed or handwritten: a multi-row tabular or ruled page with 4 or more separate line-item entries and amounts, often " +
        "with تفصیل آمدن and تفصیل خرچ halves and amounts written like 130/-). Urdu pages read right to left: آمدن (income) is usually the right half, خرچ (expenses) the left; ٹوٹل / کل / بقایا rows are totals, not entries. It is always the ONLY action, never record_expense, create_order or add_product from its lines. " +
        "One bill or receipt, one customer's order, a price list or a product page is not a register_page. " +
        "A single physical product, medicine or cosmetic box, garment, packaged item or barcode with no multi-row ledger table is NEVER a register_page, whatever is printed on it. " +
        "For register_page set ledger_rows to the number of separate line-item rows with an amount you can see; for every other action set it to null.\n";

    // Sent only while the bot is waiting on a question, so a message with nothing open gets the request it always got.
    private const string MidFlowPrompt =
        "MID-FLOW: the owner may express intent in any mix of Urdu script, Roman Urdu, Punjabi or English, with unseen slang, indirect phrasing or speech-to-text typos. " +
        "When WHAT THE BOT IS WAITING FOR RIGHT NOW is given, always infer the conversational intent from it. Judge the meaning, never particular words. Return one entry:\n" +
        "- provide_field: the owner supplies the information, value or option the bot asked for (name, phone, address, city, price, quantity, date, choice). " +
        "value = the clean value only, without the words around it; spoken number words in any dialect become digits; when numbered choices are listed, " +
        "an ordinal or descriptive pick ('the first one', 'pehla wala', 'dooja', 'doosri wali') is that option's NUMBER as a digit ('1', '2'), never the option's text ('doosri' = 2, even when option 2 is called 'blue').\n" +
        "- A bare refusal or hesitation at a question that must be answered ('nahi yaar', 'no', 'hmm nahi') carries no detail and no clear wish to abort: return clarify (ask in one short line whether to go on or stop), never confused, never a cancel.\n" +
        "- A detail the owner says they do not have ('number nahi hai', 'phone nahi', 'address maloom nahi', 'price baad mein') is simply absent: leave that field null and carry on with the rest of the message; it is never a cancel, never reject_action and never a reason to drop the open draft. " +
        "Shop spending (kharcha: rent, bijli, petrol, supplies the shop paid for) is record_expense, never an order; money coming in from a buyer for goods is an order or payment, never an expense. " +
        "Do not rely on fixed keywords: judge by who pays whom and for what, in any mix of Roman Urdu, Urdu script and English.\n" +
        "- skip_field: the situation says the question is optional or may be skipped, and the owner does not have it, does not know it, puts it off or wants to move on. " +
        "Deferring or lacking a detail is NEVER reject_action or cancel_order. If a required answer is put off the same way, still return skip_field; the bot explains that it is needed.\n" +
        "- confirm_action: the situation is a confirmation, and the owner agrees, approves or is ready to proceed. A doubt, a condition or a change is not agreement.\n" +
        "Use skip_field only when the whole message is about not giving that detail. If it also changes the draft (a quantity, item or price), return that change, " +
        "never skip_field alone. Asking to save or make the order without the detail ('order bana lo', 'aage barho') is about the waiting draft: skip_field, never create_order. " +
        "Asking for one of the numbered choices ('aakhri wala de do') is provide_field, never show_orders.\n" +
        "- reject_action: only a clear wish to abort the open draft or prompt, or to refuse the confirmation. Between skip_field and reject_action, prefer skip_field when the question is optional, otherwise clarify.\n" +
        "- A new topic: when the owner ignores the question and gives a new command or question ('aaj ke orders dikhao'), return that action (show_orders), not a mid-flow one.\n" +
        "Without a waiting question, never return these four.\n";

    internal const int MaxCompletionTokens = 1500;

    // Sent only while an order draft is open.
    private const string DraftPrompt =
        "OPEN DRAFT: an order is being written and is not saved. A change to it is about the draft, never about a saved order or the catalog: quantity, price, adding or " +
        "removing an item, discount = edit_order with order_id null and customer_name null ('is mein ek aur piece dal do' = op add, item = the draft item's name, quantity 1; " +
        "'yeh suit mehnga kar diya ab 5000' = op set_price; another colour or size of a draft item ('kaala nahi safed karna tha') = two lines: remove the old item, add the listed product in the new colour with the same quantity). The buyer's name, phone or address = edit_customer with customer_name null. Delivery = set_delivery, " +
        "an advance = record_payment, both with no order number.\n";

    private const string SurenessPrompt =
        "SURENESS: for every entry give score = how sure you are, from 0 to 10, that its action is what the owner means (10 = certain, 5 = it could easily be something else, 0 = a guess), " +
        "and alternatives = up to 2 OTHER actions from the list that could also fit the message, each with its own score (an empty list when nothing else fits). " +
        "Be honest: a very short or unclear message, or a task none of the actions really covers, gets a low score. Use out_of_scope when no action fits.";

    public async Task<TurnAction?> UnderstandAsync(TurnContext context, string text, AiImageInput? image = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || (string.IsNullOrWhiteSpace(text) && image is null)) return null;
        using var picture = image is null ? null : ConversationTrace.TagAiKind("understand");

        var catalog = context.Catalog.Count == 0 ? "(no products yet)"
            : string.Join("\n", context.Catalog.Select(c => $"- {c.Name}: Rs.{c.Price}"));
        var midFlow = context.Situation is { Length: > 0 };
        var system = Prompt + (image is null ? "" : RegisterPagePrompt) + (midFlow ? MidFlowPrompt : "") + (context.ActiveDraft is null ? "" : DraftPrompt) + SurenessPrompt +
            $"\n\nToday: {PakistanToday():yyyy-MM-dd}. Shop: {context.BusinessName}. Shop type: {context.ShopType ?? "not set"}. Shop kind: {SellerIndustry.Current.Title}. Units they sell in: {SellerIndustry.Current.Token("units")}. It has {context.CatalogSize} products in all; the list below is the likely part." +
            $"\nLikely products:\n{catalog}" +
            (context.KnownCustomers.Count > 0 ? "\nCustomers: " + string.Join("; ", context.KnownCustomers) : "") +
            (context.RecentOrders.Count > 0 ? "\nLatest orders:\n" + string.Join("\n", context.RecentOrders) : "") +
            (context.RecentExchanges.Count > 0 ? "\nRecent chat (background only, to understand an answer or words like 'wohi'; it is already handled: never return an action or a question for something only said there, and never copy a question the Bot asked):\n" + string.Join("\n", context.RecentExchanges) : "") +
            (context.ActiveDraft is { Length: > 0 } draft ? "\nOpen order draft: " + draft : "") +
            (context.LastDiscussed is { Length: > 0 } last ? "\nLast discussed: " + last : "") +
            (context.Situation is { Length: > 0 } situation ? "\nWHAT THE BOT IS WAITING FOR RIGHT NOW (the message may answer it, change the draft, or be a new request; never cancel or delete on a doubt, use clarify): " + situation : "") +
            (midFlow ? $"\nUNSAVED WORK: {(context.HasUnsavedWork ? "yes (an order or product draft is open)" : "no")}. Set \"disposition\" to answer_open_prompt (the message answers the waiting question), switch_or_escape (a new command, a typo of one, or an exit such as cancel / menu), answer_and_queue_second (it answers AND adds a second request) or negated_no_op (the seller said NOT to do something: \"cancel mat karna\")." : "") +
            (context.FromVoice ? "\nThe text is a voice note transcript." : "") +
            FractionHint(text) +
            (context.ConfirmedAction is { Length: > 0 } confirmed
                ? $"\nThe owner has just confirmed that this message means the action \"{confirmed}\". Return exactly that action, with its fields filled from the message, and score 10."
                : "");

        try
        {
            var body = new JsonObject
            {
                ["model"] = _options.Model,
                ["temperature"] = 0.0,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = SellerIndustry.Fill(system) },
                    new JsonObject { ["role"] = "user", ["content"] = UserContent(text, image) }
                },
                ["response_format"] = Schema(midFlow, picture: image is not null),
                // One action and its fields fit well inside this; a runaway answer ends here instead of holding the reply back.
                ["max_completion_tokens"] = MaxCompletionTokens
            };
            using var response = await OpenAiRetry.PostAsync(_http, _options, "chat/completions", body, _options.Model, RetryDelay, _logger, cancellationToken);
            var payload = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken);
            var content = payload?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(content) ? null : Parse(content, context.LastDiscussed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Turn interpreter failed.");
            return null;
        }
    }

    /// <summary>"sarhay chay sau" and the like are worked out in code and handed over: the model reads the fraction wrong.</summary>
    private static string FractionHint(string text) =>
        SpokenNumbers.FractionAmounts(text) is { Count: > 0 } amounts
            ? "\nAmounts in this message, already worked out: " + string.Join("; ", amounts.Select(a => $"'{a.Phrase}' = {a.Value}")) + "."
            : "";

    // Words that point at someone without naming them.
    private static readonly HashSet<string> Pointers = new(StringComparer.OrdinalIgnoreCase)
    {
        "us", "uska", "uski", "uske", "un", "unka", "unki", "unke", "is", "iska", "iski", "iske", "wahi", "wohi", "wo", "woh", "اس", "ان", "وہی",
    };

    // "order #3; customer Sara Khan, 0300..." as the engine describes what was last discussed.
    private static readonly Regex DiscussedCustomer = new(@"(?:^|;\s*)customer ([^,;]+)", RegexOptions.Compiled);

    /// <summary>A pointing word returned as the name is the last discussed customer, or nobody.</summary>
    private static string? CustomerNamed(string? name, string? lastDiscussed)
    {
        if (name is null || !Pointers.Contains(name)) return name;
        var last = DiscussedCustomer.Match(lastDiscussed ?? "");
        return last.Success ? last.Groups[1].Value.Trim() : null;
    }

    /// <summary>Plain text, or text plus the picture when there is one (a screenshot of an order or a payment receipt).</summary>
    private static JsonNode UserContent(string text, AiImageInput? image)
    {
        if (image is null) return JsonValue.Create(text)!;
        var dataUrl = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}";
        return new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = string.IsNullOrWhiteSpace(text) ? "The owner sent this picture." : text },
            new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = dataUrl } }
        };
    }

    /// <summary>Parses the model's JSON. Returns null when the action is not in the closed list.</summary>
    internal static TurnAction? Parse(string json, string? lastDiscussed = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // The reply lists every action the message asked for; the first is returned, the rest hang off it in order (TurnAction.Also).
        if (root.TryGetProperty("actions", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            var parsed = list.EnumerateArray().Select(a => ParseOne(a, lastDiscussed)).OfType<TurnAction>().Take(TurnAction.MaxActionsPerMessage).ToList();
            if (parsed.Count == 0) return null;
            parsed[0].Also.AddRange(parsed.Skip(1));
            return parsed[0];
        }
        return ParseOne(root, lastDiscussed);
    }

    /// <summary>One action object (the fields of the closed list), or null when its action is not in the list.</summary>
    internal static TurnAction? ParseOne(JsonElement root, string? lastDiscussed = null)
    {
        var action = Str(root, "action");
        if (action is null || !TurnAction.All.Contains(action)) return null;

        var orders = new List<AiOrderDraft>();
        if (root.TryGetProperty("orders", out var ordersEl) && ordersEl.ValueKind == JsonValueKind.Array)
            foreach (var o in ordersEl.EnumerateArray())
            {
                var items = new List<AiOrderItemDraft>();
                if (o.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                    foreach (var i in itemsEl.EnumerateArray())
                    {
                        var name = Str(i, "product_name");
                        if (name is null) continue;
                        // No quantity written = 1. A number that is not a whole count above zero ("1.5", 0, -2) is a misread: 0 makes the engine refuse the line
                        // and ask again, instead of drafting a quantity the seller never wrote.
                        var qty = i.TryGetProperty("quantity", out var q) && q.ValueKind == JsonValueKind.Number ? (q.TryGetInt32(out var qv) && qv > 0 ? qv : 0) : 1;
                        items.Add(new AiOrderItemDraft
                        {
                            ProductName = name, Quantity = qty, StatedUnitPrice = Dec(i, "unit_price"),
                            InPacks = i.TryGetProperty("in_packs", out var inPacks) && inPacks.ValueKind == JsonValueKind.True,
                            MatchedCatalogProductName = Str(i, "matched_product"),
                            OtherCatalogProductName = Str(i, "other_product"),
                            MatchConfidence = Str(i, "matched_product") is null ? null
                                : i.TryGetProperty("match_score", out var ms) && ms.ValueKind == JsonValueKind.Number ? Math.Clamp(ms.GetDouble(), 0, 1) : 0,
                        });
                    }
                orders.Add(new AiOrderDraft
                {
                    CustomerName = Str(o, "customer_name"),
                    Phone = Str(o, "phone"),
                    Address = Str(o, "address"),
                    PaymentMethod = Str(o, "payment_method"),
                    DeliveryCharge = Dec(o, "delivery_charge"),
                    AdvancePaid = Dec(o, "advance_paid"),
                    Items = items,
                });
            }

        var products = new List<AiNewProduct>();
        if (root.TryGetProperty("products", out var prodEl) && prodEl.ValueKind == JsonValueKind.Array)
            foreach (var p in prodEl.EnumerateArray())
            {
                var name = Str(p, "name");
                if (name is null) continue;
                products.Add(new AiNewProduct
                {
                    Name = name,
                    Price = Dec(p, "price"),
                    Cost = Dec(p, "cost"),
                    Stock = Int(p, "stock"),
                    PackName = Str(p, "pack_name"),
                    PackQty = Int(p, "pack_qty"),
                    PackCost = Dec(p, "pack_cost"),
                    PackPrice = Dec(p, "pack_price"),
                    StockPacks = Int(p, "stock_packs"),
                    OldPrice = Dec(p, "old_price"),
                    Attributes = ProductAttributes(p),
                    Sizes = StandardSizes.NormalizeAll(p.TryGetProperty("sizes", out var sizesEl) && sizesEl.ValueKind == JsonValueKind.Array
                        ? sizesEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                        : new List<string>()),
                    Colors = p.TryGetProperty("colors", out var colorsEl) && colorsEl.ValueKind == JsonValueKind.Array
                        ? colorsEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).ToList()
                        : new List<string>(),
                });
            }

        var orderEdits = new List<AiOrderEdit>();
        if (root.TryGetProperty("edit_lines", out var editEl) && editEl.ValueKind == JsonValueKind.Array)
            foreach (var e in editEl.EnumerateArray())
            {
                var op = Str(e, "op");
                if (op is null || !TurnAction.OrderEditOps.Contains(op)) continue;
                orderEdits.Add(new AiOrderEdit { Op = op, Item = Str(e, "item"), Quantity = Int(e, "quantity"), Price = Dec(e, "price") });
            }

        int? orderId = root.TryGetProperty("order_id", out var oid) && oid.ValueKind == JsonValueKind.Number && oid.TryGetInt32(out var idv) && idv > 0 ? idv : null;
        var status = Str(root, "status");
        var period = Str(root, "period");
        var field = Str(root, "field");
        var topic = Str(root, "topic");
        AiNewCustomer? customer = null;
        if (root.TryGetProperty("customer", out var cust) && cust.ValueKind == JsonValueKind.Object && Str(cust, "name") is { } customerName)
            customer = new AiNewCustomer { Name = customerName, Phone = Str(cust, "phone"), Address = Str(cust, "address"), City = Str(cust, "city") };

        // The model sometimes writes a loss or a stock correction as an order line; its count is read from there before orders are dropped.
        if (action is TurnAction.RecordLoss or TurnAction.SetStock) FillStockFromOrderLine(root, products);

        // The model fills fields that do not belong to its action (a customer block on a "show" action, an order on a status change).
        // Only the fields of the chosen action are kept, so nothing is run or checked from a stray one.
        if (action != TurnAction.CreateOrder) orders.Clear();
        // "chini ka rate?": the one product asked about, by name. Several names are the model copying the catalog, so the whole list is shown.
        if (action == TurnAction.ShowCatalog) products = products.Count == 1 ? [new AiNewProduct { Name = products[0].Name }] : [];
        else if (action is not (TurnAction.AddProduct or TurnAction.EditProduct or TurnAction.AddStock or TurnAction.DeleteProduct or TurnAction.RestoreProduct or TurnAction.RecordLoss or TurnAction.SetStock))
            products.Clear();
        // A product to remove or bring back is its name only: a price or stock the model copied from the catalog is not part of it.
        if (action is TurnAction.DeleteProduct or TurnAction.RestoreProduct) products = products.Select(p => new AiNewProduct { Name = p.Name }).ToList();
        if (action != TurnAction.AddCustomer) customer = null;
        if (action != TurnAction.EditOrder) orderEdits.Clear();
        var itemName = action == TurnAction.ExchangeSize ? Str(root, "item_name") : null;
        // Stock that arrived is a product's name and a count; a price the model copied from the catalog is not part of it.
        if (action is TurnAction.AddStock or TurnAction.RecordLoss or TurnAction.SetStock)
            products = products.Select(p => new AiNewProduct { Name = p.Name, Stock = p.Stock, StockPacks = p.StockPacks }).ToList();

        return new TurnAction
        {
            Action = action,
            Orders = orders,
            Products = products,
            OrderId = orderId,
            OrderByReference = root.TryGetProperty("order_ref", out var byRef) && byRef.ValueKind == JsonValueKind.True,
            PaidHalf = action == TurnAction.RecordPayment && root.TryGetProperty("paid_half", out var half) && half.ValueKind == JsonValueKind.True,
            CustomerName = CustomerNamed(Str(root, "customer_name"), lastDiscussed),
            Status = action == TurnAction.UpdateStatus && status is not null && TurnAction.Statuses.Contains(status) ? status : null,
            Period = period is not null && TurnAction.Periods.Contains(period) ? period : null,
            PendingOnly = root.TryGetProperty("pending_only", out var po) && po.ValueKind == JsonValueKind.True,
            Customer = customer,
            Field = field is not null && TurnAction.CustomerFields.Contains(field) ? field : null,
            Value = Str(root, "value"),
            ItemName = itemName,
            Topic = topic is not null && TurnAction.HowToTopics.Contains(topic) ? topic : null,
            Question = Str(root, "question"),
            OrderEdits = orderEdits,
            // An amount is carried only for money actions (payment, payout, expense); on any other action it is dropped.
            // A delivery charge may be 0 (free); every other amount is above 0.
            Amount = action is TurnAction.RecordPayment or TurnAction.RecordPayout or TurnAction.RecordExpense or TurnAction.MonthlyExpense or TurnAction.SetDelivery
                     && Dec(root, "amount") is { } paid && (paid > 0 || action == TurnAction.SetDelivery) ? paid : null,
            PaidInFull = action == TurnAction.RecordPayment && root.TryGetProperty("paid_in_full", out var full) && full.ValueKind == JsonValueKind.True,
            Courier = action is TurnAction.RecordPayout or TurnAction.SetTracking ? Str(root, "courier") : null,
            Score = root.TryGetProperty("score", out var scoreEl) && scoreEl.ValueKind == JsonValueKind.Number && scoreEl.TryGetInt32(out var score) ? Math.Clamp(score, 0, 10) : null,
            Alternatives = ParseAlternatives(root, action),
            Disposition = Str(root, "disposition") is { } disposition && TurnAction.Dispositions.Contains(disposition) ? disposition : null,
        };
    }

    /// <summary>
    /// Fills a missing product or stock figure from orders[0].items[0]. Only a number the model wrote counts: an absent quantity stays absent.
    /// </summary>
    private static void FillStockFromOrderLine(JsonElement root, List<AiNewProduct> products)
    {
        if (products.Count > 1 || products is [{ Stock: not null }] or [{ StockPacks: not null }]) return;
        if (!root.TryGetProperty("orders", out var orders) || orders.ValueKind != JsonValueKind.Array || orders.GetArrayLength() != 1) return;
        if (!orders[0].TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 1) return;
        if (Int(items[0], "quantity") is not { } quantity) return;
        if (products.Count == 1) products[0] = new AiNewProduct { Name = products[0].Name, Stock = quantity };
        else if ((Str(items[0], "matched_product") ?? Str(items[0], "product_name")) is { } name) products.Add(new AiNewProduct { Name = name, Stock = quantity });
    }

    /// <summary>The "alternatives" list: other actions of the closed list with a 0 to 10 score, at most two, never the chosen action itself.</summary>
    private static List<ActionGuess> ParseAlternatives(JsonElement root, string chosen)
    {
        var guesses = new List<ActionGuess>();
        if (!root.TryGetProperty("alternatives", out var list) || list.ValueKind != JsonValueKind.Array) return guesses;
        foreach (var item in list.EnumerateArray())
        {
            var name = item.ValueKind == JsonValueKind.Object ? Str(item, "action") : null;
            if (name is null || name == chosen || !TurnAction.All.Contains(name) || guesses.Any(g => g.Action == name)) continue;
            if (!item.TryGetProperty("score", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out var value)) continue;
            guesses.Add(new ActionGuess(name, Math.Clamp(value, 0, 10)));
            if (guesses.Count == 2) break;
        }
        return guesses;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;

    private static decimal? Dec(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) && d >= 0 ? d : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= 0 ? n : null;

    private static DateTime PakistanToday() => OrderTrackerBot.Application.Time.SellerClock.ToLocal(null, DateTime.UtcNow).Date;

    /// <summary>The page's details as key/value pairs ("fabric" -> "Premium Khaddar", "size chart" -> "Length 80"). Empty pairs are dropped.</summary>
    private static Dictionary<string, string> ProductAttributes(JsonElement p)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!p.TryGetProperty("attributes", out var list) || list.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in list.EnumerateArray())
        {
            var key = Str(item, "key")?.Trim();
            var value = Str(item, "value")?.Trim();
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(value)) result[key] = value;
        }
        return result;
    }

    private static JsonObject NullableString() => new() { ["type"] = new JsonArray { "string", "null" } };
    private static JsonObject NullableNumber() => new() { ["type"] = new JsonArray { "number", "null" } };

    private static JsonObject NullableEnum(IReadOnlyList<string> values) => new()
    {
        ["type"] = new JsonArray { "string", "null" },
        ["enum"] = new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(v)).Append(null).ToArray()),
    };

    private static JsonObject Schema(bool midFlow, bool picture = false)
    {
        var actionNames = TurnAction.All
            .Where(a => picture || a != TurnAction.RegisterPage)
            .Where(a => midFlow || a is not (TurnAction.ProvideField or TurnAction.SkipField or TurnAction.ConfirmAction or TurnAction.RejectAction))
            .ToArray();
        var item = Obj(new JsonObject
        {
            ["product_name"] = NullableString(),
            ["quantity"] = NullableNumber(),
            ["unit_price"] = NullableNumber(),
            ["in_packs"] = new JsonObject { ["type"] = "boolean" },
            ["matched_product"] = NullableString(),
            ["match_score"] = NullableNumber(),
            ["other_product"] = NullableString(),
        });
        var order = Obj(new JsonObject
        {
            ["customer_name"] = NullableString(),
            ["phone"] = NullableString(),
            ["address"] = NullableString(),
            ["payment_method"] = NullableString(),
            ["delivery_charge"] = NullableNumber(),
            ["advance_paid"] = NullableNumber(),
            ["items"] = new JsonObject { ["type"] = "array", ["items"] = item },
        });
        var product = Obj(new JsonObject
        {
            ["name"] = NullableString(),
            ["price"] = NullableNumber(),
            ["cost"] = NullableNumber(),
            ["stock"] = NullableNumber(),
            ["pack_name"] = NullableString(),
            ["pack_qty"] = NullableNumber(),
            ["pack_cost"] = NullableNumber(),
            ["pack_price"] = NullableNumber(),
            ["stock_packs"] = NullableNumber(),
            ["sizes"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            ["colors"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            ["old_price"] = NullableNumber(),
            ["attributes"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = Obj(new JsonObject { ["key"] = NullableString(), ["value"] = NullableString() }),
            },
        });
        var editLine = Obj(new JsonObject
        {
            ["op"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(TurnAction.OrderEditOps.Select(o => (JsonNode?)JsonValue.Create(o)).ToArray()) },
            ["item"] = NullableString(),
            ["quantity"] = NullableNumber(),
            ["price"] = NullableNumber(),
        });
        var actionSchema = Obj(new JsonObject
        {
            ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(actionNames.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()) },
            ["orders"] = new JsonObject { ["type"] = "array", ["items"] = order },
            ["products"] = new JsonObject { ["type"] = "array", ["items"] = product },
            ["order_id"] = NullableNumber(),
            ["order_ref"] = new JsonObject { ["type"] = "boolean" },
            ["customer_name"] = NullableString(),
            ["status"] = NullableEnum(TurnAction.Statuses),
            ["period"] = NullableEnum(TurnAction.Periods),
            ["pending_only"] = new JsonObject { ["type"] = "boolean" },
            ["customer"] = Obj(new JsonObject
            {
                ["name"] = NullableString(),
                ["phone"] = NullableString(),
                ["address"] = NullableString(),
                ["city"] = NullableString(),
            }),
            ["field"] = NullableEnum(TurnAction.CustomerFields),
            ["value"] = NullableString(),
            ["item_name"] = NullableString(),
            ["topic"] = NullableEnum(TurnAction.HowToTopics),
            ["question"] = NullableString(),
            ["edit_lines"] = new JsonObject { ["type"] = "array", ["items"] = editLine },
            ["amount"] = NullableNumber(),
            ["paid_in_full"] = new JsonObject { ["type"] = "boolean" },
            ["paid_half"] = new JsonObject { ["type"] = "boolean" },
            ["courier"] = NullableString(),
            ["score"] = new JsonObject { ["type"] = "integer" },
            ["disposition"] = NullableEnum(TurnAction.Dispositions),
            ["alternatives"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = Obj(new JsonObject
                {
                    ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(actionNames.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()) },
                    ["score"] = new JsonObject { ["type"] = "integer" },
                }),
            },
        });
        if (picture)
        {
            ((JsonObject)actionSchema["properties"]!)["ledger_rows"] = NullableNumber();
            ((JsonArray)actionSchema["required"]!).Add("ledger_rows");
        }
        var root = Obj(new JsonObject
        {
            ["actions"] = new JsonObject { ["type"] = "array", ["items"] = actionSchema },
        });
        return new JsonObject
        {
            ["type"] = "json_schema",
            ["json_schema"] = new JsonObject { ["name"] = "turn_actions", ["strict"] = true, ["schema"] = root },
        };
    }

    /// <summary>The strict reply schema, for tests that check it describes what the parser reads.</summary>
    internal static JsonObject BuildSchemaForTests() => Schema(midFlow: true);

    private static JsonObject Obj(JsonObject properties) => new()
    {
        ["type"] = "object",
        ["properties"] = properties,
        ["required"] = new JsonArray(properties.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray()),
        ["additionalProperties"] = false,
    };
}
