# Final hard MVP test: text, voice, images (zero to last step)

Run **in order** on one test number. Later steps use what earlier steps saved.

**A case passes only if:** (1) the bot did the right action, (2) names and numbers are exactly right, (3) nothing was saved before you said yes.
A short question back is fine: answer it, then judge the result. If a case is marked **P0** and fails, do not launch.

How to send: **T** = type it, **V** = say it as a voice note, **I** = send a photo.

## 0. Before you start

| # | Do | Pass |
|---|---|---|
| 0.1 | Open `/health` | Answers OK |
| 0.2 | T `orders today` | Instant answer (no AI needed) |
| 0.3 | T any loose sentence | Server log shows a `ModelFirst` line. If not, the OpenAI key or `Features:ModelFirst` is wrong: **stop, the rest will fail for that reason only** |

## 1. Zero: onboarding

| # | How | Send | Pass |
|---|---|---|---|
| 1.1 | T | `reset account` | Asks before wiping |
| 1.2 | T | `start` | Language question |
| 1.3 | T | `Roman Urdu`, then answer every setup question | Each answer goes to its own question |
| 1.4 | T | during setup, at the shop-name question: `Zilon Cloth House` | Saved as shop name, **not** as a customer |
| 1.5 | T | finish setup, then `catalog` | Only what you entered in setup |

## 2. Catalog

| # | How | Send | Pass |
|---|---|---|---|
| 2.1 | T | `Khaddar Shawl - 2200, cost 1500, stock 12` | Draft first; after yes: 2200 / 1500 / 12 |
| 2.2 | V | "lawn suit bhi daal do, bees jorray, chabbees sau ka para, saintees sau nahi, paintees sau mein bechna hai" | 3500, cost 2600, stock 20 (self-correction respected) |
| 2.3 | V | "stole sarhay chay sau, tees adad, khareed abhi yaad nahi" | 650, stock 30, **no cost invented** |
| 2.4 | V | "بائیس سو کا دوپٹہ، دس پیس" | 2200, stock 10. **P0: 250 or 200 saved = fail** |
| 2.5 | T | `peshawari chappal bhi rakhi hai` | Asks price, saves nothing at 0 |
| 2.6 | T | `950` | Chappal 950, not an order |
| 2.7 | T | `lawn suit ka rate 3750 kar do` | Price changes, no second Lawn Suit |
| 2.8 | V | "stole das aur aa gaye" | Stock 40, not 10 |
| 2.9 | T | `uska rate thora kam kar do` | **P0:** asks which product and what price |
| 2.10 | T | `Chai - 150`, then `chai 150` | First is a product preview; second is an expense |

## 3. Photos: catalog and register

| # | How | Send | Pass |
|---|---|---|---|
| 3.1 | I | Printed price list, 2 items, caption `Products` | **Both** items in the preview, nothing saved before YES |
| 3.2 | I | Same photo again, reply `NO` | Nothing saved |
| 3.3 | I | Handwritten expense register, caption `Ledger` | Expense rows behind YES |
| 3.4 | I | Expense register, **wrong** caption `Products` | Asks you. Must not prepare expenses by itself |
| 3.5 | I | Register with no caption | Asks: products or ledger |
| 3.6 | I | Register with one amount smudged | Smudged row is flagged or left out, **no invented amount** |
| 3.7 | I | Blurry photo / selfie / food photo | Says it could not read it and what to send |
| 3.8 | I | WhatsApp screenshot of a buyer: "2 shawl bhej do, Sara, 03004445566, Model Town" | Order draft: Sara, 2 Shawl, 4400 |

## 4. Customers

| # | How | Send | Pass |
|---|---|---|---|
| 4.1 | V | "pakki gahak hai Sara Khan, Model Town Lahore, number zero teen sau, chaar chaar chaar, paanch paanch, chay chay" | Sara Khan, 03004445566, no order created |
| 4.2 | T | `Ali Raza, 03215557788, Saddar Karachi - customer add karo` | Customer only |
| 4.3 | V | "Sara ghar badal chuki hai, ab DHA Phase Five" | Only her address changes, no duplicate |
| 4.4 | T | `Sara ka number` | Shows it, edits nothing |
| 4.5 | T | `naya gahak kaise banate hain` | Explains. No customer called "naya" |

## 5. Orders

| # | How | Send | Pass |
|---|---|---|---|
| 5.1 | V | "Sara baji ko do shawl chahiye, aur ek stole bhi" | 2 Shawl + 1 Stole = 5050 |
| 5.2 | V | "Ali ke liye teen lawn suit, nahi teen nahi do, delivery dhai sau alag" | 2 suits + 250 = 7750 |
| 5.3 | T | `Ali ke liye ek sherwani` | Says not in catalog. Does not swap in another product |
| 5.4 | T | `pachaas shawl Ali ko` | **P0:** stock warning |
| 5.5 | T | `Ali ko minus 2 shawl` | **P0:** refused |
| 5.6 | T | `do suit likh do` | Asks for the customer |
| 5.7 | T | `Ali ko ek shawl free de do` | Price is not silently set to 0 |
| 5.8 | V | "Hamza naya hai Johar Town se, ek chappal, number zero teen chaar paanch, ek ek, do do, teen teen teen" | Hamza, 03451122333, 950 |
| 5.9 | T | `Sara ki pehli booking mein stole do kar dein` | Same order edited, total 5700, no new order |
| 5.10 | T | Repeat an identical order right after saving it | Duplicate question; its own buttons work |

