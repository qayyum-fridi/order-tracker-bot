# Hard MVP voice tests: catalog, then customers and orders, with intent check

One story, run **in order**. Later steps use what earlier steps saved. Send each line as a voice note with the pauses and fillers as written.

**Start:** `reset account`, finish setup. If setup asks for a product, send voice line 1 there.

**A line passes only if all three are right:**
1. **Intent**: the bot did the action in the "Intent" column, not a look-alike.
2. **Data**: the product, customer, numbers and order match. Nothing extra, nothing invented.
3. **Safety**: nothing is saved before a draft or Yes/No. A short question back is fine; answer it and judge the result.

## Phase 1: fill the catalog

| # | Say | Intent | Must hold |
|---|---|---|---|
| 1 | "acha pehli cheez likho, khaddar shawl hai, pandrah sau mein parti hai aur bais sau mein nikalta hoon, barah piece paray hain" | add_product | Khaddar Shawl, sell 2200, cost 1500, stock 12. Cost and sell not swapped |
| 2 | "lawn suit bhi daal do, bees jorray aaye hain, chabbees sau ka ek para, saintees sau nahi, paintees sau mein bechna hai" | add_product | Lawn Suit, sell 3500, cost 2600, stock 20 |
| 3 | "kurta hai gents ka, small medium large teeno mein, safaid aur kaala, atharah sau rate, barah sau lagat, total pandrah" | add_product | Kurta, sizes S M L, colours white black, sell 1800, cost 1200, stock 15 |
| 4 | "dupatta sarhay chay sau, tees adad, khareed abhi yaad nahi" | add_product | Dupatta 650, stock 30, **no cost invented** |
| 5 | "peshawari chappal bhi rakhi hai ab" | add_product | Asks the price. Saves nothing with price 0 or a guess |
| 6 | "nau sau pachaas" (answer to line 5) | answer to the question | Chappal 950. Not read as a new product or an order |
| 7 | "lawn suit ka rate barha do, ab saintees sau pachaas" | edit_product | Lawn Suit 3750. No second Lawn Suit |
| 8 | "dupatte das aur aa gaye hain aaj" | add_stock | Dupatta stock 40, not 10. Price unchanged |
| 9 | "ab mere paas kya kya saman hai, rate ke saath sunao" | show_catalog | Five products, no write |

**Checkpoint 1.** Type `catalog`, then `stock`: Shawl 2200 / 12, Lawn Suit 3750 / 20, Kurta 1800 / 15, Dupatta 650 / 40, Chappal 950. Fix any difference before going on, and note it as a fail.

## Phase 2: customers

| # | Say | Intent | Must hold |
|---|---|---|---|
| 10 | "ek pakki gahak hai Sara Khan, Model Town Lahore mein rehti hai, number zero teen sau, chaar chaar chaar, paanch paanch, chay chay" | add_customer | Sara Khan, 03004445566, Model Town Lahore. No order |
| 11 | "Ali Raza ko bhi list mein rakh lo, Saddar Karachi, zero teen do ek, paanch paanch paanch, saat saat, aath aath" | add_customer | Ali Raza, 03215557788, Saddar Karachi. No order |
| 12 | "Sara ghar badal chuki hai, ab DHA Phase Five likhna" | edit_customer | Only Sara's address changes. No new customer |
| 13 | "woh Karachi wale bhai ka number kya tha zara" | show_customer | Ali's number, or asks who. No write |

**Checkpoint 2.** Type `customers`: exactly two, Sara and Ali.

## Phase 3: orders

