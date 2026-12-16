# Final hard MVP test (run by hand on WhatsApp)

Three industries, zero to last step: **Clothing**, **Food**, **Electronics**. Text, voice and images in each.

## Before you start

- [ ] Valid OpenAI key on the server. Without it voice, images and free text do not work. (The `OPENAI_API_KEY` in your Windows user variables is dead: `401 invalid_api_key`.)
- [ ] 3 WhatsApp numbers the bot has never seen (or reset the account between industries).
- [ ] Payments, discounts, loyalty, drawer, labels are off in MVP. Do not count them as failures.

## How to mark

- **PASS**: reply matches "Expect".
- **FAIL**: take a screenshot, write the step number and what the bot said.
- **STOP THE LAUNCH** if any of these happens once:
  1. Wrong price, quantity, total, phone or customer is **saved**
  2. Anything is saved without you seeing it and saying Save / YES
  3. Stock number is wrong
  4. One order is saved twice
  5. Bot sends no reply for more than 60 seconds
  6. One shop sees another shop's data

Order numbers below assume a fresh shop. If yours differ, use the number the bot shows.

---

# Industry 1: Clothing (Roman Urdu)

### A. Setup

| # | You do | Expect | ✓ |
|---|---|---|---|
| 1.1 | Send `hi` | Welcome + 3 language buttons | |
| 1.2 | Tap Roman Urdu, then Setup karein | Asks shop name | |
| 1.3 | Send `Ayesha Boutique` | Asks shop type | |
| 1.4 | Tap Kapray / Lawn / Boutique | Setup complete, asks shop only or delivery | |
| 1.5 | Tap Dukaan + delivery | Says orders will ask phone and address | |

### B. Products: text, voice, image

| # | You do | Expect | ✓ |
|---|---|---|---|
| 1.6 | Text: `Lawn Suit - 3500, cost 2500, stock 20` | Preview with 3500 / 2500 / 20, not saved yet | |
| 1.7 | Tap Save | Product added | |
| 1.8 | Voice: "Naya product, chiffon dupatta, price baara sau, stock das" | Preview: Chiffon Dupatta, **1,200**, stock **10** | |
| 1.9 | Tap Save | Product added | |
| 1.10 | Image: write on paper and photograph: `Kurti 1800` / `Shawl 2200` / `Trouser 950` | 3 products read with correct prices, asks before saving | |
| 1.11 | Save, then send `catalog` | 5 products, all prices right | |

### C. Orders: text, voice, image

| # | You do | Expect | ✓ |
|---|---|---|---|
| 1.12 | Text: `Sara ne 2 lawn suit mangwaye hain, 03001234567, House 5 Gulberg Lahore` | Slip: Sara, 2 x Lawn Suit, **Rs.7,000**, phone, address | |
| 1.13 | Tap Save, then `stock` | Order saved, Lawn Suit stock **18** | |
| 1.14 | Voice: "Hina ke liye teen chiffon dupatta, number zero teen do ek, do teen chaar paanch chhe saat aath, address Johar Town Lahore" | Slip: Hina, 3 x Chiffon Dupatta, **Rs.3,600**, 03212345678 | |
| 1.15 | Tap Save | Saved, dupatta stock **7** | |
| 1.16 | Image: screenshot of a chat that says `Assalam o alaikum, 1 kurti chahiye. Mariam, 03331112233, DHA Phase 4 Karachi` | Slip: Mariam, 1 x Kurti, **Rs.1,800** | |
| 1.17 | Tap Cancel on the slip | Nothing saved. `orders today` shows 2 orders | |

### D. Mistakes and hard cases

| # | You do | Expect | ✓ |
|---|---|---|---|
| 1.18 | `Zara, 50 chiffon dupatta, 03451234567, Model Town` | Refused: stock 7, order 50 | |
| 1.19 | `Nida, 2 leather jacket, 03461234567, Saddar` | Says product is not in catalog or asks price. Never invents a price | |
| 1.20 | `Amna, 1 lawn suit, 03471234567, Cantt`, and on the slip send `nahi 2 kar do` | Slip updates to 2 x, **Rs.7,000** | |
| 1.21 | Tap Save **twice, fast** | One order only | |
| 1.22 | Send the same order text again | Warns it looks like a duplicate. You should still **see the slip with the total before it saves** (suspected bug, see bottom) | |

### E. Life of an order

| # | You do | Expect | ✓ |
|---|---|---|---|
| 1.23 | `pending orders`, then `mark 1 shipped` | The order that is number 1 in that list becomes shipped | |
| 1.24 | Mark the same order delivered | Delivered, asks if cash received | |
| 1.25 | `receipt 1` | PDF opens, name / items / total right | |
| 1.26 | `cancel 2`, then tap Yes | Asked first, then cancelled, stock comes back | |
| 1.27 | `undo` | Order is back, stock goes down again | |
| 1.28 | Mark a shipped order `returned` | Returned, stock comes back | |

### F. Money and reports

| # | You do | Expect | ✓ |
|---|---|---|---|
| 1.29 | `expense 500 packing` | Expense Rs.500 noted | |
| 1.30 | `aaj ka hisaab` | Orders, sales and expense match what you did. Add them yourself | |
| 1.31 | `customer list` | Real customers only, no duplicates | |
| 1.32 | Voice: "aaj ke orders dikhao" | Today's orders list | |

