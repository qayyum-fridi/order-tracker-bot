# Multi-shop central number — design draft (not built)

Status: DECLINED — the owner chose to stay merchant-only; nothing was built. Kept for reference only. It reverses a current rule: today the bot serves the **merchant only and never messages buyers**
(`CLAUDE.md`, `docs/feature-notes.md`). Nothing below should start until that change is decided.

## What the code does today (why this is not a small change)

- Identity = sender phone. `Seller.WhatsAppPhoneNumber` is the key; `ConversationEngine` resolves the seller with
  `_db.Sellers...FirstOrDefaultAsync(s => s.WhatsAppPhoneNumber == phone)` (`ConversationEngine.cs:547`, `.Forms.cs:31`).
- `ConversationSession` is 1:1 with `Seller` (`SellerId`, `State`, `ContextJson`). One state machine per seller.
- Every entity is already scoped by `SellerId` (Product, Customer, Order, ...). That part of the proposal is already true.
- Consequence: **a buyer who messages the number today is treated as a new seller and put through onboarding.** Any central-number
  design must decide the sender's role *before* the engine runs.

## Flow

Role is resolved in the webhook path, before `ConversationEngine`, from the sender phone:

1. Phone matches a verified `Seller` -> existing engine, unchanged (shop-owner path).
2. Otherwise -> buyer path (new `BuyerEngine`, small, separate state machine). A phone is never both without an explicit switch.
3. Unknown phone sending a shop code/QR text (`SHOP-1234`) -> buyer path with that shop selected.
4. Unknown phone with no code -> buyer path asks "kaun si dukaan?" (name or code; recent shops as buttons).

Buyer path, per message: `BuyerSession { BuyerPhone, SelectedSellerId, State, ContextJson }`.
`SelectedSellerId` is set **only** from an explicit buyer choice or a verified code, never from AI output.
All catalog/price/stock reads take that `SellerId` as a parameter; the AI sees only that shop's catalog.

Order: buyer text/voice/photo -> same interpreter with buyer-role context -> deterministic matching against the selected shop's
catalog -> summary + total computed in code -> buyer YES -> `Order` saved under that `SellerId` as Pending, source `buyer_whatsapp`.

Shop owner notification: new buyer order is sent to the owner's chat. **WhatsApp rule:** a business-initiated message outside the
24h customer-service window must be an approved template. Owners who have not messaged recently need a template ("naya order
aaya, jawab dein"); the order details follow once they reply. This also applies to any buyer notification (status updates).

## Hard rules (test each)

- A buyer phone can never reach a seller command (cross-role test through `ConversationEngine`).
- A query without `SellerId` must not compile or must fail a guard test (like `TemplateGuardTests`): review every new `_db.` read.
- Buyer-order customer records are per `SellerId`; the same phone ordering from two shops makes two `Customer` rows.
- Shop code collisions/guessing: codes are random, not sequential, rate-limited per phone.
- Money, stock, totals: existing deterministic code (`OrderMoney`, `StockFootprint`), never the model.

## Build order (smallest first)

1. Role resolver + `BuyerSession` + shop code table + guard tests. No AI. Prove routing = 100% with tests.
2. Buyer catalog browse and typed order for ONE test shop; owner notification (template + follow-up).
3. Buyer voice/photo through the existing interpreter with buyer context.
4. QR/link per shop (`wa.me/<central>?text=SHOP-xxxx`).

## Open decisions (need the owner)

1. Confirm the pivot: the bot now messages buyers (affects privacy text, consent, the "never messages buyers" rule and docs).
2. Can one phone be both owner and buyer? (Recommended: no; owner uses a separate test number.)
3. Who verifies a shop owner (manual approval by you at first)?
4. Delivery vs pickup, and who tells the buyer the order status (needs templates).
5. Existing sellers on their own numbers: migrate to the central number, or run both?