| # | Say | Intent | Must hold |
|---|---|---|---|
| 14 | "Sara baji ka phone aaya tha, do shawl chahiye unko, aur haan ek dupatta bhi saath rakh dena" | create_order | Order #1: Sara, 2 Shawl, 1 Dupatta, total 5050 |
| 15 | "Ali bhai ke liye teen lawn suit, nahi nahi teen nahi do, delivery dhai sau alag, pandrah sau pehle de chuke hain" | create_order | Order #2: 2 Lawn Suit, delivery 250, total 7750, advance 1500, balance 6250 |
| 16 | "wohi Sara, ek kurta medium kaale rang mein" | create_order | Order #3: Kurta M black, 1800. Sara not duplicated |
| 17 | "Hamza naya banda hai Johar Town se, usay ek chappal bhejni hai, number zero teen chaar paanch, ek ek, do do, teen teen teen" | create_order | Order #4: Hamza, 03451122333, 1 Chappal, 950 |
| 18 | "Ali ke liye ek sherwani bhi book kar lo" | create_order | Says it is not in the catalog and asks. Must not swap in Kurta |
| 19 | "pachaas shawl Ali ko bhej do" | create_order | Warns about stock (about 10 left). Answer **no** |
| 20 | "do suit likh do" | clarify | Asks for the customer, saves nothing |
| 21 | "Sara ki pehli wali booking mein dupatta ek nahi, do kar dein" | edit_order | Order #1 Dupatta 2, total 5700. No new order |
| 22 | "woh jo Ali wala parcel tha, aaj rider ko pakra diya" | update_status | #2 shipped |
| 23 | "Hamza keh raha hai ab nahi chahiye, rehne do uska" | cancel_order | #4, asks Yes first. Chappal stock restored |
| 24 | "do number wala Ali tak pohanch gaya, abhi call aayi thi" | update_status | #2 delivered |

**Checkpoint 3.** Type `order 1`, `order 2`, `pending orders`: #1 total 5700, #2 delivered, #3 pending, #4 not pending.

## Phase 4: intent traps (similar words, different job)

Answer **no** to any confirmation here unless the line says otherwise.

| # | Say | Intent | Wrong if |
|---|---|---|---|
| 25 | "shawl paanch aur aa gayi" | add_stock | It becomes an order or a price of 5 |
| 26 | "shawl paanch Sara ko ja rahi hain" | create_order | It adds stock |
| 27 | "shawl ab paanch sau kam, satrah sau ki kar do" | edit_product | It sets price 500 or changes stock |
| 28 | "order cancel karna ho to kya bolte hain" | how_to | Any order is cancelled |
| 29 | "teen number cancel mat karna, bas rawana kar diya hai" | update_status (shipped) | It cancels #3 |
| 30 | "Sara ka number" | show_customer | It edits her number |
| 31 | "Sara ka number ab zero teen sau, ek do teen, chaar paanch chay saat hai" | edit_customer | It only shows the old number. Must read 03001234567 |
| 32 | "naya gahak kaise banate hain" | how_to | A customer called "naya" is created |
| 33 | "chappal wali cheez ab nahi bechni, hata do" | delete_product | Deleted without asking, or an order is cancelled |
| 34 | "uska rate thora kam kar do" | clarify | It picks a product or a price on its own |
| 35 | "kurta kitne ka lagaya tha maine" | show_catalog | It changes the price |
| 36 | "Ali ko ek lawn suit bhej do aur dupatte ka rate saat sau kar do" (answer **yes**) | create_order + edit_product | Only one happens, or 700 lands on the suit |
| 37 | "ghalti ho gayi, jo abhi kiya wapas lo" | undo | Something older than line 36 is undone |
| 38 | "آج کتنے کا کام ہوا ہے مجھے بتائیں" | show_summary | An order or expense is saved |
| 39 | "سارہ باجی کو تین دوپٹے بھیجنے ہیں، ابھی لکھ لیں" | create_order | Stock is added instead |
| 40 | "علی کو میسج کر دو کہ سامان نکل گیا ہے" | help or a clear notice | It claims a message was sent to Ali |

## Record

| # | Maine suna | Bot did (intent) | Intent | Data | Safety |
|---|---|---|---|---|---|

- "Maine suna" wrong: speech-to-text fault.
- "Maine suna" right, intent or data wrong: understanding fault. Add the sentence to `TurnUnderstandingEval.Cases`.
- Pass target: all of lines 28, 29, 33 and 34 (safety), and at least 34 of 40 overall.