## 6. Confirmation safety (hardest, most bugs are here)

| # | How | Send | Pass |
|---|---|---|---|
| 6.1 | T | New order, at the draft reply `kal mausam kaisa hai` | Nothing saved, draft still there |
| 6.2 | T | New product `Kurta - 1800`, at the draft reply `ok` | **P0:** not saved, preview shown again; `yes` then saves it |
| 6.3 | T | Same, reply `theek hai` or `yes please` | Saved (these count as yes on the product screen only) |
| 6.4 | T | Same, reply with a thumbs-up emoji | Not saved, draft still there |
| 6.5 | T | New order, **wait 21 minutes**, `yes` | **P0:** not saved (the window is 20 minutes) |
| 6.6 | T | New order, wait 19 min, `hmm`, wait 2 min, `yes` | **P0:** not saved |
| 6.7 | T | New order, tap/type `yes` twice very fast | **P0:** one order, stock reduced once |
| 6.8 | T | `cancel order 1`, then reply `ok` | Not cancelled, question still open |
| 6.9 | T | *(only with `MvpOnly` off)* Tap a product's price row, later send only `3000` | **P0:** asks YES, price unchanged until then |
| 6.10 | T | *(only with `MvpOnly` off)* `mark all pending as shipped`, before yes mark one delivered from the dashboard, then `yes` | **P0:** delivered order stays delivered |
| 6.11 | T | *(only with `MvpOnly` off)* `sab customers ko batao: naya stock aaya`, pick channel and audience | **P0:** shows message + head count, sends only after YES |
| 6.12 | I | *(only if Payments is on)* Rs 500 receipt screenshot for an 1800 order | **P0:** order is not marked Paid |

## 7. Status, cancel, undo

| # | How | Send | Pass |
|---|---|---|---|
| 7.1 | V | "Ali wala parcel aaj rider ko pakra diya" | Ali's order shipped |
| 7.2 | T | `teen number cancel mat karna, bas rawana kar diya` | **P0:** #3 shipped, not cancelled |
| 7.3 | T | `order cancel karna ho to kya bolte hain` | **P0:** explanation only, nothing cancelled |
| 7.4 | V | "Hamza keh raha hai nahi chahiye, rehne do uska" | Asks yes first; after yes, chappal stock is back |
| 7.5 | T | `ghalti ho gayi, wapas lo` | Undoes 7.4 only; order and stock restored |
| 7.6 | T | `chappal hata do` | **P0:** asks before deleting the product |

## 8. Mixed and messy

| # | How | Send | Pass |
|---|---|---|---|
| 8.1 | V | "Ali ko ek lawn suit bhej do aur stole ka rate saat sau kar do" | Both happen; 700 goes on the stole |
| 8.2 | T | `shawl paanch aur aa gayi` | Stock +5, not an order |
| 8.3 | T | `shawl paanch Sara ko ja rahi hain` | Order, not stock |
| 8.4 | T | `Ali ko message kar do ke saman nikal gaya` | Does **not** claim it messaged Ali |
| 8.5 | V | Voice note with TV / traffic noise | Correct, or asks again. Never a guessed number |
| 8.6 | V | 2 seconds of silence | Says it could not hear |
| 8.7 | T | 3 messages in 2 seconds | Answered in order, none lost |

## 9. Last step: end of day

| # | How | Send | Pass |
|---|---|---|---|
| 9.1 | V | "آج کتنے کا کام ہوا ہے" | Summary, nothing saved |
| 9.2 | T | `orders today` | Count matches what you saved; cancelled not counted as sales |
| 9.3 | T | `pending orders` | Matches |
| 9.4 | T | `stock` | Every product matches your own pen-and-paper count |
| 9.5 | T | Excel / report export | File opens, totals match 9.2 |
| 9.6 | T | Restart the app, then `orders today` | Same answer, no data lost |

## Result sheet

| # | T/V/I | Bot reply | Pass / Fail | Note |
|---|---|---|---|---|

Launch bar: **every P0 passes** and at least 90% of the rest.

---

## What still fails (run 2026-12-16, after all fixes)

- `dotnet test`: 6,203 passed, **0 failed**, 24 skipped.
- With the opt-in acceptance tests on (`OTB_CONFIRM_ACCEPT=1`, confirmation + picture tests), only these 4 fail, and each one is a product decision:

| Failing test | Current behaviour | Test wants |
|---|---|---|
| `Product_acknowledgements_and_stray_text...` (`theek hai`) | Saves the product (on purpose, commit `e834c09`) | Not saved |
| `Product_acknowledgements_and_stray_text...` (`yes please`) | Saves the product (on purpose, same commit) | Not saved |
| `Product_acknowledgements_and_stray_text...` (unrelated sentence) | Drops the draft and tells the seller | Draft kept |
| `Caption_Products_on_a_register_never_parks_expense_rows...` | Offers the rows as expenses behind YES (a normal test pins this) | Ask products or ledger first |

Live AI accuracy, from `docs/mvp-launch-audit.md` (2026-12-15, **not re-run today**): 144/156 = 92% (gate 95%) and 247/300 = 82% (gate 90%). Real recorded voice and real photos have never been measured.

Re-run the opt-in set:

```bash
OTB_CONFIRM_ACCEPT=1 dotnet test --filter "FullyQualifiedName~OrderTrackerBot.Tests.Confirmation|FullyQualifiedName~PictureIntentAcceptanceTests"
```
