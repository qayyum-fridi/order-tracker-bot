# Command dictionary

Every phrase below was checked against the real parser (`CommandParser.TryParse`) and is pinned by `CommandDictionaryTests`.
Capital words in `[ ]` are values you fill in. Case does not matter. Roman Urdu, English and Urdu script all work where shown.

## Words used everywhere

| Meaning | Words |
|---|---|
| Yes | `yes` `y` `ha` `haan` `han` `hanji` `ji` `jee` `ہاں` `جی` (a tap on ✅ Save also counts) |
| OK (keeps an order draft or a product card open and shows it again; saves nothing) | `ok` `okay` `theek hai` `thik hai` `👍` `✅` |
| No | `no` `n` `nahi` `nahin` `nhi` `nai` `نہیں` |
| Cancel / leave a question | `cancel` `stop` `back` `chhod do` `chhodo` `rehne do` `رہنے دو` (a tap on ❌ Cancel too) |
| Finished (edit / design / product list) | `done` |
| Help | `help` · `kya karun` · `kaise karun` · `?` |
| Basic commands cheat sheet (examples of the seller's own kind of shop, in their language) | `commands` · `command list` · `basic commands` · `commands dikhao` · `show commands` · `cheat sheet` · `کمانڈز` |
| Today / yesterday | `aaj` `آج` · `kal` |
| Marked done | `ho gaya` `kar diya` `کر دیا` can follow a status word: `shipped kar diya` |

## Orders

| Task | Write | Also works |
|---|---|---|
| New order | `new order` · `naya order banao` · forward the customer's message, send a 🎤 voice note or a 📷 screenshot | `Ayesha, 2 suit, 03001234567` |
| Orders of a day / period | `orders today` | `orders` · `show orders` · `today orders` · `orders yesterday` · `orders tomorrow` · `orders this week` · `orders last week` · `orders last month` · `orders 30 days` · `aaj ke orders` |
| Customers / products by period | `customers this week` · `products this week` | `customers last month` · `products 7 days` · `products yesterday` |
| Expenses / wages / losses by period | `expenses this week` · `wages last month` · `losses yesterday` | `expenses` · `wages` · `losses 7 days` |
| How to enter data (formats) | `data help` | `how to add` · `kaise dalein` |
| Next / previous page of the last order list | `orders next` | `orders prev` · `orders last` · `orders page 3` · `orders size 25` (also sets the catalog page size) |
| Pending / unpaid / COD owed | `pending orders` · `unpaid orders` · `cod pending` | `pending` · `active orders` · `pending payments` · `payment due list` · `kitne paise baqi hain` · `kis ka paisa baqi hai` · `baqi paise` · `kis ne paise dene hain` (unpaid; each order is a tap that marks it paid) |
| A buyer paid (her unpaid orders appear as taps; the sentence alone marks nothing) | `Hina ka paisa aa gaya` | `Hina se payment mil gayi` · `Hina ne paise de diye` (asks how much if not all) |
| Orders on the way (each a tap that marks it delivered; "Sab deliver ho gaye" asks YES for all) | `shipped orders` | `deliver ho gaye?` · `raste mein` |
| Monthly expense, added by itself on the 1st | `kiraya har mahine 15000` | `har mahine bijli 8000` · `monthly internet 2500` · salary: `Ali ki tankhwah har mahine 20000` · list: `har mahine list` · stop: `kiraya har mahine band` |
| Change a price by tap (then only the new price) | `price badlein` | `rate badlo` · `edit price` |
| Time of the automatic daily close | `hisaab time 10` | `closing time 22` (1-11 = evening) |
| A buyer paid part of what she owes (her newest open order, after YES, the balance shown) | `Hina ne 1000 diye` | `Hina se 1,500 mil gaye` |
| One order in full | `order 12` | `#12` · `order 12 details` |
| Change status | `mark 12 shipped` | `delivered` · `returned` · `paid` · `bhej diya` · `mukammal` |
| Cancel an order | `cancel 12` | |
| Edit a saved order | `edit order 12` | `edit order` (the latest) — inside: `1 = 3` · `price 1 = 1500` · `remove 2` · `add Shirt 2` · `phone ...` · `address ...` · `delivery 250` · `done` |
| Change size or colour of one order item (same product, other variant; stock moves, undo works) | `exchange 12 1 to L` · `size exchange 12 2 to color white` |
| Add a custom field (text, choice, number, date; `private` keeps it off receipts) | `add field product Fabric` · `add field product Fabric: Cotton, Lawn, Silk` · `add field product Cost: number private` |
| Remove a custom field (undo brings it back) | `remove field product Fabric` |
| List fields, or one record's values | `fields` · `fields product Frock` |
| Set or clear a custom value (or pick the field by tap) | `set product Frock Fabric = Cotton` · `set product Frock Fabric = -` · `set product Frock` |
| Add or remove a choice of a choice field | `add option product Fabric: Silk` · `remove option product Fabric: Silk` |
| Hide or show a field on receipts and the shared catalog | `hide field product Cost` · `show field product Cost` |
| A customer's orders | `Ayesha ka order` | |
| Order for a saved customer | `order for Sara` | her usual items appear as buttons; with none yet, the best-selling products appear as taps |
| Order for a new customer (the "➕ Naya customer" tap under `new order`) | `naya customer` | `new customer` · then type the name (and phone / address); products appear as taps |
| Advance / part payment | `order 12 advance 500` | |
| Delivery charge | `delivery 200` (default) · `free delivery` | `order 12 delivery 300` |
| Order note | `note 12 gift wrap` | `note 12 off` |
| Undo the last action | `undo` | |
| Undo everything the last voice note did | `undo note` | |

## Receipts, labels, printing

| Task | Write |
|---|---|
| Receipt PDF | `receipt` · `receipt 12` · `Ayesha ki receipt` · `print receipt` · `print bill` · `duplicate receipt` |
| Design the receipt live | `receipt design` (then `color blue` · `title Invoice` · `layout center` · `logo off` · `text large` · `preview` · `reset` · `done`) |
| Paper size | `receipt size 80mm` (`58mm` · `A5` · `A4`) |
| Header / contact / footer | `receipt header [line]` · `receipt contact [line]` · `receipt footer [up to 4 lines]` — `off` clears |
| All receipt settings | `receipt settings` |
| Email | `email ali@shop.com` · `email receipt 12` · `email receipt 12 to buyer` (saved buyer email) · `email export orders 30 days` · `email summary` (each with `to x@mail.com` for another address) |
| Parcel / shop label | `label 12` · `print label` · `order label` (asks which label) · `business label` · `label size a6` |
| Logo / banner | `logo` · `banner` (then send the picture) |
| Printer help | `printer` |

## Catalog and stock

| Task | Write |
|---|---|
| See / share | `catalog` (or `products` · `maal` · `rate list` · `price list` · `catalogue` · `product list` · `show products` · `all products` · `products dikhao`) · `share catalog` |
| How to add a product (shows the example lines for your shop) | `add product` · `new product` |
| Catalog pages and order (10 a page, grouped by category > sub-category) | `catalog next` · `catalog prev` · `catalog page 2` · `catalog a-z` · `catalog latest` · `catalog reset` |
| Catalog search, jump, last page, page size (remembered) | `catalog search chini` · `search chini` · `find lawn suit` · `catalog page 8` · `page 8` · `catalog last` · `catalog size 25` (5-50) · `catalog reset` |
| Add a product | `Shirt - 1800` · `naya product: Shirt - 1800` · `Polo Shirt - 500, cost 300, stock 10, category: Shirts` |
| Find a product by its SKU or design code (exact match, else search) | `sku 1203` · `code 1203` · `design 1203` |
| Price for a customer group (blank = regular price) | `Polo Shirt - 500, price B 450` (also `price A` and `price C`) |
| Change / remove | `edit product: Shirt - 1900` · `delete product: Shirt` |
| Stock | `stock` (or `stock check` · `show stock` · `current stock` · `stock report` · `maal kitna hai`) · only items with 3 or fewer left: `low stock` · `kam stock` · `short stock` · `out of stock` · `khatam maal` · `restock list` · `stock Shirt 20` (`+10` · `off`) |
| Filter | `products category Shirts` · `products vendor Ali` |
| Barcode | `barcode Shirt 8961234567890` · `scan cart` · `scan done` · `scan clear` |

## Money

| Task | Write |
|---|---|
| Today's account | `aaj ka hisaab` · `today's summary` · `hisaab` · `hisaab kitab` · `daily report` · `daily summary` · `today report` · `aaj ka account` · `آج کا حساب` (sales, top item, expenses, drawer cash) |
| Other days | `kal ka hisaab` · `weekly summary` |
| Profit | `profit` · `profit today` · `munafa` · `profit per product` (ranked by profit; `product wise profit`) |
| Sales split by category | `sales by category` · `category wise sales` · `sales by category this week` (default: last 30 days) |
| One product's sales, this month against last | `Polo Shirt ka report` |
| Margin / how much discount a product can take | `margin` · `margin list` · `profit margin` · `discount room` |
| Margin actually made in a period (sales that happened) | `margin last month` · `margin 7 days` · `profit margin this week` |
| Buyer questions (the bot cannot see buyers' chats: write down what was asked) | `enquiry Shirt blue` · `buyer ne pucha Lawn Suit` · `enquiries` (asked vs sold per product) · `enquiries last month` |
| Wages said naturally (pay a worker; ask what was paid) | `Ali ki salary 20000 de di` · `Ali ko 20000 salary diya` · `mazdoor ko 1500 di` · `Bilal ko 800 dihari di` · `is mahine salary kitni gayi` (lists every worker; a name does not filter yet) |
| Expense said naturally (an expense word, or a verb of spending; never "Ali ko 500 di") | `kiraya 15000 diya` · `bijli ka bill 8000` · `petrol 1000` · `aaj chai pe 200 lage` · `rent 30000 paid` · `packaging ke 500 lag gaye` · `800 ka kharcha tha rickshaw` (expense words: kiraya, rent, bijli, electricity, petrol, diesel, gas, internet, wifi, rickshaw, chai, pani, packaging, safai, mobile load) |
| Expenses | `expense 500 packaging` · `expense 500 chai on 28/11` (a past day, day first, within 400 days) · `kharcha 800 petrol` · `expenses` · `monthly net` · `expense edit 12 800 packaging` · `expense delete 12` (the number is the #12 that `expenses` shows) |
| Supplier of a product | `supplier Lawn Suit Shah Alam` · `supplier Lawn Suit: Shah Alam` · `supplier Shah Alam: Lawn Suit, Shirt` (several at once) · `Lawn Suit ka supplier Shah Alam` · `supplier remove Lawn Suit` · `suppliers` (sale and profit per supplier) |
| What the courier charged for a parcel | `courier fee 12 250` · `order 12 courier fee 250` · `courier fee report` (fees against the delivery charged to buyers) |
| Payment link / methods | `payment link` · `add payment: jazzcash, 03001234567` |
| Cash drawer | (`gala` · `galla` = `drawer`) `drawer open 5000` · `cash in 500 float` · `cash out 300 chai` · `drawer` · `drawer close 12000` |
| Courier payouts | `payout pending` · `courier payout` · `payout 11700 TCS orders 1 2 3` · `payout list` |
| Counter sale | `walkin Shirt 2` · `counter sale 1500` |

## Ask a business question in your own words

These are recognised from a few key words, in any word order, in Roman Urdu, English or Urdu script (typed or spoken). The bot answers from your saved data; it never guesses a number.
Add a period if you want one (`pichle hafte`, `last month`, `is mahine`, `30 din`, `1 May se 15 May`).

| Ask | Example |
|---|---|
| Dearest / cheapest product and how often it sold | `sab se mehnga product kaun sa hai` · `sab se sasta product` |
| Average daily sale (and best day) | `pichle 30 din ki average sale` · `roz ki average bikri` |
| Should the price go up? | `stole ki qeemat barhani chahiye` · `price review` |
| What a discount does to the margin | `lawn suit par 10% discount do to margin kitna bachega` |
| Discount given | `pichle mahine kitna discount diya` |
| Lowest margin / best margin / room for a discount | `sab se kam margin kis item par hai` · `kis product par sab se zyada munafa` · `kitna discount de sakta hoon` |
| Customers who stopped coming | `kaun se customers pichle ek mahine se wapas nahi aaye` · `... 14 din se nahi aaye` |
| Biggest / repeat / new customers | `mera sab se bada customer kaun hai` · `bar bar aane wale customers` · `naye customers kitne aaye` |
| Who owes how much | `Bilal ka kitna udhaar hai` · `kis kis ka udhaar baqi hai` (unpaid and part-paid orders) |
| Last purchase | `Sara ne pichli baar kya kharida` |
| Cash against Easypaisa / bank | `log zyada tar COD lete hain ya easypaisa` · `payment method split` |
| Orders from a place | `Model Town se kitne orders aaye` · `city wise orders` |
| Cancelled and returned | `kitne orders cancel ya return hue` · `return rate` |
| Delivery time per courier | `TCS ka average delivery time` · `kaun sa courier sab se tez hai` (needs `mark N shipped` and `mark N delivered`) |
| Stock running out / how many days it lasts | `kaun sa stock agle 3 din mein khatam hoga` · `polo shirt kitne din chalega` · `polo shirt ka stock kitna bacha hai` |
| Re-order? | `lawn suit ka naya batch mangwana chahiye` (first tell the supplier's time once: `maal aane mein 5 din lagte hain`) |
| Products whose stock is not tracked | `kitne products ka stock track nahi kiya` |
| Pick the kind of shop (examples, tips, first data to enter) | `industry`, `business type kiryana`, `dukaan ki qism food` |
| Check what data is still missing (cost, category, stock, stale orders, expenses) | `data check`, `checklist`, `ڈیٹا چیک` |
| How many categories the catalog has (with product counts) | `mere paas kitni categories hain`, `میرے پاس کتنی کیٹیگریز ہیں` |
| Products listed under each category | `category wise products ki list`, `مجھے کیٹیگری وائز شو کریں پروڈکٹس کی لسٹ` |
| Spending on one thing / biggest expense | `petrol par ab tak kitna kharcha hua` · `sab se zyada kharcha kis cheez par` · `total kharche kitne hain` |
| Today against yesterday / this week or month against the last | `kal ke muqable aaj sale kaisi rahi` · `is mahine ki sale pichle mahine se kaisi hai` |
| Profit or loss (product profit minus expenses) | `kya main faide mein hoon ya nuksan mein` |
| Sales of one product, this month against last | `polo shirt ki sale pichle mahine se behtar hai ya kam` |
| Sales per category | `kapron se kitni sale hui aur grocery se` |
| Top / slow sellers (also by season) | `sab se zyada kya bika` · `kaun sa maal nahi bik raha` · `pichle saal sardiyon mein kya bika` |
| Net sale / revenue / net profit for a period | `pichle hafte ki net sale kitni thi` · `is mahine ka total revenue` · `aaj ka khalis munafa` |
| Drawer short or over | `aaj galle mein kitna cash short ya zyada hai` |
| Which products sell together / never alone / a bundle idea | `shirt ke saath kya bikta hai` · `kaun se products akele nahi bikte` · `bundle offer suggest karo` |
| Regular customers who went quiet / whose order size halved | `kaun se customers ne 60 din se order nahi diya lekin pehle har hafte kharidte the` · `kin customers ka order size aadha reh gaya` |
| What a win-back discount costs | `agar 50 purane customers ko 200 rupay ka discount doon to` (arithmetic and past win-back rate, not a forecast) |
| One customer's buying pattern | `Sara Khan ki kharidari ka pattern` |
| Cost went up: new price? / price change effect | `lawn suit ki cost 300 barh gayi nayi price kya ho` · `polo shirt 500 se 550 kar dun to kya asar` |
| Dear product with a thin margin | `kaun sa product mehnga hai magar margin sab se kam` |
| Sales and profit per supplier | `kis supplier ka maal zyada bika` (save `supplier: Shah Alam` on the product line) |
| Courier returns / loss on returns / outside the city / cancel by payment | `kis courier ke orders zyada return hote hain` · `return ka dead loss` · `Lahore ke bahar delivery time` · `COD zyada cancel hote hain ya advance` |
| Cash: drawer shortage, delivered but unpaid, money stuck, expense share | `pichle 7 din drawer mein kitna cash short hua` · `delivered orders ka paisa jama nahi` · `mera kitna paisa phansa hua hai` · `kharche meri sale ka kitne fisad hain` |
| Stock capital: locked, overstocked, until Eid | `kitna sarmaya 90 din se na bikne wale stock mein phansa hai` · `overstocked products` · `agli eid tak kaun sa stock khatam ho jayega` |
| Ramadan / Eid sales; category mix between months | `pichle saal ramazan mein roz ki sale` · `september se october mein grocery aur kapron ka ratio` |
| One-message shop check | `business audit` · `mere business ka audit karo` (locked stock, stock running out, money owed, thin margins, quiet customers, expense share) |
| What a customer is really worth | `kaun sa bada customer discount aur return ki wajah se sab se kam fayda deta hai` · `Bilal Khan ne pichle saal kitna khalis munafa diya` |
| New-customer retention / VIP share | `pehli baar kharidne walon mein se kitne ne dobara order diya` · `mere top 10% customers ka sale mein hissa` |
| Sales that fell by half / fast movers / days of stock / out of stock but selling | `jin ki sales 15 din mein 50% gir gayi` · `kaun sa maal fast moving hai` · `mera sara stock kitne din mein saaf hoga` · `out of stock magar bikta tha` |
| Margin that fell / cost spike / cost fell but price unchanged | `kaun se products ka margin sab se zyada gira` · `kapron ki cost 15% barh jaye to break even` · `cost kam hui magar rate purana` |
| Courier cash not received / failed deliveries by city / returned stock / delivery charge change | `TCS ke paas kitna cash baqi` · `kaun se shehar mein parcel fail hote hain` · `return ka stock aur kharab maal` · `delivery charges 200 se 250 kar dun to` |
| Cash forecast for the next N days (default 30; pace of the last 30 days, paid orders minus expenses and wages) | `agle 30 din mein kitna cash aayega` · `cash forecast` · `next 60 days cash forecast` |
| Cash flow / what to keep in the drawer tonight | `kharche cash sales se zyada hain? net cash flow` · `drawer band karne ke baad kal supplier ko 20000 dene hain` |
| Discount codes: return on a code / new customers by promotion / do code buyers come back at full price | `jo code EID10 chalaya us se munafa barha` · `kis promotion se naye gahak aaye` · `discount wale gahak pura rate dete hain?` |
| Eid stock plan / daily sale to cover rent and bills / products near end of life / premium vs budget mix | `eid par grocery ka stock kitna barhana chahiye` · `kiraya aur bijli ke liye roz kam se kam kitni sale` · `kaun sa product lifecycle ke aakhri marhale par hai` · `mehnge ya sasti cheezon ka rujhan` |

### Strategic questions (classified by area)

Every phrase below is pinned in `StrategicInsightParserTests` (Urdu script and Roman Urdu) and its numbers in `StrategicInsightReportTests`.

| Area | Ask | Example |
|---|---|---|
| Buyer behaviour | Month-end days (25th on): walk-in vs online order size and cash share | `mahine ke aakhri 5 din walk-in aur online ka order size aur cash payment` |
| Buyer behaviour | Customers who started on a discount: spend since against full-price starters | `discount par pehli baar kharidne walon ki lifetime contribution aam rate walon se kitni kam ya zyada` |
| Buyer behaviour | Busiest weekday and part of the day | `hafte ke kis din aur kis waqt sab se zyada orders book hote hain` |
| Buyer behaviour | Advance for dear items but COD for cheap ones | `kaun mehnga maal advance easypaisa se leta hai aur sasta COD par` |
| Stock cost | Holding cost of stock idle N days (rent and bills shared by stock value) | `lawn suit 60 din se pada rahe to holding cost margin kitna kam karti hai` |
| Stock cost | Low margin but the most total profit (fast turnover) | `kam margin lekin tez turnover wala product jo sab se zyada munafa deta hai` |
| Stock cost | Cash released by selling dead stock N% below cost | `90 din se na bika dead stock cost se 10% sasta bech dun to liquidity` |
| Suppliers | Margin per supplier (lead time is one shop-wide setting) | `supplier Khan aur Shah Alam ke maal par margin aur lead time` |
| Suppliers | Defect / return / write-off rate per supplier | `kis supplier ke maal mein sab se zyada kharabi nikli` |
| Suppliers | Wholesale rate up N%: price for the same margin / same profit per piece | `supplier ne wholesale rate 20% barha diya to kam se kam kitna rate barhana paray` |
| Couriers | Days returned parcels stay in transit, per courier | `kis courier ke paas return parcel sab se zyada din raaste mein phanse rehte hain` |
| Couriers | Two cities: delivery days and returned share | `Karachi aur Islamabad ka delivery time aur refusal` |
| Couriers | Share of profit spent on returned parcels | `pichle 90 din return parcels ka kiraya kul munafa ka kitna fisad` |
| Cash audit | Paid then cancelled / returned: is there a matching cash out? | `paid mark hone ke baad cancel hue magar drawer se raqam kam nahi hui` |
| Cash audit | Drawer mismatch worst day / shift over N days | `pichle 30 din drawer ka cash mismatch kis din sab se zyada` |
| Cash audit | Petty expenses as % of net sale, against last month | `chhote kharche meri sale ka kitne fisad` |
| Discounts | Code cannibalisation (customers who would have paid full price) | `EID50 code se mustaqil gahak bhi sasta maal le gaye?` |
| Discounts | Category where discounts lift the order size most | `kis category par discount dene se basket size sab se zyada barha` |
| Discounts | Return rate of discount buyers vs full-price buyers | `discount par khareedne walon ka return rate` |
| Payments | Settlement time: wallet/bank vs COD cash vs courier payout | `advance payments aur COD ke paison ke aane ke waqt mein farq` |
| Payments | Do advance payers place bigger orders? | `advance wale customers ka order size bara hota hai?` |
| Planning | Daily takings needed to cover rent, bills and supplier payments by the 5th | `agle mahine ki 5 tarikh tak kiraya bijli aur suppliers ki payment ke liye roz kitni sale` |
| Planning | Ramadan / Eid first days and safety stock; grocery vs clothes mix; life-cycle end; premium vs budget | `pichle saal ramazan eid mein roz ki sale aur safety stock` · `grocery se kapron par budget shift` · `kaun sa product life cycle ke aakhri marhale par hai` · `mehnge ya sasti cheezon ka rujhan` |
| Losses | Cash really lost to cancellations, returns and wastage | `pichle 30 din cancellation return aur wastage se kitna nuqsan` |
| Losses | Money still to be collected from customers and couriers | `mera kitna sarmaya customers aur courier se wasool hona baqi hai` |

## Customers and discounts

| Task | Write |
|---|---|
| List / detail / search | `customer list` (or `customers` · `show customers` · `all customers` · `saare customers`) · `customer 1` · `search customer: Sara` · `search customer Sara` · `customer search Sara` |
| Order search | `search order Sara` · `find order Sara` · `order search 1203` (order number, customer name or phone, product name, or a product's design code / SKU; newest 10) |
| Add a customer (no order yet) | `customer add Sara, Model Town, 03001234567` · `naya client Sara address Model Town phone 03001234567` · `add customer Sara` · said aloud: `mera customer hai jiska naam Sara hai, uska address Model Town hai` (name, then phone / address / city as you have them; works at every setup step too) |
| Correct details | `Sara ka phone 03001234567` · `Sara ka address ...` · `Sara ka email sara@mail.com` |
| Customer price group (A / B / C; `none` = regular price) | `Sara ka group B` · `Sara ka group none` |
| Delete / restore | `delete customer Sara` · `restore customer Sara` |
| Support / Instagram | `support queries` · `comment leads` · `connect instagram` |
| Message all customers | `sab customers ko batao: naya stock aaya` |
| Discount codes | `create discount: EID10, 10 percent` · `discount list` · `discount performance` |
| Category sale: percent off every product in a category (automatic on new orders) | `create discount: WINTER20, 20 percent, category Winter 26` |
| Loyalty | `create loyalty` · `loyal customers` · `campaign status` |
| Reports | `trending products` · `slow movers` · `customer feedback` |

## Account and settings

| Task | Write |
|---|---|
| Menu / guide / language | `help` (or `how to use` · `madad chahiye`) · `menu` · `guide` · `change language` |
| Business info / plan | `update business info` · `subscribe` |
| Bottom buttons | `shortcut off` (`shortcut on`) |
| Data | `export` · `export orders 30 days` · `export expenses` · `import` |
| Which build is running | `version` |
| What the bot accepts (voice note length, pictures and messages per hour) | `limits` · `hadood` · `حدود` |
| The daily jobs as taps (new order, today's account, expense, wages, stock, menu) | `rozana` · `roz ka kaam` · `daily jobs` · `روزانہ` |
| Sign in to the client dashboard (a code comes here) | `login` (`dashboard login`) |
| End every dashboard session (if a login was not you) | `dashboard logout` (`logout all`, `sign out`) |
| Tell us something | `feedback: [message]` |
| Talk to a person (recorded, the team is alerted; contact details come from the `Support` config) | `contact support` · `support` · `contact support [what it is about]` |
| Staff | `staff add Ali 03001234567 driver` · `staff list` · `staff remove Ali` |
| Ask "how do I ...?" in your own words, typed or by voice (staff, expense, order...) | any question with kaise / how do I / کیسے — answered with the line to type and an example, never run |
| Wipe everything | `reset account` (asks to confirm) |

## Not commands (handled inside a question)

`cancel` and `kya karun` are understood in any step but are not in the command table: `cancel` only means something while a question is open, and `kya karun` answers with a tip for the current step.

## Left out on purpose (more than one meaning)

`udhaar` on its own (credit given — there is no credit ledger; "Bilal ka kitna udhaar hai" is read as the unpaid balance of his orders), `ledger`, `items`, `slip` · `courier slip`, `all orders` · `orders` · `recent orders` (all of today? all ever?), `aaj ki kamai` (sales or profit?), `minus 1000` (expense or cash out?), `mark delivered` / `mark paid` without an order number, `Sara ka balance`, `discount 100`, `loyalty`, `shirt ka rate` (a price lookup does not exist yet). These go to the assistant, which offers the possible actions as buttons.