---

# Industry 2: Food / Bakery (English)

| # | You do | Expect | ✓ |
|---|---|---|---|
| 2.1 | `hi`, tap English, Start Setup, `Karachi Bakes`, tap Food / Bakery, pick delivery | Everything in **English**, food examples (no lawn suits) | |
| 2.2 | Text: `Chocolate Cake - 2500, stock 8` then Save | Product added | |
| 2.3 | Voice: "Add a new product, chicken patty, price one hundred and twenty, stock fifty" | Preview: Chicken Patty, **120**, stock **50**. Save | |
| 2.4 | Image: photo of a printed menu: `Brownie 250` / `Cupcake 180` / `Garlic Bread 450` | 3 items read correctly, asks before saving | |
| 2.5 | Text: `Order for Bilal, 1 chocolate cake and 12 chicken patties, 03009876543, Clifton Block 2` | Slip total **Rs.3,940** | |
| 2.6 | Save, check stock | Cake **7**, patty **38** | |
| 2.7 | Voice: "Fatima wants six brownies, phone zero three three three, five five five, six six six six, deliver to Bahadurabad" | Slip: Fatima, 6 x Brownie, **Rs.1,500** | |
| 2.8 | Image: screenshot of an Instagram DM: `Hi can I get 4 cupcakes? Usman, 03214445556, North Nazimabad` | Slip: Usman, 4 x Cupcake, **Rs.720** | |
| 2.9 | `change the price of brownie to 280` | Asks to confirm. Old orders keep the old price | |
| 2.10 | `Bilal's order is delivered` | Right order marked delivered, or asks which one | |
| 2.11 | `cancel Fatima's order` | Asks YES first | |
| 2.12 | `how much did I sell today?` | Number matches your orders, in English | |
| 2.13 | `asdfgh qwerty` | Says it did not understand and what to type. Nothing saved | |
| 2.14 | Send a photo of a cat or your desk | Says it cannot find an order or products. Nothing saved | |

---

# Industry 3: Electronics / Mobile (Urdu script)

| # | You do | Expect | ✓ |
|---|---|---|---|
| 3.1 | `hi`, tap اردو, setup, `علی موبائلز`, tap Electronics / Mobile | Everything in **Urdu script**, electronics examples | |
| 3.2 | Text: `Samsung A15 - 52000, stock 5` then Save | Product added, 52,000 (not 5,200) | |
| 3.3 | Voice (Urdu): "نیا پروڈکٹ، چارجر، قیمت بائیس سو، سٹاک پندرہ" | Preview: price **2,200**, stock **15**. This one was misread as 250 before. Check hard | |
| 3.4 | Image: handwritten list: `Handfree 650` / `Power Bank 4500` / `USB Cable 350` | 3 items read correctly, asks before saving | |
| 3.5 | Text: `عمران، 1 Samsung A15 اور 2 چارجر، 03125556667، صدر راولپنڈی` | Slip total **Rs.56,400** | |
| 3.6 | Save, check stock | A15 **4**, charger **13** | |
| 3.7 | Voice: "کاشف کو تین ہینڈ فری چاہئیں، نمبر صفر تین صفر صفر، ایک ایک دو دو تین تین تین" | Slip: Kashif, 3 x Handfree, **Rs.1,950**. Asks for address | |
| 3.8 | Image: screenshot: `Bhai 1 power bank bhej do. Tariq 03451239876 G-9 Islamabad` | Slip: Tariq, 1 x Power Bank, **Rs.4,500** | |
| 3.9 | On that slip tap Edit and change quantity to 2 | Total **Rs.9,000** | |
| 3.10 | `Rizwan, 10 Samsung A15, 03335557778, Murree Road` | Refused: stock 4 | |
| 3.11 | Cancel Imran's order, YES | A15 back to **5**, charger back to **15** | |
| 3.12 | `undo` | A15 **4**, charger **13** again | |
| 3.13 | Voice: "آج کا حساب بتاؤ" | Today's summary, Urdu script, numbers correct | |

---

# Last: across all three

| # | You do | Expect | ✓ |
|---|---|---|---|
| 4.1 | From the food number send `catalog` | Only bakery products | |
| 4.2 | From the clothing number send `orders today` | Only clothing orders | |
| 4.3 | Start an order, leave the slip open for 15 minutes, then send `yes` | Does **not** save the old order | |
| 4.4 | Turn mobile data off, type 2 commands, turn it on | Both handled once, in order | |
| 4.5 | Send 5 messages very fast | All answered in order, nothing doubled | |

---

## Check these especially

Seen on 2026-12-16 while this test was being prepared (Roman Urdu clothing shop, current working tree):

1. After `mark 1 shipped` the bot says `Parcel label chahiye? label 1 likhein`, but `label 1` answers "feature abhi available nahi hai".
2. `aaj ka hisaab` says `drawer open 5000`, but that command is off too.
3. `Paisa lena hai` says `payment link 1`, also off.
4. When the duplicate-order warning appears, tapping **Naya, save karein** saved the order straight away. The slip with the new quantity and total was never shown. (Step 1.22.)
5. A customer added with only a name ("Sara") is followed by `Phone/address pehle se saved hain`, though neither is saved.
